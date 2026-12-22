using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using kWiz.Core.Formatting;
using kWiz.Core.Models;
using kWiz.Core.Services;

namespace kWiz.Core.Controls;

public sealed class FlatTreeRowViewModel : INotifyPropertyChanged
{
    private bool _isExpanded;

    public FlatTreeRowViewModel(FileNode node, int depth)
    {
        Node = node;
        Depth = depth;
        BadgeBrush = CreateBadgeBrush(node);
        Node.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(FileNode.IsChecked))
            {
                OnPropertyChanged(nameof(IsChecked));
            }
        };
    }

    public FileNode Node { get; }
    public int Depth { get; }
    public Brush BadgeBrush { get; }

    public string Name => Node.Name;
    public string FullPath => Node.FullPath;

    public Thickness IndentMargin => new(Depth * 16, 0, 0, 0);

    public Visibility ExpandButtonVisibility =>
        Node.IsDirectory && Node.Children.Count > 0 ? Visibility.Visible : Visibility.Hidden;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ExpandGlyph));
            }
        }
    }

    public string ExpandGlyph => _isExpanded ? "▾" : "▸";

    public bool IsChecked
    {
        get => Node.IsChecked;
        set
        {
            if (Node.IsChecked != value)
            {
                Node.IsChecked = value;
                OnPropertyChanged();
            }
        }
    }

    public double PercentBarWidth => Math.Clamp(Node.PercentOfParent / 100.0 * 108.0, 0.0, 108.0);
    public string PercentText => $"{Node.PercentOfParent:F1}%";
    public string SizeText => ByteFormatter.FormatBytes(Node.SizeBytes);
    public string AllocatedText => ByteFormatter.FormatBytes(Node.AllocatedBytes);
    public string FileCountText => Node.IsDirectory ? $"{Node.FileCount:N0}" : "-";
    public string DirectoryCountText => Node.IsDirectory ? $"{Node.DirectoryCount:N0}" : "-";
    public string ModifiedText => Node.LastModifiedUtc == default
        ? "-"
        : Node.LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private static Brush CreateBadgeBrush(FileNode node)
    {
        Color c = node.IsDirectory
            ? Color.FromRgb(250, 204, 21)
            : ExtensionColorPalette.GetColor(node.Extension);
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public partial class DirectoryTreeGridControl : UserControl
{
    private readonly ObservableCollection<FlatTreeRowViewModel> _visibleRows = new();
    private readonly HashSet<FileNode> _checkedNodes = new();
    private FileNode? _root;
    private bool _suppressSelectionEvent;

    public event EventHandler<FileNode?>? SelectedNodeChanged;
    public event EventHandler<FileNode>? NodeDoubleClicked;
    public event EventHandler<FileNode>? NodeRightClicked;
    public event EventHandler? CheckedNodesChanged;

    public DirectoryTreeGridControl()
    {
        InitializeComponent();
        TreeListView.ItemsSource = _visibleRows;
        TreeListView.PreviewMouseRightButtonUp += TreeListView_PreviewMouseRightButtonUp;
    }

    public FileNode? SelectedNode => (TreeListView.SelectedItem as FlatTreeRowViewModel)?.Node;

    public void SetRoot(FileNode? root, bool scanTreeForPreChecked = false)
    {
        _root = root;
        _visibleRows.Clear();
        _checkedNodes.Clear();

        if (root is null)
        {
            CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (scanTreeForPreChecked)
        {
            SyncCheckedSetFromTree(root);
        }

        var rootVm = new FlatTreeRowViewModel(root, 0) { IsExpanded = true };
        _visibleRows.Add(rootVm);

        for (int i = 0; i < root.Children.Count; i++)
        {
            _visibleRows.Add(new FlatTreeRowViewModel(root.Children[i], 1));
        }

        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Determines the best surviving neighbor or parent directory to keep selected
    /// BEFORE deleted nodes are removed from their parent Children lists.
    /// </summary>
    public FileNode? FindSurvivingFocusTarget(IReadOnlyList<FileNode> targetsAboutToBeRemoved)
    {
        if (_root is null || targetsAboutToBeRemoved.Count == 0)
        {
            return SelectedNode;
        }

        var removingSet = new HashSet<FileNode>(targetsAboutToBeRemoved);
        FileNode anchor = (SelectedNode is not null && IsInOrDescendantOfSet(SelectedNode, removingSet))
            ? FindTopRemovedAncestor(SelectedNode, removingSet)
            : targetsAboutToBeRemoved[0];

        if (SelectedNode is not null && !IsInOrDescendantOfSet(SelectedNode, removingSet))
        {
            return SelectedNode;
        }

        FileNode? parent = anchor.Parent;
        if (parent is null)
        {
            return _root;
        }

        List<FileNode> siblings = parent.Children;
        int idx = siblings.IndexOf(anchor);
        if (idx >= 0)
        {
            for (int next = idx + 1; next < siblings.Count; next++)
            {
                if (!removingSet.Contains(siblings[next]))
                {
                    return siblings[next];
                }
            }

            for (int prev = idx - 1; prev >= 0; prev--)
            {
                if (!removingSet.Contains(siblings[prev]))
                {
                    return siblings[prev];
                }
            }
        }

        return parent;
    }

    /// <summary>
    /// Re-projects visible rows in place after a file cleanup action without collapsing
    /// expanded folders or resetting the user's vertical scroll position back to the drive root.
    /// </summary>
    public void RefreshInPlace(FileNode? preferredSelection = null)
    {
        if (_root is null)
        {
            _visibleRows.Clear();
            _checkedNodes.Clear();
            CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        // 1. Capture currently expanded directories and scroll offset
        var expandedDirs = new HashSet<FileNode> { _root };
        for (int i = 0; i < _visibleRows.Count; i++)
        {
            FlatTreeRowViewModel row = _visibleRows[i];
            if (row.IsExpanded && row.Node.IsDirectory && IsAttachedToRoot(row.Node, _root))
            {
                expandedDirs.Add(row.Node);
            }
        }

        FileNode? targetSelect = (preferredSelection is not null && IsAttachedToRoot(preferredSelection, _root))
            ? preferredSelection
            : (SelectedNode is not null && IsAttachedToRoot(SelectedNode, _root) ? SelectedNode : null);

        // Ensure ancestors of targetSelect remain expanded
        FileNode? anc = targetSelect?.Parent;
        while (anc is not null)
        {
            expandedDirs.Add(anc);
            anc = anc.Parent;
        }

        // 2. Purge any deleted nodes from _checkedNodes
        _checkedNodes.RemoveWhere(n => !IsAttachedToRoot(n, _root) || !n.IsChecked);

        ScrollViewer? sv = FindScrollViewer(TreeListView);
        double savedVerticalOffset = sv?.VerticalOffset ?? 0.0;

        // 3. Re-project only the expanded subtree rows with updated rolled-up sizes & percentages
        var rebuilt = new List<FlatTreeRowViewModel>(Math.Max(32, _visibleRows.Count));
        var stack = new Stack<(FileNode Node, int Depth)>(64);
        stack.Push((_root, 0));

        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            bool shouldExpand = node.IsDirectory && node.Children.Count > 0 && expandedDirs.Contains(node);
            var vm = new FlatTreeRowViewModel(node, depth)
            {
                IsExpanded = shouldExpand
            };
            rebuilt.Add(vm);

            if (shouldExpand)
            {
                List<FileNode> children = node.Children;
                for (int i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push((children[i], depth + 1));
                }
            }
        }

        _suppressSelectionEvent = true;
        try
        {
            _visibleRows.Clear();
            for (int i = 0; i < rebuilt.Count; i++)
            {
                _visibleRows.Add(rebuilt[i]);
            }

            if (targetSelect is not null)
            {
                FlatTreeRowViewModel? match = _visibleRows.FirstOrDefault(r => ReferenceEquals(r.Node, targetSelect));
                if (match is not null)
                {
                    TreeListView.SelectedItem = match;
                }
            }

            TreeListView.UpdateLayout();
            sv?.ScrollToVerticalOffset(savedVerticalOffset);
        }
        finally
        {
            _suppressSelectionEvent = false;
        }

        SelectedNodeChanged?.Invoke(this, SelectedNode);
        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<FileNode> GetCheckedNodes()
    {
        return StandardFileActionService.DeduplicateTopLevelTargets(_checkedNodes);
    }

    public void SetCheckedNodes(IEnumerable<FileNode> nodesToSelect, bool clearExisting = true)
    {
        if (clearExisting && _root is not null)
        {
            ClearCheckedRecursive(_root);
            _checkedNodes.Clear();
        }

        foreach (FileNode node in nodesToSelect)
        {
            node.IsChecked = true;
            _checkedNodes.Add(node);
        }

        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearCheckedNodes()
    {
        if (_root is not null)
        {
            ClearCheckedRecursive(_root);
        }

        _checkedNodes.Clear();
        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RevealAndSelectNode(FileNode? target)
    {
        if (target is null || _root is null)
        {
            return;
        }

        var lineage = new Stack<FileNode>();
        FileNode? cursor = target;
        while (cursor is not null)
        {
            lineage.Push(cursor);
            if (ReferenceEquals(cursor, _root))
            {
                break;
            }

            cursor = cursor.Parent;
        }

        FlatTreeRowViewModel? foundVm = null;
        while (lineage.Count > 0)
        {
            FileNode step = lineage.Pop();
            foundVm = _visibleRows.FirstOrDefault(r => ReferenceEquals(r.Node, step));
            if (foundVm is null)
            {
                break;
            }

            if (lineage.Count > 0 && foundVm.Node.IsDirectory && !foundVm.IsExpanded)
            {
                ExpandRow(foundVm);
            }
        }

        if (foundVm is not null)
        {
            _suppressSelectionEvent = true;
            try
            {
                TreeListView.SelectedItem = foundVm;
                TreeListView.ScrollIntoView(foundVm);
            }
            finally
            {
                _suppressSelectionEvent = false;
            }
        }
    }

    private void ExpandButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FlatTreeRowViewModel row)
        {
            ToggleRowExpansion(row);
        }
    }

    private void ToggleRowExpansion(FlatTreeRowViewModel row)
    {
        if (!row.Node.IsDirectory || row.Node.Children.Count == 0)
        {
            return;
        }

        if (row.IsExpanded)
        {
            CollapseRow(row);
        }
        else
        {
            ExpandRow(row);
        }
    }

    private void ExpandRow(FlatTreeRowViewModel row)
    {
        int index = _visibleRows.IndexOf(row);
        if (index < 0)
        {
            return;
        }

        row.IsExpanded = true;
        int insertIndex = index + 1;
        int childDepth = row.Depth + 1;

        for (int i = 0; i < row.Node.Children.Count; i++)
        {
            _visibleRows.Insert(insertIndex + i, new FlatTreeRowViewModel(row.Node.Children[i], childDepth));
        }
    }

    private void CollapseRow(FlatTreeRowViewModel row)
    {
        int index = _visibleRows.IndexOf(row);
        if (index < 0)
        {
            return;
        }

        row.IsExpanded = false;
        int removeIndex = index + 1;
        while (removeIndex < _visibleRows.Count && _visibleRows[removeIndex].Depth > row.Depth)
        {
            _visibleRows.RemoveAt(removeIndex);
        }
    }

    private void RowCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FlatTreeRowViewModel row)
        {
            if (row.Node.IsChecked)
            {
                _checkedNodes.Add(row.Node);
            }
            else
            {
                _checkedNodes.Remove(row.Node);
            }

            CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void TreeListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvent)
        {
            return;
        }

        SelectedNodeChanged?.Invoke(this, SelectedNode);
    }

    private void TreeListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TreeListView.SelectedItem is FlatTreeRowViewModel row)
        {
            if (row.Node.IsDirectory && row.Node.Children.Count > 0)
            {
                ToggleRowExpansion(row);
            }

            NodeDoubleClicked?.Invoke(this, row.Node);
        }
    }

    private void TreeListView_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && current is not ListViewItem)
        {
            if (current is ScrollBar)
            {
                return;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        if (current is ListViewItem item && item.DataContext is FlatTreeRowViewModel row)
        {
            TreeListView.SelectedItem = row;
            e.Handled = true;
            NodeRightClicked?.Invoke(this, row.Node);
        }
    }

    private static bool IsAttachedToRoot(FileNode node, FileNode root)
    {
        if (ReferenceEquals(node, root))
        {
            return true;
        }

        FileNode? child = node;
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

    private static bool IsInOrDescendantOfSet(FileNode candidate, HashSet<FileNode> set)
    {
        FileNode? cursor = candidate;
        while (cursor is not null)
        {
            if (set.Contains(cursor))
            {
                return true;
            }

            cursor = cursor.Parent;
        }

        return false;
    }

    private static FileNode FindTopRemovedAncestor(FileNode candidate, HashSet<FileNode> set)
    {
        FileNode best = candidate;
        FileNode? cursor = candidate;
        while (cursor is not null)
        {
            if (set.Contains(cursor))
            {
                best = cursor;
            }

            cursor = cursor.Parent;
        }

        return best;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv)
        {
            return sv;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            ScrollViewer? found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private void SyncCheckedSetFromTree(FileNode root)
    {
        var stack = new Stack<FileNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            FileNode n = stack.Pop();
            if (n.IsChecked)
            {
                _checkedNodes.Add(n);
            }

            for (int i = 0; i < n.Children.Count; i++)
            {
                stack.Push(n.Children[i]);
            }
        }
    }

    private static void ClearCheckedRecursive(FileNode root)
    {
        var stack = new Stack<FileNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            FileNode n = stack.Pop();
            if (n.IsChecked)
            {
                n.IsChecked = false;
            }

            for (int i = 0; i < n.Children.Count; i++)
            {
                stack.Push(n.Children[i]);
            }
        }
    }
}
