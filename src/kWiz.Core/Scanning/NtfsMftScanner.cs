using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using kWiz.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace kWiz.Core.Scanning;

/// <summary>
/// High-speed direct NTFS Master File Table ($MFT) parser reading raw $MFT clusters
/// from the volume device handle when running elevated with volume read access.
/// </summary>
public sealed class NtfsMftScanner
{
    private const uint FileSignature = 0x454C4946; // "FILE"
    private const ushort FlagInUse = 0x0001;
    private const ushort FlagIsDirectory = 0x0002;
    private const ulong NtfsRootRecordIndex = 5UL;
    private const ulong ReservedMetadataLimit = 16UL;
    private const int UsaSectorStride = 512;

    private const uint AttrStandardInformation = 0x10;
    private const uint AttrAttributeList = 0x20;
    private const uint AttrFileName = 0x30;
    private const uint AttrData = 0x80;
    private const uint AttrEnd = 0xFFFFFFFF;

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

    private sealed class MftParsedEntry
    {
        public ulong RecordIndex;
        public ulong ParentIndex;
        public string? Name;
        public byte BestNameNamespace = 255; // Lower rank = preferred (Win32/Win32+DOS/POSIX over DOS 8.3)
        public bool IsDirectory;
        public bool HasSize;
        public long LogicalSize;
        public long AllocatedSize;
        public long FallbackFnLogicalSize;
        public long FallbackFnAllocatedSize;
        public DateTime LastModifiedUtc;
        public FileAttributes Attributes;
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

            string driveLetter = pathRoot.TrimEnd('\\', '/'); // e.g. "C:"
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

            ulong targetRootRecord = NtfsRootRecordIndex;
            if (!isVolumeRoot)
            {
                if (!NativeNtfsInterop.TryGetDirectoryMftIndex(fullTarget, out targetRootRecord))
                {
                    return false;
                }
            }

            NativeNtfsInterop.TryEnableVolumePrivileges();

