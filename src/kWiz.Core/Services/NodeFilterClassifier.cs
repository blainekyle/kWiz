using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using kWiz.Core.Models;
using Microsoft.Win32;

namespace kWiz.Core.Services;

public enum TreeSortColumn
{
    Size = 0,
    Allocated = 1,
    PercentOfParent = 2,
    Name = 3,
    FileCount = 4,
    DirectoryCount = 5,
    LastModified = 6
}

public enum TreeSortDirection
{
    Descending = 0,
    Ascending = 1
}

public sealed class CustomViewFilterRule
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string? Tooltip { get; init; }
    public bool IsVisible { get; set; } = true;
    public required Predicate<FileNode> Matches { get; init; }
}

public sealed class TreeViewFilterSettings
{
    public TreeSortColumn SortColumn { get; set; } = TreeSortColumn.Size;
    public TreeSortDirection SortDirection { get; set; } = TreeSortDirection.Descending;

    public bool ShowHydratedCloudFiles { get; set; } = true;
    public bool ShowDehydratedCloudFiles { get; set; } = true;
    public bool ShowProtectedSystemFiles { get; set; } = true;
    public bool ShowRegisteredAppDirectories { get; set; } = true;
    public bool ShowPathDirectories { get; set; } = true;
    public bool ShowHiddenItems { get; set; } = true;
    public bool ShowNtfsJunctions { get; set; } = true;
    public bool ShowSymlinks { get; set; } = true;
    public bool ShowLockedOrUnenumerated { get; set; } = true;

    public List<CustomViewFilterRule> CustomRules { get; } = new();

    public bool HasAnyActiveHideFilter =>
        !ShowHydratedCloudFiles ||
        !ShowDehydratedCloudFiles ||
        !ShowProtectedSystemFiles ||
        !ShowRegisteredAppDirectories ||
        !ShowPathDirectories ||
        !ShowHiddenItems ||
        !ShowNtfsJunctions ||
        !ShowSymlinks ||
        !ShowLockedOrUnenumerated ||
        CustomRules.Any(r => !r.IsVisible);
}

/// <summary>
/// Environment-aware classifier for cloud sync roots, OS protected system files,
/// Registry/standard Registered App Directories, System &amp; User PATH directories,
/// hidden items, NTFS junctions, symlinks, and locked/unenumerated items.
/// </summary>
public static class NodeFilterClassifier
{
    private static readonly Lazy<EnvironmentPathSets> CachedEnvSets = new(BuildEnvironmentPathSets, isThreadSafe: true);

    private sealed class EnvironmentPathSets
    {
        public readonly HashSet<string> CloudSyncRoots = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> RegisteredAppDirs = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> PathEnvDirs = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> ProtectedSystemPaths = new(StringComparer.OrdinalIgnoreCase);
    }

    public static bool ShouldDisplayNode(FileNode node, TreeViewFilterSettings settings)
    {
        // Always display the root node of the scan itself
        if (node.Parent is null)
        {
            return true;
        }

        if (!settings.HasAnyActiveHideFilter)
        {
            return true;
        }

        // 1. Custom host filter rules (e.g., default-hidden rules registered by downstream apps)
        for (int i = 0; i < settings.CustomRules.Count; i++)
        {
            CustomViewFilterRule rule = settings.CustomRules[i];
            if (!rule.IsVisible && rule.Matches(node))
            {
                return false;
            }
        }

        NodeSpecialFlags special = node.SpecialFlags;
        FileAttributes attrs = node.Attributes;

        // 2. Fast bitflag checks (zero path string construction needed when flags match!)
        if (!settings.ShowHiddenItems && (attrs & FileAttributes.Hidden) != 0)
        {
            return false;
        }

        if (!settings.ShowNtfsJunctions && (special & NodeSpecialFlags.Junction) != 0)
        {
            return false;
        }

        if (!settings.ShowSymlinks && (special & NodeSpecialFlags.Symlink) != 0)
        {
            return false;
        }

        if (!settings.ShowLockedOrUnenumerated && (special & NodeSpecialFlags.LockedOrUnenumerated) != 0)
        {
            return false;
        }

        if (!settings.ShowDehydratedCloudFiles && (special & NodeSpecialFlags.DehydratedCloud) != 0)
        {
            return false;
        }

        if (!settings.ShowHydratedCloudFiles && (special & NodeSpecialFlags.HydratedCloud) != 0)
        {
            return false;
        }

        if (!settings.ShowProtectedSystemFiles && IsProtectedSystemNode(node))
        {
            return false;
        }

        // 3. Path-based environment checks (only evaluated when those toggles are turned off)
        if (!settings.ShowHydratedCloudFiles ||
            !settings.ShowRegisteredAppDirectories ||
            !settings.ShowPathDirectories)
        {
            EnvironmentPathSets env = CachedEnvSets.Value;
            string normPath = NormalizeDir(node.FullPath);

            if (!settings.ShowHydratedCloudFiles &&
                (special & NodeSpecialFlags.DehydratedCloud) == 0 &&
                IsUnderAnyRoot(normPath, env.CloudSyncRoots))
            {
                return false;
            }

            if (!settings.ShowRegisteredAppDirectories && IsRegisteredAppDirectoryNode(node, normPath, env))
            {
                return false;
            }

            if (!settings.ShowPathDirectories && env.PathEnvDirs.Contains(normPath))
            {
                return false;
            }
        }

        return true;
    }

