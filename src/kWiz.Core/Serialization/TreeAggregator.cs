using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using kWiz.Core.Formatting;
using kWiz.Core.Models;

namespace kWiz.Core.Serialization;

/// <summary>
/// Multi-core bottom-up tree size/count rollup, child sorting, and zero-allocation
/// ReadOnlySpan&lt;char&gt; extension breakdown aggregator.
/// </summary>
public static class TreeAggregator
{
    private static readonly Comparison<FileNode> DescendingSizeComparer = static (a, b) =>
    {
        int cmp = b.SizeBytes.CompareTo(a.SizeBytes);
        return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    };

    /// <summary>
    /// Open-addressed hash table keyed by ReadOnlySpan&lt;char&gt; so millions of file extensions
    /// are bucketed without allocating Path.GetExtension() or ToLowerInvariant() substrings.
    /// </summary>
    private sealed class SpanExtensionTable
    {
        public struct Slot
        {
            public uint Hash;
            public string? Extension;
            public long TotalBytes;
            public long AllocatedBytes;
            public long FileCount;
        }

        private Slot[] _slots;
        private int _mask;
        private int _count;

        private long _noExtTotalBytes;
        private long _noExtAllocatedBytes;
        private long _noExtFileCount;

        public SpanExtensionTable(int initialCapacity = 512)
        {
            int cap = 1;
            while (cap < initialCapacity) cap <<= 1;
            _slots = new Slot[cap];
            _mask = cap - 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddFile(string fileName, long sizeBytes, long allocatedBytes)
        {
            ReadOnlySpan<char> extSpan = ExtractExtensionSpan(fileName);
            if (extSpan.IsEmpty)
            {
                _noExtTotalBytes += sizeBytes;
                _noExtAllocatedBytes += allocatedBytes;
                _noExtFileCount++;
                return;
            }

            uint hash = ComputeCaseInsensitiveHash(extSpan);
            int idx = (int)hash & _mask;

            while (true)
            {
                ref Slot slot = ref _slots[idx];
                if (slot.Extension is null)
                {
                    if ((_count + 1) * 4 >= _slots.Length * 3)
                    {
                        Grow();
                        idx = (int)hash & _mask;
                        continue;
                    }

                    slot.Hash = hash;
                    slot.Extension = NormalizeLowercaseExtension(extSpan);
                    slot.TotalBytes = sizeBytes;
                    slot.AllocatedBytes = allocatedBytes;
                    slot.FileCount = 1;
                    _count++;
                    return;
                }

                if (slot.Hash == hash && extSpan.Equals(slot.Extension.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    slot.TotalBytes += sizeBytes;
                    slot.AllocatedBytes += allocatedBytes;
                    slot.FileCount++;
                    return;
                }

                idx = (idx + 1) & _mask;
            }
        }

        public void MergeFrom(SpanExtensionTable other)
        {
            _noExtTotalBytes += other._noExtTotalBytes;
            _noExtAllocatedBytes += other._noExtAllocatedBytes;
            _noExtFileCount += other._noExtFileCount;

            Slot[] otherSlots = other._slots;
            for (int i = 0; i < otherSlots.Length; i++)
            {
                ref Slot s = ref otherSlots[i];
                if (s.Extension is not null)
                {
                    AddPreNormalizedBucket(s.Extension, s.Hash, s.TotalBytes, s.AllocatedBytes, s.FileCount);
                }
            }
        }

        private void AddPreNormalizedBucket(string normalizedExt, uint hash, long totalBytes, long allocBytes, long fileCount)
        {
            int idx = (int)hash & _mask;
            while (true)
            {
                ref Slot slot = ref _slots[idx];
                if (slot.Extension is null)
                {
                    if ((_count + 1) * 4 >= _slots.Length * 3)
                    {
                        Grow();
                        idx = (int)hash & _mask;
                        continue;
                    }

                    slot.Hash = hash;
                    slot.Extension = normalizedExt;
                    slot.TotalBytes = totalBytes;
                    slot.AllocatedBytes = allocBytes;
                    slot.FileCount = fileCount;
                    _count++;
                    return;
                }

                if (slot.Hash == hash && string.Equals(slot.Extension, normalizedExt, StringComparison.Ordinal))
                {
                    slot.TotalBytes += totalBytes;
                    slot.AllocatedBytes += allocBytes;
                    slot.FileCount += fileCount;
                    return;
                }

                idx = (idx + 1) & _mask;
            }
        }

        public List<ExtensionStat> ToSortedStats(long rootTotalBytes)
        {
            long denom = Math.Max(1, rootTotalBytes);
            var list = new List<ExtensionStat>(_count + 1);

            if (_noExtFileCount > 0)
            {
                list.Add(new ExtensionStat
                {
                    Extension = "<no ext>",
                    TotalBytes = _noExtTotalBytes,
                    AllocatedBytes = _noExtAllocatedBytes,
                    FileCount = _noExtFileCount,
                    PercentOfTotal = rootTotalBytes > 0 ? (double)_noExtTotalBytes / denom * 100.0 : 0.0,
                    ColorHex = ExtensionColorPalette.GetColorHex("<no ext>")
                });
            }

            for (int i = 0; i < _slots.Length; i++)
            {
                ref Slot s = ref _slots[i];
                if (s.Extension is not null)
                {
                    list.Add(new ExtensionStat
                    {
                        Extension = s.Extension,
                        TotalBytes = s.TotalBytes,
                        AllocatedBytes = s.AllocatedBytes,
                        FileCount = s.FileCount,
                        PercentOfTotal = rootTotalBytes > 0 ? (double)s.TotalBytes / denom * 100.0 : 0.0,
                        ColorHex = ExtensionColorPalette.GetColorHex(s.Extension)
                    });
                }
            }

            list.Sort(static (a, b) =>
            {
                int cmp = b.TotalBytes.CompareTo(a.TotalBytes);
                return cmp != 0 ? cmp : b.FileCount.CompareTo(a.FileCount);
            });

            return list;
        }

        private void Grow()
        {
            Slot[] old = _slots;
            int newCap = old.Length << 1;
            _slots = new Slot[newCap];
            _mask = newCap - 1;

            for (int i = 0; i < old.Length; i++)
            {
                ref Slot s = ref old[i];
                if (s.Extension is null)
                {
                    continue;
                }

                int idx = (int)s.Hash & _mask;
                while (_slots[idx].Extension is not null)
                {
                    idx = (idx + 1) & _mask;
                }

                _slots[idx] = s;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ReadOnlySpan<char> ExtractExtensionSpan(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return ReadOnlySpan<char>.Empty;
            }

            for (int i = name.Length - 1; i >= 0; i--)
            {
                char c = name[i];
                if (c == '.')
                {
                    // Match Path.GetExtension semantics: trailing dot "foo." has empty extension; leading ".gitignore" has ".gitignore"
                    return i == name.Length - 1
                        ? ReadOnlySpan<char>.Empty
                        : name.AsSpan(i);
                }

                if (c == '\\' || c == '/' || c == ':')
                {
                    break;
                }
            }

            return ReadOnlySpan<char>.Empty;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ComputeCaseInsensitiveHash(ReadOnlySpan<char> span)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < span.Length; i++)
            {
                uint c = span[i];
                if (c - 'A' <= 'Z' - 'A')
                {
                    c |= 0x20u;
                }
                else if (c > 0x7Fu)
                {
                    c = char.ToLowerInvariant((char)c);
                }

                hash = (hash ^ c) * 16777619u;
            }

            return hash == 0 ? 1u : hash;
        }

        private static string NormalizeLowercaseExtension(ReadOnlySpan<char> span)
        {
            Span<char> buf = span.Length <= 64 ? stackalloc char[span.Length] : new char[span.Length];
            span.ToLowerInvariant(buf);
            return new string(buf);
        }
    }

    public static IReadOnlyList<ExtensionStat> AggregateAndSort(FileNode root)
    {
        if (!root.IsDirectory)
        {
            var singleTable = new SpanExtensionTable(4);
            root.FileCount = 0;
            root.DirectoryCount = 0;
            singleTable.AddFile(root.Name, root.SizeBytes, root.AllocatedBytes);
            return singleTable.ToSortedStats(root.SizeBytes);
        }

        var mainExtTable = new SpanExtensionTable(1024);
        var parallelSubtrees = new List<FileNode>(512);
        var topSkeletonPostOrder = new List<FileNode>(64);

        // Split the top 3 directory levels into hundreds of independent subtrees for balanced multi-core execution
        DecomposeWork(root, depth: 0, parallelSubtrees, topSkeletonPostOrder, mainExtTable);

        if (parallelSubtrees.Count > 0)
        {
            object mergeLock = new();
            Parallel.ForEach(
                parallelSubtrees,
                static () => new SpanExtensionTable(512),
                static (subtree, _, localTable) =>
                {
                    AggregateSingleSubtree(subtree, localTable);
                    return localTable;
                },
                localTable =>
                {
                    lock (mergeLock)
                    {
                        mainExtTable.MergeFrom(localTable);
                    }
                });
        }

        // Roll up and sort the top-level skeleton directories in exact post-order
        for (int i = 0; i < topSkeletonPostOrder.Count; i++)
        {
            FinalizeDirectoryRollup(topSkeletonPostOrder[i]);
        }

        return mainExtTable.ToSortedStats(root.SizeBytes);
    }

    private static void DecomposeWork(
        FileNode dir,
        int depth,
        List<FileNode> parallelSubtrees,
        List<FileNode> topSkeletonPostOrder,
        SpanExtensionTable mainExtTable)
    {
        List<FileNode> children = dir.Children;
        for (int i = 0; i < children.Count; i++)
        {
            FileNode child = children[i];
            child.Parent = dir;

            if (!child.IsDirectory)
            {
                child.FileCount = 0;
                child.DirectoryCount = 0;
                mainExtTable.AddFile(child.Name, child.SizeBytes, child.AllocatedBytes);
            }
            else if (depth < 2 && child.Children.Count > 0)
            {
                DecomposeWork(child, depth + 1, parallelSubtrees, topSkeletonPostOrder, mainExtTable);
            }
            else
            {
                parallelSubtrees.Add(child);
            }
        }

        topSkeletonPostOrder.Add(dir);
    }

    private static void AggregateSingleSubtree(FileNode subtreeRoot, SpanExtensionTable extTable)
    {
        var stack = new Stack<(FileNode Node, bool Visited)>(128);
        stack.Push((subtreeRoot, false));

        while (stack.Count > 0)
        {
            var (node, visited) = stack.Pop();
            if (!node.IsDirectory)
            {
                node.FileCount = 0;
                node.DirectoryCount = 0;
                extTable.AddFile(node.Name, node.SizeBytes, node.AllocatedBytes);
                continue;
            }

            List<FileNode> children = node.Children;
            if (!visited)
            {
                if (children.Count == 0)
                {
                    node.SizeBytes = 0;
                    node.AllocatedBytes = 0;
                    node.FileCount = 0;
                    node.DirectoryCount = 0;
                    continue;
                }

                stack.Push((node, true));
                for (int i = 0; i < children.Count; i++)
                {
                    FileNode child = children[i];
                    child.Parent = node;
                    stack.Push((child, false));
                }
            }
            else
            {
                FinalizeDirectoryRollup(node);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinalizeDirectoryRollup(FileNode dir)
    {
        List<FileNode> children = dir.Children;
        int count = children.Count;
        if (count == 0)
        {
            dir.SizeBytes = 0;
            dir.AllocatedBytes = 0;
            dir.FileCount = 0;
            dir.DirectoryCount = 0;
            return;
        }

        long sizeSum = 0;
        long allocSum = 0;
        long files = 0;
        long dirs = 0;

        for (int i = 0; i < count; i++)
        {
            FileNode child = children[i];
            sizeSum += child.SizeBytes;
            allocSum += child.AllocatedBytes;
            if (child.IsDirectory)
            {
                dirs += 1 + child.DirectoryCount;
                files += child.FileCount;
            }
            else
            {
                files += 1;
            }
        }

        dir.SizeBytes = sizeSum;
        dir.AllocatedBytes = allocSum;
        dir.FileCount = files;
        dir.DirectoryCount = dirs;

        if (count > 1)
        {
            children.Sort(DescendingSizeComparer);
        }
    }
}
