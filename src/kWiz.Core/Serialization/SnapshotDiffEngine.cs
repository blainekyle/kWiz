using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using kWiz.Core.Formatting;
using kWiz.Core.Models;

namespace kWiz.Core.Serialization;

public sealed class DirectoryDiffEntry
{
    public required string Path { get; init; }
    public required string HowChanged { get; init; }
    public required long OldSizeBytes { get; init; }
    public required long NewSizeBytes { get; init; }
    public long DeltaBytes => NewSizeBytes - OldSizeBytes;
    public required int AddedCount { get; init; }
    public required int ModifiedCount { get; init; }
    public required int RemovedCount { get; init; }
    public required DateTime LatestChangeUtc { get; init; }
    public required string AttributedUser { get; init; }

    public string DeltaFormatted => (DeltaBytes >= 0 ? "+" : "") + ByteFormatter.FormatBytes(DeltaBytes);
    public string BeforeAfterFormatted => $"{ByteFormatter.FormatBytes(OldSizeBytes)} -> {ByteFormatter.FormatBytes(NewSizeBytes)}";
    public string WhenFormatted => LatestChangeUtc == default
        ? "Between snapshots"
        : LatestChangeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed class FileDiffEntry
{
    public required string Path { get; init; }
    public required string ChangeType { get; init; } // Added, Grew, Shrunk, Modified, Removed
    public required string HowDescription { get; init; }
    public required long OldSizeBytes { get; init; }
    public required long NewSizeBytes { get; init; }
    public long DeltaBytes => NewSizeBytes - OldSizeBytes;
    public required DateTime WhenUtc { get; init; }
    public required string AttributedUser { get; init; }

    public string DeltaFormatted => (DeltaBytes >= 0 ? "+" : "") + ByteFormatter.FormatBytes(DeltaBytes);
    public string WhenFormatted => WhenUtc == default
        ? "Prior to target snapshot"
        : WhenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
}

public sealed class UnchangedDirectorySummary
{
    public required string Path { get; init; }
    public required long SizeBytes { get; init; }
    public required long FileCount { get; init; }
    public string SizeFormatted => ByteFormatter.FormatBytes(SizeBytes);
}

public sealed class SnapshotDiffReport
{
    public required ScanMetadata BaselineMetadata { get; init; }
    public required ScanMetadata TargetMetadata { get; init; }
    public required long NetDeltaBytes { get; init; }
    public required int TotalAddedFiles { get; init; }
    public required long TotalAddedBytes { get; init; }
    public required int TotalModifiedFiles { get; init; }
    public required long TotalModifiedNetBytes { get; init; }
    public required int TotalRemovedFiles { get; init; }
    public required long TotalRemovedBytes { get; init; }
    public required long UnchangedFileCount { get; init; }
    public required long UnchangedBytes { get; init; }
    public required IReadOnlyList<DirectoryDiffEntry> ChangedDirectories { get; init; }
    public required IReadOnlyList<FileDiffEntry> ChangedFiles { get; init; }
    public required IReadOnlyList<UnchangedDirectorySummary> UnchangedTopDirectories { get; init; }
    public required string FormattedReportText { get; init; }
}

/// <summary>
/// Compares two ScanResult snapshots (live treemap vs saved snapshot, or two historical snapshots)
/// producing detailed breakdowns of which directories and files changed, when, by whom, and how,
/// while presenting unchanged content secondarily.
/// </summary>
public static class SnapshotDiffEngine
{
    private sealed class DirChangeAccumulator
    {
        public string DisplayPath = string.Empty;
        public long OldSize;
        public long NewSize;
        public bool ExistedInOld;
        public bool ExistsInNew;
        public int Added;
        public int Modified;
        public int Removed;
        public DateTime LatestChangeUtc;
        public string? SampleLiveOrChangedPath;
    }

    public static Task<SnapshotDiffReport> CompareAsync(
        ScanResult baseline,
        ScanResult target,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ComputeDiff(baseline, target, cancellationToken), cancellationToken);
    }

