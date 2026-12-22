using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using kWiz.Core.Models;
using kWiz.Core.Services;

namespace kWiz.Core.Controls;

public sealed class DirectoryProbeContext
{
    public required FileNode Node { get; init; }
    public required string FullPath { get; init; }
    public bool ExistsOnDisk { get; init; }
    public bool IsRootVolumeOrScanRoot { get; init; }
    public bool IsWritable { get; init; }
    public string? DetectedTerminalExecutable { get; init; }
    public string? DetectedTerminalDisplayName { get; init; }
}

public sealed class ContextFlyoutOption
{
    public required string Label { get; init; }
    public string? RightHint { get; init; }
    public bool IsEnabled { get; init; } = true;
    public bool IsDanger { get; init; }
    public bool InsertSeparatorBefore { get; init; }
    public Action? Execute { get; init; }
}

/// <summary>
/// Instantaneous zero-I/O universal right-click context menu (Copy, Copy Path, Properties)
/// with an asynchronous hourglass-indicated directory flyout that compiles directory-specific
/// options off-thread and auto-expands as soon as ready—with strict cancellation isolation.
/// </summary>
public sealed class NodeContextMenuController : IDisposable
{
    private static readonly Geometry HourglassGeometry =
        Geometry.Parse("M 1.5,1 H 10.5 V 3.2 L 7.2,6 L 10.5,8.8 V 11 H 1.5 V 8.8 L 4.8,6 L 1.5,3.2 Z");

    private static readonly Geometry FolderArrowGeometry =
        Geometry.Parse("M 1,2.5 H 5.2 L 6.6,4 H 11 V 10.5 H 1 Z");

    private static readonly SolidColorBrush PopupSurfaceBrush = CreateFrozenBrush(0x1E, 0x29, 0x3B);
    private static readonly SolidColorBrush PopupBorderBrush = CreateFrozenBrush(0x38, 0xBD, 0xF8);
    private static readonly SolidColorBrush DividerBrush = CreateFrozenBrush(0x33, 0x41, 0x55);
    private static readonly SolidColorBrush HoverRowBrush = CreateFrozenBrush(0x1E, 0x3A, 0x5F);
    private static readonly SolidColorBrush DangerHoverRowBrush = CreateFrozenBrush(0x7F, 0x1D, 0x1D);
    private static readonly SolidColorBrush TextPrimaryBrush = CreateFrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly SolidColorBrush TextMutedBrush = CreateFrozenBrush(0x64, 0x74, 0x8B);
    private static readonly SolidColorBrush TextHintBrush = CreateFrozenBrush(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush TextDangerBrush = CreateFrozenBrush(0xFC, 0xA5, 0xA5);
    private static readonly SolidColorBrush HourglassAmberBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush AccentCyanBrush = CreateFrozenBrush(0x38, 0xBD, 0xF8);

    private readonly Window _ownerWindow;
    private readonly Func<DirectoryProbeContext, CancellationToken, IReadOnlyList<ContextFlyoutOption>> _directoryOptionsCompiler;
    private readonly Action<string>? _statusFeedback;

    private readonly Popup _basePopup;
    private readonly StackPanel _baseItemsHost;
    private readonly Popup _flyoutPopup;
    private readonly StackPanel _flyoutItemsHost;

    private CancellationTokenSource? _compileCts;
    private long _menuGeneration;
    private bool _disposed;

    static NodeContextMenuController()
    {
        HourglassGeometry.Freeze();
        FolderArrowGeometry.Freeze();
    }

    public NodeContextMenuController(
        Window ownerWindow,
        Func<DirectoryProbeContext, CancellationToken, IReadOnlyList<ContextFlyoutOption>> directoryOptionsCompiler,
        Action<string>? statusFeedback = null)
    {
        _ownerWindow = ownerWindow;
        _directoryOptionsCompiler = directoryOptionsCompiler;
        _statusFeedback = statusFeedback;

        _baseItemsHost = new StackPanel();
        _flyoutItemsHost = new StackPanel();

        var flyoutBorder = new Border
        {
            MinWidth = 248,
            MaxWidth = 340,
            Background = PopupSurfaceBrush,
            BorderBrush = PopupBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5),
            Child = _flyoutItemsHost
        };

        // Nested logically inside _basePopup's container so WPF StaysOpen="False" mouse capture covers both menus!
        _flyoutPopup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = true,
            Placement = PlacementMode.Right,
            HorizontalOffset = 3,
            VerticalOffset = -5,
            Child = flyoutBorder
        };

