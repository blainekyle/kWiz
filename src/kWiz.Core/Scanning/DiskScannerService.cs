using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using kWiz.Core.Models;
using kWiz.Core.Serialization;

namespace kWiz.Core.Scanning;

public sealed class DiskScannerService
{
    public async Task<ScanResult> ScanAsync(
        string targetPath,
        ScanThrottleMode throttleMode,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("Target path cannot be empty.", nameof(targetPath));
        }

        string normalizedPath = Path.GetFullPath(targetPath);
        var sw = Stopwatch.StartNew();

        FileNode? root = null;
        string engineUsed = "NTFS $MFT Direct";

        // Attempt high-speed direct NTFS $MFT scan first; silently fall back to Win32 enumeration when unprivileged or non-NTFS
        bool mftSucceeded = await Task.Run(() =>
            NtfsMftScanner.TryScan(normalizedPath, throttleMode, progress, cancellationToken, out root),
            cancellationToken).ConfigureAwait(false);

        if (!mftSucceeded || root is null)
        {
            engineUsed = "Win32 Multi-Threaded";
            root = await Win32FallbackScanner
                .ScanAsync(normalizedPath, throttleMode, progress, cancellationToken)
                .ConfigureAwait(false);
        }

        progress?.Report(new ScanProgress
        {
            EngineName = engineUsed,
            Phase = "Aggregating tree",
            FilesScanned = 0,
            DirectoriesScanned = 0,
            BytesScanned = 0,
            PercentComplete = 99.0,
            CurrentItem = normalizedPath
        });

        IReadOnlyList<ExtensionStat> extensionStats = await Task.Run(
            () => TreeAggregator.AggregateAndSort(root),
            cancellationToken).ConfigureAwait(false);

        sw.Stop();

        long? volumeTotal = null;
        long? volumeFree = null;
        try
        {
            string? pathRoot = Path.GetPathRoot(normalizedPath);
            if (!string.IsNullOrWhiteSpace(pathRoot) && !pathRoot.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var di = new DriveInfo(pathRoot);
                if (di.IsReady)
                {
                    volumeTotal = di.TotalSize;
                    volumeFree = di.AvailableFreeSpace;
                }
            }
        }
        catch
        {
            // Volume capacity metadata is optional.
        }

        var metadata = new ScanMetadata
        {
            TargetPath = normalizedPath,
            HostName = Environment.MachineName,
            EngineUsed = engineUsed,
            CapturedAtUtc = DateTime.UtcNow,
            ScanDurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 3),
            TotalBytes = root.SizeBytes,
            TotalAllocatedBytes = root.AllocatedBytes,
            TotalFiles = root.IsDirectory ? root.FileCount : 1,
            TotalDirectories = root.IsDirectory ? root.DirectoryCount : 0,
            VolumeCapacityBytes = volumeTotal,
            VolumeFreeBytes = volumeFree
        };

        return new ScanResult
        {
            Root = root,
            ExtensionStats = extensionStats,
            Metadata = metadata
        };
    }

    public static bool IsElevated => NativeNtfsInterop.IsCurrentProcessElevated();
}