    public static Comparison<FileNode> GetSortComparison(TreeSortColumn column, TreeSortDirection direction)
    {
        int sign = direction == TreeSortDirection.Ascending ? 1 : -1;

        return (a, b) =>
        {
            int cmp = column switch
            {
                TreeSortColumn.Size => a.SizeBytes.CompareTo(b.SizeBytes) * sign,
                TreeSortColumn.Allocated => a.AllocatedBytes.CompareTo(b.AllocatedBytes) * sign,
                TreeSortColumn.PercentOfParent => a.PercentOfParent.CompareTo(b.PercentOfParent) * sign,
                TreeSortColumn.Name => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) * sign,
                TreeSortColumn.FileCount => (a.IsDirectory ? a.FileCount : 0L).CompareTo(b.IsDirectory ? b.FileCount : 0L) * sign,
                TreeSortColumn.DirectoryCount => (a.IsDirectory ? a.DirectoryCount : 0L).CompareTo(b.IsDirectory ? b.DirectoryCount : 0L) * sign,
                TreeSortColumn.LastModified => a.LastModifiedUtc.CompareTo(b.LastModifiedUtc) * sign,
                _ => a.SizeBytes.CompareTo(b.SizeBytes) * sign
            };

            return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        };
    }

    private static bool IsProtectedSystemNode(FileNode node)
    {
        if ((node.Attributes & FileAttributes.System) != 0)
        {
            return true;
        }

        EnvironmentPathSets env = CachedEnvSets.Value;
        string norm = NormalizeDir(node.FullPath);
        return env.ProtectedSystemPaths.Contains(norm);
    }

    private static bool IsRegisteredAppDirectoryNode(FileNode node, string normPath, EnvironmentPathSets env)
    {
        if (env.RegisteredAppDirs.Contains(normPath))
        {
            return true;
        }

        // Also match per-user C:\Users\*\AppData directories dynamically
        if (node.IsDirectory &&
            string.Equals(node.Name, "AppData", StringComparison.OrdinalIgnoreCase) &&
            node.Parent?.Parent is not null &&
            string.Equals(node.Parent.Parent.Name, "Users", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsUnderAnyRoot(string candidatePath, HashSet<string> roots)
    {
        foreach (string root in roots)
        {
            if (string.Equals(candidatePath, root, StringComparison.OrdinalIgnoreCase) ||
                candidatePath.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static EnvironmentPathSets BuildEnvironmentPathSets()
    {
        var sets = new EnvironmentPathSets();

        // 1. Protected System Roots
        AddIfValid(sets.ProtectedSystemPaths, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        AddIfValid(sets.ProtectedSystemPaths, @"C:\Windows");
        AddIfValid(sets.ProtectedSystemPaths, @"C:\Recovery");
        AddIfValid(sets.ProtectedSystemPaths, @"C:\System Volume Information");
        AddIfValid(sets.ProtectedSystemPaths, @"C:\$Recycle.Bin");
        AddIfValid(sets.ProtectedSystemPaths, @"C:\pagefile.sys");
        AddIfValid(sets.ProtectedSystemPaths, @"C:\hiberfil.sys");
        AddIfValid(sets.ProtectedSystemPaths, @"C:\swapfile.sys");
        AddIfValid(sets.ProtectedSystemPaths, @"C:\bootmgr");

        // 2. Registered App Directories (Program Files, AppData, ProgramData, Registry App Paths & Uninstall locations)
        AddIfValid(sets.RegisteredAppDirs, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddIfValid(sets.RegisteredAppDirs, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        AddIfValid(sets.RegisteredAppDirs, Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        AddIfValid(sets.RegisteredAppDirs, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        AddIfValid(sets.RegisteredAppDirs, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

        string? currentUserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(currentUserProfile))
        {
            AddIfValid(sets.RegisteredAppDirs, Path.Combine(currentUserProfile, "AppData"));
        }

        HarvestRegistryAppDirectories(Registry.LocalMachine, sets.RegisteredAppDirs);
        HarvestRegistryAppDirectories(Registry.CurrentUser, sets.RegisteredAppDirs);

        // 3. System & User PATH Directories
        HarvestPathVariable(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine), sets.PathEnvDirs);
        HarvestPathVariable(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User), sets.PathEnvDirs);
        HarvestPathVariable(Environment.GetEnvironmentVariable("PATH"), sets.PathEnvDirs);

        // 4. Cloud Sync Roots (OneDrive Consumer/Commercial, Registry OneDrive accounts, iCloudDrive, Dropbox)
        AddIfValid(sets.CloudSyncRoots, Environment.GetEnvironmentVariable("OneDrive"));
        AddIfValid(sets.CloudSyncRoots, Environment.GetEnvironmentVariable("OneDriveCommercial"));
        AddIfValid(sets.CloudSyncRoots, Environment.GetEnvironmentVariable("OneDriveConsumer"));

        if (!string.IsNullOrWhiteSpace(currentUserProfile))
        {
            string icloud = Path.Combine(currentUserProfile, "iCloudDrive");
            if (Directory.Exists(icloud)) AddIfValid(sets.CloudSyncRoots, icloud);

            string dropbox = Path.Combine(currentUserProfile, "Dropbox");
            if (Directory.Exists(dropbox)) AddIfValid(sets.CloudSyncRoots, dropbox);
        }

        try
        {
            using RegistryKey? accountsKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
            if (accountsKey is not null)
            {
                foreach (string subName in accountsKey.GetSubKeyNames())
                {
                    using RegistryKey? sub = accountsKey.OpenSubKey(subName);
                    AddIfValid(sets.CloudSyncRoots, sub?.GetValue("UserFolder") as string);
                }
            }
        }
        catch
        {
            // Ignore restricted registry reads.
        }

        return sets;
    }

    private static void HarvestRegistryAppDirectories(RegistryKey hive, HashSet<string> targetSet)
    {
        try
        {
            using RegistryKey? appPaths = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
            if (appPaths is not null)
            {
                foreach (string subName in appPaths.GetSubKeyNames())
                {
                    using RegistryKey? sub = appPaths.OpenSubKey(subName);
                    string? pathVal = sub?.GetValue("Path") as string;
                    if (!string.IsNullOrWhiteSpace(pathVal))
                    {
                        foreach (string seg in pathVal.Split(';', StringSplitOptions.RemoveEmptyEntries))
                        {
                            AddIfValid(targetSet, Environment.ExpandEnvironmentVariables(seg));
                        }
                    }

                    string? exeVal = sub?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(exeVal))
                    {
                        string cleaned = Environment.ExpandEnvironmentVariables(exeVal.Trim().Trim('"'));
                        try
                        {
                            AddIfValid(targetSet, Path.GetDirectoryName(cleaned));
                        }
                        catch { }
                    }
                }
            }

            using RegistryKey? uninstall = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is not null)
            {
                foreach (string subName in uninstall.GetSubKeyNames())
                {
                    using RegistryKey? sub = uninstall.OpenSubKey(subName);
                    string? loc = sub?.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(loc))
                    {
                        AddIfValid(targetSet, Environment.ExpandEnvironmentVariables(loc));
                    }
                }
            }
        }
        catch
        {
            // Ignore registry permission errors.
        }
    }

    private static void HarvestPathVariable(string? rawPathVar, HashSet<string> targetSet)
    {
        if (string.IsNullOrWhiteSpace(rawPathVar))
        {
            return;
        }

        foreach (string part in rawPathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string expanded = Environment.ExpandEnvironmentVariables(part.Trim().Trim('"'));
            AddIfValid(targetSet, expanded);
        }
    }

    private static void AddIfValid(HashSet<string> set, string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        try
        {
            string norm = NormalizeDir(Path.GetFullPath(rawPath.Trim().Trim('"')));
            // Never register a bare drive root ("C:") as an app/PATH exclusion directory
            if (norm.Length > 3)
            {
                set.Add(norm);
            }
        }
        catch
        {
            // Ignore malformed registry path entries.
        }
    }

    private static string NormalizeDir(string path)
    {
        string trimmed = path.Trim();
        return trimmed.Length > 3
            ? trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : trimmed;
    }
}
