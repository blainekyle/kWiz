using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using kWiz.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace kWiz.Core.Scanning;

/// <summary>
/// High-throughput direct NTFS Master File Table ($MFT) parser featuring:
/// - Multi-handle page-aligned unbuffered DMA reads (FILE_FLAG_NO_BUFFERING) on SSD/NVMe
/// - Dedicated sequential DMA ring-buffer reader + multi-core parsers on rotational HDDs
/// - Physical LCN run coalescing and monotonic LCN ordering to eliminate disk seeks
/// - Lock-free 64K-paged struct array (zero Dictionary hashing, zero per-record heap objects)
/// - Resident &amp; non-resident $ATTRIBUTE_LIST decoding and deferred extension record merging
/// - Parallel FileNode instantiation with exact pre-counted directory List capacities
/// </summary>
public sealed class NtfsMftScanner
{
    private const uint FileSignature = 0x454C4946; // "FILE"
    private const ushort HeaderFlagInUse = 0x0001;
    private const ushort HeaderFlagIsDirectory = 0x0002;
    private const uint NtfsRootRecordIndex = 5u;
    private const uint ReservedMetadataLimit = 16u;
    private const int UsaSectorStride = 512;

    private const uint AttrStandardInformation = 0x10;
    private const uint AttrAttributeList = 0x20;
    private const uint AttrFileName = 0x30;
    private const uint AttrData = 0x80;
    private const uint AttrReparsePoint = 0xC0;
    private const uint AttrEnd = 0xFFFFFFFF;

    private const uint IoReparseTagMountPoint = 0xA0000003u;
    private const uint IoReparseTagSymlink = 0xA000000Cu;
    private const uint IoReparseTagCloudMask = 0xFFFF0FFFu;
    private const uint IoReparseTagCloudBase = 0x9000001Au;

    private const uint FileAttrOffline = 0x00001000u;
    private const uint FileAttrEncrypted = 0x00004000u;
    private const uint FileAttrRecallOnOpen = 0x00040000u;
    private const uint FileAttrPinned = 0x00080000u;
    private const uint FileAttrRecallOnDataAccess = 0x00400000u;

    // Paged flat struct table parameters: 65,536 records per page (~3.1 MB per page)
    private const int PageShift = 16;
    private const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;

    private const byte EntryFlagInUse = 0x01;
    private const byte EntryFlagIsDir = 0x02;
    private const byte EntryFlagHasPrimaryData = 0x04;
    private const byte EntryFlagValidTreeMember = 0x08;

    private readonly struct DataRun
    {
        public readonly long StartVcn;
        public readonly long StartLcn;
        public readonly long ClusterCount;

        public DataRun(long startVcn, long startLcn, long clusterCount)
        {
            StartVcn = startVcn;
            StartLcn = startLcn;
            ClusterCount = clusterCount;
        }
    }

    private readonly struct MftReadChunk
    {
        public readonly long DiskByteOffset;
        public readonly int ByteLength;
        public readonly uint StartRecordIndex;
        public readonly int ValidRecordCount;

        public MftReadChunk(long diskByteOffset, int byteLength, uint startRecordIndex, int validRecordCount)
        {
            DiskByteOffset = diskByteOffset;
            ByteLength = byteLength;
            StartRecordIndex = startRecordIndex;
            ValidRecordCount = validRecordCount;
        }
    }

    private struct RawMftEntry
    {
        public uint ParentIndex;
        public int ChildCount;
        public long LogicalSize;
        public long AllocatedSize;
        public long LastWriteFileTime;
        public string? Name;
        public uint DosAttributes;
        public byte Flags;
        public byte BestNameRank;
        public NodeSpecialFlags SpecialFlags;
    }

    private struct ExtensionRecordPatch
    {
        public uint TargetBaseIndex;
        public uint ParentIndex;
        public string? Name;
        public byte NameRank;
        public bool HasPrimaryData;
        public long LogicalSize;
        public long AllocatedSize;
        public long FallbackFnLogicalSize;
        public long FallbackFnAllocatedSize;
        public long LastWriteFileTime;
        public uint DosAttributes;
        public bool HasStdInfo;
        public uint ReparseTag;
    }

