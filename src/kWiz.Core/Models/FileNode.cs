using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace kWiz.Core.Models;

[Flags]
public enum NodeSpecialFlags : byte
{
    None = 0,
    Junction = 1 << 0,
    Symlink = 1 << 1,
    HydratedCloud = 1 << 2,
    DehydratedCloud = 1 << 3,
    LockedOrUnenumerated = 1 << 4
}

public sealed class FileNode : INotifyPropertyChanged
{
    internal static readonly List<FileNode> SharedEmptyChildren = new(0);

    private List<FileNode>? _children;
    private string? _cachedFullPath;
    private bool _isChecked;

    public string Name { get; set; } = string.Empty;

    public bool IsDirectory { get; set; }

    public long SizeBytes { get; set; }

    public long AllocatedBytes { get; set; }

    public long FileCount { get; set; }

    public long DirectoryCount { get; set; }

    public DateTime LastModifiedUtc { get; set; }

    public FileAttributes Attributes { get; set; }

    public NodeSpecialFlags SpecialFlags { get; set; }

    /// <summary>
    /// Child nodes list. Leaf files and empty folders share a zero-allocation singleton empty list
    /// unless populated, saving millions of List allocations on large drives.
    /// </summary>
    public List<FileNode> Children
    {
        get => _children ?? SharedEmptyChildren;
        set => _children = value;
    }

    internal bool HasAllocatedChildrenList => _children is not null && !ReferenceEquals(_children, SharedEmptyChildren);

    [JsonIgnore]
    public FileNode? Parent { get; set; }

    /// <summary>
    /// Explicit root path override used on the root node (e.g. "C:\" or "\\server\share\folder").
    /// Child nodes compute FullPath dynamically from Parent to minimize memory footprint across million-node MFT scans.
    /// </summary>
    public string? RootPath { get; set; }

    [JsonIgnore]
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked != value)
            {
                _isChecked = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonIgnore]
    public string FullPath
    {
        get
        {
            if (_cachedFullPath is not null)
            {
                return _cachedFullPath;
            }

            if (!string.IsNullOrEmpty(RootPath))
            {
                _cachedFullPath = RootPath;
                return _cachedFullPath;
            }

            if (Parent is null)
            {
                _cachedFullPath = Name;
                return _cachedFullPath;
            }

            var segments = new Stack<string>(16);
            FileNode? cursor = this;
            string rootPrefix = string.Empty;

            while (cursor is not null)
            {
                if (!string.IsNullOrEmpty(cursor.RootPath))
                {
                    rootPrefix = cursor.RootPath;
                    break;
                }

                if (cursor.Parent is null)
                {
                    rootPrefix = cursor.Name;
                    break;
                }

                segments.Push(cursor.Name);
                cursor = cursor.Parent;
            }

            string combined = rootPrefix;
            while (segments.Count > 0)
            {
                string part = segments.Pop();
                combined = string.IsNullOrEmpty(combined)
                    ? part
                    : Path.Combine(combined, part);
            }

            _cachedFullPath = combined;
            return _cachedFullPath;
        }
    }

    [JsonIgnore]
    public double PercentOfParent
    {
        get
        {
            if (Parent is null)
            {
                return 100.0;
            }

            if (Parent.SizeBytes <= 0)
            {
                return 0.0;
            }

            return Math.Clamp((double)SizeBytes / Parent.SizeBytes * 100.0, 0.0, 100.0);
        }
    }

    [JsonIgnore]
    public string Extension
    {
        get
        {
            if (IsDirectory)
            {
                return "<Folder>";
            }

            string ext = Path.GetExtension(Name);
            return string.IsNullOrEmpty(ext) ? "<no ext>" : ext.ToLowerInvariant();
        }
    }

    public void InvalidatePathCache()
    {
        var stack = new Stack<FileNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            FileNode current = stack.Pop();
            current._cachedFullPath = null;
            List<FileNode> children = current.Children;
            for (int i = 0; i < children.Count; i++)
            {
                stack.Push(children[i]);
            }
        }
    }

    public void RestoreParentLinks()
    {
        var stack = new Stack<FileNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            FileNode current = stack.Pop();
            List<FileNode> children = current.Children;
            for (int i = 0; i < children.Count; i++)
            {
                FileNode child = children[i];
                child.Parent = current;
                stack.Push(child);
            }
        }
    }

    public FileNode? FindByPath(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return null;
        }

        string normalizedTarget = NormalizeComparisonPath(targetPath);
        string normalizedSelf = NormalizeComparisonPath(FullPath);

        if (string.Equals(normalizedSelf, normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return this;
        }

        var stack = new Stack<FileNode>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            FileNode node = stack.Pop();
            string currentPath = NormalizeComparisonPath(node.FullPath);
            if (string.Equals(currentPath, normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            if (node.IsDirectory && normalizedTarget.StartsWith(currentPath, StringComparison.OrdinalIgnoreCase))
            {
                List<FileNode> children = node.Children;
                for (int i = 0; i < children.Count; i++)
                {
                    stack.Push(children[i]);
                }
            }
        }

        return null;
    }

    private static string NormalizeComparisonPath(string path)
    {
        string full = path.Trim();
        if (full.Length > 3)
        {
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return full;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