            string devicePath = @"\\.\" + driveLetter;
            using SafeFileHandle volumeHandle = NativeNtfsInterop.CreateFileW(
                devicePath,
                NativeNtfsInterop.GENERIC_READ,
                NativeNtfsInterop.FILE_SHARE_READ | NativeNtfsInterop.FILE_SHARE_WRITE | NativeNtfsInterop.FILE_SHARE_DELETE,
                IntPtr.Zero,
                NativeNtfsInterop.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (volumeHandle.IsInvalid)
            {
                return false;
            }

            if (!NativeNtfsInterop.DeviceIoControl(
                volumeHandle,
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
            if (recordSize <= 0 || clusterSize <= 0 || volData.MftValidDataLength <= 0)
            {
                return false;
            }

            List<DataRun>? mftRuns = ExtractMftDataRuns(volumeHandle, volData);
            if (mftRuns is null || mftRuns.Count == 0)
            {
                return false;
            }

            long totalExpectedRecords = volData.MftValidDataLength / recordSize;
            int initialCapacity = (int)Math.Clamp(totalExpectedRecords / 2, 4096, 4_000_000);
            var entries = new Dictionary<ulong, MftParsedEntry>(initialCapacity);

            int bufferSize = ScanThrottleResolver.GetMftReadBufferBytes(throttleMode, clusterSize);
            byte[] readBuffer = new byte[bufferSize];

            ulong currentRecordIndex = 0;
            long filesFound = 0;
            long dirsFound = 0;
            long bytesFound = 0;
            long lastProgressTick = Environment.TickCount64;

            foreach (DataRun run in mftRuns)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (run.StartLcn <= 0 || run.ClusterCount <= 0)
                {
                    currentRecordIndex += (ulong)((run.ClusterCount * clusterSize) / recordSize);
                    continue;
                }

                long runByteOffset = run.StartLcn * clusterSize;
                long runBytesRemaining = run.ClusterCount * clusterSize;

                if (!NativeNtfsInterop.SetFilePointerEx(volumeHandle, runByteOffset, out _, 0))
                {
                    return false;
                }

                while (runBytesRemaining > 0 && (long)currentRecordIndex < totalExpectedRecords)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int toRead = (int)Math.Min(readBuffer.Length, runBytesRemaining);
                    // Ensure whole-cluster read alignment for 512e and 4Kn drives
                    toRead = (toRead / clusterSize) * clusterSize;
                    if (toRead <= 0)
                    {
                        break;
                    }

                    if (!NativeNtfsInterop.ReadFile(volumeHandle, readBuffer, toRead, out int bytesRead, IntPtr.Zero) || bytesRead <= 0)
                    {
                        return false;
                    }

                    int offset = 0;
                    while (offset + recordSize <= bytesRead && (long)currentRecordIndex < totalExpectedRecords)
                    {
                        Span<byte> recordSpan = readBuffer.AsSpan(offset, recordSize);
                        ParseMftRecord(recordSpan, currentRecordIndex, entries, ref filesFound, ref dirsFound, ref bytesFound);
                        currentRecordIndex++;
                        offset += recordSize;
                    }

                    runBytesRemaining -= bytesRead;

                    long now = Environment.TickCount64;
                    if (progress is not null && now - lastProgressTick >= 80)
                    {
                        lastProgressTick = now;
                        double pct = totalExpectedRecords > 0
                            ? Math.Clamp((double)currentRecordIndex / totalExpectedRecords * 100.0, 0.0, 99.5)
                            : 0.0;
                        progress.Report(new ScanProgress
                        {
                            EngineName = "NTFS $MFT Direct",
                            Phase = "Reading $MFT",
                            FilesScanned = filesFound,
                            DirectoriesScanned = dirsFound,
                            BytesScanned = bytesFound,
                            PercentComplete = pct,
                            CurrentItem = $"{driveLetter}\\ ($MFT record {currentRecordIndex:N0} / {totalExpectedRecords:N0})"
                        });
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

            rootNode = AssembleFileTree(entries, targetRootRecord, fullTarget, isVolumeRoot, driveLetter + "\\");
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

    private static List<DataRun>? ExtractMftDataRuns(
        SafeFileHandle volumeHandle,
        NativeNtfsInterop.NTFS_VOLUME_DATA_BUFFER volData)
    {
        int recordSize = (int)volData.BytesPerFileRecordSegment;
        int clusterSize = (int)volData.BytesPerCluster;

        byte[]? record0 = ReadSingleMftRecord(volumeHandle, 0, recordSize, clusterSize, volData.MftStartLcn);
        if (record0 is null || !ApplyUsaFixup(record0))
        {
            return null;
        }

        var runs = new List<DataRun>();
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
                ParseDataRunsFromNonResidentAttribute(attrSpan, runs);
            }
            else if (attrType == AttrAttributeList)
            {
                CollectExtensionRecordsFromAttributeList(attrSpan, extensionRecordsToInspect);
            }

            attrOffset = (ushort)(attrOffset + attrLength);
        }

        foreach (ulong extRec in extensionRecordsToInspect)
        {
            if (extRec == 0)
            {
                continue;
            }

            byte[]? extBytes = FetchRecordViaIoctl(volumeHandle, (long)extRec, recordSize);
            if (extBytes is null || !ApplyUsaFixup(extBytes))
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
                    ParseDataRunsFromNonResidentAttribute(attrSpan, runs);
                }

                extAttrOffset = (ushort)(extAttrOffset + attrLength);
            }
        }

        runs.Sort(static (a, b) => a.StartVcn.CompareTo(b.StartVcn));
        return runs;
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

        // NTFS_FILE_RECORD_OUTPUT_BUFFER has a 12-byte header (8-byte FileReferenceNumber + 4-byte FileRecordLength)
        byte[] output = new byte[12 + recordSize];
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

    private static void CollectExtensionRecordsFromAttributeList(ReadOnlySpan<byte> attrSpan, List<ulong> targetRecords)
    {
        if (attrSpan[8] != 0)
        {
            // Non-resident attribute list on Record 0 is ultra-rare; skip safely.
            return;
        }

        uint valueLength = BinaryPrimitives.ReadUInt32LittleEndian(attrSpan.Slice(16, 4));
        ushort valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attrSpan.Slice(20, 2));
        if (valueOffset + valueLength > attrSpan.Length)
        {
            return;
        }

        ReadOnlySpan<byte> list = attrSpan.Slice(valueOffset, (int)valueLength);
        int pos = 0;
        while (pos + 26 <= list.Length)
        {
            uint entryType = BinaryPrimitives.ReadUInt32LittleEndian(list.Slice(pos, 4));
            ushort entryLen = BinaryPrimitives.ReadUInt16LittleEndian(list.Slice(pos + 4, 2));
            if (entryLen < 26 || pos + entryLen > list.Length)
            {
                break;
            }

            if (entryType == AttrData)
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

    private static bool ApplyUsaFixup(Span<byte> record)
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

    private static void ParseMftRecord(
        Span<byte> record,
        ulong recordIndex,
        Dictionary<ulong, MftParsedEntry> entries,
        ref long filesFound,
        ref long dirsFound,
        ref long bytesFound)
    {
        if (!ApplyUsaFixup(record))
        {
            return;
        }

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(22, 2));
        if ((flags & FlagInUse) == 0)
        {
            return;
        }

        // Skip NTFS internal system metadata records except root directory (Record 5)
        if (recordIndex < ReservedMetadataLimit && recordIndex != NtfsRootRecordIndex)
        {
            return;
        }

        ulong baseRecordRaw = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(32, 8));
        ulong baseRecordIndex = baseRecordRaw & 0x0000FFFFFFFFFFFFUL;
        ulong targetRecordIndex = baseRecordIndex != 0 ? baseRecordIndex : recordIndex;

        if (targetRecordIndex < ReservedMetadataLimit && targetRecordIndex != NtfsRootRecordIndex)
        {
            return;
        }

        if (!entries.TryGetValue(targetRecordIndex, out MftParsedEntry? entry))
        {
            entry = new MftParsedEntry
            {
                RecordIndex = targetRecordIndex
            };
            entries[targetRecordIndex] = entry;
        }

        if (baseRecordIndex == 0)
        {
            bool isDir = (flags & FlagIsDirectory) != 0;
            entry.IsDirectory = isDir;
            if (isDir)
            {
                dirsFound++;
            }
            else
            {
                filesFound++;
            }
        }

        ushort attrOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(20, 2));
        while (attrOffset + 24 <= record.Length)
        {
            uint attrType = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset, 4));
            if (attrType == AttrEnd || attrType == 0)
            {
                break;
            }

