using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using kWiz.Core.Extensibility;
using kWiz.Core.Formatting;
using kWiz.Core.Models;
using kWiz.Core.Serialization;

namespace kWiz.Core.Services;

public static class StandardFileActionService
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT FileOp);

    public static void OpenInExplorer(FileNode node)
    {
        string path = node.FullPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (Directory.Exists(path) && node.Parent is null)
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"")
            {
                UseShellExecute = true
            });
            return;
        }

        if (File.Exists(path) || Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true
            });
        }
    }

    public static bool CopyPathToClipboard(FileNode node)
    {
        return SafeClipboardService.TryCopyText(node?.FullPath);
    }

    public static bool CopyNodeToClipboard(FileNode node)
    {
        return SafeClipboardService.TryCopyNode(node);
    }

    /// <summary>
    /// Deduplicates a selection list so that if both a directory and one of its descendants are checked,
    /// only the top-most ancestor node is processed.
    /// </summary>
    public static IReadOnlyList<FileNode> DeduplicateTopLevelTargets(IEnumerable<FileNode> nodes)
    {
        List<FileNode> list = nodes.Where(n => n is not null).Distinct().ToList();
        var set = new HashSet<FileNode>(list);
        var result = new List<FileNode>(list.Count);

        foreach (FileNode node in list)
        {
            bool hasSelectedAncestor = false;
            FileNode? cursor = node.Parent;
            while (cursor is not null)
            {
                if (set.Contains(cursor))
                {
                    hasSelectedAncestor = true;
                    break;
                }

                cursor = cursor.Parent;
            }

            if (!hasSelectedAncestor)
            {
                result.Add(node);
            }
        }

        return result;
    }

    public static async Task<StorageActionResult> MoveToRecycleBinAsync(
        IReadOnlyList<FileNode> rawTargets,
        IProgress<StorageTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FileNode> targets = DeduplicateTopLevelTargets(rawTargets);
        if (targets.Count == 0)
        {
            return new StorageActionResult
            {
                Succeeded = true,
                ActionId = "recycle",
                SummaryMessage = "No items selected."
            };
        }

        long totalBytes = targets.Sum(t => t.SizeBytes);
        var errors = new List<string>();
        long processedBytes = 0;
        int processedCount = 0;
        var sw = Stopwatch.StartNew();

        await Task.Run(() =>
        {
            for (int i = 0; i < targets.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileNode target = targets[i];
                string fullPath = target.FullPath;

                if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                {
                    continue;
                }

                var op = new SHFILEOPSTRUCT
                {
                    wFunc = FO_DELETE,
                    pFrom = fullPath + "\0\0",
                    fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT
                };

                int hr = SHFileOperationW(ref op);
                if (hr != 0 || op.fAnyOperationsAborted)
                {
                    errors.Add($"Recycle Bin failed for '{fullPath}' (code 0x{hr:X}).");
                }
                else
                {
                    processedBytes += target.SizeBytes;
                    processedCount++;
                }

                double elapsedSec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                double speed = processedBytes / elapsedSec;
                long remainingBytes = Math.Max(0, totalBytes - processedBytes);
                TimeSpan? eta = speed > 1024 ? TimeSpan.FromSeconds(remainingBytes / speed) : null;

                progress?.Report(new StorageTransferProgress
                {
                    OperationName = "Moving to Recycle Bin",
                    CurrentFile = fullPath,
                    FilesCompleted = i + 1,
                    TotalFiles = targets.Count,
                    BytesTransferred = processedBytes,
                    TotalBytes = totalBytes,
                    BytesPerSecond = speed,
                    EstimatedRemaining = eta
                });
            }
        }, cancellationToken).ConfigureAwait(false);

        return new StorageActionResult
        {
            Succeeded = errors.Count == 0,
            ActionId = "recycle",
            BytesProcessed = processedBytes,
            FilesProcessed = processedCount,
            SummaryMessage = $"Moved {processedCount:N0} item(s) ({ByteFormatter.FormatBytes(processedBytes)}) to Recycle Bin.",
            Errors = errors
        };
    }

    public static async Task<StorageActionResult> PermanentDeleteAsync(
        IReadOnlyList<FileNode> rawTargets,
        IProgress<StorageTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FileNode> targets = DeduplicateTopLevelTargets(rawTargets);
        if (targets.Count == 0)
        {
            return new StorageActionResult
            {
                Succeeded = true,
                ActionId = "delete",
                SummaryMessage = "No items selected."
            };
        }

        // Flatten leaf files so progress reports granular MB/s and ETA across large directories
        var filesToDelete = new List<(string Path, long Size)>();
        var dirsToDelete = new List<string>();

        foreach (FileNode target in targets)
        {
            CollectFileSystemEntries(target.FullPath, filesToDelete, dirsToDelete);
        }

        long totalBytes = filesToDelete.Sum(f => f.Size);
        long processedBytes = 0;
        int deletedFiles = 0;
        var errors = new List<string>();
        var sw = Stopwatch.StartNew();

        await Task.Run(() =>
        {
            for (int i = 0; i < filesToDelete.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (filePath, fileSize) = filesToDelete[i];

                try
                {
                    if (File.Exists(filePath))
                    {
                        FileAttributes attrs = File.GetAttributes(filePath);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
                        }

                        File.Delete(filePath);
                    }

                    processedBytes += fileSize;
                    deletedFiles++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{filePath}: {ex.Message}");
                }

                if (i % 8 == 0 || i == filesToDelete.Count - 1)
                {
                    double elapsedSec = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    double speed = processedBytes / elapsedSec;
                    long remainingBytes = Math.Max(0, totalBytes - processedBytes);
                    TimeSpan? eta = speed > 1024 ? TimeSpan.FromSeconds(remainingBytes / speed) : null;

                    progress?.Report(new StorageTransferProgress
                    {
                        OperationName = "Permanently Deleting",
                        CurrentFile = filePath,
                        FilesCompleted = i + 1,
                        TotalFiles = filesToDelete.Count,
                        BytesTransferred = processedBytes,
                        TotalBytes = totalBytes,
                        BytesPerSecond = speed,
                        EstimatedRemaining = eta
                    });
                }
            }

            // Delete directories deepest-first
            foreach (string dir in dirsToDelete.OrderByDescending(d => d.Length))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (Directory.Exists(dir))
                    {
                        FileAttributes attrs = File.GetAttributes(dir);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
                        }

                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{dir}: {ex.Message}");
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        return new StorageActionResult
        {
            Succeeded = errors.Count == 0,
            ActionId = "delete",
            BytesProcessed = processedBytes,
            FilesProcessed = deletedFiles,
            SummaryMessage = $"Permanently deleted {deletedFiles:N0} file(s) ({ByteFormatter.FormatBytes(processedBytes)}).",
            Errors = errors
        };
    }

    public static IReadOnlyList<ExtensionStat> PruneRemovedNodesFromTree(
        FileNode root,
        IEnumerable<FileNode> targets)
    {
        foreach (FileNode node in targets)
        {
            string path = node.FullPath;
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                node.Parent?.Children.Remove(node);
            }
        }

        return TreeAggregator.AggregateAndSort(root);
    }

    private static void CollectFileSystemEntries(
        string rootPath,
        List<(string Path, long Size)> files,
        List<string> directories)
    {
        if (File.Exists(rootPath))
        {
            long len = 0;
            try { len = new FileInfo(rootPath).Length; } catch { }
            files.Add((rootPath, len));
            return;
        }

        if (!Directory.Exists(rootPath))
        {
            return;
        }

        var dirStack = new Stack<string>();
        dirStack.Push(rootPath);

        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        while (dirStack.Count > 0)
        {
            string current = dirStack.Pop();
            directories.Add(current);

            try
            {
                var di = new DirectoryInfo(current);
                foreach (FileSystemInfo fsi in di.EnumerateFileSystemInfos("*", opts))
                {
                    if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (fsi is DirectoryInfo sub)
                    {
                        dirStack.Push(sub.FullName);
                    }
                    else if (fsi is FileInfo fi)
                    {
                        long len = 0;
                        try { len = fi.Length; } catch { }
                        files.Add((fi.FullName, len));
                    }
                }
            }
            catch
            {
                // Ignore inaccessible subfolders during pre-scan; deletion loop will record any failures.
            }
        }
    }
}
