using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using kWiz.Core.Models;
using kWiz.Core.Services;

namespace kWiz.Core.Scanning;

public sealed class DuplicateFileGroup
{
    public required int GroupNumber { get; init; }
    public required long FileSizeBytes { get; init; }
    public required string Sha256Hex { get; init; }
    public required List<FileNode> Files { get; init; }

    public long ReclaimableBytes => FileSizeBytes * Math.Max(0, Files.Count - 1);
}

/// <summary>
/// High-speed 4-stage duplicate file scanner operating over an in-memory FileNode tree:
/// Stage 1: Zero-I/O exact SizeBytes bucketing (eliminates ~90% of files instantly)
/// Stage 2: Parallel 4 KB header + 4 KB trailer quick fingerprint (eliminates non-matching containers)
/// Stage 3: Parallel 16 KB midpoint sample for files &gt; 1 MB
/// Stage 4: Full streaming SHA-256 verification (zero false positives)
/// Note: Never opens DehydratedCloud placeholders so cloud files are never accidentally hydrated/downloaded.
/// </summary>
public sealed class FastDuplicateScanner
{
    private const int EdgeSampleBytes = 4096;
    private const int MidSampleBytes = 16384;
    private const long MidSampleThresholdBytes = 1024 * 1024;

    public async Task<IReadOnlyList<DuplicateFileGroup>> ScanDuplicatesAsync(
        FileNode root,
        TreeViewFilterSettings? activeFilters,
        ScanThrottleMode throttleMode,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Stage 1: Group eligible leaf files by exact SizeBytes in memory
        progress?.Report(new ScanProgress
        {
            EngineName = "Duplicate Cascade",
            Phase = "Grouping files by exact byte size",
            PercentComplete = 5.0,
            CurrentItem = root.FullPath
        });

        List<List<FileNode>> sizeCandidates = await Task.Run(
            () => CollectSameSizeBuckets(root, activeFilters, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        if (sizeCandidates.Count == 0)
        {
            return Array.Empty<DuplicateFileGroup>();
        }

        int maxConcurrency = Math.Max(1, ScanThrottleResolver.GetWorkerCount(throttleMode));
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxConcurrency,
            CancellationToken = cancellationToken
        };

        // Partition into small files (<= 8 KB: full hash directly) and larger files (> 8 KB: 4KB edge sample first)
        var smallCandidates = new List<FileNode>();
        var largeCandidates = new List<FileNode>();

        foreach (List<FileNode> bucket in sizeCandidates)
        {
            long sz = bucket[0].SizeBytes;
            if (sz <= EdgeSampleBytes * 2)
            {
                smallCandidates.AddRange(bucket);
            }
            else
            {
                largeCandidates.AddRange(bucket);
            }
        }

        // Stage 2: 4 KB Header + 4 KB Trailer Fingerprint on large candidates
        var survivorsForMidOrFull = new List<FileNode>(smallCandidates);

        if (largeCandidates.Count > 0)
        {
            long edgeDone = 0;
            long lastReport = Environment.TickCount64;
            var edgeMap = new ConcurrentDictionary<(long Size, string Hash), ConcurrentBag<FileNode>>();

            await Parallel.ForEachAsync(largeCandidates, parallelOpts, async (node, ct) =>
            {
                string? edgeHash = await ComputeEdgeFingerprintAsync(node.FullPath, node.SizeBytes, ct).ConfigureAwait(false);
                if (edgeHash is not null)
                {
                    ConcurrentBag<FileNode> bag = edgeMap.GetOrAdd((node.SizeBytes, edgeHash), static _ => new ConcurrentBag<FileNode>());
                    bag.Add(node);
                }

                long done = Interlocked.Increment(ref edgeDone);
                long now = Environment.TickCount64;
                long prev = Volatile.Read(ref lastReport);
                if (progress is not null && now - prev >= 90 && Interlocked.CompareExchange(ref lastReport, now, prev) == prev)
                {
                    double pct = 10.0 + (double)done / largeCandidates.Count * 35.0;
                    progress.Report(new ScanProgress
                    {
                        EngineName = "Duplicate Cascade",
                        Phase = "Stage 2: 8 KB edge fingerprinting",
                        FilesScanned = done,
                        PercentComplete = pct,
                        CurrentItem = node.Name
                    });
                }
            }).ConfigureAwait(false);

            var needMidCheck = new List<FileNode>();
            foreach (var kvp in edgeMap)
            {
                if (kvp.Value.Count < 2)
                {
                    continue;
                }

                if (kvp.Key.Size > MidSampleThresholdBytes)
                {
                    needMidCheck.AddRange(kvp.Value);
                }
                else
                {
                    survivorsForMidOrFull.AddRange(kvp.Value);
                }
            }

            // Stage 3: 16 KB Midpoint Sample for > 1 MB survivors
            if (needMidCheck.Count > 0)
            {
                long midDone = 0;
                var midMap = new ConcurrentDictionary<(long Size, string Hash), ConcurrentBag<FileNode>>();

                await Parallel.ForEachAsync(needMidCheck, parallelOpts, async (node, ct) =>
                {
                    string? midHash = await ComputeMidpointFingerprintAsync(node.FullPath, node.SizeBytes, ct).ConfigureAwait(false);
                    if (midHash is not null)
                    {
                        ConcurrentBag<FileNode> bag = midMap.GetOrAdd((node.SizeBytes, midHash), static _ => new ConcurrentBag<FileNode>());
                        bag.Add(node);
                    }

                    long done = Interlocked.Increment(ref midDone);
                    long now = Environment.TickCount64;
                    long prev = Volatile.Read(ref lastReport);
                    if (progress is not null && now - prev >= 90 && Interlocked.CompareExchange(ref lastReport, now, prev) == prev)
                    {
                        double pct = 45.0 + (double)done / needMidCheck.Count * 15.0;
                        progress.Report(new ScanProgress
                        {
                            EngineName = "Duplicate Cascade",
                            Phase = "Stage 3: 16 KB midpoint sampling",
                            FilesScanned = done,
                            PercentComplete = pct,
                            CurrentItem = node.Name
                        });
                    }
                }).ConfigureAwait(false);

                foreach (var kvp in midMap)
                {
                    if (kvp.Value.Count >= 2)
                    {
                        survivorsForMidOrFull.AddRange(kvp.Value);
                    }
                }
            }
        }

        if (survivorsForMidOrFull.Count < 2)
        {
            return Array.Empty<DuplicateFileGroup>();
        }

        // Stage 4: Full Cryptographic SHA-256 Verification
        long fullTotalBytes = survivorsForMidOrFull.Sum(n => n.SizeBytes);
        long fullBytesHashed = 0;
        long fullFilesHashed = 0;
        long lastFullReport = Environment.TickCount64;
        var verifiedMap = new ConcurrentDictionary<(long Size, string Sha256), ConcurrentBag<FileNode>>();

        await Parallel.ForEachAsync(survivorsForMidOrFull, parallelOpts, async (node, ct) =>
        {
            string? sha256 = await ComputeFullSha256Async(
                node.FullPath,
                chunk =>
                {
                    long curBytes = Interlocked.Add(ref fullBytesHashed, chunk);
                    long now = Environment.TickCount64;
                    long prev = Volatile.Read(ref lastFullReport);
                    if (progress is not null && now - prev >= 90 && Interlocked.CompareExchange(ref lastFullReport, now, prev) == prev)
                    {
                        double pct = fullTotalBytes > 0
                            ? 60.0 + Math.Clamp((double)curBytes / fullTotalBytes * 39.0, 0.0, 39.0)
                            : 85.0;
                        progress.Report(new ScanProgress
                        {
                            EngineName = "Duplicate Cascade",
                            Phase = "Stage 4: Full SHA-256 verification",
                            FilesScanned = Volatile.Read(ref fullFilesHashed),
                            BytesScanned = curBytes,
                            PercentComplete = pct,
                            CurrentItem = node.Name
                        });
                    }
                },
                ct).ConfigureAwait(false);

            Interlocked.Increment(ref fullFilesHashed);
            if (sha256 is not null)
            {
                ConcurrentBag<FileNode> bag = verifiedMap.GetOrAdd((node.SizeBytes, sha256), static _ => new ConcurrentBag<FileNode>());
                bag.Add(node);
            }
        }).ConfigureAwait(false);

        var rawGroups = verifiedMap
            .Where(kv => kv.Value.Count >= 2)
            .Select(kv => (
                Size: kv.Key.Size,
                Sha256: kv.Key.Sha256,
                Files: kv.Value
                    .OrderBy(f => f.Parent?.FullPath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList()))
            .OrderByDescending(g => g.Size)
            .ThenByDescending(g => g.Size * (g.Files.Count - 1))
            .ToList();

        var finalGroups = new List<DuplicateFileGroup>(rawGroups.Count);
        for (int i = 0; i < rawGroups.Count; i++)
        {
            finalGroups.Add(new DuplicateFileGroup
            {
                GroupNumber = i + 1,
                FileSizeBytes = rawGroups[i].Size,
                Sha256Hex = rawGroups[i].Sha256,
                Files = rawGroups[i].Files
            });
        }

        return finalGroups;
    }

    private static List<List<FileNode>> CollectSameSizeBuckets(
        FileNode root,
        TreeViewFilterSettings? filters,
        CancellationToken cancellationToken)
    {
        var bySize = new Dictionary<long, List<FileNode>>(16384);
        var stack = new Stack<FileNode>(256);
        stack.Push(root);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileNode node = stack.Pop();

            if (filters is not null && !NodeFilterClassifier.ShouldDisplayNode(node, filters))
            {
                continue;
            }

            if ((node.SpecialFlags & (NodeSpecialFlags.Junction | NodeSpecialFlags.Symlink | NodeSpecialFlags.DehydratedCloud)) != 0)
            {
                continue;
            }

            if (node.IsDirectory)
            {
                List<FileNode> children = node.Children;
                for (int i = 0; i < children.Count; i++)
                {
                    stack.Push(children[i]);
                }
            }
            else if (node.SizeBytes > 0)
            {
                if (!bySize.TryGetValue(node.SizeBytes, out List<FileNode>? list))
                {
                    list = new List<FileNode>(2);
                    bySize[node.SizeBytes] = list;
                }

                list.Add(node);
            }
        }

        return bySize.Values.Where(b => b.Count >= 2).ToList();
    }

    private static async Task<string?> ComputeEdgeFingerprintAsync(string path, long expectedSize, CancellationToken ct)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(EdgeSampleBytes * 2);
        try
        {
            await using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: EdgeSampleBytes,
                useAsync: true);

            if (fs.Length != expectedSize)
            {
                return null;
            }

            int headRead = await ReadExactOrUntilEofAsync(fs, rented.AsMemory(0, EdgeSampleBytes), ct).ConfigureAwait(false);
            fs.Seek(Math.Max(0, expectedSize - EdgeSampleBytes), SeekOrigin.Begin);
            int tailRead = await ReadExactOrUntilEofAsync(fs, rented.AsMemory(EdgeSampleBytes, EdgeSampleBytes), ct).ConfigureAwait(false);

            byte[] digest = SHA256.HashData(rented.AsSpan(0, headRead + tailRead));
            return Convert.ToHexString(digest);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async Task<string?> ComputeMidpointFingerprintAsync(string path, long expectedSize, CancellationToken ct)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(MidSampleBytes);
        try
        {
            await using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: MidSampleBytes,
                useAsync: true);

            if (fs.Length != expectedSize)
            {
                return null;
            }

            fs.Seek(Math.Max(0, (expectedSize / 2) - (MidSampleBytes / 2)), SeekOrigin.Begin);
            int read = await ReadExactOrUntilEofAsync(fs, rented.AsMemory(0, MidSampleBytes), ct).ConfigureAwait(false);

            byte[] digest = SHA256.HashData(rented.AsSpan(0, read));
            return Convert.ToHexString(digest);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async Task<string?> ComputeFullSha256Async(
        string path,
        Action<int>? onChunkRead,
        CancellationToken ct)
    {
        const int bufLen = 131072;
        byte[] rented = ArrayPool<byte>.Shared.Rent(bufLen);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: bufLen,
                useAsync: true);

            int read;
            while ((read = await fs.ReadAsync(rented.AsMemory(0, bufLen), ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(rented, 0, read);
                onChunkRead?.Invoke(read);
            }

            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async Task<int> ReadExactOrUntilEofAsync(FileStream fs, Memory<byte> target, CancellationToken ct)
    {
        int total = 0;
        while (total < target.Length)
        {
            int n = await fs.ReadAsync(target.Slice(total), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }
}
