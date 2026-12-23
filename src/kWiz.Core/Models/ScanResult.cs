using System;
using System.Collections.Generic;

namespace kWiz.Core.Models;

public sealed class ExtensionStat
{
    public string Extension { get; init; } = string.Empty;
    public long TotalBytes { get; init; }
    public long AllocatedBytes { get; init; }
    public long FileCount { get; init; }
    public double PercentOfTotal { get; init; }
    public string ColorHex { get; init; } = "#4CC2FF";
}

public sealed class ScanProgress
{
    public string EngineName { get; init; } = string.Empty;
    public string Phase { get; init; } = "Scanning";
    public long FilesScanned { get; init; }
    public long DirectoriesScanned { get; init; }
    public long BytesScanned { get; init; }
    public double? PercentComplete { get; init; }
    public string CurrentItem { get; init; } = string.Empty;
}

public sealed class ScanMetadata
{
    public string TargetPath { get; set; } = string.Empty;
    public string HostName { get; set; } = Environment.MachineName;
    public string CapturedBy { get; set; } = $"{Environment.UserDomainName}\\{Environment.UserName}";
    public string EngineUsed { get; set; } = string.Empty;
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public double ScanDurationSeconds { get; set; }
    public long TotalBytes { get; set; }
    public long TotalAllocatedBytes { get; set; }
    public long TotalFiles { get; set; }
    public long TotalDirectories { get; set; }
    public long? VolumeCapacityBytes { get; set; }
    public long? VolumeFreeBytes { get; set; }
}

public sealed class ScanSnapshotDocument
{
    public string SchemaVersion { get; set; } = "1.0";
    public ScanMetadata Metadata { get; set; } = new();
    public List<ExtensionStat> ExtensionBreakdown { get; set; } = new();
    public FileNode Root { get; set; } = new();
}

public sealed class ScanResult
{
    public required FileNode Root { get; init; }
    public required IReadOnlyList<ExtensionStat> ExtensionStats { get; init; }
    public required ScanMetadata Metadata { get; init; }
}
