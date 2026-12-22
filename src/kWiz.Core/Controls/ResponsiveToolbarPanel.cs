using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace kWiz.Core.Controls;

/// <summary>
/// Single-row toolbar panel that keeps trailing items right-aligned when space permits
/// and automatically wraps overflow items onto subsequent rows without clipping when narrowed.
/// </summary>
public sealed class ResponsiveToolbarPanel : Panel
{
    public static readonly DependencyProperty ItemSpacingProperty =
        DependencyProperty.Register(
            nameof(ItemSpacing),
            typeof(double),
            typeof(ResponsiveToolbarPanel),
            new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty RowSpacingProperty =
        DependencyProperty.Register(
            nameof(RowSpacing),
            typeof(double),
            typeof(ResponsiveToolbarPanel),
            new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty AlignRightProperty =
        DependencyProperty.RegisterAttached(
            "AlignRight",
            typeof(bool),
            typeof(ResponsiveToolbarPanel),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentArrange));

    public double ItemSpacing
    {
        get => (double)GetValue(ItemSpacingProperty);
        set => SetValue(ItemSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => (double)GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    public static bool GetAlignRight(DependencyObject element) =>
        (bool)element.GetValue(AlignRightProperty);

    public static void SetAlignRight(DependencyObject element, bool value) =>
        element.SetValue(AlignRightProperty, value);

    private sealed class ToolbarRow
    {
        public readonly List<UIElement> LeftItems = new();
        public readonly List<UIElement> RightItems = new();
        public double TotalWidth;
        public double MaxHeight;

        public int Count => LeftItems.Count + RightItems.Count;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = double.IsInfinity(availableSize.Width)
            ? double.MaxValue
            : Math.Max(1.0, availableSize.Width);

        double itemGap = Math.Max(0.0, ItemSpacing);
        double rowGap = Math.Max(0.0, RowSpacing);
        var childConstraint = new Size(maxWidth, double.PositiveInfinity);

        var rows = new List<ToolbarRow>(2);
        var currentRow = new ToolbarRow();

        foreach (UIElement? child in InternalChildren)
        {
            if (child is null)
            {
                continue;
            }

            if (child.Visibility == Visibility.Collapsed)
            {
                child.Measure(Size.Empty);
                continue;
            }

            child.Measure(childConstraint);
            Size desired = child.DesiredSize;

            double neededGap = currentRow.Count > 0 ? itemGap : 0.0;
            if (currentRow.Count > 0 && currentRow.TotalWidth + neededGap + desired.Width > maxWidth)
            {
                rows.Add(currentRow);
                currentRow = new ToolbarRow();
                neededGap = 0.0;
            }

            if (GetAlignRight(child))
            {
                currentRow.RightItems.Add(child);
            }
            else
            {
                currentRow.LeftItems.Add(child);
            }

            currentRow.TotalWidth += neededGap + desired.Width;
            if (desired.Height > currentRow.MaxHeight)
            {
                currentRow.MaxHeight = desired.Height;
            }
        }

        if (currentRow.Count > 0)
        {
            rows.Add(currentRow);
        }

        if (rows.Count == 0)
        {
            return Size.Empty;
        }

        double widest = 0.0;
        double totalHeight = 0.0;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].TotalWidth > widest)
            {
                widest = rows[i].TotalWidth;
            }

            totalHeight += rows[i].MaxHeight;
            if (i > 0)
            {
                totalHeight += rowGap;
            }
        }

        double resultWidth = double.IsInfinity(availableSize.Width)
            ? widest
            : Math.Min(availableSize.Width, widest);

        return new Size(resultWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double maxWidth = Math.Max(1.0, finalSize.Width);
        double itemGap = Math.Max(0.0, ItemSpacing);
        double rowGap = Math.Max(0.0, RowSpacing);

        var rows = new List<ToolbarRow>(2);
        var currentRow = new ToolbarRow();

        foreach (UIElement? child in InternalChildren)
        {
            if (child is null || child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            Size desired = child.DesiredSize;
            double neededGap = currentRow.Count > 0 ? itemGap : 0.0;
            if (currentRow.Count > 0 && currentRow.TotalWidth + neededGap + desired.Width > maxWidth)
            {
                rows.Add(currentRow);
                currentRow = new ToolbarRow();
                neededGap = 0.0;
            }

            if (GetAlignRight(child))
            {
                currentRow.RightItems.Add(child);
            }
            else
            {
                currentRow.LeftItems.Add(child);
            }

            currentRow.TotalWidth += neededGap + desired.Width;
            if (desired.Height > currentRow.MaxHeight)
            {
                currentRow.MaxHeight = desired.Height;
            }
        }

        if (currentRow.Count > 0)
        {
            rows.Add(currentRow);
        }

        double y = 0.0;
        for (int r = 0; r < rows.Count; r++)
        {
            ToolbarRow row = rows[r];
            double leftX = 0.0;

            for (int i = 0; i < row.LeftItems.Count; i++)
            {
                UIElement item = row.LeftItems[i];
                Size sz = item.DesiredSize;
                double w = Math.Min(sz.Width, Math.Max(0.0, maxWidth - leftX));
                double top = y + Math.Max(0.0, (row.MaxHeight - sz.Height) / 2.0);
                item.Arrange(new Rect(leftX, top, w, sz.Height));
                leftX += w + itemGap;
            }

            if (row.RightItems.Count > 0)
            {
                double rightBlockWidth = 0.0;
                for (int i = 0; i < row.RightItems.Count; i++)
                {
                    if (i > 0) rightBlockWidth += itemGap;
                    rightBlockWidth += row.RightItems[i].DesiredSize.Width;
                }

                double minStart = row.LeftItems.Count > 0 ? leftX : 0.0;
                double rightX = Math.Max(minStart, maxWidth - rightBlockWidth);

                for (int i = 0; i < row.RightItems.Count; i++)
                {
                    UIElement item = row.RightItems[i];
                    Size sz = item.DesiredSize;
                    double w = Math.Min(sz.Width, Math.Max(0.0, maxWidth - rightX));
                    double top = y + Math.Max(0.0, (row.MaxHeight - sz.Height) / 2.0);
                    item.Arrange(new Rect(rightX, top, w, sz.Height));
                    rightX += w + itemGap;
                }
            }

            y += row.MaxHeight + rowGap;
        }

        return finalSize;
    }
}