    private static SnapshotDiffReport ComputeDiff(
        ScanResult baseline,
        ScanResult target,
        CancellationToken cancellationToken)
    {
        string baseRootPrefix = NormalizePath(baseline.Root.FullPath);
        string targetRootPrefix = NormalizePath(target.Root.FullPath);

        var oldFiles = new Dictionary<string, FileNode>(StringComparer.OrdinalIgnoreCase);
        var newFiles = new Dictionary<string, FileNode>(StringComparer.OrdinalIgnoreCase);
        var oldDirs = new Dictionary<string, FileNode>(StringComparer.OrdinalIgnoreCase);
        var newDirs = new Dictionary<string, FileNode>(StringComparer.OrdinalIgnoreCase);

        IndexTree(baseline.Root, baseRootPrefix, oldFiles, oldDirs, cancellationToken);
        IndexTree(target.Root, targetRootPrefix, newFiles, newDirs, cancellationToken);

        var dirAccumulators = new Dictionary<string, DirChangeAccumulator>(StringComparer.OrdinalIgnoreCase);
        var changedFiles = new List<FileDiffEntry>();

        int addedCount = 0;
        long addedBytes = 0;
        int modifiedCount = 0;
        long modifiedNetBytes = 0;
        int removedCount = 0;
        long removedBytes = 0;
        long unchangedFiles = 0;
        long unchangedBytes = 0;

        var ownerCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string fallbackTargetActor = !string.IsNullOrWhiteSpace(target.Metadata.CapturedBy)
            ? target.Metadata.CapturedBy
            : target.Metadata.HostName;

        // 1. Inspect Target (New) files for Added, Modified (Grew / Shrunk / Rewritten), and Unchanged
        foreach (var kvp in newFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relKey = kvp.Key;
            FileNode newNode = kvp.Value;
            string parentRelKey = GetParentRelativeKey(relKey);

            if (!oldFiles.TryGetValue(relKey, out FileNode? oldNode))
            {
                addedCount++;
                addedBytes += newNode.SizeBytes;

                DirChangeAccumulator acc = GetOrAddDirAccumulator(dirAccumulators, parentRelKey, oldDirs, newDirs, targetRootPrefix);
                acc.Added++;
                if (newNode.LastModifiedUtc > acc.LatestChangeUtc)
                {
                    acc.LatestChangeUtc = newNode.LastModifiedUtc;
                }
                acc.SampleLiveOrChangedPath ??= newNode.FullPath;

                changedFiles.Add(new FileDiffEntry
                {
                    Path = newNode.FullPath,
                    ChangeType = "Added",
                    HowDescription = $"Created (+{ByteFormatter.FormatBytes(newNode.SizeBytes)})",
                    OldSizeBytes = 0,
                    NewSizeBytes = newNode.SizeBytes,
                    WhenUtc = newNode.LastModifiedUtc != default ? newNode.LastModifiedUtc : target.Metadata.CapturedAtUtc,
                    AttributedUser = ResolveAttributedUser(newNode.FullPath, fallbackTargetActor, ownerCache, probeDiskAcl: changedFiles.Count < 400)
                });
            }
            else
            {
                long delta = newNode.SizeBytes - oldNode.SizeBytes;
                bool timestampChanged = Math.Abs((newNode.LastModifiedUtc - oldNode.LastModifiedUtc).TotalSeconds) > 2.0;

                if (delta != 0 || timestampChanged)
                {
                    modifiedCount++;
                    modifiedNetBytes += delta;

                    DirChangeAccumulator acc = GetOrAddDirAccumulator(dirAccumulators, parentRelKey, oldDirs, newDirs, targetRootPrefix);
                    acc.Modified++;
                    if (newNode.LastModifiedUtc > acc.LatestChangeUtc)
                    {
                        acc.LatestChangeUtc = newNode.LastModifiedUtc;
                    }
                    acc.SampleLiveOrChangedPath ??= newNode.FullPath;

                    string changeType = delta > 0 ? "Grew" : (delta < 0 ? "Shrunk" : "Modified");
                    string how = delta > 0
                        ? $"Expanded {ByteFormatter.FormatBytes(oldNode.SizeBytes)} -> {ByteFormatter.FormatBytes(newNode.SizeBytes)} (+{ByteFormatter.FormatBytes(delta)})"
                        : delta < 0
                            ? $"Reduced {ByteFormatter.FormatBytes(oldNode.SizeBytes)} -> {ByteFormatter.FormatBytes(newNode.SizeBytes)} ({ByteFormatter.FormatBytes(delta)})"
                            : $"Updated in-place ({ByteFormatter.FormatBytes(newNode.SizeBytes)}, timestamp changed)";

                    changedFiles.Add(new FileDiffEntry
                    {
                        Path = newNode.FullPath,
                        ChangeType = changeType,
                        HowDescription = how,
                        OldSizeBytes = oldNode.SizeBytes,
                        NewSizeBytes = newNode.SizeBytes,
                        WhenUtc = newNode.LastModifiedUtc != default ? newNode.LastModifiedUtc : target.Metadata.CapturedAtUtc,
                        AttributedUser = ResolveAttributedUser(newNode.FullPath, fallbackTargetActor, ownerCache, probeDiskAcl: changedFiles.Count < 400)
                    });
                }
                else
                {
                    unchangedFiles++;
                    unchangedBytes += newNode.SizeBytes;
                }
            }
        }

        // 2. Inspect Baseline (Old) files for Removed items
        foreach (var kvp in oldFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relKey = kvp.Key;
            if (newFiles.ContainsKey(relKey))
            {
                continue;
            }

            FileNode oldNode = kvp.Value;
            removedCount++;
            removedBytes += oldNode.SizeBytes;

            string parentRelKey = GetParentRelativeKey(relKey);
            DirChangeAccumulator acc = GetOrAddDirAccumulator(dirAccumulators, parentRelKey, oldDirs, newDirs, baseRootPrefix);
            acc.Removed++;
            if (target.Metadata.CapturedAtUtc > acc.LatestChangeUtc)
            {
                acc.LatestChangeUtc = target.Metadata.CapturedAtUtc;
            }

            changedFiles.Add(new FileDiffEntry
            {
                Path = oldNode.FullPath,
                ChangeType = "Removed",
                HowDescription = $"Deleted (-{ByteFormatter.FormatBytes(oldNode.SizeBytes)} reclaimed)",
                OldSizeBytes = oldNode.SizeBytes,
                NewSizeBytes = 0,
                WhenUtc = target.Metadata.CapturedAtUtc,
                AttributedUser = ResolveAttributedUser(oldNode.FullPath, fallbackTargetActor, ownerCache, probeDiskAcl: false)
            });
        }

        // 3. Build Changed Directories list (ranked by |DeltaBytes| then total change events)
        var changedDirectories = dirAccumulators.Values
            .Select(acc =>
            {
                string how = !acc.ExistedInOld
                    ? $"New directory (+{acc.Added:N0} files)"
                    : !acc.ExistsInNew
                        ? $"Deleted directory (-{acc.Removed:N0} files)"
                        : $"+{acc.Added:N0} added, ~{acc.Modified:N0} modified, -{acc.Removed:N0} deleted";

                string samplePath = acc.SampleLiveOrChangedPath ?? acc.DisplayPath;
                return new DirectoryDiffEntry
                {
                    Path = acc.DisplayPath,
                    HowChanged = how,
                    OldSizeBytes = acc.OldSize,
                    NewSizeBytes = acc.NewSize,
                    AddedCount = acc.Added,
                    ModifiedCount = acc.Modified,
                    RemovedCount = acc.Removed,
                    LatestChangeUtc = acc.LatestChangeUtc,
                    AttributedUser = ResolveAttributedUser(samplePath, fallbackTargetActor, ownerCache, probeDiskAcl: true)
                };
            })
            .OrderByDescending(d => Math.Abs(d.DeltaBytes))
            .ThenByDescending(d => d.AddedCount + d.ModifiedCount + d.RemovedCount)
            .Take(250)
            .ToList();

        // Sort changed files by |DeltaBytes| descending so biggest space movers lead
        var topChangedFiles = changedFiles
            .OrderByDescending(f => Math.Abs(f.DeltaBytes))
            .ThenByDescending(f => f.WhenUtc)
            .Take(500)
            .ToList();

        // 4. Collect Secondary Unchanged Top-Level Directories
        var unchangedDirs = new List<UnchangedDirectorySummary>();
        foreach (FileNode topChild in target.Root.Children)
        {
            string rel = MakeRelativeKey(topChild.FullPath, targetRootPrefix);
            if (topChild.IsDirectory &&
                oldDirs.TryGetValue(rel, out FileNode? oldTop) &&
                oldTop.SizeBytes == topChild.SizeBytes &&
                oldTop.FileCount == topChild.FileCount &&
                !HasChangesUnderPrefix(dirAccumulators.Keys, rel))
            {
                unchangedDirs.Add(new UnchangedDirectorySummary
                {
                    Path = topChild.FullPath,
                    SizeBytes = topChild.SizeBytes,
                    FileCount = topChild.FileCount
                });
            }
        }

        unchangedDirs.Sort(static (a, b) => b.SizeBytes.CompareTo(a.SizeBytes));

        long netDelta = target.Root.SizeBytes - baseline.Root.SizeBytes;
        string formattedText = RenderDigestReportText(
            baseline.Metadata,
            target.Metadata,
            netDelta,
            addedCount,
            addedBytes,
            modifiedCount,
            modifiedNetBytes,
            removedCount,
            removedBytes,
            unchangedFiles,
            unchangedBytes,
            changedDirectories,
            topChangedFiles,
            unchangedDirs);

        return new SnapshotDiffReport
        {
            BaselineMetadata = baseline.Metadata,
            TargetMetadata = target.Metadata,
            NetDeltaBytes = netDelta,
            TotalAddedFiles = addedCount,
            TotalAddedBytes = addedBytes,
            TotalModifiedFiles = modifiedCount,
            TotalModifiedNetBytes = modifiedNetBytes,
            TotalRemovedFiles = removedCount,
            TotalRemovedBytes = removedBytes,
            UnchangedFileCount = unchangedFiles,
            UnchangedBytes = unchangedBytes,
            ChangedDirectories = changedDirectories,
            ChangedFiles = topChangedFiles,
            UnchangedTopDirectories = unchangedDirs,
            FormattedReportText = formattedText
        };
    }

