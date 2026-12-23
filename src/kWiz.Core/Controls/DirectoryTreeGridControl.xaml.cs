using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using kWiz.Core.Formatting;
using kWiz.Core.Models;
using kWiz.Core.Scanning;
using kWiz.Core.Services;

namespace kWiz.Core.Controls;

public sealed class FlatTreeRowViewModel : INotifyPropertyChanged
{
    private bool _isExpanded;

    public FlatTreeRowViewModel(FileNode node, int depth, bool hasVisibleChildren)
    {
        Node = node;
        Depth = depth;
        HasVisibleChildren = hasVisibleChildren;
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
    public bool HasVisibleChildren { get; }
    public Brush BadgeBrush { get; }

    public string Name => Node.Name;
    public string FullPath => Node.FullPath;

    public Thickness IndentMargin => new(Depth * 16, 0, 0, 0);

    public Visibility ExpandButtonVisibility =>
        Node.IsDirectory && HasVisibleChildren ? Visibility.Visible : Visibility.Hidden;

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

    internal static Brush CreateBadgeBrush(FileNode node)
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

public sealed class DuplicateRowViewModel : INotifyPropertyChanged
{
    private static readonly Brush EvenPairBrush = CreateFrozen(0x38, 0xBD, 0xF8);
    private static readonly Brush OddPairBrush = CreateFrozen(0xA7, 0xF3, 0xD0);

    public DuplicateRowViewModel(
        FileNode node,
        int groupNumber,
        int indexInGroup,
        int groupCount,
        string sha256Hex)
    {
        Node = node;
        GroupNumber = groupNumber;
        BadgeBrush = FlatTreeRowViewModel.CreateBadgeBrush(node);
        PairAccentBrush = (groupNumber % 2 == 1) ? EvenPairBrush : OddPairBrush;

        PairBracketGlyph = indexInGroup == 0
            ? "┌"
            : (indexInGroup == groupCount - 1 ? "└" : "├");

        string shortHash = sha256Hex.Length >= 8 ? sha256Hex.Substring(0, 8) : sha256Hex;
        PairSummaryText = groupCount == 2
            ? $"Pair #{groupNumber} ({shortHash})"
            : $"Set #{groupNumber} ({indexInGroup + 1}/{groupCount})";

        ParentDirectoryPath = node.Parent?.FullPath
            ?? Path.GetDirectoryName(node.FullPath)
            ?? string.Empty;

        Node.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(FileNode.IsChecked))
            {
                OnPropertyChanged(nameof(IsChecked));
            }
        };
    }

    public FileNode Node { get; }
    public int GroupNumber { get; }
    public Brush BadgeBrush { get; }
    public Brush PairAccentBrush { get; }
    public string PairBracketGlyph { get; }
    public string PairSummaryText { get; }
    public string ParentDirectoryPath { get; }

    public string Name => Node.Name;
    public string FullPath => Node.FullPath;
    public string SizeText => ByteFormatter.FormatBytes(Node.SizeBytes);
    public string ModifiedText => Node.LastModifiedUtc == default
        ? "-"
        : Node.LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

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

    private static Brush CreateFrozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public partial class DirectoryTreeGridControl : UserControl
{
    private static readonly SolidColorBrush MenuDividerBrush = CreateFrozenBrush(0x33, 0x41, 0x55);
    private static readonly SolidColorBrush MenuHoverBrush = CreateFrozenBrush(0x1E, 0x3A, 0x5F);
    private static readonly SolidColorBrush MenuSectionBrush = CreateFrozenBrush(0x64, 0x74, 0x8B);
    private static readonly SolidColorBrush MenuTextPrimaryBrush = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush MenuAccentBrush = CreateFrozenBrush(0x38, 0xBD, 0xF8);
    private static readonly SolidColorBrush EyeFilterActiveBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);

    private readonly ObservableCollection<FlatTreeRowViewModel> _visibleRows = new();
    private readonly ObservableCollection<DuplicateRowViewModel> _duplicateRows = new();
    private readonly HashSet<FileNode> _checkedNodes = new();
    private readonly TreeViewFilterSettings _filterSettings = new();

    private List<DuplicateFileGroup> _activeDuplicateGroups = new();
    private FileNode? _root;
    private bool _isDuplicatesMode;
    private bool _suppressSelectionEvent;
    private long _eyePopupClosedTick;

