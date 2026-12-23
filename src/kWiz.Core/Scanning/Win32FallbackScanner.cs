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
    private const uint FileAttrOffline = 0x00001000u;
    private const uint FileAttrRecallOnOpen = 0x00040000u;
    private const uint FileAttrPinned = 0x00080000u;
    private const uint FileAttrRecallOnDataAccess = 0x00400000u;

    // Enumerate reparse point stubs (without recursing into them) and surface UnauthorizedAccessException on locked folders
    private static readonly EnumerationOptions ProbeEnumOptions = new()
    {
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = 0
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
                Attributes = fi.Attributes,
                SpecialFlags = ClassifyWin32Item(fi, isDir: false)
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

                        foreach (FileSystemInfo fsi in item.Dir.EnumerateFileSystemInfos("*", ProbeEnumOptions))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            FileAttributes attrs = fsi.Attributes;
                            bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;

                            if (fsi is DirectoryInfo subDir)
                            {
                                NodeSpecialFlags special = ClassifyWin32Item(subDir, isDir: true);
                                var childDirNode = new FileNode
                                {
                                    Name = subDir.Name,
                                    Parent = item.Node,
                                    IsDirectory = true,
                                    LastModifiedUtc = SafeGetLastWriteUtc(subDir),
                                    Attributes = attrs,
                                    SpecialFlags = special
                                };
                                children.Add(childDirNode);
                                Interlocked.Increment(ref dirsScanned);

                                // Never recurse into NTFS junctions or directory symlinks to prevent loops & double counting
                                if (!isReparse)
                                {
                                    Interlocked.Increment(ref pendingWork);
                                    workQueue.Enqueue((subDir, childDirNode));
                                }
                            }
                            else if (fsi is FileInfo file)
                            {
                                NodeSpecialFlags special = ClassifyWin32Item(file, isDir: false);
                                bool isSymlinkFile = (special & NodeSpecialFlags.Symlink) != 0;
                                long len = isSymlinkFile ? 0 : SafeGetLength(file);
                                long alloc = (special & NodeSpecialFlags.DehydratedCloud) != 0 ? 0 : AlignToCluster(len);

                                var childFileNode = new FileNode
                                {
                                    Name = file.Name,
                                    Parent = item.Node,
                                    IsDirectory = false,
                                    SizeBytes = len,
                                    AllocatedBytes = alloc,
                                    LastModifiedUtc = SafeGetLastWriteUtc(file),
                                    Attributes = attrs,
                                    SpecialFlags = special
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
                    catch (UnauthorizedAccessException)
                    {
                        item.Node.SpecialFlags |= NodeSpecialFlags.LockedOrUnenumerated;
                    }
                    catch
                    {
                        item.Node.SpecialFlags |= NodeSpecialFlags.LockedOrUnenumerated;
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

    private static NodeSpecialFlags ClassifyWin32Item(FileSystemInfo fsi, bool isDir)
    {
        NodeSpecialFlags flags = NodeSpecialFlags.None;
        uint rawAttrs = (uint)fsi.Attributes;

        if ((rawAttrs & (FileAttrRecallOnDataAccess | FileAttrRecallOnOpen | FileAttrOffline)) != 0)
        {
            flags |= NodeSpecialFlags.DehydratedCloud;
        }
        else if ((rawAttrs & FileAttrPinned) != 0)
        {
            flags |= NodeSpecialFlags.HydratedCloud;
        }

        if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0 &&
            (flags & (NodeSpecialFlags.DehydratedCloud | NodeSpecialFlags.HydratedCloud)) == 0)
        {
            try
            {
                if (fsi.LinkTarget is not null)
                {
                    // Distinguish NTFS directory junctions from symbolic links:
                    // File reparse links are symlinks; directory links default to Junction if volume-local mount point
                    flags |= isDir ? NodeSpecialFlags.Junction : NodeSpecialFlags.Symlink;
                }
                else
                {
                    flags |= isDir ? NodeSpecialFlags.Junction : NodeSpecialFlags.HydratedCloud;
                }
            }
            catch
            {
                flags |= isDir ? NodeSpecialFlags.Junction : NodeSpecialFlags.LockedOrUnenumerated;
            }
        }

        return flags;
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
