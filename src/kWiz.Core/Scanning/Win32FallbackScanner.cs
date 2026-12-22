using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using kWiz.Core.Models;

namespace kWiz.Core.Scanning;

/// <summary>
/// Parallelized Win32 directory enumerator used automatically when running without elevation
/// or when scanning SMB/UNC, FAT32, exFAT, or ReFS targets.
/// </summary>
public sealed class Win32FallbackScanner
{
    private static readonly EnumerationOptions SafeEnumOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static async Task<FileNode> ScanAsync(
        string targetPath,
        ScanThrottleMode throttleMode,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        string fullPath = Path.GetFullPath(targetPath);
        if (File.Exists(fullPath))
        {
            var fi = new FileInfo(fullPath);
            return new FileNode
            {
                Name = fi.Name,
                RootPath = fi.FullName,
                IsDirectory = false,
                SizeBytes = fi.Length,
                AllocatedBytes = AlignToCluster(fi.Length),
                LastModifiedUtc = fi.LastWriteTimeUtc,
                Attributes = fi.Attributes
            };
        }

        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Scan target directory not found: '{fullPath}'");
        }

        var rootDirInfo = new DirectoryInfo(fullPath);
        bool isRootDrive = string.Equals(
            rootDirInfo.FullName.TrimEnd('\\'),
            Path.GetPathRoot(rootDirInfo.FullName)?.TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);

        string displayName = isRootDrive
            ? Path.GetPathRoot(rootDirInfo.FullName) ?? rootDirInfo.FullName
            : rootDirInfo.Name;

        var rootNode = new FileNode
        {
            Name = displayName,
            RootPath = isRootDrive
                ? (Path.GetPathRoot(rootDirInfo.FullName) ?? rootDirInfo.FullName)
                : rootDirInfo.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            IsDirectory = true,
            LastModifiedUtc = SafeGetLastWriteUtc(rootDirInfo),
            Attributes = FileAttributes.Directory
        };

        int workerCount = ScanThrottleResolver.GetWorkerCount(throttleMode);
        var workQueue = new ConcurrentQueue<(DirectoryInfo Dir, FileNode Node)>();
        workQueue.Enqueue((rootDirInfo, rootNode));

        int pendingWork = 1;
        using var doneEvent = new ManualResetEventSlim(false);

        long filesScanned = 0;
        long dirsScanned = 1;
        long bytesScanned = 0;
        long lastProgressTick = Environment.TickCount64;

        var workers = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            workers[w] = Task.Run(() =>
            {
                var spin = new SpinWait();
                int localProcessed = 0;

                while (!doneEvent.IsSet)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!workQueue.TryDequeue(out var item))
                    {
                        if (Volatile.Read(ref pendingWork) == 0)
                        {
                            doneEvent.Set();
                            break;
                        }

                        spin.SpinOnce();
                        continue;
                    }

                    spin.Reset();
                    try
                    {
                        var children = new List<FileNode>();

                        foreach (FileSystemInfo fsi in item.Dir.EnumerateFileSystemInfos("*", SafeEnumOptions))
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            // Double-check reparse point skip
                            if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                continue;
                            }

                            if (fsi is DirectoryInfo subDir)
                            {
                                var childDirNode = new FileNode
                                {
                                    Name = subDir.Name,
                                    Parent = item.Node,
                                    IsDirectory = true,
                                    LastModifiedUtc = SafeGetLastWriteUtc(subDir),
                                    Attributes = subDir.Attributes
                                };
                                children.Add(childDirNode);
                                Interlocked.Increment(ref dirsScanned);
                                Interlocked.Increment(ref pendingWork);
                                workQueue.Enqueue((subDir, childDirNode));
                            }
                            else if (fsi is FileInfo file)
                            {
                                long len = SafeGetLength(file);
                                var childFileNode = new FileNode
                                {
                                    Name = file.Name,
                                    Parent = item.Node,
                                    IsDirectory = false,
                                    SizeBytes = len,
                                    AllocatedBytes = AlignToCluster(len),
                                    LastModifiedUtc = SafeGetLastWriteUtc(file),
                                    Attributes = file.Attributes
                                };
                                children.Add(childFileNode);
                                Interlocked.Increment(ref filesScanned);
                                Interlocked.Add(ref bytesScanned, len);
                            }

                            localProcessed++;
                            if (throttleMode == ScanThrottleMode.Low && localProcessed % 128 == 0)
                            {
                                Thread.Sleep(2);
                            }
                            else if (throttleMode == ScanThrottleMode.Balanced && localProcessed % 512 == 0)
                            {
                                Thread.Yield();
                            }
                        }

                        if (children.Count > 0)
                        {
                            item.Node.Children = children;
                        }

                        long now = Environment.TickCount64;
                        long prev = Volatile.Read(ref lastProgressTick);
                        if (progress is not null && now - prev >= 100 &&
                            Interlocked.CompareExchange(ref lastProgressTick, now, prev) == prev)
                        {
                            progress.Report(new ScanProgress
                            {
                                EngineName = "Win32 Multi-Threaded",
                                Phase = "Enumerating",
                                FilesScanned = Volatile.Read(ref filesScanned),
                                DirectoriesScanned = Volatile.Read(ref dirsScanned),
                                BytesScanned = Volatile.Read(ref bytesScanned),
                                PercentComplete = null,
                                CurrentItem = item.Dir.FullName
                            });
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // Ignore transient directory access race conditions.
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref pendingWork) == 0)
                        {
                            doneEvent.Set();
                        }
                    }
                }
            }, cancellationToken);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return rootNode;
    }

    private static long SafeGetLength(FileInfo fi)
    {
        try
        {
            return Math.Max(0, fi.Length);
        }
        catch
        {
            return 0;
        }
    }

    private static DateTime SafeGetLastWriteUtc(FileSystemInfo fsi)
    {
        try
        {
            return fsi.LastWriteTimeUtc;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static long AlignToCluster(long length)
    {
        if (length <= 0)
        {
            return 0;
        }

        const long defaultCluster = 4096;
        return ((length + defaultCluster - 1) / defaultCluster) * defaultCluster;
    }
}