    public event EventHandler<FileNode?>? SelectedNodeChanged;
    public event EventHandler<FileNode>? NodeDoubleClicked;
    public event EventHandler<FileNode>? NodeRightClicked;
    public event EventHandler? CheckedNodesChanged;
    public event EventHandler? ViewFiltersChanged;
    public event EventHandler<bool>? DuplicatesModeChanged;

    public DirectoryTreeGridControl()
    {
        InitializeComponent();
        TreeListView.ItemsSource = _visibleRows;
        DuplicatesListView.ItemsSource = _duplicateRows;

        TreeListView.PreviewMouseRightButtonUp += ListView_PreviewMouseRightButtonUp;
        DuplicatesListView.PreviewMouseRightButtonUp += ListView_PreviewMouseRightButtonUp;

        EyeViewMenuPopup.Closed += (_, _) => _eyePopupClosedTick = Environment.TickCount64;
    }

    public TreeViewFilterSettings FilterSettings => _filterSettings;
    public bool IsDuplicatesMode => _isDuplicatesMode;

    public FileNode? SelectedNode => _isDuplicatesMode
        ? (DuplicatesListView.SelectedItem as DuplicateRowViewModel)?.Node
        : (TreeListView.SelectedItem as FlatTreeRowViewModel)?.Node;

    public IReadOnlyList<FileNode> GetMultiSelectedNodes()
    {
        var list = new List<FileNode>();
        if (_isDuplicatesMode)
        {
            foreach (object? item in DuplicatesListView.SelectedItems)
            {
                if (item is DuplicateRowViewModel dup)
                {
                    list.Add(dup.Node);
                }
            }
        }
        else
        {
            foreach (object? item in TreeListView.SelectedItems)
            {
                if (item is FlatTreeRowViewModel row)
                {
                    list.Add(row.Node);
                }
            }
        }

        return list;
    }

    /// <summary>
    /// Unified target resolution combining explicit CheckBoxes with Ctrl+Click / Shift+Click / Shift+Arrow multi-selection.
    /// </summary>
    public IReadOnlyList<FileNode> GetActionTargets()
    {
        IReadOnlyList<FileNode> selectedRows = GetMultiSelectedNodes();
        if (selectedRows.Count > 1)
        {
            return StandardFileActionService.DeduplicateTopLevelTargets(_checkedNodes.Concat(selectedRows));
        }

        if (_checkedNodes.Count > 0)
        {
            return StandardFileActionService.DeduplicateTopLevelTargets(_checkedNodes);
        }

        if (selectedRows.Count == 1)
        {
            return selectedRows;
        }

        return Array.Empty<FileNode>();
    }

    public (int Count, long TotalBytes, string Prefix) GetSelectionSummary()
    {
        IReadOnlyList<FileNode> selectedRows = GetMultiSelectedNodes();
        if (_checkedNodes.Count > 0 && selectedRows.Count <= 1)
        {
            IReadOnlyList<FileNode> dedup = StandardFileActionService.DeduplicateTopLevelTargets(_checkedNodes);
            return (dedup.Count, dedup.Sum(n => n.SizeBytes), "Checked");
        }

        if (selectedRows.Count > 1)
        {
            IReadOnlyList<FileNode> combined = StandardFileActionService.DeduplicateTopLevelTargets(_checkedNodes.Concat(selectedRows));
            string label = _checkedNodes.Count > 0 ? "Checked + Selected" : "Selected";
            return (combined.Count, combined.Sum(n => n.SizeBytes), label);
        }

        if (selectedRows.Count == 1 && selectedRows[0].Parent is not null)
        {
            return (1, selectedRows[0].SizeBytes, "Selected");
        }

        return (0, 0L, "Selected");
    }