            uint attrLength = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset + 4, 4));
            if (attrLength < 16 || attrOffset + attrLength > record.Length)
            {
                break;
            }

            ReadOnlySpan<byte> attr = record.Slice(attrOffset, (int)attrLength);
            byte nonResident = attr[8];
            byte attrNameLen = attr[9];

            if (attrType == AttrStandardInformation && nonResident == 0)
            {
                ParseStandardInformation(attr, entry);
            }
            else if (attrType == AttrFileName && nonResident == 0)
            {
                ParseFileNameAttribute(attr, entry);
            }
            else if (attrType == AttrData && attrNameLen == 0)
            {
                // Unnamed primary $DATA stream
                ParsePrimaryDataAttribute(attr, nonResident, entry, ref bytesFound);
            }

            attrOffset = (ushort)(attrOffset + attrLength);
        }
    }

    private static void ParseStandardInformation(ReadOnlySpan<byte> attr, MftParsedEntry entry)
    {
        uint valLen = BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
        ushort valOff = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(20, 2));
        if (valLen < 36 || valOff + 36 > attr.Length)
        {
            return;
        }

        ReadOnlySpan<byte> body = attr.Slice(valOff, (int)valLen);
        long lastWriteFileTime = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(8, 8));
        uint dosFlags = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(32, 4));

        if (lastWriteFileTime > 0)
        {
            try
            {
                entry.LastModifiedUtc = DateTime.FromFileTimeUtc(lastWriteFileTime);
            }
            catch
            {
                // Ignore malformed timestamps
            }
        }

        entry.Attributes = (FileAttributes)dosFlags;
    }

    private static void ParseFileNameAttribute(ReadOnlySpan<byte> attr, MftParsedEntry entry)
    {
        uint valLen = BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
        ushort valOff = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(20, 2));
        if (valLen < 66 || valOff + valLen > attr.Length)
        {
            return;
        }

        ReadOnlySpan<byte> body = attr.Slice(valOff, (int)valLen);
        ulong parentRef = BinaryPrimitives.ReadUInt64LittleEndian(body.Slice(0, 8)) & 0x0000FFFFFFFFFFFFUL;
        long allocSize = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(40, 8));
        long realSize = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(48, 8));
        byte charCount = body[64];
        byte nameNamespace = body[65]; // 0=POSIX, 1=Win32, 2=DOS, 3=Win32&DOS

        if (66 + charCount * 2 > body.Length)
        {
            return;
        }

        // Rank Win32 (1) and Win32&DOS (3) highest, POSIX (0) next, DOS 8.3 (2) lowest
        byte rank = nameNamespace switch
        {
            1 => 0,
            3 => 0,
            0 => 1,
            2 => 2,
            _ => 3
        };

        if (rank < entry.BestNameNamespace || entry.Name is null)
        {
            entry.BestNameNamespace = rank;
            entry.ParentIndex = parentRef;
            entry.Name = Encoding.Unicode.GetString(body.Slice(66, charCount * 2));
            if (allocSize >= 0)
            {
                entry.FallbackFnAllocatedSize = allocSize;
            }

            if (realSize >= 0)
            {
                entry.FallbackFnLogicalSize = realSize;
            }

            if (entry.LastModifiedUtc == default)
            {
                long fnModTime = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(16, 8));
                if (fnModTime > 0)
                {
                    try
                    {
                        entry.LastModifiedUtc = DateTime.FromFileTimeUtc(fnModTime);
                    }
                    catch
                    {
                        // Ignore malformed timestamp
                    }
                }
            }
        }
    }

    private static void ParsePrimaryDataAttribute(
        ReadOnlySpan<byte> attr,
        byte nonResident,
        MftParsedEntry entry,
        ref long bytesFound)
    {
        if (nonResident == 0)
        {
            if (attr.Length < 24)
            {
                return;
            }

            uint valLen = BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
            if (!entry.HasSize)
            {
                entry.HasSize = true;
                entry.LogicalSize = valLen;
                entry.AllocatedSize = valLen;
                bytesFound += valLen;
            }
        }
        else
        {
            if (attr.Length < 64)
            {
                return;
            }

            long lowestVcn = BinaryPrimitives.ReadInt64LittleEndian(attr.Slice(16, 8));
            if (lowestVcn != 0)
            {
                // Continuation extent of $DATA; total file sizes are stored on the VCN 0 header
                return;
            }

            ushort attrFlags = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(12, 2));
            long allocatedSize = BinaryPrimitives.ReadInt64LittleEndian(attr.Slice(40, 8));
            long dataSize = BinaryPrimitives.ReadInt64LittleEndian(attr.Slice(48, 8));

            // Compressed or sparse attributes include CompressedSize at offset 64
            bool isCompressedOrSparse = (attrFlags & 0x80FF) != 0;
            if (isCompressedOrSparse && attr.Length >= 72)
            {
                long compressedSize = BinaryPrimitives.ReadInt64LittleEndian(attr.Slice(64, 8));
                if (compressedSize >= 0)
                {
                    allocatedSize = compressedSize;
                }
            }

            if (dataSize >= 0 && !entry.HasSize)
            {
                entry.HasSize = true;
                entry.LogicalSize = dataSize;
                entry.AllocatedSize = Math.Max(0, allocatedSize);
                bytesFound += dataSize;
            }
        }
    }

    private static FileNode? AssembleFileTree(
        Dictionary<ulong, MftParsedEntry> entries,
        ulong targetRootRecord,
        string fullTarget,
        bool isVolumeRoot,
        string volumeRootDisplay)
    {
        var nodes = new Dictionary<ulong, FileNode>(entries.Count);

        foreach (var kvp in entries)
        {
            ulong idx = kvp.Key;
            MftParsedEntry entry = kvp.Value;

            if (idx != NtfsRootRecordIndex && string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            // Skip NTFS metafiles ($Extend, $MFT, etc.) at root
            if (entry.ParentIndex == NtfsRootRecordIndex &&
                entry.Name is not null &&
                entry.Name.StartsWith('$') &&
                !string.Equals(entry.Name, "$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long logical = entry.HasSize ? entry.LogicalSize : entry.FallbackFnLogicalSize;
            long allocated = entry.HasSize ? entry.AllocatedSize : entry.FallbackFnAllocatedSize;

            var node = new FileNode
            {
                Name = idx == NtfsRootRecordIndex ? volumeRootDisplay : entry.Name!,
                IsDirectory = idx == NtfsRootRecordIndex || entry.IsDirectory,
                SizeBytes = idx == NtfsRootRecordIndex || entry.IsDirectory ? 0 : Math.Max(0, logical),
                AllocatedBytes = idx == NtfsRootRecordIndex || entry.IsDirectory ? 0 : Math.Max(0, allocated),
                LastModifiedUtc = entry.LastModifiedUtc,
                Attributes = entry.Attributes
            };

            if (entry.IsDirectory)
            {
                node.Attributes |= FileAttributes.Directory;
            }

            nodes[idx] = node;
        }

        if (!nodes.TryGetValue(targetRootRecord, out FileNode? targetRootNode))
        {
            return null;
        }

        foreach (var kvp in entries)
        {
            ulong idx = kvp.Key;
            if (idx == NtfsRootRecordIndex || idx == targetRootRecord)
            {
                continue;
            }

            if (!nodes.TryGetValue(idx, out FileNode? childNode))
            {
                continue;
            }

            ulong parentIdx = kvp.Value.ParentIndex;
            if (parentIdx == idx)
            {
                continue;
            }

            if (nodes.TryGetValue(parentIdx, out FileNode? parentNode) && parentNode.IsDirectory)
            {
                childNode.Parent = parentNode;
                parentNode.Children.Add(childNode);
            }
        }

        if (isVolumeRoot)
        {
            targetRootNode.Name = volumeRootDisplay;
            targetRootNode.RootPath = volumeRootDisplay;
        }
        else
        {
            string trimmed = fullTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            targetRootNode.Name = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(targetRootNode.Name))
            {
                targetRootNode.Name = trimmed;
            }

            targetRootNode.Parent = null;
            targetRootNode.RootPath = trimmed;
        }

        return targetRootNode;
    }
}
