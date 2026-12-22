using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using kWiz.Core.Formatting;
using kWiz.Core.Models;

namespace kWiz.Core.Controls;

/// <summary>
/// High-performance custom WPF Squarified Treemap visualization synchronized with
/// DirectoryTreeGridControl and ExtensionBreakdownControl.
/// </summary>
public sealed class TreemapControl : FrameworkElement
{
    private readonly struct RenderedCell
    {
        public readonly Rect Bounds;
        public readonly FileNode Node;

        public RenderedCell(Rect bounds, FileNode node)
        {
            Bounds = bounds;
            Node = node;
        }
    }

    public static readonly DependencyProperty RootNodeProperty =
        DependencyProperty.Register(
            nameof(RootNode),
            typeof(FileNode),
            typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnRootNodeChanged));

    public static readonly DependencyProperty ZoomRootNodeProperty =
        DependencyProperty.Register(
            nameof(ZoomRootNode),
            typeof(FileNode),
            typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnZoomRootChanged));

    public static readonly DependencyProperty SelectedNodeProperty =
        DependencyProperty.Register(
            nameof(SelectedNode),
            typeof(FileNode),
            typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HighlightedExtensionProperty =
        DependencyProperty.Register(
            nameof(HighlightedExtension),
            typeof(string),
            typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly List<RenderedCell> _hitCells = new(4096);
    private readonly ToolTip _hoverTip;
    private FileNode? _hoveredNode;
    private readonly Typeface _labelTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public event EventHandler<FileNode?>? SelectedNodeChanged;
    public event EventHandler<FileNode?>? ZoomRootChanged;
    public event EventHandler<FileNode>? NodeRightClicked;

    public TreemapControl()
    {
        ClipToBounds = true;
        Focusable = true;
        _hoverTip = new ToolTip
        {
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6)
        };
        ToolTip = _hoverTip;
    }

    public FileNode? RootNode
    {
        get => (FileNode?)GetValue(RootNodeProperty);
        set => SetValue(RootNodeProperty, value);
    }

    public FileNode? ZoomRootNode
    {
        get => (FileNode?)GetValue(ZoomRootNodeProperty);
        set => SetValue(ZoomRootNodeProperty, value);
    }

    public FileNode? SelectedNode
    {
        get => (FileNode?)GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    public string? HighlightedExtension
    {
        get => (string?)GetValue(HighlightedExtensionProperty);
        set => SetValue(HighlightedExtensionProperty, value);
    }

    public void ZoomOutOneLevel()
    {
        FileNode? current = ZoomRootNode ?? RootNode;
        if (current?.Parent is not null && current != RootNode)
        {
            ZoomRootNode = current.Parent;
        }
        else
        {
            ZoomRootNode = RootNode;
        }
    }

    public void ResetZoom()
    {
        ZoomRootNode = RootNode;
    }

    /// <summary>
    /// Refreshes the Treemap after nodes are removed while preserving the user's
    /// current subfolder zoom target (stepping up to the nearest surviving parent only if the zoomed folder itself was deleted).
    /// </summary>
    public void RefreshAfterTreeMutation(FileNode? preferredSelection = null)
    {
        FileNode? root = RootNode;
        if (root is null)
        {
            InvalidateVisual();
            return;
        }

        FileNode? currentZoom = ZoomRootNode;
        if (currentZoom is not null && !ReferenceEquals(currentZoom, root))
        {
            while (currentZoom is not null && !ReferenceEquals(currentZoom, root) && !IsStillAttachedToRoot(currentZoom, root))
            {
                currentZoom = currentZoom.Parent;
            }

            ZoomRootNode = currentZoom ?? root;
        }

        SelectedNode = (preferredSelection is not null && IsStillAttachedToRoot(preferredSelection, root))
            ? preferredSelection
            : null;

        _hoveredNode = null;
        _hoverTip.IsOpen = false;
        InvalidateVisual();
    }

    private static bool IsStillAttachedToRoot(FileNode node, FileNode root)
    {
        if (ReferenceEquals(node, root))
        {
            return true;
        }

        FileNode child = node;
        FileNode? parent = node.Parent;
        while (parent is not null)
        {
            if (!parent.Children.Contains(child))
            {
                return false;
            }

            if (ReferenceEquals(parent, root))
            {
                return true;
            }

            child = parent;
            parent = parent.Parent;
        }

        return false;
    }

    private static void OnRootNodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TreemapControl ctrl)
        {
            ctrl.ZoomRootNode = e.NewValue as FileNode;
        }
    }

    private static void OnZoomRootChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TreemapControl ctrl)
        {
            ctrl.ZoomRootChanged?.Invoke(ctrl, e.NewValue as FileNode);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _hitCells.Clear();

        var fullRect = new Rect(0, 0, ActualWidth, ActualHeight);
        if (fullRect.Width < 10 || fullRect.Height < 10)
        {
            return;
        }

        var bgBrush = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        bgBrush.Freeze();
        dc.DrawRectangle(bgBrush, null, fullRect);

        FileNode? activeRoot = ZoomRootNode ?? RootNode;
        if (activeRoot is null || activeRoot.SizeBytes <= 0)
        {
            DrawCenteredPlaceholder(dc, fullRect, activeRoot is null
                ? "Select a drive or folder and click Scan to render the disk space treemap."
                : "No non-empty files in current view.");
            return;
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(150, 15, 23, 42)), 0.8);
        borderPen.Freeze();

        var dirFramePen = new Pen(new SolidColorBrush(Color.FromArgb(180, 51, 65, 85)), 1.0);
        dirFramePen.Freeze();

        var dirHeaderBrush = new SolidColorBrush(Color.FromArgb(210, 30, 41, 59));
        dirHeaderBrush.Freeze();

        RenderSubtree(
            dc,
            activeRoot,
            new Rect(2, 2, Math.Max(1, fullRect.Width - 4), Math.Max(1, fullRect.Height - 4)),
            depth: 0,
            maxDepth: 5,
            dpi: dpi,
            borderPen: borderPen,
            dirFramePen: dirFramePen,
            dirHeaderBrush: dirHeaderBrush);

        // Overlay selection & hover outlines
        DrawSelectionHighlight(dc, SelectedNode, Color.FromRgb(255, 255, 255), 2.2);
        if (_hoveredNode is not null && !ReferenceEquals(_hoveredNode, SelectedNode))
        {
            DrawSelectionHighlight(dc, _hoveredNode, Color.FromRgb(56, 189, 248), 1.6);
        }
    }

    private void RenderSubtree(
        DrawingContext dc,
        FileNode parent,
        Rect bounds,
        int depth,
        int maxDepth,
        double dpi,
        Pen borderPen,
        Pen dirFramePen,
        Brush dirHeaderBrush)
    {
        if (bounds.Width < 2.5 || bounds.Height < 2.5 || parent.SizeBytes <= 0)
        {
            return;
        }

        if (!parent.IsDirectory || parent.Children.Count == 0 || depth >= maxDepth || (bounds.Width < 18 && bounds.Height < 18))
        {
            DrawLeafCell(dc, parent, bounds, dpi, borderPen);
            return;
        }

        Rect innerBounds = bounds;
        if (depth > 0 && bounds.Width > 48 && bounds.Height > 36)
        {
            dc.DrawRectangle(null, dirFramePen, bounds);
            const double headerHeight = 15.0;
            var headerRect = new Rect(bounds.X, bounds.Y, bounds.Width, headerHeight);
            dc.DrawRectangle(dirHeaderBrush, null, headerRect);

            if (bounds.Width > 55)
            {
                DrawClippedText(
                    dc,
                    $"{parent.Name} ({ByteFormatter.FormatBytes(parent.SizeBytes)})",
                    new Rect(bounds.X + 4, bounds.Y + 1, bounds.Width - 8, headerHeight - 1),
                    Brushes.LightGray,
                    9.5,
                    dpi);
            }

            innerBounds = new Rect(
                bounds.X + 1.5,
                bounds.Y + headerHeight + 0.5,
                Math.Max(0, bounds.Width - 3.0),
                Math.Max(0, bounds.Height - headerHeight - 2.0));
        }

        if (innerBounds.Width < 2 || innerBounds.Height < 2)
        {
            return;
        }

        List<FileNode> visibleChildren = new(Math.Min(parent.Children.Count, 250));
        double totalArea = innerBounds.Width * innerBounds.Height;
        double totalSize = parent.SizeBytes;

        for (int i = 0; i < parent.Children.Count; i++)
        {
            FileNode child = parent.Children[i];
            if (child.SizeBytes <= 0)
            {
                continue;
            }

            double expectedPixelArea = (double)child.SizeBytes / totalSize * totalArea;
            if (expectedPixelArea < 4.0 && visibleChildren.Count >= 8)
            {
                break;
            }

            visibleChildren.Add(child);
            if (visibleChildren.Count >= 300)
            {
                break;
            }
        }

        if (visibleChildren.Count == 0)
        {
            DrawLeafCell(dc, parent, innerBounds, dpi, borderPen);
            return;
        }

        List<(FileNode Node, Rect Rect)> layout = SquarifyLayout(visibleChildren, innerBounds);
        foreach (var (childNode, childRect) in layout)
        {
            RenderSubtree(dc, childNode, childRect, depth + 1, maxDepth, dpi, borderPen, dirFramePen, dirHeaderBrush);
        }
    }

    private void DrawLeafCell(DrawingContext dc, FileNode node, Rect rect, double dpi, Pen borderPen)
    {
        if (rect.Width < 1.5 || rect.Height < 1.5)
        {
            return;
        }

        Color baseColor = node.IsDirectory
            ? Color.FromRgb(71, 85, 105)
            : ExtensionColorPalette.GetColor(node.Extension);

        string? filterExt = HighlightedExtension;
        bool dimmed = !string.IsNullOrEmpty(filterExt) &&
                      !string.Equals(node.Extension, filterExt, StringComparison.OrdinalIgnoreCase);

        if (dimmed)
        {
            byte gray = (byte)((baseColor.R + baseColor.G + baseColor.B) / 6);
            baseColor = Color.FromArgb(140, gray, (byte)(gray + 8), (byte)(gray + 18));
        }

        Color topColor = Lighten(baseColor, node.IsChecked ? 0.30 : 0.16);
        Color bottomColor = Darken(baseColor, 0.25);

        var gradient = new LinearGradientBrush(topColor, bottomColor, 45.0);
        gradient.Freeze();

        dc.DrawRectangle(gradient, borderPen, rect);
        _hitCells.Add(new RenderedCell(rect, node));

        if (node.IsChecked && rect.Width > 8 && rect.Height > 8)
        {
            var checkPen = new Pen(new SolidColorBrush(Color.FromRgb(250, 204, 21)), 1.6);
            checkPen.Freeze();
            dc.DrawRectangle(null, checkPen, new Rect(rect.X + 1, rect.Y + 1, rect.Width - 2, rect.Height - 2));
        }

        if (rect.Width >= 46 && rect.Height >= 18)
        {
            string label = rect.Height >= 32
                ? $"{node.Name}\n{ByteFormatter.FormatBytes(node.SizeBytes)}"
                : node.Name;
            DrawClippedText(
                dc,
                label,
                new Rect(rect.X + 4, rect.Y + 2, rect.Width - 8, rect.Height - 4),
                dimmed ? Brushes.Gray : Brushes.White,
                10.5,
                dpi);
        }
    }

    private void DrawSelectionHighlight(DrawingContext dc, FileNode? target, Color outlineColor, double thickness)
    {
        if (target is null)
        {
            return;
        }

        Rect? union = null;
        for (int i = 0; i < _hitCells.Count; i++)
        {
            FileNode cellNode = _hitCells[i].Node;
            if (ReferenceEquals(cellNode, target) || IsDescendantOf(cellNode, target))
            {
                union = union.HasValue ? Rect.Union(union.Value, _hitCells[i].Bounds) : _hitCells[i].Bounds;
            }
        }

        if (union.HasValue && union.Value.Width > 1 && union.Value.Height > 1)
        {
            var pen = new Pen(new SolidColorBrush(outlineColor), thickness);
            pen.Freeze();
            dc.DrawRectangle(null, pen, union.Value);
        }
    }

    private static bool IsDescendantOf(FileNode candidate, FileNode ancestor)
    {
        FileNode? cursor = candidate.Parent;
        while (cursor is not null)
        {
            if (ReferenceEquals(cursor, ancestor))
            {
                return true;
            }

            cursor = cursor.Parent;
        }

        return false;
    }

    private void DrawClippedText(DrawingContext dc, string text, Rect box, Brush brush, double fontSize, double dpi)
    {
        if (box.Width <= 4 || box.Height <= 4)
        {
            return;
        }

        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            _labelTypeface,
            fontSize,
            brush,
            dpi)
        {
            MaxTextWidth = box.Width,
            MaxTextHeight = box.Height,
            Trimming = TextTrimming.CharacterEllipsis
        };

        dc.PushClip(new RectangleGeometry(box));
        dc.DrawText(ft, new Point(box.X, box.Y));
        dc.Pop();
    }

    private void DrawCenteredPlaceholder(DrawingContext dc, Rect bounds, string text)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            _labelTypeface,
            13.5,
            new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            dpi)
        {
            MaxTextWidth = Math.Max(100, bounds.Width - 40),
            TextAlignment = TextAlignment.Center
        };

        dc.DrawText(ft, new Point(20, Math.Max(10, (bounds.Height - ft.Height) / 2.0)));
    }

    private static List<(FileNode Node, Rect Rect)> SquarifyLayout(List<FileNode> items, Rect bounds)
    {
        var results = new List<(FileNode, Rect)>(items.Count);
        double totalWeight = items.Sum(i => (double)i.SizeBytes);
        if (totalWeight <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return results;
        }

        double areaScale = (bounds.Width * bounds.Height) / totalWeight;
        Rect remaining = bounds;
        var currentRow = new List<(FileNode Node, double Area)>();

        int index = 0;
        while (index < items.Count && remaining.Width > 0.5 && remaining.Height > 0.5)
        {
            FileNode candidate = items[index];
            double area = Math.Max(0.1, candidate.SizeBytes * areaScale);
            double shortSide = Math.Min(remaining.Width, remaining.Height);

            if (currentRow.Count == 0)
            {
                currentRow.Add((candidate, area));
                index++;
                continue;
            }

            double currentWorst = WorstAspectRatio(currentRow, shortSide);
            currentRow.Add((candidate, area));
            double nextWorst = WorstAspectRatio(currentRow, shortSide);

            if (nextWorst <= currentWorst)
            {
                index++;
            }
            else
            {
                currentRow.RemoveAt(currentRow.Count - 1);
                remaining = LayoutRow(currentRow, remaining, results);
                currentRow.Clear();
            }
        }

        if (currentRow.Count > 0 && remaining.Width > 0.5 && remaining.Height > 0.5)
        {
            LayoutRow(currentRow, remaining, results);
        }

        return results;
    }

    private static double WorstAspectRatio(List<(FileNode Node, double Area)> row, double sideLength)
    {
        if (row.Count == 0 || sideLength <= 0)
        {
            return double.MaxValue;
        }

        double sum = 0;
        double min = double.MaxValue;
        double max = 0;
        for (int i = 0; i < row.Count; i++)
        {
            double a = row[i].Area;
            sum += a;
            if (a < min) min = a;
            if (a > max) max = a;
        }

        if (min <= 0 || sum <= 0)
        {
            return double.MaxValue;
        }

        double s2 = sum * sum;
        double w2 = sideLength * sideLength;
        return Math.Max((w2 * max) / s2, s2 / (w2 * min));
    }

    private static Rect LayoutRow(
        List<(FileNode Node, double Area)> row,
        Rect container,
        List<(FileNode, Rect)> output)
    {
        double rowArea = 0;
        for (int i = 0; i < row.Count; i++)
        {
            rowArea += row[i].Area;
        }

        bool horizontalSplit = container.Width >= container.Height;
        if (horizontalSplit)
        {
            double stripWidth = Math.Min(container.Width, rowArea / Math.Max(0.1, container.Height));
            double y = container.Y;
            for (int i = 0; i < row.Count; i++)
            {
                double h = stripWidth > 0 ? row[i].Area / stripWidth : 0;
                if (i == row.Count - 1)
                {
                    h = Math.Max(0, container.Bottom - y);
                }

                output.Add((row[i].Node, new Rect(container.X, y, stripWidth, Math.Max(0, h))));
                y += h;
            }

            return new Rect(
                container.X + stripWidth,
                container.Y,
                Math.Max(0, container.Width - stripWidth),
                container.Height);
        }
        else
        {
            double stripHeight = Math.Min(container.Height, rowArea / Math.Max(0.1, container.Width));
            double x = container.X;
            for (int i = 0; i < row.Count; i++)
            {
                double w = stripHeight > 0 ? row[i].Area / stripHeight : 0;
                if (i == row.Count - 1)
                {
                    w = Math.Max(0, container.Right - x);
                }

                output.Add((row[i].Node, new Rect(x, container.Y, Math.Max(0, w), stripHeight)));
                x += w;
            }

            return new Rect(
                container.X,
                container.Y + stripHeight,
                container.Width,
                Math.Max(0, container.Height - stripHeight));
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point pt = e.GetPosition(this);
        FileNode? hit = HitTestNode(pt);

        if (!ReferenceEquals(hit, _hoveredNode))
        {
            _hoveredNode = hit;
            InvalidateVisual();

            if (hit is not null)
            {
                FileNode viewRoot = ZoomRootNode ?? RootNode ?? hit;
                double pctOfView = viewRoot.SizeBytes > 0
                    ? (double)hit.SizeBytes / viewRoot.SizeBytes * 100.0
                    : 100.0;

                _hoverTip.Content =
                    $"{hit.FullPath}\n" +
                    $"Size: {ByteFormatter.FormatBytes(hit.SizeBytes)}  |  Allocated: {ByteFormatter.FormatBytes(hit.AllocatedBytes)} ({pctOfView:F2}% of view)\n" +
                    $"Type: {hit.Extension}  |  Modified: {(hit.LastModifiedUtc == default ? "N/A" : hit.LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))}";
                _hoverTip.IsOpen = true;
            }
            else
            {
                _hoverTip.IsOpen = false;
            }
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredNode is not null)
        {
            _hoveredNode = null;
            _hoverTip.IsOpen = false;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        FileNode? hit = HitTestNode(e.GetPosition(this));
        if (hit is null)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            FileNode? zoomTarget = hit.IsDirectory ? hit : hit.Parent;
            if (zoomTarget is not null && !ReferenceEquals(zoomTarget, ZoomRootNode))
            {
                ZoomRootNode = zoomTarget;
            }
        }
        else
        {
            SelectedNode = hit;
            SelectedNodeChanged?.Invoke(this, hit);
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        Focus();
        FileNode? hit = HitTestNode(e.GetPosition(this));
        if (hit is not null)
        {
            SelectedNode = hit;
            SelectedNodeChanged?.Invoke(this, hit);
            NodeRightClicked?.Invoke(this, hit);
            e.Handled = true;
        }
    }

    private FileNode? HitTestNode(Point pt)
    {
        for (int i = _hitCells.Count - 1; i >= 0; i--)
        {
            if (_hitCells[i].Bounds.Contains(pt))
            {
                return _hitCells[i].Node;
            }
        }

        return null;
    }

    private static Color Lighten(Color c, double factor)
    {
        return Color.FromArgb(
            c.A,
            (byte)Math.Min(255, c.R + (255 - c.R) * factor),
            (byte)Math.Min(255, c.G + (255 - c.G) * factor),
            (byte)Math.Min(255, c.B + (255 - c.B) * factor));
    }

    private static Color Darken(Color c, double factor)
    {
        return Color.FromArgb(
            c.A,
            (byte)Math.Max(0, c.R * (1.0 - factor)),
            (byte)Math.Max(0, c.G * (1.0 - factor)),
            (byte)Math.Max(0, c.B * (1.0 - factor)));
    }
}