    private static string RenderDigestReportText(
        ScanMetadata baseMeta,
        ScanMetadata targetMeta,
        long netDelta,
        int addedFiles,
        long addedBytes,
        int modFiles,
        long modNetBytes,
        int remFiles,
        long remBytes,
        long unchangedFiles,
        long unchangedBytes,
        IReadOnlyList<DirectoryDiffEntry> changedDirs,
        IReadOnlyList<FileDiffEntry> changedFiles,
        IReadOnlyList<UnchangedDirectorySummary> unchangedDirs)
    {
        var sb = new StringBuilder(16384);
        string netSign = netDelta >= 0 ? "+" : "";

        sb.AppendLine("========================================================================================");
        sb.AppendLine("                         kWiz SNAPSHOT COMPARISON (DIFF) REPORT                         ");
        sb.AppendLine("========================================================================================");
        sb.AppendLine($"Baseline (A) : {baseMeta.TargetPath}  [{baseMeta.HostName}]");
        sb.AppendLine($"               Captured {baseMeta.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} (Local) | Size: {ByteFormatter.FormatBytes(baseMeta.TotalBytes)} ({baseMeta.TotalFiles:N0} files)");
        sb.AppendLine($"Target   (B) : {targetMeta.TargetPath}  [{targetMeta.HostName}]");
        sb.AppendLine($"               Captured {targetMeta.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} (Local) | Size: {ByteFormatter.FormatBytes(targetMeta.TotalBytes)} ({targetMeta.TotalFiles:N0} files)");
        sb.AppendLine("----------------------------------------------------------------------------------------");
        sb.AppendLine($"NET STORAGE DELTA : {netSign}{ByteFormatter.FormatBytes(netDelta)} ({netSign}{netDelta:N0} bytes)");
        sb.AppendLine($"  [+] Added       : {addedFiles:N0} file(s)   (+{ByteFormatter.FormatBytes(addedBytes)})");
        sb.AppendLine($"  [~] Modified    : {modFiles:N0} file(s)   ({(modNetBytes >= 0 ? "+" : "")}{ByteFormatter.FormatBytes(modNetBytes)} net)");
        sb.AppendLine($"  [-] Deleted     : {remFiles:N0} file(s)   (-{ByteFormatter.FormatBytes(remBytes)})");
        sb.AppendLine("========================================================================================");
        sb.AppendLine();

        sb.AppendLine("1. CHANGED DIRECTORIES BREAKDOWN (WHAT CHANGED, WHEN, BY WHOM & HOW)");
        sb.AppendLine("----------------------------------------------------------------------------------------");
        if (changedDirs.Count == 0)
        {
            sb.AppendLine("  No directory-level changes detected between the two snapshots.");
        }
        else
        {
            int limit = Math.Min(changedDirs.Count, 60);
            for (int i = 0; i < limit; i++)
            {
                DirectoryDiffEntry d = changedDirs[i];
                sb.AppendLine($"  [{d.DeltaFormatted,12}]  {d.Path}");
                sb.AppendLine($"                 How  : {d.HowChanged}  ({d.BeforeAfterFormatted})");
                sb.AppendLine($"                 When : {d.WhenFormatted}   |   By Whom : {d.AttributedUser}");
            }

            if (changedDirs.Count > limit)
            {
                sb.AppendLine($"  ... and {changedDirs.Count - limit:N0} additional changed directories (see Interactive Tables tab).");
            }
        }

        sb.AppendLine();
        sb.AppendLine("2. DETAILED FILE-LEVEL CHANGES (RANKED BY STORAGE IMPACT)");
        sb.AppendLine("----------------------------------------------------------------------------------------");
        if (changedFiles.Count == 0)
        {
            sb.AppendLine("  No file-level additions, modifications, or deletions detected.");
        }
        else
        {
            int limit = Math.Min(changedFiles.Count, 100);
            for (int i = 0; i < limit; i++)
            {
                FileDiffEntry f = changedFiles[i];
                string tag = f.ChangeType switch
                {
                    "Added" => "[+ADDED]   ",
                    "Grew" => "[▲GREW]    ",
                    "Shrunk" => "[▼SHRUNK]  ",
                    "Removed" => "[-DELETED] ",
                    _ => "[~MODIFIED]"
                };

                sb.AppendLine($"  {tag} {f.DeltaFormatted,12}  |  {f.Path}");
                sb.AppendLine($"              How: {f.HowDescription}  |  When: {f.WhenFormatted}  |  By Whom: {f.AttributedUser}");
            }

            if (changedFiles.Count > limit)
            {
                sb.AppendLine($"  ... and {changedFiles.Count - limit:N0} additional changed files.");
            }
        }

        sb.AppendLine();
        sb.AppendLine("----------------------------------------------------------------------------------------");
        sb.AppendLine("3. SECONDARY SUMMARY — UNCHANGED CONTENT");
        sb.AppendLine("----------------------------------------------------------------------------------------");
        double totalDenom = Math.Max(1, targetMeta.TotalBytes);
        double unchangedPct = targetMeta.TotalBytes > 0 ? (double)unchangedBytes / totalDenom * 100.0 : 0.0;
        sb.AppendLine($"  Unchanged Footprint : {ByteFormatter.FormatBytes(unchangedBytes)} across {unchangedFiles:N0} file(s) ({unchangedPct:F1}% of target volume)");
        if (unchangedDirs.Count > 0)
        {
            sb.AppendLine("  Largest Completely Unchanged Top-Level Directories:");
            foreach (UnchangedDirectorySummary u in unchangedDirs.Take(15))
            {
                sb.AppendLine($"    - {u.SizeFormatted,10}  ({u.FileCount:N0} files)  {u.Path}");
            }
        }

        sb.AppendLine("========================================================================================");
        return sb.ToString();
    }

