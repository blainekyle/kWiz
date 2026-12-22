using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using kWiz.Core.Cli;
using kWiz.Core.Controls;
using kWiz.Core.Formatting;
using kWiz.Core.Models;
using kWiz.Core.Scanning;
using kWiz.Core.Serialization;
using kWiz.Core.Services;

namespace kWiz;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        RegisterCrashGuards();
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        CommandLineOptions options = CommandLineOptions.Parse(e.Args);
        bool attachedConsole = false;
        if (options.HasAnyCliAction || options.ParseErrors.Count > 0)
        {
            attachedConsole = ConsoleAttachmentHelper.TryAttachParentConsole();
        }

        if (options.ParseErrors.Count > 0)
        {
            string errText = string.Join(Environment.NewLine, options.ParseErrors);
            if (attachedConsole)
            {
                Console.Error.WriteLine(errText);
                Console.Error.WriteLine("Run with --help for usage.");
            }
            else if (!options.Headless)
            {
                MessageBox.Show(errText, "kWiz CLI Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            ConsoleAttachmentHelper.DetachConsole();
            Shutdown(ExitCodes.Error);
            return;
        }

        if (options.ShowHelp)
        {
            string help = GetHelpText();
            if (attachedConsole)
            {
                Console.WriteLine(help);
            }
            else
            {
                MessageBox.Show(help, "kWiz Command-Line Usage", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            ConsoleAttachmentHelper.DetachConsole();
            Shutdown(ExitCodes.Success);
            return;
        }

        if (options.Headless)
        {
            int exitCode = await RunHeadlessAsync(options, attachedConsole);
            ConsoleAttachmentHelper.DetachConsole();
            Shutdown(exitCode);
            return;
        }

        if (!DiskScannerService.IsElevated)
        {
            ElevationPromptOutcome choice = ElevationPromptWindow.ShowPrompt("kWiz", e.Args);
            if (choice != ElevationPromptOutcome.ContinueFallback)
            {
                ConsoleAttachmentHelper.DetachConsole();
                Shutdown(ExitCodes.Success);
                return;
            }
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var mainWindow = new MainWindow(options);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private void RegisterCrashGuards()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            try
            {
                MessageBox.Show(
                    $"An unexpected UI error was caught and recovered without closing your scan session:\n\n{args.Exception.Message}",
                    "kWiz Recovered Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            catch
            {
                // Suppress secondary dialog error.
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
        };
    }

    private static async Task<int> RunHeadlessAsync(CommandLineOptions options, bool logToConsole)
    {
        using var cts = new CancellationTokenSource();
        using var tray = new TrayProgressService("kWiz");
        tray.ExitRequested += (_, _) => cts.Cancel();

        try
        {
            string target = string.IsNullOrWhiteSpace(options.ScanTarget)
                ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\")
                : options.ScanTarget!;

            if (!Directory.Exists(target) && !File.Exists(target))
            {
                string msg = $"Target path does not exist: '{target}'";
                if (logToConsole) Console.Error.WriteLine(msg);
                tray.ShowBalloon("kWiz Scan Failed", msg, TrayBalloonLevel.Error);
                return ExitCodes.Error;
            }

            ScanThrottleMode throttle = options.ThrottleOverride ?? ScanThrottleResolver.ResolveDefault();
            tray.Show($"Scanning {target}");
            if (logToConsole)
            {
                Console.WriteLine($"[kWiz] Starting headless scan of '{target}' (Throttle={throttle})...");
            }

            var scanner = new DiskScannerService();
            var progress = new Progress<ScanProgress>(p =>
            {
                tray.UpdateProgress(p.PercentComplete, p.Phase);
            });

            ScanResult result = await scanner.ScanAsync(target, throttle, progress, cts.Token);

            if (!string.IsNullOrWhiteSpace(options.ExportSnapshotPath))
            {
                tray.UpdateProgress(96, "Exporting snapshot");
                await SnapshotSerializer.SaveSnapshotAsync(result, options.ExportSnapshotPath!, cts.Token);
                if (logToConsole)
                {
                    Console.WriteLine($"[kWiz] Snapshot written to '{options.ExportSnapshotPath}'.");
                }
            }

            if (!string.IsNullOrWhiteSpace(options.ExportCsvPath))
            {
                tray.UpdateProgress(98, "Exporting CSV");
                await CsvExporter.ExportFlatInventoryAsync(result.Root, options.ExportCsvPath!, cancellationToken: cts.Token);
                if (logToConsole)
                {
                    Console.WriteLine($"[kWiz] CSV inventory written to '{options.ExportCsvPath}'.");
                }
            }

            string summary =
                $"Scanned {result.Metadata.TotalFiles:N0} files ({ByteFormatter.FormatBytes(result.Metadata.TotalBytes)}) " +
                $"via {result.Metadata.EngineUsed} in {result.Metadata.ScanDurationSeconds:F2}s.";
            tray.UpdateProgress(100, "Complete");
            tray.ShowBalloon("kWiz Headless Complete", summary, TrayBalloonLevel.Info, 3000);

            if (logToConsole)
            {
                Console.WriteLine($"[kWiz] {summary}");
            }

            // Brief pause so OS notification toast commits before process exit
            await Task.Delay(350);
            return ExitCodes.Success;
        }
        catch (UnauthorizedAccessException ex)
        {
            if (logToConsole) Console.Error.WriteLine($"[kWiz] Permission failure: {ex.Message}");
            tray.ShowBalloon("kWiz Permission Error", ex.Message, TrayBalloonLevel.Error);
            return ExitCodes.AuthOrPermissionFailure;
        }
        catch (OperationCanceledException)
        {
            if (logToConsole) Console.Error.WriteLine("[kWiz] Headless operation cancelled.");
            return ExitCodes.Error;
        }
        catch (Exception ex)
        {
            if (logToConsole) Console.Error.WriteLine($"[kWiz] Error: {ex.Message}");
            tray.ShowBalloon("kWiz Error", ex.Message, TrayBalloonLevel.Error);
            return ExitCodes.Error;
        }
    }

    private static string GetHelpText() =>
        """
        kWiz — High-Speed NTFS $MFT & Win32 Disk Space Analyzer

        Usage:
          kWiz.exe [options]

        Options:
          --scan <DriveOrPath>               Immediately scan target volume or directory
          --export-snapshot <Out.json.gz>    Export GZip-compressed JSON tree snapshot
          --export-csv <Out.csv>             Export flat CSV file inventory
          --throttle <Fast|Balanced|Low>     Override scan I/O throttle mode
          --headless                         Run silently in system tray and exit when complete
          --help                             Display command-line help

        Environment Variables:
          KWIZ_SCAN_THROTTLE                 Default scan throttle (Fast | Balanced | Low)

        Exit Codes:
          0 = Success
          1 = General / Runtime Error
          2 = Authentication / Permission Failure
        """;
}
