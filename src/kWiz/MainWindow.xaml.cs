using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using kWiz.Core.Cli;
using kWiz.Core.Controls;
using kWiz.Core.Extensibility;
using kWiz.Core.Formatting;
using kWiz.Core.Models;
using kWiz.Core.Scanning;
using kWiz.Core.Serialization;
using kWiz.Core.Services;
using Microsoft.Win32;

namespace kWiz;

public partial class MainWindow : Window
{
    private readonly CommandLineOptions _startupOptions;
    private readonly DiskScannerService _scanner = new();
    private readonly FastDuplicateScanner _duplicateScanner = new();
    private readonly TrayProgressService _trayService = new("kWiz");
    private readonly NodeContextMenuController _contextMenu;
    private CancellationTokenSource? _activeCts;
    private ScanResult? _currentScan;
    private long _snapshotPopupClosedTick;

    private sealed class DriveComboEntry
    {
        public required string Path { get; init; }
        public required string Display { get; init; }
        public override string ToString() => Path;
    }

    public MainWindow(CommandLineOptions startupOptions)
    {
        _startupOptions = startupOptions;
        InitializeComponent();

        WindowChromeHelper.Attach(this, OuterWindowBorder, TitleBarBorder, MaximizeGlyphPath, MaximizeWindowButton);
        SnapshotMenuPopup.Closed += (_, _) => _snapshotPopupClosedTick = Environment.TickCount64;
        _contextMenu = new NodeContextMenuController(
            this,
            CompileDirectoryFlyoutOptions,
            msg => Dispatcher.InvokeAsync(() => StatusTextBlock.Text = msg));

        ThrottleSelector.SelectedThrottle = startupOptions.ThrottleOverride ?? ScanThrottleResolver.ResolveDefault();
        ConfigureElevationHeader();
        PopulateDrives();
        WireControlSynchronization();

        _trayService.RestoreRequested += (_, _) => Dispatcher.Invoke(RestoreFromTray);
        _trayService.ExitRequested += (_, _) => Dispatcher.Invoke(Close);

        PreviewKeyDown += MainWindow_PreviewKeyDown;
        Loaded += MainWindow_Loaded;
        Closed += (_, _) =>
        {
            _contextMenu.Dispose();
            _activeCts?.Cancel();
            _trayService.Dispose();
        };
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_startupOptions.ScanTarget))
        {
            TargetDriveCombo.Text = _startupOptions.ScanTarget;
            await ExecuteScanAsync(_startupOptions.ScanTarget);

            if (_currentScan is not null)
            {
                if (!string.IsNullOrWhiteSpace(_startupOptions.ExportSnapshotPath))
                {
                    await SnapshotSerializer.SaveSnapshotAsync(_currentScan, _startupOptions.ExportSnapshotPath);
                    StatusTextBlock.Text = $"Saved snapshot to {_startupOptions.ExportSnapshotPath}";
                }

                if (!string.IsNullOrWhiteSpace(_startupOptions.ExportCsvPath))
                {
                    await CsvExporter.ExportFlatInventoryAsync(_currentScan.Root, _startupOptions.ExportCsvPath);
                    StatusTextBlock.Text = $"Exported CSV to {_startupOptions.ExportCsvPath}";
                }
            }
        }
    }

    private void ConfigureElevationHeader()
    {
        if (DiskScannerService.IsElevated)
        {
            ElevationBadge.Background = new SolidColorBrush(Color.FromRgb(6, 78, 59));
            ElevationBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            ElevationBadge.ToolTip = "Running with Administrator privileges — direct NTFS $MFT engine active.";
            ElevationBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(167, 243, 208));
            ElevationBadgeText.Text = "Elevated ($MFT)";
            ElevateButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            ElevationBadge.Background = new SolidColorBrush(Color.FromRgb(69, 26, 3));
            ElevationBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            ElevationBadge.ToolTip = "Running without elevation — using Win32 directory enumeration fallback.";
            ElevationBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(253, 230, 138));
            ElevationBadgeText.Text = "Fallback Mode";
            ElevateButton.Visibility = Visibility.Visible;
        }
    }

    private void PopulateDrives()
    {
        TargetDriveCombo.Items.Clear();
        TargetDriveCombo.DisplayMemberPath = nameof(DriveComboEntry.Display);

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                string label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "Local Disk" : drive.VolumeLabel;
                string display =
                    $"{drive.Name} [{drive.DriveFormat}] {label} — {ByteFormatter.FormatBytes(drive.AvailableFreeSpace)} free / {ByteFormatter.FormatBytes(drive.TotalSize)}";
                TargetDriveCombo.Items.Add(new DriveComboEntry
                {
                    Path = drive.Name,
                    Display = display
                });
            }
            catch
            {
                // Skip inaccessible removable drives.
            }
        }

        if (TargetDriveCombo.Items.Count > 0)
        {
            TargetDriveCombo.SelectedIndex = 0;
        }
    }

    private void WireControlSynchronization()
    {
        TreeGrid.SelectedNodeChanged += (_, node) =>
        {
            Treemap.SelectedNode = node;
            if (node is not null)
            {
                StatusTextBlock.Text = $"{node.FullPath}  ({ByteFormatter.FormatBytes(node.SizeBytes)})";
            }
        };

        TreeGrid.CheckedNodesChanged += (_, _) => UpdateCheckedSummary();

        Treemap.SelectedNodeChanged += (_, node) =>
        {
            TreeGrid.RevealAndSelectNode(node);
            if (node is not null)
            {
                StatusTextBlock.Text = $"{node.FullPath}  ({ByteFormatter.FormatBytes(node.SizeBytes)})";
            }
        };

        Treemap.ZoomRootChanged += (_, zoomNode) =>
        {
            TreemapBreadcrumbText.Text = zoomNode is null
                ? "Treemap View"
                : $"Treemap Focus: {zoomNode.FullPath} ({ByteFormatter.FormatBytes(zoomNode.SizeBytes)})";
        };

        ExtensionPanel.SelectedExtensionChanged += (_, ext) =>
        {
            Treemap.HighlightedExtension = ext;
        };

        TreeGrid.NodeRightClicked += (_, node) =>
        {
            _contextMenu.ShowForNode(node, TreeGrid);
        };

        TreeGrid.DuplicatesModeChanged += (_, isDup) =>
        {
            FindDuplicatesButtonLabel.Text = isDup ? "Rescan Duplicates" : "Duplicates";
        };

        Treemap.NodeRightClicked += (_, node) =>
        {
            _contextMenu.ShowForNode(node, Treemap);
        };
    }

    private IReadOnlyList<ContextFlyoutOption> CompileDirectoryFlyoutOptions(
        DirectoryProbeContext probe,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileNode dir = probe.Node;
        var list = new List<ContextFlyoutOption>(10)
        {
            new()
            {
                Label = "Open Folder in Explorer",
                IsEnabled = probe.ExistsOnDisk,
                Execute = () => StandardFileActionService.OpenInExplorer(dir)
            },
            new()
            {
                Label = $"Open in {probe.DetectedTerminalDisplayName ?? "PowerShell"}",
                IsEnabled = probe.ExistsOnDisk,
                Execute = () => NodeContextMenuController.OpenTerminalAtDirectory(probe.FullPath, probe.DetectedTerminalExecutable)
            },
            new()
            {
                Label = "Zoom Treemap to This Folder",
                RightHint = ByteFormatter.FormatBytes(dir.SizeBytes),
                IsEnabled = dir.SizeBytes > 0,
                InsertSeparatorBefore = true,
                Execute = () => Treemap.ZoomRootNode = dir
            }
        };

        if (Treemap.ZoomRootNode is not null && !ReferenceEquals(Treemap.ZoomRootNode, Treemap.RootNode))
        {
            list.Add(new ContextFlyoutOption
            {
                Label = "Zoom Out Treemap One Level",
                IsEnabled = true,
                Execute = () => Treemap.ZoomOutOneLevel()
            });
        }

        list.Add(new ContextFlyoutOption
        {
            Label = "Scan Only This Folder",
            IsEnabled = probe.ExistsOnDisk && _activeCts is null,
            Execute = () =>
            {
                TargetDriveCombo.SelectedItem = null;
                TargetDriveCombo.Text = probe.FullPath;
                _ = ExecuteScanAsync(probe.FullPath);
            }
        });

        list.Add(new ContextFlyoutOption
        {
            Label = "Export Folder Subtree to CSV...",
            RightHint = ".csv",
            IsEnabled = true,
            InsertSeparatorBefore = true,
            Execute = () => _ = ExportSubtreeCsvAsync(dir)
        });

        bool canDelete = probe.ExistsOnDisk && !probe.IsRootVolumeOrScanRoot && _activeCts is null;
        IReadOnlyList<FileNode> multi = TreeGrid.GetMultiSelectedNodes();
        IReadOnlyList<FileNode> effectiveTargets = (multi.Count > 1 && multi.Contains(dir))
            ? StandardFileActionService.DeduplicateTopLevelTargets(multi)
            : new[] { dir };
        string targetNoun = effectiveTargets.Count > 1 ? $"{effectiveTargets.Count} Selected Items" : "Folder";

        list.Add(new ContextFlyoutOption
        {
            Label = $"Move {targetNoun} to Recycle Bin...",
            IsEnabled = canDelete,
            InsertSeparatorBefore = true,
            Execute = () => _ = PromptAndRecycleTargetsAsync(effectiveTargets)
        });

        list.Add(new ContextFlyoutOption
        {
            Label = $"Permanent Delete {targetNoun}...",
            IsEnabled = canDelete,
            IsDanger = true,
            Execute = () => _ = PromptAndPermanentDeleteTargetsAsync(effectiveTargets)
        });

        return list;
    }

    private string ResolveSelectedTargetPath()
    {
        if (TargetDriveCombo.SelectedItem is DriveComboEntry entry)
        {
            return entry.Path;
        }

        return TargetDriveCombo.Text?.Trim() ?? string.Empty;
    }

    private void UpdateCheckedSummary()
    {
        var (count, totalBytes, prefix) = TreeGrid.GetSelectionSummary();
        SelectionSummaryText.Text = $"{prefix}: {count:N0} item(s) ({ByteFormatter.FormatBytes(totalBytes)})";
        Treemap.InvalidateVisual();
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        string target = ResolveSelectedTargetPath();
        if (string.IsNullOrWhiteSpace(target))
        {
            MessageBox.Show("Please enter or select a drive or folder to scan.", "kWiz", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await ExecuteScanAsync(target);
    }

    private async Task ExecuteScanAsync(string targetPath)
    {
        if (_activeCts is not null)
        {
            return;
        }

        _activeCts = new CancellationTokenSource();
        SetBusyUi(true, $"Scanning {targetPath}...");

        try
        {
            var progress = new Progress<ScanProgress>(p =>
            {
                if (p.PercentComplete.HasValue)
                {
                    OperationProgressBar.IsIndeterminate = false;
                    OperationProgressBar.Value = p.PercentComplete.Value;
                }
                else
                {
                    OperationProgressBar.IsIndeterminate = true;
                }

                StatusTextBlock.Text =
                    $"[{p.EngineName}] {p.Phase}: {p.FilesScanned:N0} files, {p.DirectoriesScanned:N0} folders ({ByteFormatter.FormatBytes(p.BytesScanned)}) — {p.CurrentItem}";
            });

            ScanResult result = await _scanner.ScanAsync(
                targetPath,
                ThrottleSelector.SelectedThrottle,
                progress,
                _activeCts.Token);

            ApplyScanResult(result);
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Scan failed: {ex.Message}";
            MessageBox.Show(ex.Message, "kWiz Scan Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusyUi(false);
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private void ApplyScanResult(ScanResult result)
    {
        _currentScan = result;
        TreeGrid.SetRoot(result.Root);
        ExtensionPanel.SetStats(result.ExtensionStats);
        Treemap.RootNode = result.Root;
        UpdateCheckedSummary();

        StatusTextBlock.Text =
            $"Scanned {result.Metadata.TargetPath} via {result.Metadata.EngineUsed} in {result.Metadata.ScanDurationSeconds:F2}s.";
        VolumeMetricsText.Text =
            $"{result.Metadata.TotalFiles:N0} files | {result.Metadata.TotalDirectories:N0} folders | {ByteFormatter.FormatBytes(result.Metadata.TotalBytes)}";
    }

    private void CancelScanButton_Click(object sender, RoutedEventArgs e)
    {
        _activeCts?.Cancel();
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select Folder to Analyze"
        };

        if (dlg.ShowDialog(this) == true)
        {
            TargetDriveCombo.SelectedItem = null;
            TargetDriveCombo.Text = dlg.FolderName;
        }
    }

    private void ElevateButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                return;
            }

            Process.Start(new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                Verb = "runas"
            });
            Close();
        }
        catch
        {
            // User declined UAC prompt.
        }
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || _activeCts is not null)
        {
            return;
        }

        // Do not intercept Delete/Shift+Delete while editing text inside the target path box
        if (e.OriginalSource is TextBoxBase || Keyboard.FocusedElement is TextBoxBase)
        {
            return;
        }

        ModifierKeys mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None)
        {
            e.Handled = true;
            _contextMenu.Close();
            _ = PromptAndRecycleTargetsAsync(ResolveActionTargets());
        }
        else if (mods == ModifierKeys.Shift)
        {
            e.Handled = true;
            _contextMenu.Close();
            _ = PromptAndPermanentDeleteTargetsAsync(ResolveActionTargets());
        }
    }

    private IReadOnlyList<FileNode> ResolveActionTargets()
    {
        IReadOnlyList<FileNode> targets = TreeGrid.GetActionTargets();
        if (targets.Count == 0 && Treemap.SelectedNode is { Parent: not null } tmNode)
        {
            return new[] { tmNode };
        }

        return targets;
    }

    private void OpenExplorer_Click(object sender, RoutedEventArgs e)
    {
        FileNode? node = TreeGrid.SelectedNode ?? TreeGrid.GetActionTargets().FirstOrDefault();
        if (node is null)
        {
            MessageBox.Show("Select a file or folder first.", "kWiz", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        StandardFileActionService.OpenInExplorer(node);
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        _contextMenu.Close();
        IReadOnlyList<FileNode> targets = TreeGrid.GetActionTargets();
        if (targets.Count == 0)
        {
            return;
        }

        string payload = targets.Count == 1
            ? targets[0].FullPath
            : string.Join(Environment.NewLine, targets.Select(t => t.FullPath));

        bool copied = SafeClipboardService.TryCopyText(payload);
        StatusTextBlock.Text = copied
            ? (targets.Count == 1 ? $"Copied path: {payload}" : $"Copied {targets.Count:N0} paths to clipboard.")
            : "Clipboard was temporarily busy in another application; please try again.";
    }

    private async void FindDuplicates_Click(object sender, RoutedEventArgs e)
    {
        _contextMenu.Close();
        if (_currentScan is null)
        {
            MessageBox.Show(this, "Scan a drive or folder first before searching for duplicates.", "kWiz Duplicate Finder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_activeCts is not null)
        {
            return;
        }

        _activeCts = new CancellationTokenSource();
        SetBusyUi(true, "Scanning for duplicate files...");

        try
        {
            var progress = new Progress<ScanProgress>(p =>
            {
                if (p.PercentComplete.HasValue)
                {
                    OperationProgressBar.IsIndeterminate = false;
                    OperationProgressBar.Value = p.PercentComplete.Value;
                }
                else
                {
                    OperationProgressBar.IsIndeterminate = true;
                }

                StatusTextBlock.Text = $"[{p.EngineName}] {p.Phase} — {p.CurrentItem}";
            });

            IReadOnlyList<DuplicateFileGroup> groups = await _duplicateScanner.ScanDuplicatesAsync(
                _currentScan.Root,
                TreeGrid.FilterSettings,
                ThrottleSelector.SelectedThrottle,
                progress,
                _activeCts.Token);

            TreeGrid.EnterDuplicatesMode(groups);
            long reclaimable = groups.Sum(g => g.ReclaimableBytes);
            StatusTextBlock.Text = groups.Count > 0
                ? $"Found {groups.Count:N0} duplicate file group(s) ({ByteFormatter.FormatBytes(reclaimable)} reclaimable). Switched to Duplicates-Only view."
                : "No duplicate files found in the active scan.";
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "Duplicate scan cancelled.";
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Duplicate scan error: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Duplicate Scan Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusyUi(false);
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private void ClearChecked_Click(object sender, RoutedEventArgs e)
    {
        TreeGrid.ClearCheckedNodes();
    }

    private async void MoveToRecycleBin_Click(object sender, RoutedEventArgs e)
    {
        _contextMenu.Close();
        IReadOnlyList<FileNode> targets = ResolveActionTargets();
        await PromptAndRecycleTargetsAsync(targets);
    }

    private async Task PromptAndRecycleTargetsAsync(IReadOnlyList<FileNode> targets)
    {
        if (targets.Count == 0)
        {
            MessageBox.Show("Check or select at least one file or directory.", "kWiz", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (targets.Any(t => t.Parent is null))
        {
            MessageBox.Show("Cannot delete the root scan target itself.", "kWiz", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        long totalBytes = targets.Sum(t => t.SizeBytes);
        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"Move {targets.Count:N0} item(s) ({ByteFormatter.FormatBytes(totalBytes)}) to the Windows Recycle Bin?",
            "Confirm Recycle Bin",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        await RunCleanupOperationAsync(
            "Recycle Bin Cleanup",
            targets,
            (progress, token) => StandardFileActionService.MoveToRecycleBinAsync(targets, progress, token));
    }

    private async void PermanentDelete_Click(object sender, RoutedEventArgs e)
    {
        _contextMenu.Close();
        IReadOnlyList<FileNode> targets = ResolveActionTargets();
        await PromptAndPermanentDeleteTargetsAsync(targets);
    }

    private async Task PromptAndPermanentDeleteTargetsAsync(IReadOnlyList<FileNode> targets)
    {
        if (targets.Count == 0)
        {
            MessageBox.Show("Check or select at least one file or directory.", "kWiz", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (targets.Any(t => t.Parent is null))
        {
            MessageBox.Show("Cannot delete the root scan target itself.", "kWiz", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        long totalBytes = targets.Sum(t => t.SizeBytes);
        MessageBoxResult confirm = MessageBox.Show(
            this,
            $"PERMANENTLY DELETE {targets.Count:N0} item(s) ({ByteFormatter.FormatBytes(totalBytes)})?\n\nThis action bypasses the Recycle Bin and cannot be undone.",
            "Confirm Permanent Delete",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        await RunCleanupOperationAsync(
            "Permanent Delete",
            targets,
            (progress, token) => StandardFileActionService.PermanentDeleteAsync(targets, progress, token));
    }

    private async Task RunCleanupOperationAsync(
        string operationTitle,
        IReadOnlyList<FileNode> targets,
        Func<IProgress<StorageTransferProgress>, CancellationToken, Task<StorageActionResult>> action)
    {
        if (_activeCts is not null)
        {
            return;
        }

        _activeCts = new CancellationTokenSource();
        bool runInTray = RunInTrayCheckBox.IsChecked == true;
        SetBusyUi(true, $"{operationTitle} starting...");

        if (runInTray)
        {
            _trayService.Show(operationTitle);
            Hide();
        }

        try
        {
            var progress = new Progress<StorageTransferProgress>(p =>
            {
                OperationProgressBar.IsIndeterminate = false;
                OperationProgressBar.Value = p.PercentComplete;
                StatusTextBlock.Text =
                    $"{p.OperationName}: {p.PercentComplete:F1}% ({ByteFormatter.FormatSpeed(p.BytesPerSecond)}, ETA {ByteFormatter.FormatEta(p.EstimatedRemaining)}) — {p.CurrentFile}";

                if (runInTray || _trayService.IsVisible)
                {
                    _trayService.UpdateProgress(p.PercentComplete, p.OperationName, p.BytesPerSecond, p.EstimatedRemaining);
                }
            });

            StorageActionResult outcome = await action(progress, _activeCts.Token);
            RefreshTreeAfterCleanup(targets);

            StatusTextBlock.Text = outcome.SummaryMessage;
            if (runInTray || _trayService.IsVisible)
            {
                _trayService.UpdateProgress(100, "Complete");
                _trayService.ShowBalloon(
                    $"kWiz — {operationTitle}",
                    outcome.SummaryMessage,
                    outcome.Succeeded ? TrayBalloonLevel.Info : TrayBalloonLevel.Warning);
            }

            if (!outcome.Succeeded && IsVisible)
            {
                string details = string.Join("\n", outcome.Errors.Take(10));
                MessageBox.Show(this, $"{outcome.SummaryMessage}\n\nErrors:\n{details}", "kWiz Cleanup Warnings", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = $"{operationTitle} cancelled.";
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"{operationTitle} error: {ex.Message}";
            if (runInTray || _trayService.IsVisible)
            {
                _trayService.ShowBalloon("kWiz Error", ex.Message, TrayBalloonLevel.Error);
            }
            else
            {
                MessageBox.Show(this, ex.Message, "kWiz Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            SetBusyUi(false);
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private void RefreshTreeAfterCleanup(IReadOnlyList<FileNode> targets)
    {
        if (_currentScan is null)
        {
            return;
        }

        // Capture surviving sibling/parent BEFORE removing deleted targets so TreeGrid & Treemap stay at the current folder depth
        FileNode? nextFocusNode = TreeGrid.FindSurvivingFocusTarget(targets);

        IReadOnlyList<ExtensionStat> updatedStats = StandardFileActionService.PruneRemovedNodesFromTree(_currentScan.Root, targets);
        _currentScan = new ScanResult
        {
            Root = _currentScan.Root,
            ExtensionStats = updatedStats,
            Metadata = _currentScan.Metadata
        };
        _currentScan.Metadata.TotalBytes = _currentScan.Root.SizeBytes;
        _currentScan.Metadata.TotalFiles = _currentScan.Root.FileCount;
        _currentScan.Metadata.TotalDirectories = _currentScan.Root.DirectoryCount;

        TreeGrid.RefreshInPlace(nextFocusNode);
        ExtensionPanel.SetStats(updatedStats);
        Treemap.RefreshAfterTreeMutation(nextFocusNode);
        UpdateCheckedSummary();

        VolumeMetricsText.Text =
            $"{_currentScan.Metadata.TotalFiles:N0} files | {_currentScan.Metadata.TotalDirectories:N0} folders | {ByteFormatter.FormatBytes(_currentScan.Metadata.TotalBytes)}";
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        if (_activeCts is null)
        {
            _trayService.Hide();
        }
    }

    private async void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        if (_currentScan is null)
        {
            MessageBox.Show("Run a scan first before exporting.", "kWiz", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await ExportSubtreeCsvAsync(_currentScan.Root);
    }

    private async Task ExportSubtreeCsvAsync(FileNode subtreeRoot)
    {
        var dlg = new SaveFileDialog
        {
            Title = $"Export Inventory to CSV ({subtreeRoot.Name})",
            Filter = "CSV File (*.csv)|*.csv",
            FileName = $"kwiz_inventory_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };

        if (dlg.ShowDialog(this) == true)
        {
            SetBusyUi(true, "Exporting CSV...");
            try
            {
                await CsvExporter.ExportFlatInventoryAsync(subtreeRoot, dlg.FileName);
                StatusTextBlock.Text = $"Exported CSV inventory to {dlg.FileName}";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "CSV Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetBusyUi(false);
            }
        }
    }

    private async void ExportSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (_currentScan is null)
        {
            MessageBox.Show("Run a scan first before exporting.", "kWiz", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Save Compressed Tree Snapshot",
            Filter = "Compressed Snapshot (*.json.gz)|*.json.gz",
            FileName = "drive_snapshot.json.gz"
        };

        if (dlg.ShowDialog(this) == true)
        {
            SetBusyUi(true, "Compressing snapshot...");
            try
            {
                await SnapshotSerializer.SaveSnapshotAsync(_currentScan, dlg.FileName);
                StatusTextBlock.Text = $"Saved compressed snapshot to {dlg.FileName}";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Snapshot Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetBusyUi(false);
            }
        }
    }

    private async void LoadSnapshot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Load Compressed Drive Snapshot",
            Filter = "Compressed Snapshot (*.json.gz)|*.json.gz|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            SetBusyUi(true, "Loading snapshot...");
            try
            {
                ScanResult loaded = await SnapshotSerializer.LoadSnapshotAsync(dlg.FileName);
                ApplyScanResult(loaded);
                StatusTextBlock.Text = $"Loaded snapshot '{dlg.FileName}' (captured {loaded.Metadata.CapturedAtUtc:u})";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Load Snapshot Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetBusyUi(false);
            }
        }
    }

    private void TreemapZoomOut_Click(object sender, RoutedEventArgs e) => Treemap.ZoomOutOneLevel();
    private void TreemapResetZoom_Click(object sender, RoutedEventArgs e) => Treemap.ResetZoom();

    private void SnapshotMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (Environment.TickCount64 - _snapshotPopupClosedTick < 180)
        {
            return;
        }

        SnapshotMenuPopup.IsOpen = !SnapshotMenuPopup.IsOpen;
    }

    private void MenuLoadSnapshot_Click(object sender, RoutedEventArgs e)
    {
        SnapshotMenuPopup.IsOpen = false;
        LoadSnapshot_Click(sender, e);
    }

    private void MenuExportSnapshot_Click(object sender, RoutedEventArgs e)
    {
        SnapshotMenuPopup.IsOpen = false;
        ExportSnapshot_Click(sender, e);
    }

    private void MenuExportCsv_Click(object sender, RoutedEventArgs e)
    {
        SnapshotMenuPopup.IsOpen = false;
        ExportCsv_Click(sender, e);
    }

    private void MenuCompareSnapshots_Click(object sender, RoutedEventArgs e)
    {
        SnapshotMenuPopup.IsOpen = false;
        var diffWindow = new SnapshotDiffWindow(_currentScan)
        {
            Owner = this
        };
        diffWindow.ShowDialog();
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) => WindowChromeHelper.ToggleMaximize(this);
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void SetBusyUi(bool busy, string? message = null)
    {
        ScanButton.IsEnabled = !busy;
        FindDuplicatesButton.IsEnabled = !busy;
        RecycleButton.IsEnabled = !busy;
        PermanentDeleteButton.IsEnabled = !busy;
        CancelScanButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        OperationProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
        {
            OperationProgressBar.IsIndeterminate = true;
        }

        if (!string.IsNullOrEmpty(message))
        {
            StatusTextBlock.Text = message;
        }
    }
}