    public void RegisterCustomFilterRule(CustomViewFilterRule rule)
    {
        _filterSettings.CustomRules.RemoveAll(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase));
        _filterSettings.CustomRules.Add(rule);
        UpdateEyeIconIndicator();
    }

    public void SetRoot(FileNode? root, bool scanTreeForPreChecked = false)
    {
        ExitDuplicatesModeInternal(notify: _isDuplicatesMode);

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

        List<FileNode> rootChildren = GetFilteredSortedChildren(root);
        var rootVm = new FlatTreeRowViewModel(root, 0, rootChildren.Count > 0) { IsExpanded = true };
        _visibleRows.Add(rootVm);

        for (int i = 0; i < rootChildren.Count; i++)
        {
            FileNode child = rootChildren[i];
            bool childHasVisible = child.IsDirectory && HasAnyVisibleChild(child);
            _visibleRows.Add(new FlatTreeRowViewModel(child, 1, childHasVisible));
        }

        UpdateSortHeaderLabels();
        UpdateEyeIconIndicator();
        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void EnterDuplicatesMode(IReadOnlyList<DuplicateFileGroup> groups)
    {
        _activeDuplicateGroups = groups.ToList();
        _isDuplicatesMode = true;

        RebuildDuplicateRowsFromGroups();

        TreeListView.Visibility = Visibility.Collapsed;
        DuplicatesListView.Visibility = Visibility.Visible;
        DuplicatesModeBanner.Visibility = Visibility.Visible;

        DuplicatesModeChanged?.Invoke(this, true);
        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ExitDuplicatesMode()
    {
        ExitDuplicatesModeInternal(notify: true);
    }

    private void ExitDuplicatesModeInternal(bool notify)
    {
        if (!_isDuplicatesMode)
        {
            return;
        }

        _isDuplicatesMode = false;
        _duplicateRows.Clear();
        _activeDuplicateGroups.Clear();

        DuplicatesModeBanner.Visibility = Visibility.Collapsed;
        DuplicatesListView.Visibility = Visibility.Collapsed;
        TreeListView.Visibility = Visibility.Visible;

        if (notify)
        {
            DuplicatesModeChanged?.Invoke(this, false);
            CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RebuildDuplicateRowsFromGroups()
    {
        _duplicateRows.Clear();
        long totalReclaimable = 0;
        int survivingGroups = 0;

        for (int g = 0; g < _activeDuplicateGroups.Count; g++)
        {
            DuplicateFileGroup grp = _activeDuplicateGroups[g];
            List<FileNode> liveFiles = _root is null
                ? grp.Files
                : grp.Files.Where(f => IsAttachedToRoot(f, _root) && NodeFilterClassifier.ShouldDisplayNode(f, _filterSettings)).ToList();

            if (liveFiles.Count < 2)
            {
                continue;
            }

            survivingGroups++;
            totalReclaimable += grp.FileSizeBytes * (liveFiles.Count - 1);

            for (int i = 0; i < liveFiles.Count; i++)
            {
                _duplicateRows.Add(new DuplicateRowViewModel(
                    liveFiles[i],
                    survivingGroups,
                    i,
                    liveFiles.Count,
                    grp.Sha256Hex));
            }
        }

        DuplicatesBannerText.Text = survivingGroups > 0
            ? $"Duplicates-Only View — {survivingGroups:N0} matched group(s) ({_duplicateRows.Count:N0} files) | {ByteFormatter.FormatBytes(totalReclaimable)} reclaimable"
            : "Duplicates-Only View — 0 duplicate pairs found in current scan";
    }

    public FileNode? FindSurvivingFocusTarget(IReadOnlyList<FileNode> targetsAboutToBeRemoved)
    {
        if (_root is null || targetsAboutToBeRemoved.Count == 0)
        {
            return SelectedNode;
        }

        var removingSet = new HashSet<FileNode>(targetsAboutToBeRemoved);

        if (_isDuplicatesMode)
        {
            for (int i = 0; i < _duplicateRows.Count; i++)
            {
                if (!IsInOrDescendantOfSet(_duplicateRows[i].Node, removingSet))
                {
                    return _duplicateRows[i].Node;
                }
            }

            return null;
        }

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

        List<FileNode> siblings = GetFilteredSortedChildren(parent);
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
    /// Re-projects visible rows in place after a file cleanup or sort/filter toggle without collapsing
    /// expanded folders or resetting the user's vertical scroll position back to the drive root.
    /// </summary>
    public void RefreshInPlace(FileNode? preferredSelection = null)
    {
        if (_root is null)
        {
            _visibleRows.Clear();
            _duplicateRows.Clear();
            _checkedNodes.Clear();
            CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _checkedNodes.RemoveWhere(n => !IsAttachedToRoot(n, _root) || !n.IsChecked);

        if (_isDuplicatesMode)
        {
            ScrollViewer? dupSv = FindScrollViewer(DuplicatesListView);
            double savedDupOffset = dupSv?.VerticalOffset ?? 0.0;
            RebuildDuplicateRowsFromGroups();

            if (preferredSelection is not null)
            {
                DuplicateRowViewModel? dupMatch = _duplicateRows.FirstOrDefault(r => ReferenceEquals(r.Node, preferredSelection));
                if (dupMatch is not null)
                {
                    DuplicatesListView.SelectedItem = dupMatch;
                }
            }

            DuplicatesListView.UpdateLayout();
            dupSv?.ScrollToVerticalOffset(savedDupOffset);
            SelectedNodeChanged?.Invoke(this, SelectedNode);
            CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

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

        FileNode? anc = targetSelect?.Parent;
        while (anc is not null)
        {
            expandedDirs.Add(anc);
            anc = anc.Parent;
        }

        ScrollViewer? sv = FindScrollViewer(TreeListView);
        double savedVerticalOffset = sv?.VerticalOffset ?? 0.0;

        var rebuilt = new List<FlatTreeRowViewModel>(Math.Max(32, _visibleRows.Count));
        var stack = new Stack<(FileNode Node, int Depth)>(64);
        stack.Push((_root, 0));

        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            List<FileNode>? visibleChildren = node.IsDirectory ? GetFilteredSortedChildren(node) : null;
            bool hasChildren = visibleChildren is { Count: > 0 };
            bool shouldExpand = hasChildren && expandedDirs.Contains(node);

            var vm = new FlatTreeRowViewModel(node, depth, hasChildren)
            {
                IsExpanded = shouldExpand
            };
            rebuilt.Add(vm);

            if (shouldExpand && visibleChildren is not null)
            {
                for (int i = visibleChildren.Count - 1; i >= 0; i--)
                {
                    stack.Push((visibleChildren[i], depth + 1));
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

        UpdateSortHeaderLabels();
        UpdateEyeIconIndicator();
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
        TreeListView.SelectedItems.Clear();
        DuplicatesListView.SelectedItems.Clear();
        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RevealAndSelectNode(FileNode? target)
    {
        if (target is null || _root is null)
        {
            return;
        }

        if (_isDuplicatesMode)
        {
            DuplicateRowViewModel? dupVm = _duplicateRows.FirstOrDefault(r => ReferenceEquals(r.Node, target));
            if (dupVm is not null)
            {
                _suppressSelectionEvent = true;
                try
                {
                    DuplicatesListView.SelectedItems.Clear();
                    DuplicatesListView.SelectedItem = dupVm;
                    DuplicatesListView.ScrollIntoView(dupVm);
                }
                finally
                {
                    _suppressSelectionEvent = false;
                }
            }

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
                TreeListView.SelectedItems.Clear();
                TreeListView.SelectedItem = foundVm;
                TreeListView.ScrollIntoView(foundVm);
            }
            finally
            {
                _suppressSelectionEvent = false;
            }
        }
    }

    public void SortByColumn(TreeSortColumn column, TreeSortDirection? explicitDirection = null)
    {
        if (explicitDirection.HasValue)
        {
            _filterSettings.SortColumn = column;
            _filterSettings.SortDirection = explicitDirection.Value;
        }
        else if (_filterSettings.SortColumn == column)
        {
            _filterSettings.SortDirection = _filterSettings.SortDirection == TreeSortDirection.Descending
                ? TreeSortDirection.Ascending
                : TreeSortDirection.Descending;
        }
        else
        {
            _filterSettings.SortColumn = column;
            _filterSettings.SortDirection = column == TreeSortColumn.Name
                ? TreeSortDirection.Ascending
                : TreeSortDirection.Descending;
        }

        RefreshInPlace(SelectedNode);
    }

    private void SortableColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is GridViewColumnHeader header &&
            header.Tag is string tagStr &&
            Enum.TryParse(tagStr, out TreeSortColumn col))
        {
            SortByColumn(col);
        }
    }

    private void EyeViewMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (Environment.TickCount64 - _eyePopupClosedTick < 180)
        {
            return;
        }

        if (EyeViewMenuPopup.IsOpen)
        {
            EyeViewMenuPopup.IsOpen = false;
            return;
        }

        BuildEyePopupContent();
        EyeViewMenuPopup.IsOpen = true;
    }

    private void BuildEyePopupContent()
    {
        EyeMenuItemsHost.Children.Clear();

        // Section 1: Sort Options
        EyeMenuItemsHost.Children.Add(CreateMenuSectionHeader("SORT BY"));
        AddSortOptionRow("Size", TreeSortColumn.Size);
        AddSortOptionRow("Allocated Size", TreeSortColumn.Allocated);
        AddSortOptionRow("% of Parent", TreeSortColumn.PercentOfParent);
        AddSortOptionRow("Name (A–Z / Z–A)", TreeSortColumn.Name);
        AddSortOptionRow("File Count", TreeSortColumn.FileCount);
        AddSortOptionRow("Folder Count", TreeSortColumn.DirectoryCount);
        AddSortOptionRow("Date Modified", TreeSortColumn.LastModified);

        EyeMenuItemsHost.Children.Add(CreateMenuDivider());

        // Section 2: Separated Show / Hide Categories
        EyeMenuItemsHost.Children.Add(CreateMenuSectionHeader("SHOW / HIDE CATEGORIES"));

        AddFilterToggleRow(
            "Hydrated Cloud Files",
            "Local disk-backed files in OneDrive, iCloud, or Dropbox sync roots",
            () => _filterSettings.ShowHydratedCloudFiles,
            v => _filterSettings.ShowHydratedCloudFiles = v);

        AddFilterToggleRow(
            "Dehydrated Cloud Files",
            "Cloud-only placeholders (0 bytes allocated locally; recall-on-access)",
            () => _filterSettings.ShowDehydratedCloudFiles,
            v => _filterSettings.ShowDehydratedCloudFiles = v);

        AddFilterToggleRow(
            "Protected System Files",
            "OS system-attributed files, Windows directory, bootmgr, and recovery stores",
            () => _filterSettings.ShowProtectedSystemFiles,
            v => _filterSettings.ShowProtectedSystemFiles = v);

        AddFilterToggleRow(
            "Registered App Directories",
            "Program Files, AppData, ProgramData, and Windows Registry App Paths / InstallLocations",
            () => _filterSettings.ShowRegisteredAppDirectories,
            v => _filterSettings.ShowRegisteredAppDirectories = v);

        AddFilterToggleRow(
            "System / User PATH Directories",
            "Directories registered in Machine or User PATH environment variables",
            () => _filterSettings.ShowPathDirectories,
            v => _filterSettings.ShowPathDirectories = v);

        AddFilterToggleRow(
            "Hidden Files / Folders",
            "Items carrying FILE_ATTRIBUTE_HIDDEN",
            () => _filterSettings.ShowHiddenItems,
            v => _filterSettings.ShowHiddenItems = v);

        AddFilterToggleRow(
            "NTFS Junctions",
            "Volume mount points and directory junctions (IO_REPARSE_TAG_MOUNT_POINT)",
            () => _filterSettings.ShowNtfsJunctions,
            v => _filterSettings.ShowNtfsJunctions = v);

        AddFilterToggleRow(
            "Symlinks",
            "Symbolic file and directory links (IO_REPARSE_TAG_SYMLINK)",
            () => _filterSettings.ShowSymlinks,
            v => _filterSettings.ShowSymlinks = v);

        AddFilterToggleRow(
            "Locked / Unenumerated Files & Folders",
            "Kernel-locked hives/swapfiles, EFS-encrypted items, or ACL-denied directories",
            () => _filterSettings.ShowLockedOrUnenumerated,
            v => _filterSettings.ShowLockedOrUnenumerated = v);

        for (int i = 0; i < _filterSettings.CustomRules.Count; i++)
        {
            CustomViewFilterRule rule = _filterSettings.CustomRules[i];
            EyeMenuItemsHost.Children.Add(CreateMenuDivider());
            AddFilterToggleRow(
                rule.DisplayName,
                rule.Tooltip,
                () => rule.IsVisible,
                v => rule.IsVisible = v);
        }
    }

    private void AddSortOptionRow(string label, TreeSortColumn column)
    {
        bool isCurrent = _filterSettings.SortColumn == column;
        string arrow = isCurrent
            ? (_filterSettings.SortDirection == TreeSortDirection.Descending ? "▾" : "▴")
            : string.Empty;

        var dock = new DockPanel();
        var rightGlyph = new TextBlock
        {
            Text = arrow,
            Foreground = MenuAccentBrush,
            FontWeight = FontWeights.Bold,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(rightGlyph, Dock.Right);
        dock.Children.Add(rightGlyph);

        dock.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = isCurrent ? FontWeights.Bold : FontWeights.Normal,
            Foreground = isCurrent ? MenuAccentBrush : MenuTextPrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });

        var row = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 5, 10, 5),
            Cursor = Cursors.Hand,
            Child = dock
        };

        row.MouseEnter += (_, _) => row.Background = MenuHoverBrush;
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SortByColumn(column);
            BuildEyePopupContent();
        };

        EyeMenuItemsHost.Children.Add(row);
    }

    private void AddFilterToggleRow(
        string label,
        string? tooltip,
        Func<bool> getter,
        Action<bool> setter)
    {
        bool isShown = getter();

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var checkText = new TextBlock
        {
            Text = isShown ? "✓" : " ",
            FontSize = 12.5,
            FontWeight = FontWeights.ExtraBold,
            Foreground = MenuAccentBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(checkText, 0);

        var nameText = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = isShown ? MenuTextPrimaryBrush : MenuSectionBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(nameText, 1);

        var stateBadge = new TextBlock
        {
            Text = isShown ? "Show" : "Hide",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = isShown ? MenuAccentBrush : EyeFilterActiveBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(stateBadge, 2);

        grid.Children.Add(checkText);
        grid.Children.Add(nameText);
        grid.Children.Add(stateBadge);

        var row = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 5, 10, 5),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = grid
        };

        row.MouseEnter += (_, _) => row.Background = MenuHoverBrush;
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            setter(!getter());
            RefreshInPlace(SelectedNode);
            ViewFiltersChanged?.Invoke(this, EventArgs.Empty);
            BuildEyePopupContent();
        };

        EyeMenuItemsHost.Children.Add(row);
    }

    private void UpdateSortHeaderLabels()
    {
        string glyph = _filterSettings.SortDirection == TreeSortDirection.Descending ? " ▾" : " ▴";
        ColHeaderName.Content = "File / Directory" + (_filterSettings.SortColumn == TreeSortColumn.Name ? glyph : "");
        ColHeaderPercent.Content = "% of Parent" + (_filterSettings.SortColumn == TreeSortColumn.PercentOfParent ? glyph : "");
        ColHeaderSize.Content = "Size" + (_filterSettings.SortColumn == TreeSortColumn.Size ? glyph : "");
        ColHeaderAllocated.Content = "Allocated" + (_filterSettings.SortColumn == TreeSortColumn.Allocated ? glyph : "");
        ColHeaderFiles.Content = "Files" + (_filterSettings.SortColumn == TreeSortColumn.FileCount ? glyph : "");
        ColHeaderFolders.Content = "Folders" + (_filterSettings.SortColumn == TreeSortColumn.DirectoryCount ? glyph : "");
        ColHeaderModified.Content = "Modified" + (_filterSettings.SortColumn == TreeSortColumn.LastModified ? glyph : "");
    }

    private void UpdateEyeIconIndicator()
    {
        bool filtered = _filterSettings.HasAnyActiveHideFilter;
        Brush brush = filtered ? EyeFilterActiveBrush : MenuAccentBrush;
        EyeIconOuterPath.Stroke = brush;
        EyeIconPupil.Fill = brush;
        EyeViewMenuButton.ToolTip = filtered
            ? "View Customizations (Active Hide Filters Applied)"
            : "View Customizations (Sort & Show/Hide Filters)";
    }

    private List<FileNode> GetFilteredSortedChildren(FileNode parent)
    {
        List<FileNode> raw = parent.Children;
        if (raw.Count == 0)
        {
            return raw;
        }

        bool hasFilter = _filterSettings.HasAnyActiveHideFilter;
        bool defaultSizeDesc = _filterSettings.SortColumn == TreeSortColumn.Size &&
                               _filterSettings.SortDirection == TreeSortDirection.Descending;

        if (!hasFilter && defaultSizeDesc)
        {
            return raw;
        }

        var result = new List<FileNode>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            FileNode child = raw[i];
            if (!hasFilter || NodeFilterClassifier.ShouldDisplayNode(child, _filterSettings))
            {
                result.Add(child);
            }
        }

        if (!defaultSizeDesc && result.Count > 1)
        {
            result.Sort(NodeFilterClassifier.GetSortComparison(_filterSettings.SortColumn, _filterSettings.SortDirection));
        }

        return result;
    }

    private bool HasAnyVisibleChild(FileNode dir)
    {
        List<FileNode> raw = dir.Children;
        if (raw.Count == 0)
        {
            return false;
        }

        if (!_filterSettings.HasAnyActiveHideFilter)
        {
            return true;
        }

        for (int i = 0; i < raw.Count; i++)
        {
            if (NodeFilterClassifier.ShouldDisplayNode(raw[i], _filterSettings))
            {
                return true;
            }
        }

        return false;
    }

    private void AutoCheckExtraDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (!_isDuplicatesMode)
        {
            return;
        }

        int currentGroup = -1;
        foreach (DuplicateRowViewModel row in _duplicateRows)
        {
            if (row.GroupNumber != currentGroup)
            {
                currentGroup = row.GroupNumber;
                row.Node.IsChecked = false;
                _checkedNodes.Remove(row.Node);
            }
            else
            {
                row.Node.IsChecked = true;
                _checkedNodes.Add(row.Node);
            }
        }

        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ExitDuplicatesMode_Click(object sender, RoutedEventArgs e)
    {
        ExitDuplicatesMode();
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
        if (!row.Node.IsDirectory || !row.HasVisibleChildren)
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

        List<FileNode> children = GetFilteredSortedChildren(row.Node);
        if (children.Count == 0)
        {
            return;
        }

        row.IsExpanded = true;
        int insertIndex = index + 1;
        int childDepth = row.Depth + 1;

        for (int i = 0; i < children.Count; i++)
        {
            FileNode c = children[i];
            bool hasVisible = c.IsDirectory && HasAnyVisibleChild(c);
            _visibleRows.Insert(insertIndex + i, new FlatTreeRowViewModel(c, childDepth, hasVisible));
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

    private void DuplicateRowCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DuplicateRowViewModel row)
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
        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DuplicatesListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvent)
        {
            return;
        }

        SelectedNodeChanged?.Invoke(this, SelectedNode);
        CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void TreeListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TreeListView.SelectedItem is FlatTreeRowViewModel row)
        {
            if (row.Node.IsDirectory && row.HasVisibleChildren)
            {
                ToggleRowExpansion(row);
            }

            NodeDoubleClicked?.Invoke(this, row.Node);
        }
    }

    private void DuplicatesListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DuplicatesListView.SelectedItem is DuplicateRowViewModel row)
        {
            NodeDoubleClicked?.Invoke(this, row.Node);
        }
    }

    private void ListView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Never allow Select-All (Ctrl+A) across drive trees
        if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            return;
        }

        // Spacebar toggles checkboxes across all currently Ctrl/Shift-selected rows
        if (e.Key == Key.Space && sender is ListView lv && lv.SelectedItems.Count > 0)
        {
            IReadOnlyList<FileNode> selected = GetMultiSelectedNodes();
            if (selected.Count > 0)
            {
                bool targetState = selected.Any(n => !n.IsChecked);
                foreach (FileNode n in selected)
                {
                    if (n.Parent is null)
                    {
                        continue;
                    }

                    n.IsChecked = targetState;
                    if (targetState)
                    {
                        _checkedNodes.Add(n);
                    }
                    else
                    {
                        _checkedNodes.Remove(n);
                    }
                }

                CheckedNodesChanged?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            }
        }
    }

    private void ListView_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListView activeList)
        {
            return;
        }

        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && current is not ListViewItem)
        {
            if (current is ScrollBar)
            {
                return;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        if (current is ListViewItem item)
        {
            FileNode? clickedNode = (item.DataContext as FlatTreeRowViewModel)?.Node
                                 ?? (item.DataContext as DuplicateRowViewModel)?.Node;

            if (clickedNode is not null)
            {
                // Preserve multi-row Ctrl/Shift selection when right-clicking an already-selected item!
                if (!item.IsSelected)
                {
                    activeList.SelectedItems.Clear();
                    activeList.SelectedItem = item.DataContext;
                }

                e.Handled = true;
                NodeRightClicked?.Invoke(this, clickedNode);
            }
        }
    }

    private static TextBlock CreateMenuSectionHeader(string title) => new()
    {
        Text = title,
        FontSize = 10,
        FontWeight = FontWeights.Bold,
        Foreground = MenuSectionBrush,
        Margin = new Thickness(8, 4, 8, 3)
    };

    private static Border CreateMenuDivider() => new()
    {
        Height = 1,
        Background = MenuDividerBrush,
        Margin = new Thickness(6, 4, 6, 4)
    };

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

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
