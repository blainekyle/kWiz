using System;
using System.Collections.Generic;
using System.Linq;
using kWiz.Core.Formatting;
using kWiz.Core.Models;

namespace kWiz.Core.Serialization;

public static class TreeAggregator
{
    private sealed class ExtensionBucket
    {
        public long TotalBytes;
        public long AllocatedBytes;
        public long FileCount;
    }

    /// <summary>
    /// Performs an iterative post-order traversal to roll up directory sizes, file/folder counts,
    /// sort children descending by SizeBytes, and build the extension breakdown summary.
    /// </summary>
    public static IReadOnlyList<ExtensionStat> AggregateAndSort(FileNode root)
    {
        var extMap = new Dictionary<string, ExtensionBucket>(StringComparer.OrdinalIgnoreCase);

        // Iterative post-order stack: (node, visitedChildren)
        var stack = new Stack<(FileNode Node, bool Visited)>(256);
        stack.Push((root, false));

        while (stack.Count > 0)
        {
            var (node, visited) = stack.Pop();
            if (!node.IsDirectory)
            {
                node.FileCount = 0;
                node.DirectoryCount = 0;

                string ext = node.Extension;
                if (!extMap.TryGetValue(ext, out ExtensionBucket? bucket))
                {
                    bucket = new ExtensionBucket();
                    extMap[ext] = bucket;
                }

                bucket.TotalBytes += node.SizeBytes;
                bucket.AllocatedBytes += node.AllocatedBytes;
                bucket.FileCount++;
                continue;
            }

            if (!visited)
            {
                stack.Push((node, true));
                for (int i = 0; i < node.Children.Count; i++)
                {
                    FileNode child = node.Children[i];
                    child.Parent = node;
                    stack.Push((child, false));
                }
            }
            else
            {
                long sizeSum = 0;
                long allocSum = 0;
                long files = 0;
                long dirs = 0;

                for (int i = 0; i < node.Children.Count; i++)
                {
                    FileNode child = node.Children[i];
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

                node.SizeBytes = sizeSum;
                node.AllocatedBytes = allocSum;
                node.FileCount = files;
                node.DirectoryCount = dirs;

                node.Children.Sort(static (a, b) =>
                {
                    int cmp = b.SizeBytes.CompareTo(a.SizeBytes);
                    return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
            }
        }

        long rootTotal = Math.Max(1, root.SizeBytes);
        return extMap
            .Select(kvp => new ExtensionStat
            {
                Extension = kvp.Key,
                TotalBytes = kvp.Value.TotalBytes,
                AllocatedBytes = kvp.Value.AllocatedBytes,
                FileCount = kvp.Value.FileCount,
                PercentOfTotal = root.SizeBytes > 0 ? (double)kvp.Value.TotalBytes / rootTotal * 100.0 : 0.0,
                ColorHex = ExtensionColorPalette.GetColorHex(kvp.Key)
            })
            .OrderByDescending(e => e.TotalBytes)
            .ThenByDescending(e => e.FileCount)
            .ToList();
    }
}