    private static bool HasChangesUnderPrefix(IEnumerable<string> changedKeys, string dirRelKey)
    {
        if (string.IsNullOrEmpty(dirRelKey))
        {
            return changedKeys.Any();
        }

        string prefix = dirRelKey + "\\";
        foreach (string k in changedKeys)
        {
            if (string.Equals(k, dirRelKey, StringComparison.OrdinalIgnoreCase) ||
                k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static DirChangeAccumulator GetOrAddDirAccumulator(
        Dictionary<string, DirChangeAccumulator> map,
        string dirRelKey,
        Dictionary<string, FileNode> oldDirs,
        Dictionary<string, FileNode> newDirs,
        string fallbackRootPrefix)
    {
        if (map.TryGetValue(dirRelKey, out DirChangeAccumulator? existing))
        {
            return existing;
        }

        bool hasOld = oldDirs.TryGetValue(dirRelKey, out FileNode? oldDir);
        bool hasNew = newDirs.TryGetValue(dirRelKey, out FileNode? newDir);

        string displayPath = newDir?.FullPath
            ?? oldDir?.FullPath
            ?? (string.IsNullOrEmpty(dirRelKey) ? fallbackRootPrefix : Path.Combine(fallbackRootPrefix, dirRelKey));

        var created = new DirChangeAccumulator
        {
            DisplayPath = displayPath,
            ExistedInOld = hasOld,
            ExistsInNew = hasNew,
            OldSize = oldDir?.SizeBytes ?? 0,
            NewSize = newDir?.SizeBytes ?? 0
        };

        map[dirRelKey] = created;
        return created;
    }

    private static void IndexTree(
        FileNode root,
        string rootPrefix,
        Dictionary<string, FileNode> filesOut,
        Dictionary<string, FileNode> dirsOut,
        CancellationToken ct)
    {
        var stack = new Stack<FileNode>(256);
        stack.Push(root);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            FileNode node = stack.Pop();
            string rel = MakeRelativeKey(node.FullPath, rootPrefix);

            if (node.IsDirectory)
            {
                dirsOut[rel] = node;
                List<FileNode> children = node.Children;
                for (int i = 0; i < children.Count; i++)
                {
                    stack.Push(children[i]);
                }
            }
            else if (!string.IsNullOrEmpty(rel))
            {
                filesOut[rel] = node;
            }
        }
    }

    private static string ResolveAttributedUser(
        string fullPath,
        string fallbackOperator,
        Dictionary<string, string> cache,
        bool probeDiskAcl)
    {
        string? dirKey = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dirKey) && cache.TryGetValue(dirKey, out string? cachedOwner))
        {
            return cachedOwner;
        }

        // 1. Check live NTFS ACL owner if present on local disk
        if (probeDiskAcl)
        {
            try
            {
                string? aclTarget = File.Exists(fullPath)
                    ? fullPath
                    : (Directory.Exists(fullPath) ? fullPath : (dirKey is not null && Directory.Exists(dirKey) ? dirKey : null));

                if (aclTarget is not null)
                {
                    IdentityReference? owner = File.Exists(aclTarget)
                        ? new FileInfo(aclTarget).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(NTAccount))
                        : new DirectoryInfo(aclTarget).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(NTAccount));

                    if (owner is not null && !string.IsNullOrWhiteSpace(owner.Value))
                    {
                        if (!string.IsNullOrEmpty(dirKey)) cache[dirKey] = owner.Value;
                        return owner.Value;
                    }
                }
            }
            catch
            {
                // Fall through to path-based profile inference.
            }
        }

        // 2. Infer user profile owner from *\Users\<Username>\* paths (works even on deleted files & offline snapshots!)
        int usersIdx = fullPath.IndexOf(@"\Users\", StringComparison.OrdinalIgnoreCase);
        if (usersIdx >= 0)
        {
            string rest = fullPath.Substring(usersIdx + 7);
            int nextSlash = rest.IndexOfAny(new[] { '\\', '/' });
            string profileName = nextSlash > 0 ? rest.Substring(0, nextSlash) : rest;
            if (!string.IsNullOrWhiteSpace(profileName))
            {
                string resolved = $"Profile:{profileName}";
                if (!string.IsNullOrEmpty(dirKey)) cache[dirKey] = resolved;
                return resolved;
            }
        }

        if (fullPath.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(@"C:\ProgramData", StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(@"C:\Program Files", StringComparison.OrdinalIgnoreCase))
        {
            return "NT AUTHORITY\\SYSTEM / Installer";
        }

        return string.IsNullOrWhiteSpace(fallbackOperator) ? "Local Operator" : fallbackOperator;
    }

    private static string MakeRelativeKey(string fullPath, string rootPrefix)
    {
        string norm = NormalizePath(fullPath);
        if (string.Equals(norm, rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (norm.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return norm.Substring(rootPrefix.Length).TrimStart('\\', '/');
        }

        return norm;
    }

    private static string GetParentRelativeKey(string relKey)
    {
        int idx = relKey.LastIndexOf('\\');
        return idx > 0 ? relKey.Substring(0, idx) : string.Empty;
    }

    private static string NormalizePath(string path)
    {
        string trimmed = path.Trim().Replace('/', '\\');
        return trimmed.Length > 3 ? trimmed.TrimEnd('\\') : trimmed;
    }
}
