using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using kWiz.Core.Models;

namespace kWiz.Core.Extensibility;

public sealed class StorageTransferProgress
{
    public string OperationName { get; init; } = string.Empty;
    public string CurrentFile { get; init; } = string.Empty;
    public int FilesCompleted { get; init; }
    public int TotalFiles { get; init; }
    public long BytesTransferred { get; init; }
    public long TotalBytes { get; init; }
    public double BytesPerSecond { get; init; }
    public TimeSpan? EstimatedRemaining { get; init; }

    public double PercentComplete =>
        TotalBytes > 0
            ? Math.Clamp((double)BytesTransferred / TotalBytes * 100.0, 0.0, 100.0)
            : TotalFiles > 0
                ? Math.Clamp((double)FilesCompleted / TotalFiles * 100.0, 0.0, 100.0)
                : 0.0;
}

public sealed class StorageActionResult
{
    public bool Succeeded { get; init; }
    public string ActionId { get; init; } = string.Empty;
    public string? ReferenceId { get; init; }
    public long BytesProcessed { get; init; }
    public int FilesProcessed { get; init; }
    public string SummaryMessage { get; init; } = string.Empty;
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

public sealed class GuardrailValidationResult
{
    public bool IsAllowed { get; init; }
    public string? BlockedPath { get; init; }
    public string? Reason { get; init; }

    public static GuardrailValidationResult Allowed() => new() { IsAllowed = true };

    public static GuardrailValidationResult Denied(string path, string reason) => new()
    {
        IsAllowed = false,
        BlockedPath = path,
        Reason = reason
    };
}

public interface IStorageActionProvider
{
    string ActionId { get; }
    string DisplayName { get; }
    string Description { get; }

    GuardrailValidationResult ValidateTargets(IReadOnlyList<FileNode> targets);

    Task<StorageActionResult> ExecuteAsync(
        IReadOnlyList<FileNode> targets,
        ScanResult? activeScanSnapshot,
        IProgress<StorageTransferProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class ScanProfile
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string Description { get; init; } = string.Empty;
    public IReadOnlyList<string> PathPatterns { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Extensions { get; init; } = Array.Empty<string>();
}

public interface IScanProfileProvider
{
    IReadOnlyList<ScanProfile> GetProfiles();
    ScanProfile? FindProfile(string idOrName);
    IReadOnlyList<FileNode> SelectMatchingNodes(FileNode root, ScanProfile profile);
}

public interface ITelemetrySink
{
    Task RecordEventAsync(
        string eventName,
        IReadOnlyDictionary<string, object?> properties,
        CancellationToken cancellationToken = default);

    Task RecordExceptionAsync(
        Exception exception,
        string context,
        CancellationToken cancellationToken = default);
}

public sealed class NullTelemetrySink : ITelemetrySink
{
    public static readonly NullTelemetrySink Instance = new();

    public Task RecordEventAsync(
        string eventName,
        IReadOnlyDictionary<string, object?> properties,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task RecordExceptionAsync(
        Exception exception,
        string context,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public interface IAuthGateProvider
{
    bool IsLocked { get; }
    string? AuthenticatedUser { get; }
    bool IsProcessElevated { get; }
    string StatusMessage { get; }

    event EventHandler? LockStateChanged;

    Task<bool> AuthenticateInteractiveAsync(IntPtr ownerWindowHandle);
    bool ValidateHeadlessAuthorization(out string failureReason);
    void Lock(string reason = "Manual lock");
}