    public static bool TryScan(
        string targetPath,
        ScanThrottleMode throttleMode,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken,
        out FileNode? rootNode)
    {
        rootNode = null;

        try
        {
            string fullTarget = Path.GetFullPath(targetPath);
            string? pathRoot = Path.GetPathRoot(fullTarget);
            if (string.IsNullOrWhiteSpace(pathRoot) || pathRoot.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return false;
            }

            string driveLetter = pathRoot.TrimEnd('\\', '/');
            if (driveLetter.Length != 2 || driveLetter[1] != ':')
            {
                return false;
            }

            var driveInfo = new DriveInfo(driveLetter);
            if (!driveInfo.IsReady || !string.Equals(driveInfo.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool isVolumeRoot = string.Equals(
                fullTarget.TrimEnd('\\', '/'),
                driveLetter,
                StringComparison.OrdinalIgnoreCase);

            uint targetRootRecord = NtfsRootRecordIndex;
            if (!isVolumeRoot)
            {
                if (!NativeNtfsInterop.TryGetDirectoryMftIndex(fullTarget, out ulong dirIdx) || dirIdx >= uint.MaxValue)
                {
                    return false;
                }

                targetRootRecord = (uint)dirIdx;
            }

            NativeNtfsInterop.TryEnableVolumePrivileges();

            string devicePath = @"\\.\" + driveLetter;
            using SafeFileHandle controlHandle = NativeNtfsInterop.CreateFileW(
                devicePath,
                NativeNtfsInterop.GENERIC_READ,
                NativeNtfsInterop.FILE_SHARE_READ | NativeNtfsInterop.FILE_SHARE_WRITE | NativeNtfsInterop.FILE_SHARE_DELETE,
                IntPtr.Zero,
                NativeNtfsInterop.OPEN_EXISTING,
                NativeNtfsInterop.FILE_FLAG_SEQUENTIAL_SCAN,
                IntPtr.Zero);

            if (controlHandle.IsInvalid)
            {
                return false;
            }

            if (!NativeNtfsInterop.DeviceIoControl(
                controlHandle,
                NativeNtfsInterop.FSCTL_GET_NTFS_VOLUME_DATA,
                IntPtr.Zero,
                0,
                out NativeNtfsInterop.NTFS_VOLUME_DATA_BUFFER volData,
                Marshal.SizeOf<NativeNtfsInterop.NTFS_VOLUME_DATA_BUFFER>(),
                out _,
                IntPtr.Zero))
            {
                return false;
            }

            int recordSize = (int)volData.BytesPerFileRecordSegment;
            int clusterSize = (int)volData.BytesPerCluster;
            int sectorSize = (int)Math.Max(512u, volData.BytesPerSector);

            if (recordSize <= 0 || clusterSize <= 0 || volData.MftValidDataLength <= 0)
            {
                return false;
            }

            long totalExpectedRecordsLong = volData.MftValidDataLength / recordSize;
            if (totalExpectedRecordsLong <= NtfsRootRecordIndex || totalExpectedRecordsLong >= uint.MaxValue)
            {
                return false;
            }

            uint totalExpectedRecords = (uint)totalExpectedRecordsLong;
            bool incursSeekPenalty = NativeNtfsInterop.QueryIncursSeekPenalty(controlHandle);

            List<DataRun>? coalescedRuns = ExtractAndCoalesceMftRuns(controlHandle, volData);
            if (coalescedRuns is null || coalescedRuns.Count == 0)
            {
                return false;
            }

            int alignment = Math.Max(4096, Math.Max(clusterSize, sectorSize));
            int chunkBufferBytes = ScanThrottleResolver.GetMftReadBufferBytes(throttleMode, clusterSize, incursSeekPenalty);

            if (!TryBuildPhysicalReadChunks(
                coalescedRuns,
                clusterSize,
                recordSize,
                totalExpectedRecords,
                chunkBufferBytes,
                out List<MftReadChunk> chunks,
                out bool allChunksAlignedForDirectIo,
                alignment))
            {
                return false;
            }

            int pageCount = (int)(((long)totalExpectedRecords + PageSize - 1) >> PageShift);
            var pages = new RawMftEntry[pageCount][];

            uint openFlags = DetermineOptimalOpenFlags(devicePath, allChunksAlignedForDirectIo, chunks, alignment);
            int ioWorkers = ScanThrottleResolver.GetMftIoWorkerCount(throttleMode, incursSeekPenalty);

            List<ExtensionRecordPatch> allExtensionPatches;

            if (incursSeekPenalty && throttleMode == ScanThrottleMode.Fast && Environment.ProcessorCount >= 2)
            {
                // Rotational HDD Fast Path: 1 sequential DMA reader feeding parallel CPU parsers via aligned ring buffer
                bool ok = RunSequentialReaderParallelParsers(
                    devicePath,
                    openFlags,
                    chunks,
                    chunkBufferBytes,
                    alignment,
                    recordSize,
                    totalExpectedRecords,
                    pages,
                    driveLetter,
                    progress,
                    cancellationToken,
                    out allExtensionPatches);
                if (!ok)
                {
                    return false;
                }
            }
            else
            {
                // SSD / NVMe Multi-Handle Parallel DMA Reader + Parser Pool
                bool ok = RunParallelDmaWorkers(
                    devicePath,
                    openFlags,
                    ioWorkers,
                    throttleMode,
                    chunks,
                    chunkBufferBytes,
                    alignment,
                    recordSize,
                    totalExpectedRecords,
                    pages,
                    driveLetter,
                    progress,
                    cancellationToken,
                    out allExtensionPatches);
                if (!ok)
                {
                    return false;
                }
            }

            // Merge any out-of-band extension MFT records (<0.1% of records) deterministically onto base records
            ApplyExtensionPatches(pages, allExtensionPatches);

            progress?.Report(new ScanProgress
            {
                EngineName = "NTFS $MFT Direct",
                Phase = "Building directory tree",
                FilesScanned = 0,
                DirectoriesScanned = 0,
                BytesScanned = 0,
                PercentComplete = 97.0,
                CurrentItem = fullTarget
            });

            rootNode = AssembleFileTreeFast(
                pages,
                totalExpectedRecords,
                targetRootRecord,
                fullTarget,
                isVolumeRoot,
                driveLetter + "\\",
                cancellationToken);

            return rootNode is not null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            rootNode = null;
            return false;
        }
    }

    private static unsafe uint DetermineOptimalOpenFlags(
        string devicePath,
        bool chunksAligned,
        List<MftReadChunk> chunks,
        int alignment)
    {
        if (!chunksAligned || chunks.Count == 0)
        {
            return NativeNtfsInterop.FILE_FLAG_SEQUENTIAL_SCAN;
        }

        uint candidateFlags = NativeNtfsInterop.FILE_FLAG_NO_BUFFERING | NativeNtfsInterop.FILE_FLAG_SEQUENTIAL_SCAN;
        using SafeFileHandle testHandle = NativeNtfsInterop.CreateFileW(
            devicePath,
            NativeNtfsInterop.GENERIC_READ,
            NativeNtfsInterop.FILE_SHARE_READ | NativeNtfsInterop.FILE_SHARE_WRITE | NativeNtfsInterop.FILE_SHARE_DELETE,
            IntPtr.Zero,
            NativeNtfsInterop.OPEN_EXISTING,
            candidateFlags,
            IntPtr.Zero);

        if (testHandle.IsInvalid)
        {
            return NativeNtfsInterop.FILE_FLAG_SEQUENTIAL_SCAN;
        }

        // Probe a single aligned sector read to verify the storage stack accepts unbuffered volume DMA
        int probeLen = Math.Min(alignment, chunks[0].ByteLength);
        void* probeBuf = NativeMemory.AlignedAlloc((nuint)alignment, (nuint)alignment);
        try
        {
            if (NativeNtfsInterop.SetFilePointerEx(testHandle, chunks[0].DiskByteOffset, out _, 0) &&
                NativeNtfsInterop.ReadFile(testHandle, probeBuf, probeLen, out int read, IntPtr.Zero) &&
                read == probeLen)
            {
                return candidateFlags;
            }
        }
        finally
        {
            NativeMemory.AlignedFree(probeBuf);
        }

        return NativeNtfsInterop.FILE_FLAG_SEQUENTIAL_SCAN;
    }

    private static unsafe bool RunParallelDmaWorkers(
        string devicePath,
        uint openFlags,
        int workerCount,
        ScanThrottleMode throttleMode,
        List<MftReadChunk> chunks,
        int maxChunkBytes,
        int alignment,
        int recordSize,
        uint totalExpectedRecords,
        RawMftEntry[][] pages,
        string driveLetter,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken,
        out List<ExtensionRecordPatch> mergedPatches)
    {
        mergedPatches = new List<ExtensionRecordPatch>();
        int actualWorkers = Math.Max(1, Math.Min(workerCount, chunks.Count));

        int nextChunkIdx = 0;
        int failedFlag = 0;
        long recordsProcessed = 0;
        long filesFound = 0;
        long dirsFound = 0;
        long bytesFound = 0;
        long lastProgressTick = Environment.TickCount64;

        var workerPatchLists = new List<ExtensionRecordPatch>[actualWorkers];
        var tasks = new Task[actualWorkers];

        for (int w = 0; w < actualWorkers; w++)
        {
            int workerId = w;
            tasks[w] = Task.Run(() =>
            {
                var localPatches = new List<ExtensionRecordPatch>(64);
                workerPatchLists[workerId] = localPatches;

                using SafeFileHandle workerHandle = NativeNtfsInterop.CreateFileW(
                    devicePath,
                    NativeNtfsInterop.GENERIC_READ,
                    NativeNtfsInterop.FILE_SHARE_READ | NativeNtfsInterop.FILE_SHARE_WRITE | NativeNtfsInterop.FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    NativeNtfsInterop.OPEN_EXISTING,
                    openFlags,
                    IntPtr.Zero);

                if (workerHandle.IsInvalid)
                {
                    Volatile.Write(ref failedFlag, 1);
                    return;
                }

                void* alignedBuffer = NativeMemory.AlignedAlloc((nuint)maxChunkBytes, (nuint)alignment);
                try
                {
                    while (Volatile.Read(ref failedFlag) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        int chunkIndex = Interlocked.Increment(ref nextChunkIdx) - 1;
                        if (chunkIndex >= chunks.Count)
                        {
                            break;
                        }

                        MftReadChunk chunk = chunks[chunkIndex];
                        if (!NativeNtfsInterop.SetFilePointerEx(workerHandle, chunk.DiskByteOffset, out _, 0) ||
                            !NativeNtfsInterop.ReadFile(workerHandle, alignedBuffer, chunk.ByteLength, out int bytesRead, IntPtr.Zero) ||
                            bytesRead < chunk.ValidRecordCount * recordSize)
                        {
                            Volatile.Write(ref failedFlag, 1);
                            return;
                        }

                        ParseChunkRecords(
                            (byte*)alignedBuffer,
                            recordSize,
                            chunk.StartRecordIndex,
                            chunk.ValidRecordCount,
                            pages,
                            localPatches,
                            out long chunkFiles,
                            out long chunkDirs,
                            out long chunkBytes);

                        long totalRecsDone = Interlocked.Add(ref recordsProcessed, chunk.ValidRecordCount);
                        long totalFilesNow = Interlocked.Add(ref filesFound, chunkFiles);
                        long totalDirsNow = Interlocked.Add(ref dirsFound, chunkDirs);
                        long totalBytesNow = Interlocked.Add(ref bytesFound, chunkBytes);

                        if (progress is not null)
                        {
                            long now = Environment.TickCount64;
                            long prev = Volatile.Read(ref lastProgressTick);
                            if (now - prev >= 100 && Interlocked.CompareExchange(ref lastProgressTick, now, prev) == prev)
                            {
                                double pct = Math.Clamp((double)totalRecsDone / totalExpectedRecords * 96.0, 0.0, 96.0);
                                progress.Report(new ScanProgress
                                {
                                    EngineName = "NTFS $MFT Direct",
                                    Phase = "Reading $MFT",
                                    FilesScanned = totalFilesNow,
                                    DirectoriesScanned = totalDirsNow,
                                    BytesScanned = totalBytesNow,
                                    PercentComplete = pct,
                                    CurrentItem = $"{driveLetter}\\ ($MFT {totalRecsDone:N0} / {totalExpectedRecords:N0})"
                                });
                            }
                        }

                        if (throttleMode == ScanThrottleMode.Low)
                        {
                            Thread.Sleep(4);
                        }
                        else if (throttleMode == ScanThrottleMode.Balanced)
                        {
                            Thread.Yield();
                        }
                    }
                }
                finally
                {
                    NativeMemory.AlignedFree(alignedBuffer);
                }
            }, cancellationToken);
        }

        Task.WhenAll(tasks).GetAwaiter().GetResult();

        if (Volatile.Read(ref failedFlag) != 0)
        {
            return false;
        }

        int totalPatches = 0;
        for (int i = 0; i < actualWorkers; i++)
        {
            if (workerPatchLists[i] is not null)
            {
                totalPatches += workerPatchLists[i].Count;
            }
        }

        mergedPatches = new List<ExtensionRecordPatch>(totalPatches);
        for (int i = 0; i < actualWorkers; i++)
        {
            if (workerPatchLists[i] is { Count: > 0 } list)
            {
                mergedPatches.AddRange(list);
            }
        }

        return true;
    }

    private static unsafe bool RunSequentialReaderParallelParsers(
        string devicePath,
        uint openFlags,
        List<MftReadChunk> chunks,
        int maxChunkBytes,
        int alignment,
        int recordSize,
        uint totalExpectedRecords,
        RawMftEntry[][] pages,
        string driveLetter,
        IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken,
        out List<ExtensionRecordPatch> mergedPatches)
    {
        mergedPatches = new List<ExtensionRecordPatch>();
        int ringSlots = Math.Clamp(Environment.ProcessorCount / 2 + 2, 4, 8);
        int parserWorkers = Math.Clamp(Environment.ProcessorCount - 1, 2, 12);

        var freeSlots = new BlockingCollection<IntPtr>(ringSlots);
        var filledQueue = new BlockingCollection<(IntPtr Buffer, MftReadChunk Chunk)>(ringSlots);
        var allocatedPointers = new IntPtr[ringSlots];

        for (int i = 0; i < ringSlots; i++)
        {
            IntPtr ptr = (IntPtr)NativeMemory.AlignedAlloc((nuint)maxChunkBytes, (nuint)alignment);
            allocatedPointers[i] = ptr;
            freeSlots.Add(ptr, cancellationToken);
        }

        int failedFlag = 0;
        long recordsProcessed = 0;
        long filesFound = 0;
        long dirsFound = 0;
        long bytesFound = 0;
        long lastProgressTick = Environment.TickCount64;

        var parserPatchLists = new List<ExtensionRecordPatch>[parserWorkers];
        var parserTasks = new Task[parserWorkers];

        try
        {
            for (int p = 0; p < parserWorkers; p++)
            {
                int pid = p;
                parserTasks[p] = Task.Run(() =>
                {
                    var localPatches = new List<ExtensionRecordPatch>(64);
                    parserPatchLists[pid] = localPatches;

                    foreach (var (bufPtr, chunk) in filledQueue.GetConsumingEnumerable(cancellationToken))
                    {
                        try
                        {
                            ParseChunkRecords(
                                (byte*)bufPtr,
                                recordSize,
                                chunk.StartRecordIndex,
                                chunk.ValidRecordCount,
                                pages,
                                localPatches,
                                out long cFiles,
                                out long cDirs,
                                out long cBytes);

                            long recs = Interlocked.Add(ref recordsProcessed, chunk.ValidRecordCount);
                            long fNow = Interlocked.Add(ref filesFound, cFiles);
                            long dNow = Interlocked.Add(ref dirsFound, cDirs);
                            long bNow = Interlocked.Add(ref bytesFound, cBytes);

                            if (progress is not null)
                            {
                                long now = Environment.TickCount64;
                                long prev = Volatile.Read(ref lastProgressTick);
                                if (now - prev >= 100 && Interlocked.CompareExchange(ref lastProgressTick, now, prev) == prev)
                                {
                                    double pct = Math.Clamp((double)recs / totalExpectedRecords * 96.0, 0.0, 96.0);
                                    progress.Report(new ScanProgress
                                    {
                                        EngineName = "NTFS $MFT Direct",
                                        Phase = "Reading $MFT",
                                        FilesScanned = fNow,
                                        DirectoriesScanned = dNow,
                                        BytesScanned = bNow,
                                        PercentComplete = pct,
                                        CurrentItem = $"{driveLetter}\\ ($MFT {recs:N0} / {totalExpectedRecords:N0})"
                                    });
                                }
                            }
                        }
                        finally
                        {
                            freeSlots.Add(bufPtr);
                        }
                    }
                }, cancellationToken);
            }

            // Single sequential I/O thread on rotational media
            using SafeFileHandle seqHandle = NativeNtfsInterop.CreateFileW(
                devicePath,
                NativeNtfsInterop.GENERIC_READ,
                NativeNtfsInterop.FILE_SHARE_READ | NativeNtfsInterop.FILE_SHARE_WRITE | NativeNtfsInterop.FILE_SHARE_DELETE,
                IntPtr.Zero,
                NativeNtfsInterop.OPEN_EXISTING,
                openFlags,
                IntPtr.Zero);

            if (seqHandle.IsInvalid)
            {
                Volatile.Write(ref failedFlag, 1);
                filledQueue.CompleteAdding();
            }
            else
            {
                for (int i = 0; i < chunks.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MftReadChunk chunk = chunks[i];
                    IntPtr slotPtr = freeSlots.Take(cancellationToken);

                    if (!NativeNtfsInterop.SetFilePointerEx(seqHandle, chunk.DiskByteOffset, out _, 0) ||
                        !NativeNtfsInterop.ReadFile(seqHandle, (void*)slotPtr, chunk.ByteLength, out int bytesRead, IntPtr.Zero) ||
                        bytesRead < chunk.ValidRecordCount * recordSize)
                    {
                        freeSlots.Add(slotPtr);
                        Volatile.Write(ref failedFlag, 1);
                        break;
                    }

                    filledQueue.Add((slotPtr, chunk), cancellationToken);
                }

                filledQueue.CompleteAdding();
            }

            Task.WhenAll(parserTasks).GetAwaiter().GetResult();

            if (Volatile.Read(ref failedFlag) != 0)
            {
                return false;
            }

            for (int i = 0; i < parserWorkers; i++)
            {
                if (parserPatchLists[i] is { Count: > 0 } list)
                {
                    mergedPatches.AddRange(list);
                }
            }

            return true;
        }
        finally
        {
            filledQueue.Dispose();
            freeSlots.Dispose();
            for (int i = 0; i < allocatedPointers.Length; i++)
            {
                if (allocatedPointers[i] != IntPtr.Zero)
                {
                    NativeMemory.AlignedFree((void*)allocatedPointers[i]);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void ParseChunkRecords(
        byte* bufferBase,
        int recordSize,
        uint startRecordIndex,
        int recordCount,
        RawMftEntry[][] pages,
        List<ExtensionRecordPatch> localPatches,
        out long filesFound,
        out long dirsFound,
        out long bytesFound)
    {
        filesFound = 0;
        dirsFound = 0;
        bytesFound = 0;

        int cachedPageIdx = -1;
        RawMftEntry[]? currentPage = null;

        for (int r = 0; r < recordCount; r++)
        {
            uint recordIndex = startRecordIndex + (uint)r;
            if (recordIndex < ReservedMetadataLimit && recordIndex != NtfsRootRecordIndex)
            {
                continue;
            }

            byte* rec = bufferBase + (long)r * recordSize;

            // 1. Fast header check BEFORE running USA sector fixups (skips all unused/free MFT slots in 2 instructions)
            if (*(uint*)rec != FileSignature)
            {
                continue;
            }

            ushort headerFlags = *(ushort*)(rec + 22);
            if ((headerFlags & HeaderFlagInUse) == 0)
            {
                continue;
            }

            if (!ApplyUsaFixupUnsafe(rec, recordSize))
            {
                continue;
            }

            ulong baseRecordRaw = *(ulong*)(rec + 32) & 0x0000FFFFFFFFFFFFUL;
            if (baseRecordRaw >= uint.MaxValue)
            {
                continue;
            }

            uint baseRecordIndex = (uint)baseRecordRaw;
            if (baseRecordIndex != 0 && baseRecordIndex < ReservedMetadataLimit && baseRecordIndex != NtfsRootRecordIndex)
            {
                continue;
            }

            // Stack-only attribute extraction (allocates at most 1 string per MFT record!)
            int bestNameOffset = 0;
            int bestNameCharLen = 0;
            byte bestNameRank = 255;
            uint bestParentIndex = uint.MaxValue;
            long fallbackFnLogical = 0;
            long fallbackFnAllocated = 0;
            long fallbackFnModTime = 0;

            bool hasPrimaryData = false;
            long primaryLogical = 0;
            long primaryAllocated = 0;

            bool hasStdInfo = false;
            long stdLastWriteTime = 0;
            uint stdDosAttrs = 0;
            uint reparseTag = 0;

            int attrOffset = *(ushort*)(rec + 20);
            while (attrOffset + 24 <= recordSize)
            {
                byte* attr = rec + attrOffset;
                uint attrType = *(uint*)attr;
                if (attrType == AttrEnd || attrType == 0)
                {
                    break;
                }

                uint attrLen = *(uint*)(attr + 4);
                if (attrLen < 16 || attrOffset + (long)attrLen > recordSize)
                {
                    break;
                }

                byte nonResident = attr[8];
                byte attrNameLen = attr[9];

                if (attrType == AttrStandardInformation && nonResident == 0)
                {
                    uint valLen = *(uint*)(attr + 16);
                    ushort valOff = *(ushort*)(attr + 20);
                    if (valLen >= 36 && valOff + 36 <= attrLen)
                    {
                        byte* body = attr + valOff;
                        stdLastWriteTime = *(long*)(body + 8);
                        stdDosAttrs = *(uint*)(body + 32);
                        hasStdInfo = true;
                    }
                }
                else if (attrType == AttrFileName && nonResident == 0)
                {
                    uint valLen = *(uint*)(attr + 16);
                    ushort valOff = *(ushort*)(attr + 20);
                    if (valLen >= 66 && valOff + valLen <= attrLen)
                    {
                        byte* body = attr + valOff;
                        byte charCount = body[64];
                        byte ns = body[65]; // 0=POSIX, 1=Win32, 2=DOS, 3=Win32&DOS

                        if (66 + charCount * 2 <= valLen)
                        {
                            byte rank = ns switch
                            {
                                1 => 0,
                                3 => 0,
                                0 => 1,
                                2 => 2,
                                _ => 3
                            };

                            if (rank < bestNameRank)
                            {
                                ulong parentRef = *(ulong*)body & 0x0000FFFFFFFFFFFFUL;
                                if (parentRef < uint.MaxValue)
                                {
                                    bestNameRank = rank;
                                    bestParentIndex = (uint)parentRef;
                                    bestNameOffset = attrOffset + valOff + 66;
                                    bestNameCharLen = charCount;
                                    fallbackFnModTime = *(long*)(body + 16);
                                    long fnAlloc = *(long*)(body + 40);
                                    long fnReal = *(long*)(body + 48);
                                    if (fnAlloc >= 0) fallbackFnAllocated = fnAlloc;
                                    if (fnReal >= 0) fallbackFnLogical = fnReal;
                                }
                            }
                        }
                    }
                }
                else if (attrType == AttrData && attrNameLen == 0 && !hasPrimaryData)
                {
                    if (nonResident == 0)
                    {
                        uint valLen = *(uint*)(attr + 16);
                        hasPrimaryData = true;
                        primaryLogical = valLen;
                        primaryAllocated = valLen;
                    }
                    else if (attrLen >= 64)
                    {
                        long lowestVcn = *(long*)(attr + 16);
                        if (lowestVcn == 0)
                        {
                            ushort dataFlags = *(ushort*)(attr + 12);
                            long allocSz = *(long*)(attr + 40);
                            long dataSz = *(long*)(attr + 48);

                            if ((dataFlags & 0x80FF) != 0 && attrLen >= 72)
                            {
                                long compSz = *(long*)(attr + 64);
                                if (compSz >= 0)
                                {
                                    allocSz = compSz;
                                }
                            }

                            if (dataSz >= 0)
                            {
                                hasPrimaryData = true;
                                primaryLogical = dataSz;
                                primaryAllocated = Math.Max(0, allocSz);
                            }
                        }
                    }
                }
                else if (attrType == AttrReparsePoint && nonResident == 0)
                {
                    uint valLen = *(uint*)(attr + 16);
                    ushort valOff = *(ushort*)(attr + 20);
                    if (valLen >= 4 && valOff + 4 <= attrLen)
                    {
                        reparseTag = *(uint*)(attr + valOff);
                    }
                }

                attrOffset += (int)attrLen;
            }

            string? decodedName = bestNameCharLen > 0
                ? new string((char*)(rec + bestNameOffset), 0, bestNameCharLen)
                : null;

            if (baseRecordIndex != 0)
            {
                // Defer extension MFT record merge until parallel pass completes
                localPatches.Add(new ExtensionRecordPatch
                {
                    TargetBaseIndex = baseRecordIndex,
                    ParentIndex = bestParentIndex,
                    Name = decodedName,
                    NameRank = bestNameRank,
                    HasPrimaryData = hasPrimaryData,
                    LogicalSize = primaryLogical,
                    AllocatedSize = primaryAllocated,
                    FallbackFnLogicalSize = fallbackFnLogical,
                    FallbackFnAllocatedSize = fallbackFnAllocated,
                    LastWriteFileTime = hasStdInfo ? stdLastWriteTime : fallbackFnModTime,
                    DosAttributes = stdDosAttrs,
                    HasStdInfo = hasStdInfo,
                    ReparseTag = reparseTag
                });
                continue;
            }

            // Base record: write lock-free into its unique slot
            int pageIdx = (int)(recordIndex >> PageShift);
            if (pageIdx != cachedPageIdx || currentPage is null)
            {
                cachedPageIdx = pageIdx;
                currentPage = EnsurePage(pages, pageIdx);
            }

            bool isDir = (headerFlags & HeaderFlagIsDirectory) != 0;
            byte entryFlags = EntryFlagInUse;
            if (isDir)
            {
                entryFlags |= EntryFlagIsDir;
                dirsFound++;
            }
            else
            {
                filesFound++;
            }

            long finalLogical;
            long finalAllocated;
            if (hasPrimaryData)
            {
                entryFlags |= EntryFlagHasPrimaryData;
                finalLogical = primaryLogical;
                finalAllocated = primaryAllocated;
            }
            else
            {
                finalLogical = fallbackFnLogical;
                finalAllocated = fallbackFnAllocated;
            }

            if (!isDir && finalLogical > 0)
            {
                bytesFound += finalLogical;
            }

            ref RawMftEntry slot = ref currentPage[recordIndex & PageMask];
            slot.ParentIndex = bestParentIndex;
            slot.LogicalSize = finalLogical;
            slot.AllocatedSize = finalAllocated;
            slot.LastWriteFileTime = stdLastWriteTime > 0 ? stdLastWriteTime : fallbackFnModTime;
            slot.Name = decodedName;
            slot.DosAttributes = stdDosAttrs;
            slot.Flags = entryFlags;
            slot.BestNameRank = bestNameRank;
            slot.SpecialFlags = ClassifySpecialFlags(isDir, bestParentIndex, decodedName, stdDosAttrs, reparseTag, finalLogical, finalAllocated);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static NodeSpecialFlags ClassifySpecialFlags(
        bool isDir,
        uint parentIndex,
        string? name,
        uint dosAttrs,
        uint reparseTag,
        long logicalSize,
        long allocatedSize)
    {
        NodeSpecialFlags flags = NodeSpecialFlags.None;

        if (reparseTag == IoReparseTagMountPoint)
        {
            flags |= NodeSpecialFlags.Junction;
        }
        else if (reparseTag == IoReparseTagSymlink)
        {
            flags |= NodeSpecialFlags.Symlink;
        }

        bool isCloudTag = (reparseTag & IoReparseTagCloudMask) == IoReparseTagCloudBase;
        bool isDehydratedAttr = (dosAttrs & (FileAttrRecallOnDataAccess | FileAttrRecallOnOpen | FileAttrOffline)) != 0;

        if (isDehydratedAttr || (isCloudTag && !isDir && logicalSize > 0 && allocatedSize == 0))
        {
            flags |= NodeSpecialFlags.DehydratedCloud;
        }
        else if (isCloudTag || (dosAttrs & FileAttrPinned) != 0)
        {
            flags |= NodeSpecialFlags.HydratedCloud;
        }

        if ((dosAttrs & FileAttrEncrypted) != 0)
        {
            flags |= NodeSpecialFlags.LockedOrUnenumerated;
        }
        else if (name is not null)
        {
            if (parentIndex == NtfsRootRecordIndex)
            {
                if (string.Equals(name, "System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "Recovery", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "Config.Msi", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "swapfile.sys", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "DumpStack.log.tmp", StringComparison.OrdinalIgnoreCase))
                {
                    flags |= NodeSpecialFlags.LockedOrUnenumerated;
                }
            }
            else if (!isDir &&
                     (string.Equals(name, "NTUSER.DAT", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(name, "UsrClass.dat", StringComparison.OrdinalIgnoreCase)))
            {
                flags |= NodeSpecialFlags.LockedOrUnenumerated;
            }
        }

        return flags;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static RawMftEntry[] EnsurePage(RawMftEntry[][] pages, int pageIdx)
    {
        RawMftEntry[]? existing = Volatile.Read(ref pages[pageIdx]);
        if (existing is not null)
        {
            return existing;
        }

        var created = new RawMftEntry[PageSize];
        RawMftEntry[]? raced = Interlocked.CompareExchange(ref pages[pageIdx], created, null);
        return raced ?? created;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool ApplyUsaFixupUnsafe(byte* rec, int recordSize)
    {
        ushort usaOffset = *(ushort*)(rec + 4);
        ushort usaCount = *(ushort*)(rec + 6);

        if (usaCount < 2 || usaOffset + usaCount * 2 > recordSize)
        {
            return false;
        }

        ushort updateSeqNumber = *(ushort*)(rec + usaOffset);
        int sectors = usaCount - 1;
        ushort* arrayPtr = (ushort*)(rec + usaOffset + 2);

        for (int i = 0; i < sectors; i++)
        {
            int sectorEndOffset = (i + 1) * UsaSectorStride - 2;
            if (sectorEndOffset + 2 > recordSize)
            {
                break;
            }

            ushort* tailPtr = (ushort*)(rec + sectorEndOffset);
            if (*tailPtr != updateSeqNumber)
            {
                return false;
            }

            *tailPtr = arrayPtr[i];
        }

        return true;
    }

    private static void ApplyExtensionPatches(RawMftEntry[][] pages, List<ExtensionRecordPatch> patches)
    {
        for (int i = 0; i < patches.Count; i++)
        {
            ExtensionRecordPatch patch = patches[i];
            int pageIdx = (int)(patch.TargetBaseIndex >> PageShift);
            if ((uint)pageIdx >= (uint)pages.Length)
            {
                continue;
            }

            RawMftEntry[]? page = pages[pageIdx];
            if (page is null)
            {
                continue;
            }

            ref RawMftEntry baseEntry = ref page[patch.TargetBaseIndex & PageMask];
            if ((baseEntry.Flags & EntryFlagInUse) == 0)
            {
                continue;
            }

            if (patch.Name is not null && (baseEntry.Name is null || patch.NameRank < baseEntry.BestNameRank))
            {
                baseEntry.Name = patch.Name;
                baseEntry.ParentIndex = patch.ParentIndex;
                baseEntry.BestNameRank = patch.NameRank;
                if ((baseEntry.Flags & EntryFlagHasPrimaryData) == 0)
                {
                    baseEntry.LogicalSize = patch.FallbackFnLogicalSize;
                    baseEntry.AllocatedSize = patch.FallbackFnAllocatedSize;
                }
            }

            if (patch.HasPrimaryData && (baseEntry.Flags & EntryFlagHasPrimaryData) == 0)
            {
                baseEntry.Flags |= EntryFlagHasPrimaryData;
                baseEntry.LogicalSize = patch.LogicalSize;
                baseEntry.AllocatedSize = patch.AllocatedSize;
            }

            if (patch.LastWriteFileTime > 0 && baseEntry.LastWriteFileTime <= 0)
            {
                baseEntry.LastWriteFileTime = patch.LastWriteFileTime;
            }

            if (patch.HasStdInfo && baseEntry.DosAttributes == 0)
            {
                baseEntry.DosAttributes = patch.DosAttributes;
            }

            if (patch.ReparseTag != 0)
            {
                bool isDir = (baseEntry.Flags & EntryFlagIsDir) != 0;
                baseEntry.SpecialFlags |= ClassifySpecialFlags(
                    isDir,
                    baseEntry.ParentIndex,
                    baseEntry.Name,
                    baseEntry.DosAttributes,
                    patch.ReparseTag,
                    baseEntry.LogicalSize,
                    baseEntry.AllocatedSize);
            }
        }
    }

    private static FileNode? AssembleFileTreeFast(
        RawMftEntry[][] pages,
        uint totalExpectedRecords,
        uint targetRootRecord,
        string fullTarget,
        bool isVolumeRoot,
        string volumeRootDisplay,
        CancellationToken cancellationToken)
    {
        int rootPageIdx = (int)(targetRootRecord >> PageShift);
        if ((uint)rootPageIdx >= (uint)pages.Length || pages[rootPageIdx] is null)
        {
            return null;
        }

        // Ensure Record 5 ($ROOT) is marked active if present
        if (pages[0] is not null)
        {
            ref RawMftEntry rec5 = ref pages[0][NtfsRootRecordIndex];
            if ((rec5.Flags & EntryFlagInUse) != 0)
            {
                rec5.Flags |= (byte)(EntryFlagIsDir | EntryFlagValidTreeMember);
                rec5.Name = volumeRootDisplay;
            }
        }

        // Pass 1: Filter eligible nodes and pre-count exact ChildCount on every parent directory
        for (int p = 0; p < pages.Length; p++)
        {
            RawMftEntry[]? page = pages[p];
            if (page is null)
            {
                continue;
            }

            uint baseIdx = (uint)p << PageShift;
            int limit = (int)Math.Min(PageSize, totalExpectedRecords - baseIdx);

            for (int s = 0; s < limit; s++)
            {
                uint idx = baseIdx + (uint)s;
                ref RawMftEntry entry = ref page[s];
                if ((entry.Flags & EntryFlagInUse) == 0)
                {
                    continue;
                }

                if (idx == NtfsRootRecordIndex)
                {
                    entry.Flags |= EntryFlagValidTreeMember;
                    continue;
                }

                string? name = entry.Name;
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                // Only skip NTFS internal reserved metafiles (already filtered by idx < 16);
                // keep real user/OS root folders like $Recycle.Bin, $Windows.~BT, $SysReset, and $WinREAgent.
                entry.Flags |= EntryFlagValidTreeMember;

                if (idx == targetRootRecord)
                {
                    continue;
                }

                uint parentIdx = entry.ParentIndex;
                if (parentIdx != idx && parentIdx < totalExpectedRecords)
                {
                    int parentPageIdx = (int)(parentIdx >> PageShift);
                    RawMftEntry[]? parentPage = pages[parentPageIdx];
                    if (parentPage is not null)
                    {
                        ref RawMftEntry parentEntry = ref parentPage[parentIdx & PageMask];
                        if ((parentEntry.Flags & (EntryFlagInUse | EntryFlagIsDir)) == (EntryFlagInUse | EntryFlagIsDir))
                        {
                            parentEntry.ChildCount++;
                        }
                    }
                }
            }
        }

        // Pass 2: Allocate FileNodes in parallel across all CPU cores using thread-local GC contexts,
        // pre-sizing directory Children lists to exact ChildCount and allocating zero Lists for files!
        var nodePages = new FileNode?[pages.Length][];

        Parallel.For(0, pages.Length, new ParallelOptions { CancellationToken = cancellationToken }, p =>
        {
            RawMftEntry[]? page = pages[p];
            if (page is null)
            {
                return;
            }

            var nodePage = new FileNode?[PageSize];
            nodePages[p] = nodePage;

            uint baseIdx = (uint)p << PageShift;
            int limit = (int)Math.Min(PageSize, totalExpectedRecords - baseIdx);

            for (int s = 0; s < limit; s++)
            {
                ref RawMftEntry entry = ref page[s];
                if ((entry.Flags & EntryFlagValidTreeMember) == 0)
                {
                    continue;
                }

                bool isDir = (entry.Flags & EntryFlagIsDir) != 0;
                DateTime modUtc = entry.LastWriteFileTime > 0
                    ? SafeFileTimeToUtc(entry.LastWriteFileTime)
                    : default;

                FileAttributes attrs = (FileAttributes)entry.DosAttributes;
                if (isDir)
                {
                    attrs |= FileAttributes.Directory;
                }

                var node = new FileNode
                {
                    Name = entry.Name!,
                    IsDirectory = isDir,
                    SizeBytes = isDir ? 0 : Math.Max(0, entry.LogicalSize),
                    AllocatedBytes = isDir ? 0 : Math.Max(0, entry.AllocatedSize),
                    LastModifiedUtc = modUtc,
                    Attributes = attrs,
                    SpecialFlags = entry.SpecialFlags
                };

                if (isDir && entry.ChildCount > 0)
                {
                    node.Children = new List<FileNode>(entry.ChildCount);
                }

                nodePage[s] = node;
            }
        });

        FileNode? targetRootNode = nodePages[rootPageIdx]?[targetRootRecord & PageMask];
        if (targetRootNode is null)
        {
            return null;
        }

        // Pass 3: Fast O(N) direct array-indexed parent-child linking (zero List reallocations, zero hashing)
        for (int p = 0; p < pages.Length; p++)
        {
            RawMftEntry[]? page = pages[p];
            FileNode?[]? nodePage = nodePages[p];
            if (page is null || nodePage is null)
            {
                continue;
            }

            uint baseIdx = (uint)p << PageShift;
            int limit = (int)Math.Min(PageSize, totalExpectedRecords - baseIdx);

            for (int s = 0; s < limit; s++)
            {
                uint idx = baseIdx + (uint)s;
                if (idx == NtfsRootRecordIndex || idx == targetRootRecord)
                {
                    continue;
                }

                FileNode? childNode = nodePage[s];
                if (childNode is null)
                {
                    continue;
                }

                uint parentIdx = page[s].ParentIndex;
                if (parentIdx == idx || parentIdx >= totalExpectedRecords)
                {
                    continue;
                }

                FileNode? parentNode = nodePages[parentIdx >> PageShift]?[parentIdx & PageMask];
                if (parentNode is not null && parentNode.IsDirectory && parentNode.HasAllocatedChildrenList)
                {
                    childNode.Parent = parentNode;
                    parentNode.Children.Add(childNode);
                }
            }
        }

        if (isVolumeRoot)
        {
            targetRootNode.Name = volumeRootDisplay;
            targetRootNode.RootPath = volumeRootDisplay;
            targetRootNode.Parent = null;
        }
        else
        {
            string trimmed = fullTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leafName = Path.GetFileName(trimmed);
            targetRootNode.Name = string.IsNullOrEmpty(leafName) ? trimmed : leafName;
            targetRootNode.RootPath = trimmed;
            targetRootNode.Parent = null;
        }

        return targetRootNode;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DateTime SafeFileTimeToUtc(long fileTime)
    {
        // Valid Win32 FileTime range: 0 .. 2650467743999999999 (Year 9999)
        if ((ulong)fileTime > 2650467743999999999UL)
        {
            return default;
        }

        return DateTime.FromFileTimeUtc(fileTime);
    }

    private static bool TryBuildPhysicalReadChunks(
        List<DataRun> runs,
        int clusterSize,
        int recordSize,
        uint totalExpectedRecords,
        int maxChunkBytes,
        out List<MftReadChunk> chunks,
        out bool allAlignedForDirectIo,
        int directIoAlignment)
    {
        chunks = new List<MftReadChunk>(Math.Max(64, runs.Count * 4));
        allAlignedForDirectIo = true;

        // Every standard NTFS cluster (4KB..64KB) is an exact multiple of recordSize (1KB or 4KB)
        for (int i = 0; i < runs.Count; i++)
        {
            DataRun run = runs[i];
            if (run.StartLcn <= 0 || run.ClusterCount <= 0)
            {
                continue;
            }

            long startByteInMft = run.StartVcn * clusterSize;
            if (startByteInMft % recordSize != 0)
            {
                // Non-standard sub-record cluster boundary
                return false;
            }

            ulong runStartRecord = (ulong)(startByteInMft / recordSize);
            if (runStartRecord >= totalExpectedRecords)
            {
                continue;
            }

            long runDiskOffset = run.StartLcn * clusterSize;
            long runTotalBytes = run.ClusterCount * clusterSize;

            long offsetWithinRun = 0;
            while (offsetWithinRun < runTotalBytes)
            {
                ulong chunkStartRec = runStartRecord + (ulong)(offsetWithinRun / recordSize);
                if (chunkStartRec >= totalExpectedRecords)
                {
                    break;
                }

                int chunkBytes = (int)Math.Min(maxChunkBytes, runTotalBytes - offsetWithinRun);
                // Keep whole-cluster read size
                chunkBytes = (chunkBytes / clusterSize) * clusterSize;
                if (chunkBytes <= 0)
                {
                    break;
                }

                int maxRecsInSlice = chunkBytes / recordSize;
                int validRecs = (int)Math.Min((ulong)maxRecsInSlice, totalExpectedRecords - chunkStartRec);
                if (validRecs <= 0)
                {
                    break;
                }

                // Trim read length down to only the clusters actually needed for validRecs
                int neededBytes = validRecs * recordSize;
                int neededAlignedBytes = ((neededBytes + clusterSize - 1) / clusterSize) * clusterSize;
                chunkBytes = Math.Min(chunkBytes, neededAlignedBytes);

                long diskOffset = runDiskOffset + offsetWithinRun;
                if (diskOffset % directIoAlignment != 0 || chunkBytes % directIoAlignment != 0)
                {
                    allAlignedForDirectIo = false;
                }

                chunks.Add(new MftReadChunk(diskOffset, chunkBytes, (uint)chunkStartRec, validRecs));
                offsetWithinRun += chunkBytes;
            }
        }

        // Sort all chunks monotonically by physical LCN disk offset to eliminate backward storage seeks
        chunks.Sort(static (a, b) => a.DiskByteOffset.CompareTo(b.DiskByteOffset));
        return chunks.Count > 0;
    }

    private static List<DataRun>? ExtractAndCoalesceMftRuns(
        SafeFileHandle volumeHandle,
        NativeNtfsInterop.NTFS_VOLUME_DATA_BUFFER volData)
    {
        int recordSize = (int)volData.BytesPerFileRecordSegment;
        int clusterSize = (int)volData.BytesPerCluster;

        byte[]? record0 = ReadSingleMftRecord(volumeHandle, 0, recordSize, clusterSize, volData.MftStartLcn);
        if (record0 is null || !ApplyUsaFixupSpan(record0))
        {
            return null;
        }

        var rawRuns = new List<DataRun>();
        var extensionRecordsToInspect = new List<ulong>();

        ushort attrOffset = BinaryPrimitives.ReadUInt16LittleEndian(record0.AsSpan(20, 2));
        while (attrOffset + 24 <= record0.Length)
        {
            uint attrType = BinaryPrimitives.ReadUInt32LittleEndian(record0.AsSpan(attrOffset, 4));
            if (attrType == AttrEnd || attrType == 0)
            {
                break;
            }

            uint attrLength = BinaryPrimitives.ReadUInt32LittleEndian(record0.AsSpan(attrOffset + 4, 4));
            if (attrLength < 16 || attrOffset + attrLength > record0.Length)
            {
                break;
            }

            ReadOnlySpan<byte> attrSpan = record0.AsSpan(attrOffset, (int)attrLength);
            byte nonResident = attrSpan[8];
            byte nameLen = attrSpan[9];

            if (attrType == AttrData && nameLen == 0 && nonResident == 1)
            {
                ParseDataRunsFromNonResidentAttribute(attrSpan, rawRuns);
            }
            else if (attrType == AttrAttributeList)
            {
                CollectExtensionRecordsFromAttributeList(volumeHandle, clusterSize, attrSpan, extensionRecordsToInspect);
            }

            attrOffset = (ushort)(attrOffset + attrLength);
        }

        foreach (ulong extRec in extensionRecordsToInspect)
        {
            if (extRec == 0)
            {
                continue;
            }

            byte[]? extBytes = ReadSingleMftRecord(volumeHandle, (long)extRec, recordSize, clusterSize, volData.MftStartLcn);
            if (extBytes is null || !ApplyUsaFixupSpan(extBytes))
            {
                continue;
            }

            ushort extAttrOffset = BinaryPrimitives.ReadUInt16LittleEndian(extBytes.AsSpan(20, 2));
            while (extAttrOffset + 24 <= extBytes.Length)
            {
                uint attrType = BinaryPrimitives.ReadUInt32LittleEndian(extBytes.AsSpan(extAttrOffset, 4));
                if (attrType == AttrEnd || attrType == 0)
                {
                    break;
                }

                uint attrLength = BinaryPrimitives.ReadUInt32LittleEndian(extBytes.AsSpan(extAttrOffset + 4, 4));
                if (attrLength < 16 || extAttrOffset + attrLength > extBytes.Length)
                {
                    break;
                }

                ReadOnlySpan<byte> attrSpan = extBytes.AsSpan(extAttrOffset, (int)attrLength);
                if (attrType == AttrData && attrSpan[9] == 0 && attrSpan[8] == 1)
                {
                    ParseDataRunsFromNonResidentAttribute(attrSpan, rawRuns);
                }

                extAttrOffset = (ushort)(extAttrOffset + attrLength);
            }
        }

        if (rawRuns.Count == 0)
        {
            return null;
        }

        rawRuns.Sort(static (a, b) => a.StartVcn.CompareTo(b.StartVcn));

        // Deduplicate by StartVcn and coalesce logically + physically adjacent runs
        long maxValidClusters = (volData.MftValidDataLength + clusterSize - 1) / clusterSize;
        var coalesced = new List<DataRun>(rawRuns.Count);

        for (int i = 0; i < rawRuns.Count; i++)
        {
            DataRun cur = rawRuns[i];
            if (cur.StartVcn >= maxValidClusters || cur.ClusterCount <= 0 || cur.StartLcn <= 0)
            {
                continue;
            }

            if (i > 0 && cur.StartVcn == rawRuns[i - 1].StartVcn)
            {
                continue;
            }

            long clampedCount = Math.Min(cur.ClusterCount, maxValidClusters - cur.StartVcn);
            if (coalesced.Count > 0)
            {
                DataRun prev = coalesced[coalesced.Count - 1];
                if (prev.StartVcn + prev.ClusterCount == cur.StartVcn &&
                    prev.StartLcn + prev.ClusterCount == cur.StartLcn)
                {
                    coalesced[coalesced.Count - 1] = new DataRun(prev.StartVcn, prev.StartLcn, prev.ClusterCount + clampedCount);
                    continue;
                }
            }

            coalesced.Add(new DataRun(cur.StartVcn, cur.StartLcn, clampedCount));
        }

        return coalesced;
    }

    private static byte[]? ReadSingleMftRecord(
        SafeFileHandle volumeHandle,
        long recordIndex,
        int recordSize,
        int clusterSize,
        long mftStartLcn)
    {
        byte[]? viaIoctl = FetchRecordViaIoctl(volumeHandle, recordIndex, recordSize);
        if (viaIoctl is not null)
        {
            return viaIoctl;
        }

        int readBytes = Math.Max(clusterSize, ((recordSize + clusterSize - 1) / clusterSize) * clusterSize);
        byte[] clusterBuf = new byte[readBytes];
        long offset = mftStartLcn * clusterSize + recordIndex * recordSize;
        long alignedOffset = (offset / clusterSize) * clusterSize;
        int innerOffset = (int)(offset - alignedOffset);

        if (!NativeNtfsInterop.SetFilePointerEx(volumeHandle, alignedOffset, out _, 0))
        {
            return null;
        }

        if (!NativeNtfsInterop.ReadFile(volumeHandle, clusterBuf, readBytes, out int actualRead, IntPtr.Zero) ||
            actualRead < innerOffset + recordSize)
        {
            return null;
        }

        byte[] slice = new byte[recordSize];
        Buffer.BlockCopy(clusterBuf, innerOffset, slice, 0, recordSize);
        return slice;
    }

    private static byte[]? FetchRecordViaIoctl(SafeFileHandle volumeHandle, long recordIndex, int recordSize)
    {
        var input = new NativeNtfsInterop.NTFS_FILE_RECORD_INPUT_BUFFER
        {
            FileReferenceNumber = recordIndex
        };

        // sizeof(NTFS_FILE_RECORD_OUTPUT_BUFFER) in winioctl.h is 16 bytes on x64 (12-byte header + 1 byte + 3 padding);
        // ntfs.sys requires at least (16 + recordSize - 1) bytes, with FileRecordBuffer starting at byte offset 12.
        byte[] output = new byte[32 + recordSize];
        if (!NativeNtfsInterop.DeviceIoControl(
            volumeHandle,
            NativeNtfsInterop.FSCTL_GET_NTFS_FILE_RECORD,
            ref input,
            Marshal.SizeOf<NativeNtfsInterop.NTFS_FILE_RECORD_INPUT_BUFFER>(),
            output,
            output.Length,
            out uint returned,
            IntPtr.Zero) || returned < 12 + 48)
        {
            return null;
        }

        long returnedFrn = BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(0, 8)) & 0x0000FFFFFFFFFFFFL;
        if (returnedFrn != recordIndex)
        {
            return null;
        }

        int len = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(8, 4));
        if (len <= 0 || len > recordSize || 12 + len > returned)
        {
            return null;
        }

        byte[] record = new byte[len];
        Buffer.BlockCopy(output, 12, record, 0, len);
        return record;
    }

    private static void CollectExtensionRecordsFromAttributeList(
        SafeFileHandle volumeHandle,
        int clusterSize,
        ReadOnlySpan<byte> attrSpan,
        List<ulong> targetRecords)
    {
        if (attrSpan[8] == 0)
        {
            // Resident $ATTRIBUTE_LIST
            uint valueLength = BinaryPrimitives.ReadUInt32LittleEndian(attrSpan.Slice(16, 4));
            ushort valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attrSpan.Slice(20, 2));
            if (valueOffset + valueLength <= attrSpan.Length)
            {
                ScanAttributeListBuffer(attrSpan.Slice(valueOffset, (int)valueLength), targetRecords);
            }
        }
        else if (attrSpan.Length >= 64)
        {
            // Non-resident $ATTRIBUTE_LIST (common on heavily fragmented multi-GB $MFTs!)
            long dataSize = BinaryPrimitives.ReadInt64LittleEndian(attrSpan.Slice(48, 8));
            if (dataSize <= 0 || dataSize > 16 * 1024 * 1024)
            {
                return;
            }

            var listRuns = new List<DataRun>();
            ParseDataRunsFromNonResidentAttribute(attrSpan, listRuns);
            if (listRuns.Count == 0)
            {
                return;
            }

            long totalClusterBytes = 0;
            foreach (DataRun r in listRuns)
            {
                totalClusterBytes += r.ClusterCount * clusterSize;
            }

            if (totalClusterBytes <= 0 || totalClusterBytes > 32 * 1024 * 1024)
            {
                return;
            }

            byte[] fullListBytes = new byte[totalClusterBytes];
            int writePos = 0;
            foreach (DataRun r in listRuns)
            {
                int bytesToRead = (int)(r.ClusterCount * clusterSize);
                if (r.StartLcn <= 0 || bytesToRead <= 0)
                {
                    writePos += bytesToRead;
                    continue;
                }

                if (!NativeNtfsInterop.SetFilePointerEx(volumeHandle, r.StartLcn * clusterSize, out _, 0))
                {
                    return;
                }

                byte[] temp = new byte[bytesToRead];
                if (!NativeNtfsInterop.ReadFile(volumeHandle, temp, bytesToRead, out int actual, IntPtr.Zero) || actual < bytesToRead)
                {
                    return;
                }

                Buffer.BlockCopy(temp, 0, fullListBytes, writePos, bytesToRead);
                writePos += bytesToRead;
            }

            int validLen = (int)Math.Min(dataSize, fullListBytes.Length);
            ScanAttributeListBuffer(fullListBytes.AsSpan(0, validLen), targetRecords);
        }
    }

    private static void ScanAttributeListBuffer(ReadOnlySpan<byte> list, List<ulong> targetRecords)
    {
        int pos = 0;
        while (pos + 26 <= list.Length)
        {
            uint entryType = BinaryPrimitives.ReadUInt32LittleEndian(list.Slice(pos, 4));
            ushort entryLen = BinaryPrimitives.ReadUInt16LittleEndian(list.Slice(pos + 4, 2));
            if (entryLen < 26 || pos + entryLen > list.Length)
            {
                break;
            }

            byte nameLen = list[pos + 6];
            if (entryType == AttrData && nameLen == 0)
            {
                ulong refRecord = BinaryPrimitives.ReadUInt64LittleEndian(list.Slice(pos + 16, 8)) & 0x0000FFFFFFFFFFFFUL;
                if (refRecord != 0 && !targetRecords.Contains(refRecord))
                {
                    targetRecords.Add(refRecord);
                }
            }

            pos += entryLen;
        }
    }

    private static void ParseDataRunsFromNonResidentAttribute(ReadOnlySpan<byte> attrSpan, List<DataRun> runs)
    {
        if (attrSpan.Length < 64)
        {
            return;
        }

        long startVcn = BinaryPrimitives.ReadInt64LittleEndian(attrSpan.Slice(16, 8));
        ushort mappingPairsOffset = BinaryPrimitives.ReadUInt16LittleEndian(attrSpan.Slice(32, 2));
        if (mappingPairsOffset >= attrSpan.Length)
        {
            return;
        }

        ReadOnlySpan<byte> runBytes = attrSpan.Slice(mappingPairsOffset);
        int idx = 0;
        long currentLcn = 0;
        long currentVcn = startVcn;

        while (idx < runBytes.Length)
        {
            byte header = runBytes[idx++];
            if (header == 0)
            {
                break;
            }

            int lengthByteCount = header & 0x0F;
            int offsetByteCount = (header >> 4) & 0x0F;

            if (lengthByteCount == 0 || lengthByteCount > 8 || offsetByteCount > 8 ||
                idx + lengthByteCount + offsetByteCount > runBytes.Length)
            {
                break;
            }

            long clusterCount = ReadUnsignedVariableInt(runBytes.Slice(idx, lengthByteCount));
            idx += lengthByteCount;

            long lcnDelta = offsetByteCount > 0
                ? ReadSignedVariableInt(runBytes.Slice(idx, offsetByteCount))
                : 0;
            idx += offsetByteCount;

            if (offsetByteCount > 0)
            {
                currentLcn += lcnDelta;
                runs.Add(new DataRun(currentVcn, currentLcn, clusterCount));
            }

            currentVcn += clusterCount;
        }
    }

    private static long ReadUnsignedVariableInt(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            value |= (ulong)bytes[i] << (i * 8);
        }

        return (long)value;
    }

    private static long ReadSignedVariableInt(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            value |= (ulong)bytes[i] << (i * 8);
        }

        int shiftBits = (8 - bytes.Length) * 8;
        return ((long)(value << shiftBits)) >> shiftBits;
    }

    private static bool ApplyUsaFixupSpan(Span<byte> record)
    {
        if (record.Length < 48)
        {
            return false;
        }

        uint signature = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(0, 4));
        if (signature != FileSignature)
        {
            return false;
        }

        ushort usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(4, 2));
        ushort usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(6, 2));

        if (usaCount < 2 || usaOffset + usaCount * 2 > record.Length)
        {
            return false;
        }

        ushort updateSeqNumber = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(usaOffset, 2));
        int sectors = usaCount - 1;

        for (int i = 0; i < sectors; i++)
        {
            int sectorEndOffset = (i + 1) * UsaSectorStride - 2;
            if (sectorEndOffset + 2 > record.Length)
            {
                break;
            }

            ushort sectorMarker = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(sectorEndOffset, 2));
            if (sectorMarker != updateSeqNumber)
            {
                return false;
            }

            ushort originalBytes = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(usaOffset + (i + 1) * 2, 2));
            BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(sectorEndOffset, 2), originalBytes);
        }

        return true;
    }
}