        var rootContainer = new Grid();
        rootContainer.Children.Add(_baseItemsHost);
        rootContainer.Children.Add(_flyoutPopup);

        var baseBorder = new Border
        {
            Width = 236,
            Background = PopupSurfaceBrush,
            BorderBrush = PopupBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5),
            Child = rootContainer
        };

        _basePopup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = false,
            Placement = PlacementMode.MousePoint,
            Child = baseBorder
        };

        _basePopup.Closed += (_, _) => CancelPendingCompilationAndCloseFlyout();
        _ownerWindow.Deactivated += (_, _) => Close();
        _ownerWindow.LocationChanged += (_, _) => Close();
    }

    public void Close()
    {
        CancelPendingCompilationAndCloseFlyout();
        if (_basePopup.IsOpen)
        {
            _basePopup.IsOpen = false;
        }
    }

    /// <summary>
    /// Opens the universal context menu in 0ms with zero disk I/O and kicks off background
    /// compilation for directory-specific flyout actions if the node is a folder.
    /// </summary>
    public void ShowForNode(FileNode? node, UIElement placementTarget)
    {
        if (_disposed || node is null)
        {
            return;
        }

        // Tear down any previous menu state & cancel any in-flight compile task immediately
        Close();

        long generation = Interlocked.Increment(ref _menuGeneration);
        _baseItemsHost.Children.Clear();
        _flyoutItemsHost.Children.Clear();

        // Subtle node title header (pure in-memory)
        _baseItemsHost.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(node.Name) ? node.FullPath : node.Name,
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = TextHintBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(10, 4, 10, 4)
        });

        _baseItemsHost.Children.Add(CreateSeparator());

        // 1. Universal Base Item: Copy
        _baseItemsHost.Children.Add(CreateMenuRow(
            label: "Copy",
            rightHint: "Item",
            enabled: true,
            isDanger: false,
            onClick: () =>
            {
                Close();
                bool ok = SafeClipboardService.TryCopyNode(node);
                _statusFeedback?.Invoke(ok
                    ? $"Copied '{node.Name}' to clipboard."
                    : "Clipboard was busy in another application; please try again.");
            }));

        // 2. Universal Base Item: Copy Path
        _baseItemsHost.Children.Add(CreateMenuRow(
            label: "Copy Path",
            rightHint: "Text",
            enabled: true,
            isDanger: false,
            onClick: () =>
            {
                Close();
                bool ok = SafeClipboardService.TryCopyText(node.FullPath);
                _statusFeedback?.Invoke(ok
                    ? $"Copied path: {node.FullPath}"
                    : "Clipboard was busy in another application; please try again.");
            }));

        Border? directoryFlyoutTriggerRow = null;
        System.Windows.Shapes.Path? triggerIconPath = null;
        TextBlock? triggerLabelText = null;
        TextBlock? triggerChevronText = null;

        // 3. Directory-Specific Flyout Trigger (initially grayed-out with hourglass while compiling off-thread)
        if (node.IsDirectory)
        {
            _baseItemsHost.Children.Add(CreateSeparator());

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            triggerIconPath = new System.Windows.Shapes.Path
            {
                Data = HourglassGeometry,
                Fill = HourglassAmberBrush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            Grid.SetColumn(triggerIconPath, 0);

            triggerLabelText = new TextBlock
            {
                Text = "Folder Options (Loading...)",
                FontSize = 12.5,
                Foreground = TextMutedBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(triggerLabelText, 1);

            triggerChevronText = new TextBlock
            {
                Text = "▸",
                FontSize = 12.5,
                Foreground = TextMutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(triggerChevronText, 2);

            rowGrid.Children.Add(triggerIconPath);
            rowGrid.Children.Add(triggerLabelText);
            rowGrid.Children.Add(triggerChevronText);

            directoryFlyoutTriggerRow = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 7, 10, 7),
                Cursor = Cursors.Wait,
                IsEnabled = false,
                Child = rowGrid
            };

            _baseItemsHost.Children.Add(directoryFlyoutTriggerRow);
        }
        else
        {
            // Lightweight instant file reveal option
            _baseItemsHost.Children.Add(CreateMenuRow(
                label: "Reveal in Explorer",
                rightHint: null,
                enabled: true,
                isDanger: false,
                onClick: () =>
                {
                    Close();
                    try
                    {
                        StandardFileActionService.OpenInExplorer(node);
                    }
                    catch (Exception ex)
                    {
                        _statusFeedback?.Invoke($"Explorer launch error: {ex.Message}");
                    }
                }));
        }

        _baseItemsHost.Children.Add(CreateSeparator());

        // 4. Universal Base Item: Properties
        _baseItemsHost.Children.Add(CreateMenuRow(
            label: "Properties",
            rightHint: null,
            enabled: true,
            isDanger: false,
            onClick: () =>
            {
                Close();
                PropertiesLauncherService.ShowProperties(node, _ownerWindow);
            }));

        _basePopup.PlacementTarget = placementTarget;
        _basePopup.IsOpen = true;

        // Kick off non-blocking background directory options compilation
        if (node.IsDirectory &&
            directoryFlyoutTriggerRow is not null &&
            triggerIconPath is not null &&
            triggerLabelText is not null &&
            triggerChevronText is not null)
        {
            var cts = new CancellationTokenSource();
            _compileCts = cts;
            CancellationToken token = cts.Token;

            _ = CompileAndAutoExpandDirectoryFlyoutAsync(
                node,
                generation,
                directoryFlyoutTriggerRow,
                triggerIconPath,
                triggerLabelText,
                triggerChevronText,
                token);
        }
    }

    private async Task CompileAndAutoExpandDirectoryFlyoutAsync(
        FileNode directoryNode,
        long expectedGeneration,
        Border triggerRow,
        System.Windows.Shapes.Path iconPath,
        TextBlock labelText,
        TextBlock chevronText,
        CancellationToken token)
    {
        IReadOnlyList<ContextFlyoutOption> compiledOptions;
        try
        {
            compiledOptions = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                string fullPath = directoryNode.FullPath;
                bool exists = !string.IsNullOrWhiteSpace(fullPath) && Directory.Exists(fullPath);
                bool isWritable = false;

                if (exists)
                {
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(fullPath);
                        isWritable = (attrs & FileAttributes.ReadOnly) == 0;
                    }
                    catch
                    {
                        isWritable = false;
                    }
                }

                token.ThrowIfCancellationRequested();
                (string? termExe, string? termName) = DetectSystemTerminal();

                var probe = new DirectoryProbeContext
                {
                    Node = directoryNode,
                    FullPath = fullPath,
                    ExistsOnDisk = exists,
                    IsRootVolumeOrScanRoot = directoryNode.Parent is null,
                    IsWritable = isWritable,
                    DetectedTerminalExecutable = termExe,
                    DetectedTerminalDisplayName = termName
                };

                return _directoryOptionsCompiler(probe, token);
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        // Marshal back at Loaded priority so _basePopup & triggerRow have completed layout measurement
        await _ownerWindow.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed ||
                token.IsCancellationRequested ||
                Interlocked.Read(ref _menuGeneration) != expectedGeneration ||
                !_basePopup.IsOpen)
            {
                return;
            }

            _flyoutItemsHost.Children.Clear();
            for (int i = 0; i < compiledOptions.Count; i++)
            {
                ContextFlyoutOption opt = compiledOptions[i];
                if (opt.InsertSeparatorBefore && _flyoutItemsHost.Children.Count > 0)
                {
                    _flyoutItemsHost.Children.Add(CreateSeparator());
                }

                _flyoutItemsHost.Children.Add(CreateMenuRow(
                    label: opt.Label,
                    rightHint: opt.RightHint,
                    enabled: opt.IsEnabled,
                    isDanger: opt.IsDanger,
                    onClick: () =>
                    {
                        Close();
                        try
                        {
                            opt.Execute?.Invoke();
                        }
                        catch (Exception ex)
                        {
                            _statusFeedback?.Invoke($"Action error: {ex.Message}");
                        }
                    }));
            }

            // Transition trigger row from grayed-out hourglass to active highlighted state
            iconPath.Data = FolderArrowGeometry;
            iconPath.Fill = AccentCyanBrush;
            labelText.Text = "Folder Options";
            labelText.Foreground = Brushes.White;
            chevronText.Foreground = AccentCyanBrush;

            triggerRow.IsEnabled = true;
            triggerRow.Cursor = Cursors.Hand;
            triggerRow.Background = HoverRowBrush;

            triggerRow.MouseEnter += (_, _) =>
            {
                if (_basePopup.IsOpen)
                {
                    triggerRow.Background = HoverRowBrush;
                    _flyoutPopup.IsOpen = true;
                }
            };

            // Auto-expand the compiled flyout right away!
            _flyoutPopup.PlacementTarget = triggerRow;
            _flyoutPopup.IsOpen = true;
        }, DispatcherPriority.Loaded);
    }

    public static void OpenTerminalAtDirectory(string directoryPath, string? terminalExe)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        string exe = string.IsNullOrWhiteSpace(terminalExe) ? "powershell.exe" : terminalExe;
        string fileName = System.IO.Path.GetFileName(exe);

        ProcessStartInfo psi;
        if (string.Equals(fileName, "wt.exe", StringComparison.OrdinalIgnoreCase))
        {
            psi = new ProcessStartInfo(exe, $"-d \"{directoryPath}\"")
            {
                UseShellExecute = true
            };
        }
        else
        {
            psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = directoryPath,
                UseShellExecute = true
            };
        }

        Process.Start(psi);
    }

    private static (string? Exe, string? DisplayName) DetectSystemTerminal()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string wtPath = System.IO.Path.Combine(localAppData, @"Microsoft\WindowsApps\wt.exe");
            if (File.Exists(wtPath))
            {
                return (wtPath, "Windows Terminal");
            }

            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pwshPath = System.IO.Path.Combine(pf, @"PowerShell\7\pwsh.exe");
            if (File.Exists(pwshPath))
            {
                return (pwshPath, "PowerShell 7");
            }
        }
        catch
        {
            // Fall back to Windows PowerShell
        }

        return ("powershell.exe", "PowerShell");
    }

    private Border CreateMenuRow(
        string label,
        string? rightHint,
        bool enabled,
        bool isDanger,
        Action onClick)
    {
        var dock = new DockPanel();
        if (!string.IsNullOrWhiteSpace(rightHint))
        {
            var hintBlock = new TextBlock
            {
                Text = rightHint,
                FontSize = 11,
                Foreground = TextMutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            DockPanel.SetDock(hintBlock, Dock.Right);
            dock.Children.Add(hintBlock);
        }

        Brush fg = !enabled
            ? TextMutedBrush
            : isDanger
                ? TextDangerBrush
                : TextPrimaryBrush;

        dock.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var row = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 7, 10, 7),
            IsEnabled = enabled,
            Cursor = enabled ? Cursors.Hand : Cursors.Arrow,
            Child = dock
        };

        if (enabled)
        {
            row.MouseEnter += (_, _) =>
            {
                row.Background = isDanger ? DangerHoverRowBrush : HoverRowBrush;
            };
            row.MouseLeave += (_, _) =>
            {
                row.Background = Brushes.Transparent;
            };
            row.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                onClick();
            };
        }

        return row;
    }

    private static Border CreateSeparator() => new()
    {
        Height = 1,
        Background = DividerBrush,
        Margin = new Thickness(6, 4, 6, 4)
    };

    private void CancelPendingCompilationAndCloseFlyout()
    {
        Interlocked.Increment(ref _menuGeneration);

        if (_compileCts is not null)
        {
            try
            {
                _compileCts.Cancel();
                _compileCts.Dispose();
            }
            catch
            {
                // Ignore teardown race.
            }

            _compileCts = null;
        }

        if (_flyoutPopup.IsOpen)
        {
            _flyoutPopup.IsOpen = false;
        }
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Close();
    }
}
