using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AssetStudio.Indexing
{
    public readonly record struct SourceFileMetadata(string SerializedFileName, string OriginalPath);

    internal readonly record struct MmapAssetRecordData(
        int SourceFileIndex,
        long PathId,
        int ClassId,
        long ByteStart,
        long ByteSize,
        string UniqueId,
        string SerializedFileName,
        string OriginalPath,
        string Name,
        string Container);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public readonly struct MmapIndexHeader
    {
        public readonly ulong Magic;
        public readonly uint FormatVersion;
        public readonly int SchemaVersion;
        public readonly ulong PayloadChecksum;
        public readonly int RecordCount;
        public readonly int SourceFileCount;
        public readonly long SourceFilesOffset;
        public readonly long SourceFilesLength;
        public readonly long RecordsOffset;
        public readonly long RecordsLength;
        public readonly long StringPoolOffset;
        public readonly long StringPoolLength;
        public readonly int SignatureOffset;
        public readonly int SignatureLength;
        public readonly ulong SignatureHash64;
        public readonly long TotalFileBytes;
        public readonly long Reserved;

        public MmapIndexHeader(
            ulong magic,
            uint formatVersion,
            int schemaVersion,
            ulong payloadChecksum,
            int recordCount,
            int sourceFileCount,
            long sourceFilesOffset,
            long sourceFilesLength,
            long recordsOffset,
            long recordsLength,
            long stringPoolOffset,
            long stringPoolLength,
            int signatureOffset,
            int signatureLength,
            ulong signatureHash64,
            long totalFileBytes,
            long reserved = 0)
        {
            Magic = magic;
            FormatVersion = formatVersion;
            SchemaVersion = schemaVersion;
            PayloadChecksum = payloadChecksum;
            RecordCount = recordCount;
            SourceFileCount = sourceFileCount;
            SourceFilesOffset = sourceFilesOffset;
            SourceFilesLength = sourceFilesLength;
            RecordsOffset = recordsOffset;
            RecordsLength = recordsLength;
            StringPoolOffset = stringPoolOffset;
            StringPoolLength = stringPoolLength;
            SignatureOffset = signatureOffset;
            SignatureLength = signatureLength;
            SignatureHash64 = signatureHash64;
            TotalFileBytes = totalFileBytes;
            Reserved = reserved;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal readonly struct MmapIndexHeaderV2
    {
        public readonly ulong Magic;
        public readonly uint FormatVersion;
        public readonly int SchemaVersion;
        public readonly ulong PayloadChecksum;
        public readonly int RecordCount;
        public readonly int SourceFileCount;
        public readonly long SourceFilesOffset;
        public readonly long SourceFilesLength;
        public readonly long RecordsOffset;
        public readonly long RecordsLength;
        public readonly long NamePoolOffset;
        public readonly long NamePoolLength;
        public readonly int SignatureOffset;
        public readonly int SignatureLength;
        public readonly ulong SignatureHash64;
        public readonly long TotalFileBytes;
        public readonly long CommitGeneration;
        public readonly long MetaPoolOffset;
        public readonly long MetaPoolLength;
        public readonly long PathSegmentPoolOffset;
        public readonly long PathSegmentPoolLength;
        public readonly int PathSegmentCount;
        public readonly int DirNodeCount;
        public readonly long PathSegmentsOffset;
        public readonly long PathSegmentsLength;
        public readonly long DirNodesOffset;
        public readonly long DirNodesLength;
        public readonly int CustomUniqueIdCount;
        public readonly uint HeaderFlags;
        public readonly long CustomUniqueIdsOffset;
        public readonly long CustomUniqueIdsLength;
        public readonly long LastIndexedUtcTicks;
        public readonly long ReservedV2;

        public MmapIndexHeaderV2(
            ulong magic,
            uint formatVersion,
            int schemaVersion,
            ulong payloadChecksum,
            int recordCount,
            int sourceFileCount,
            long sourceFilesOffset,
            long sourceFilesLength,
            long recordsOffset,
            long recordsLength,
            long namePoolOffset,
            long namePoolLength,
            int signatureOffset,
            int signatureLength,
            ulong signatureHash64,
            long totalFileBytes,
            long commitGeneration,
            long metaPoolOffset,
            long metaPoolLength,
            long pathSegmentPoolOffset,
            long pathSegmentPoolLength,
            int pathSegmentCount,
            int dirNodeCount,
            long pathSegmentsOffset,
            long pathSegmentsLength,
            long dirNodesOffset,
            long dirNodesLength,
            int customUniqueIdCount,
            uint headerFlags,
            long customUniqueIdsOffset,
            long customUniqueIdsLength,
            long lastIndexedUtcTicks,
            long reservedV2 = 0)
        {
            Magic = magic;
            FormatVersion = formatVersion;
            SchemaVersion = schemaVersion;
            PayloadChecksum = payloadChecksum;
            RecordCount = recordCount;
            SourceFileCount = sourceFileCount;
            SourceFilesOffset = sourceFilesOffset;
            SourceFilesLength = sourceFilesLength;
            RecordsOffset = recordsOffset;
            RecordsLength = recordsLength;
            NamePoolOffset = namePoolOffset;
            NamePoolLength = namePoolLength;
            SignatureOffset = signatureOffset;
            SignatureLength = signatureLength;
            SignatureHash64 = signatureHash64;
            TotalFileBytes = totalFileBytes;
            CommitGeneration = commitGeneration;
            MetaPoolOffset = metaPoolOffset;
            MetaPoolLength = metaPoolLength;
            PathSegmentPoolOffset = pathSegmentPoolOffset;
            PathSegmentPoolLength = pathSegmentPoolLength;
            PathSegmentCount = pathSegmentCount;
            DirNodeCount = dirNodeCount;
            PathSegmentsOffset = pathSegmentsOffset;
            PathSegmentsLength = pathSegmentsLength;
            DirNodesOffset = dirNodesOffset;
            DirNodesLength = dirNodesLength;
            CustomUniqueIdCount = customUniqueIdCount;
            HeaderFlags = headerFlags;
            CustomUniqueIdsOffset = customUniqueIdsOffset;
            CustomUniqueIdsLength = customUniqueIdsLength;
            LastIndexedUtcTicks = lastIndexedUtcTicks;
            ReservedV2 = reservedV2;
        }

        public MmapIndexHeader ToPublicHeader() => new(
            magic: Magic,
            formatVersion: FormatVersion,
            schemaVersion: SchemaVersion,
            payloadChecksum: PayloadChecksum,
            recordCount: RecordCount,
            sourceFileCount: SourceFileCount,
            sourceFilesOffset: SourceFilesOffset,
            sourceFilesLength: SourceFilesLength,
            recordsOffset: RecordsOffset,
            recordsLength: RecordsLength,
            stringPoolOffset: NamePoolOffset,
            stringPoolLength: NamePoolLength,
            signatureOffset: SignatureOffset,
            signatureLength: SignatureLength,
            signatureHash64: SignatureHash64,
            totalFileBytes: TotalFileBytes,
            reserved: CommitGeneration);
    }

    internal static class MmapHeaderV2Flags
    {
        public const uint RecordsOrderedByUniqueId = 1u << 0;
    }

    internal static class MmapAssetRecordV2Flags
    {
        public const uint HasCustomUniqueId = 1u << 0;
    }

    internal static class MmapDirNodeV2Flags
    {
        public const byte Ascii = 1 << 0;
        public const byte HasFbxSegment = 1 << 1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public readonly struct CompactSourceFileRecord
    {
        public readonly int SerializedFileNameOffset;
        public readonly int SerializedFileNameLength;
        public readonly int OriginalPathOffset;
        public readonly int OriginalPathLength;

        public CompactSourceFileRecord(
            int serializedFileNameOffset,
            int serializedFileNameLength,
            int originalPathOffset,
            int originalPathLength)
        {
            SerializedFileNameOffset = serializedFileNameOffset;
            SerializedFileNameLength = serializedFileNameLength;
            OriginalPathOffset = originalPathOffset;
            OriginalPathLength = originalPathLength;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public readonly struct CompactAssetRecord
    {
        public readonly long PathID;
        public readonly long ByteStart;
        public readonly long ByteSize;
        public readonly int SourceFileIndex;
        public readonly int ClassID;
        public readonly int UniqueIdOffset;
        public readonly int UniqueIdLength;
        public readonly int NameOffset;
        public readonly int NameLength;
        public readonly int ContainerOffset;
        public readonly int ContainerLength;

        public CompactAssetRecord(
            long pathId,
            long byteStart,
            long byteSize,
            int sourceFileIndex,
            int classId,
            int uniqueIdOffset,
            int uniqueIdLength,
            int nameOffset,
            int nameLength,
            int containerOffset,
            int containerLength)
        {
            PathID = pathId;
            ByteStart = byteStart;
            ByteSize = byteSize;
            SourceFileIndex = sourceFileIndex;
            ClassID = classId;
            UniqueIdOffset = uniqueIdOffset;
            UniqueIdLength = uniqueIdLength;
            NameOffset = nameOffset;
            NameLength = nameLength;
            ContainerOffset = containerOffset;
            ContainerLength = containerLength;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal readonly struct CompactSourceFileRecordV2
    {
        public readonly ulong SerializedFileNameOffset;
        public readonly uint SerializedFileNameLength;
        public readonly ulong OriginalPathOffset;
        public readonly uint OriginalPathLength;
        public readonly ulong UniqueIdPrefixOffset;
        public readonly uint UniqueIdPrefixLength;

        public CompactSourceFileRecordV2(
            ulong serializedFileNameOffset,
            uint serializedFileNameLength,
            ulong originalPathOffset,
            uint originalPathLength,
            ulong uniqueIdPrefixOffset,
            uint uniqueIdPrefixLength)
        {
            SerializedFileNameOffset = serializedFileNameOffset;
            SerializedFileNameLength = serializedFileNameLength;
            OriginalPathOffset = originalPathOffset;
            OriginalPathLength = originalPathLength;
            UniqueIdPrefixOffset = uniqueIdPrefixOffset;
            UniqueIdPrefixLength = uniqueIdPrefixLength;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal readonly struct CompactAssetRecordV2
    {
        public readonly long PathID;
        public readonly long ByteStart;
        public readonly long ByteSize;
        public readonly int SourceFileIndex;
        public readonly int ClassID;
        public readonly ulong NameOffset;
        public readonly uint NameLength;
        public readonly uint Flags;
        public readonly int ContainerDirNodeId;
        public readonly int ContainerLeafSegmentId;

        public CompactAssetRecordV2(
            long pathId,
            long byteStart,
            long byteSize,
            int sourceFileIndex,
            int classId,
            ulong nameOffset,
            uint nameLength,
            uint flags,
            int containerDirNodeId,
            int containerLeafSegmentId)
        {
            PathID = pathId;
            ByteStart = byteStart;
            ByteSize = byteSize;
            SourceFileIndex = sourceFileIndex;
            ClassID = classId;
            NameOffset = nameOffset;
            NameLength = nameLength;
            Flags = flags;
            ContainerDirNodeId = containerDirNodeId;
            ContainerLeafSegmentId = containerLeafSegmentId;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal readonly struct CompactPathSegmentRecordV2
    {
        public readonly ulong Offset;
        public readonly uint Length;

        public CompactPathSegmentRecordV2(ulong offset, uint length)
        {
            Offset = offset;
            Length = length;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal readonly struct CompactDirNodeRecordV2
    {
        public readonly int ParentId;
        public readonly int SegmentId;
        public readonly byte Separator;
        public readonly byte Flags;
        public readonly ushort Reserved;

        public CompactDirNodeRecordV2(int parentId, int segmentId, byte separator, byte flags, ushort reserved = 0)
        {
            ParentId = parentId;
            SegmentId = segmentId;
            Separator = separator;
            Flags = flags;
            Reserved = reserved;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal readonly struct CompactCustomUniqueIdRecordV2
    {
        public readonly int RecordIndex;
        public readonly ulong Offset;
        public readonly uint Length;

        public CompactCustomUniqueIdRecordV2(int recordIndex, ulong offset, uint length)
        {
            RecordIndex = recordIndex;
            Offset = offset;
            Length = length;
        }
    }

    public sealed unsafe class MmapProjectIndexSnapshot : IDisposable
    {
        private const long OwnerAliveBit = 1L << 62;
        private readonly object _disposeWaitLock = new();
        private readonly bool _isWindowed;
        private readonly bool _isV2;
        private readonly long _windowSizeBytes;
        private readonly MmapIndexHeaderV2 _headerV2;
        private FileStream? _fileStream;
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;
        private byte* _basePtr;
        private readonly MappedRangeWindow? _namePoolWindow;
        private readonly MappedRangeWindow? _pathPoolWindow;
        private readonly MappedRangeWindow? _metaPoolWindow;
        private readonly MappedRangeWindow? _pathSegmentsWindow;
        private readonly MappedRangeWindow? _dirNodesWindow;
        private readonly MappedRangeWindow? _customUniqueIdsWindow;
        private long _fileLength;
        private bool _ptrAcquired;
        private long _refState = OwnerAliveBit;
        private int _finalizerRan;
        private int _releaseStarted;
        private int _releaseCompleted;

        internal MmapProjectIndexSnapshot(
            FileStream fileStream,
            MemoryMappedFile mmf,
            MemoryMappedViewAccessor accessor,
            byte* basePtr,
            long fileLength,
            MmapIndexHeader header,
            string signatureHash)
        {
            _isWindowed = false;
            _isV2 = false;
            _windowSizeBytes = 0;
            _fileStream = fileStream;
            _mmf = mmf;
            _accessor = accessor;
            _basePtr = basePtr;
            _fileLength = fileLength;
            _ptrAcquired = true;
            Header = header;
            SignatureHash = signatureHash;
        }

        internal MmapProjectIndexSnapshot(
            FileStream fileStream,
            MemoryMappedFile mmf,
            long fileLength,
            MmapIndexHeader header,
            string signatureHash,
            long windowSizeBytes)
        {
            _isWindowed = true;
            _isV2 = false;
            _windowSizeBytes = MmapProjectIndexSidecar.NormalizeWindowSize(windowSizeBytes);
            _fileStream = fileStream;
            _mmf = mmf;
            _fileLength = fileLength;
            _namePoolWindow = new MappedRangeWindow(header.StringPoolOffset, header.StringPoolLength);
            Header = header;
            SignatureHash = signatureHash;
        }

        internal MmapProjectIndexSnapshot(
            FileStream fileStream,
            MemoryMappedFile mmf,
            MemoryMappedViewAccessor accessor,
            byte* basePtr,
            long fileLength,
            MmapIndexHeaderV2 headerV2,
            string signatureHash)
        {
            _isWindowed = false;
            _isV2 = true;
            _windowSizeBytes = 0;
            _headerV2 = headerV2;
            _fileStream = fileStream;
            _mmf = mmf;
            _accessor = accessor;
            _basePtr = basePtr;
            _fileLength = fileLength;
            _ptrAcquired = true;
            Header = headerV2.ToPublicHeader();
            SignatureHash = signatureHash;
        }

        internal MmapProjectIndexSnapshot(
            FileStream fileStream,
            MemoryMappedFile mmf,
            long fileLength,
            MmapIndexHeaderV2 headerV2,
            string signatureHash,
            long windowSizeBytes)
        {
            _isWindowed = true;
            _isV2 = true;
            _windowSizeBytes = MmapProjectIndexSidecar.NormalizeWindowSize(windowSizeBytes);
            _headerV2 = headerV2;
            _fileStream = fileStream;
            _mmf = mmf;
            _fileLength = fileLength;
            _namePoolWindow = new MappedRangeWindow(headerV2.NamePoolOffset, headerV2.NamePoolLength);
            _pathPoolWindow = new MappedRangeWindow(headerV2.PathSegmentPoolOffset, headerV2.PathSegmentPoolLength);
            _metaPoolWindow = new MappedRangeWindow(headerV2.MetaPoolOffset, headerV2.MetaPoolLength);
            _pathSegmentsWindow = new MappedRangeWindow(headerV2.PathSegmentsOffset, headerV2.PathSegmentsLength);
            _dirNodesWindow = new MappedRangeWindow(headerV2.DirNodesOffset, headerV2.DirNodesLength);
            _customUniqueIdsWindow = new MappedRangeWindow(headerV2.CustomUniqueIdsOffset, headerV2.CustomUniqueIdsLength);
            Header = headerV2.ToPublicHeader();
            SignatureHash = signatureHash;
        }

        ~MmapProjectIndexSnapshot()
        {
            Dispose(disposing: false);
        }

        public MmapIndexHeader Header { get; }
        public string SignatureHash { get; }
        public int RecordCount => Header.RecordCount;
        public int SourceFileCount => Header.SourceFileCount;
        public uint FormatVersion => Header.FormatVersion;
        public long CommitGeneration => _isV2 ? _headerV2.CommitGeneration : 0L;
        public long LastIndexedUtcTicks => _isV2 ? _headerV2.LastIndexedUtcTicks : 0L;
        internal bool RecordsOrderedByUniqueId => !_isV2 || (_headerV2.HeaderFlags & MmapHeaderV2Flags.RecordsOrderedByUniqueId) != 0;
        internal bool IsWindowed => _isWindowed;

        internal long MappedWindowBytes
        {
            get
            {
                if (!_isWindowed)
                {
                    return Volatile.Read(ref _releaseStarted) == 0 && _accessor != null ? _fileLength : 0L;
                }

                long total = 0;
                total += _namePoolWindow?.MappedLength ?? 0L;
                total += _pathPoolWindow?.MappedLength ?? 0L;
                total += _metaPoolWindow?.MappedLength ?? 0L;
                total += _pathSegmentsWindow?.MappedLength ?? 0L;
                total += _dirNodesWindow?.MappedLength ?? 0L;
                total += _customUniqueIdsWindow?.MappedLength ?? 0L;
                return total;
            }
        }

        public ReadOnlySpan<byte> FileBytes
        {
            get
            {
                var basePtr = GetActivePointer(out var fileLength);
                if (_isWindowed)
                {
                    throw new NotSupportedException("Windowed .idx snapshot does not expose a contiguous full-file span; use chunked streaming readers.");
                }

                if (fileLength > int.MaxValue)
                {
                    throw new NotSupportedException("Mapped .idx sidecar exceeds ReadOnlySpan<byte> 2 GiB length limit.");
                }

                return new ReadOnlySpan<byte>(basePtr, (int)fileLength);
            }
        }

        public ReadOnlySpan<CompactSourceFileRecord> SourceFiles
        {
            get
            {
                var basePtr = GetActivePointer(out _);
                if (_isV2)
                {
                    throw new NotSupportedException("Format v2 .idx snapshot uses compact split-pool records; use EnumerateAssets, TryReadAssetSlice, or PopulateArena.");
                }

                if (_isWindowed)
                {
                    throw new NotSupportedException("Windowed .idx snapshot does not expose a contiguous source files span; use ReadSourceFilesChunk.");
                }

                if (Header.SourceFileCount == 0)
                {
                    return ReadOnlySpan<CompactSourceFileRecord>.Empty;
                }

                if (Header.SourceFilesLength > int.MaxValue)
                {
                    throw new NotSupportedException("Mapped .idx source files section exceeds ReadOnlySpan<byte> length limit.");
                }

                var slice = new ReadOnlySpan<byte>(basePtr + Header.SourceFilesOffset, (int)Header.SourceFilesLength);
                return MemoryMarshal.Cast<byte, CompactSourceFileRecord>(slice);
            }
        }

        public ReadOnlySpan<CompactAssetRecord> Records
        {
            get
            {
                var basePtr = GetActivePointer(out _);
                if (_isV2)
                {
                    throw new NotSupportedException("Format v2 .idx snapshot uses compact split-pool records; use EnumerateAssets, TryReadAssetSlice, or PopulateArena.");
                }

                if (_isWindowed)
                {
                    throw new NotSupportedException("Windowed .idx snapshot does not expose a contiguous records span; use ReadRecordsChunk.");
                }

                if (Header.RecordCount == 0)
                {
                    return ReadOnlySpan<CompactAssetRecord>.Empty;
                }

                if (Header.RecordsLength > int.MaxValue)
                {
                    throw new NotSupportedException("Mapped .idx records section exceeds ReadOnlySpan<byte> length limit.");
                }

                var slice = new ReadOnlySpan<byte>(basePtr + Header.RecordsOffset, (int)Header.RecordsLength);
                return MemoryMarshal.Cast<byte, CompactAssetRecord>(slice);
            }
        }

        public ReadOnlySpan<byte> StringPool
        {
            get
            {
                var basePtr = GetActivePointer(out _);
                if (_isWindowed)
                {
                    throw new NotSupportedException("Windowed .idx snapshot does not expose a contiguous string pool span; use GetString or TryCopyUtf8Bytes.");
                }

                if (Header.StringPoolLength == 0)
                {
                    return ReadOnlySpan<byte>.Empty;
                }

                if (Header.StringPoolLength > int.MaxValue)
                {
                    throw new NotSupportedException("Mapped .idx string pool section exceeds ReadOnlySpan<byte> length limit.");
                }

                return new ReadOnlySpan<byte>(basePtr + Header.StringPoolOffset, (int)Header.StringPoolLength);
            }
        }

        public ReadOnlySpan<byte> GetUtf8Span(int offset, int length)
        {
            if (length == 0)
            {
                return ReadOnlySpan<byte>.Empty;
            }

            var basePtr = GetActivePointer(out _);
            if (_isWindowed)
            {
                throw new NotSupportedException("Windowed .idx snapshot cannot expose raw spans over a sliding window; use TryCopyUtf8Bytes or GetString.");
            }

            ValidateSlice(offset, length, Header.StringPoolLength);
            return new ReadOnlySpan<byte>(basePtr + Header.StringPoolOffset + offset, length);
        }

        public bool TryCopyUtf8Bytes(int offset, int length, Span<byte> destination)
        {
            if (length == 0)
            {
                return true;
            }

            using var lease = AcquireViewLease();
            ValidateSlice(offset, length, Header.StringPoolLength);
            if (destination.Length < length)
            {
                return false;
            }

            if (!_isWindowed)
            {
                new ReadOnlySpan<byte>(lease.BasePtr + Header.StringPoolOffset + offset, length).CopyTo(destination);
                return true;
            }

            var window = _namePoolWindow!;
            lock (window.Sync)
            {
                window.GetSpanLocked(_mmf!, _windowSizeBytes, lease.FileLength, (ulong)offset, (uint)length).CopyTo(destination);
                return true;
            }
        }

        public string GetString(int offset, int length)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            using var lease = AcquireViewLease();
            ValidateSlice(offset, length, Header.StringPoolLength);
            if (!_isWindowed)
            {
                return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(lease.BasePtr + Header.StringPoolOffset + offset, length));
            }

            var window = _namePoolWindow!;
            lock (window.Sync)
            {
                return Encoding.UTF8.GetString(window.GetSpanLocked(_mmf!, _windowSizeBytes, lease.FileLength, (ulong)offset, (uint)length));
            }
        }

        internal int ReadSourceFilesChunk(int startIndex, Span<CompactSourceFileRecord> destination)
        {
            if (_isV2)
            {
                throw new NotSupportedException("Format v2 .idx snapshot uses compact split-pool records; use EnumerateAssets, TryReadAssetSlice, or PopulateArena.");
            }

            using var lease = AcquireViewLease();
            return ReadSectionChunkCore(
                in lease,
                Header.SourceFilesOffset,
                Header.SourceFileCount,
                MmapProjectIndexSidecar.SourceRecordSize,
                startIndex,
                destination);
        }

        internal int ReadRecordsChunk(int startIndex, Span<CompactAssetRecord> destination)
        {
            if (_isV2)
            {
                throw new NotSupportedException("Format v2 .idx snapshot uses compact split-pool records; use EnumerateAssets, TryReadAssetSlice, or PopulateArena.");
            }

            using var lease = AcquireViewLease();
            return ReadSectionChunkCore(
                in lease,
                Header.RecordsOffset,
                Header.RecordCount,
                MmapProjectIndexSidecar.AssetRecordSize,
                startIndex,
                destination);
        }

        public TResult ReadWithLease<TResult>(Func<MmapProjectIndexSnapshot, TResult> reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            using var lease = AcquireViewLease();
            return reader(this);
        }

        internal bool TryReadAssetSlice(
            int startIndex,
            int count,
            List<MmapAssetRecordData> destination,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(destination);
            destination.Clear();
            if (startIndex < 0 || count < 0 || startIndex > Header.RecordCount)
            {
                return false;
            }

            if (count == 0 || startIndex == Header.RecordCount)
            {
                return true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var lease = AcquireViewLease();

            var toRead = Math.Min(count, Header.RecordCount - startIndex);
            destination.Capacity = Math.Max(destination.Capacity, toRead);

            var batchSize = Math.Min(toRead, MmapProjectIndexSidecar.RecordStreamBatchCount);
            var batchBuffer = ArrayPool<MmapAssetRecordData>.Shared.Rent(batchSize);
            var state = CreateSliceReadState(in lease);
            try
            {
                var offset = startIndex;
                var remaining = toRead;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var take = Math.Min(remaining, batchSize);
                    var read = ReadAssetBatchCore(in lease, state, offset, batchBuffer.AsSpan(0, take), cancellationToken);
                    if (read <= 0)
                    {
                        break;
                    }

                    for (var i = 0; i < read; i++)
                    {
                        destination.Add(batchBuffer[i]);
                    }

                    offset += read;
                    remaining -= read;
                }

                return true;
            }
            finally
            {
                state.Dispose();
                ArrayPool<MmapAssetRecordData>.Shared.Return(batchBuffer, clearArray: true);
            }
        }

        internal IEnumerable<MmapAssetRecordData> EnumerateAssets(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var lease = AcquireViewLease();
            var total = Header.RecordCount;
            if (total == 0)
            {
                yield break;
            }

            var batchSize = Math.Min(total, MmapProjectIndexSidecar.RecordStreamBatchCount);
            var batchBuffer = ArrayPool<MmapAssetRecordData>.Shared.Rent(batchSize);
            var state = CreateSliceReadState(in lease);
            try
            {
                var offset = 0;
                while (offset < total)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var take = Math.Min(batchSize, total - offset);
                    var read = ReadAssetBatchCore(in lease, state, offset, batchBuffer.AsSpan(0, take), cancellationToken);
                    if (read <= 0)
                    {
                        break;
                    }

                    for (var i = 0; i < read; i++)
                    {
                        yield return batchBuffer[i];
                    }

                    offset += read;
                }
            }
            finally
            {
                state.Dispose();
                ArrayPool<MmapAssetRecordData>.Shared.Return(batchBuffer, clearArray: true);
            }
        }

        public List<AssetHandle> MaterializeHandles()
        {
            using var lease = AcquireViewLease();
            var recordCount = Header.RecordCount;
            if (recordCount == 0)
            {
                return new List<AssetHandle>();
            }

            if (_isV2)
            {
                return MaterializeHandlesV2(in lease);
            }

            return _isWindowed
                ? MaterializeHandlesV1Windowed(in lease)
                : MaterializeHandlesV1Direct(in lease);
        }

        public int PopulateArena(ProjectIndex targetIndex, out List<SourceFileMetadata> sourceFiles)
        {
            return PopulateArena(targetIndex, out sourceFiles, out _);
        }

        internal int PopulateArena(
            ProjectIndex targetIndex,
            out List<SourceFileMetadata> sourceFiles,
            out bool hasMissingOriginalPaths)
        {
            ArgumentNullException.ThrowIfNull(targetIndex);
            using var lease = AcquireViewLease();

            if (_isV2)
            {
                return PopulateArenaV2(in lease, targetIndex, allowedSources: null, out sourceFiles, out hasMissingOriginalPaths);
            }

            return _isWindowed
                ? PopulateArenaV1Windowed(in lease, targetIndex, out sourceFiles, out hasMissingOriginalPaths)
                : PopulateArenaV1Direct(in lease, targetIndex, out sourceFiles, out hasMissingOriginalPaths);
        }

        internal int PopulateArenaFiltered(
            ProjectIndex targetIndex,
            HashSet<(string SerializedFileName, string OriginalPath)> allowedSources,
            out List<SourceFileMetadata> sourceFiles)
        {
            ArgumentNullException.ThrowIfNull(targetIndex);
            ArgumentNullException.ThrowIfNull(allowedSources);
            using var lease = AcquireViewLease();

            if (_isV2)
            {
                return PopulateArenaV2(in lease, targetIndex, allowedSources, out sourceFiles, out _);
            }

            return _isWindowed
                ? PopulateArenaFilteredV1Windowed(in lease, targetIndex, allowedSources, out sourceFiles)
                : PopulateArenaFilteredV1Direct(in lease, targetIndex, allowedSources, out sourceFiles);
        }

        private SliceReadState CreateSliceReadState(in ViewLease lease)
        {
            var origins = LoadOriginsUnified(
                in lease,
                outSourceFiles: null,
                allowedSources: null,
                sourceAllowed: null,
                out _,
                out _,
                out var originPrefixUtf8,
                out _);
            return new SliceReadState(origins, originPrefixUtf8, _isV2);
        }

        private int ReadAssetBatchCore(
            in ViewLease lease,
            SliceReadState state,
            int startIndex,
            Span<MmapAssetRecordData> destination,
            CancellationToken cancellationToken)
        {
            if (_isV2)
            {
                return ReadAssetBatchV2(in lease, state, startIndex, destination, cancellationToken);
            }

            return ReadAssetBatchV1(in lease, state, startIndex, destination, cancellationToken);
        }

        private int ReadAssetBatchV1(
            in ViewLease lease,
            SliceReadState state,
            int startIndex,
            Span<MmapAssetRecordData> destination,
            CancellationToken cancellationToken)
        {
            var batchLen = destination.Length;
            var recordArray = ArrayPool<CompactAssetRecord>.Shared.Rent(batchLen);
            try
            {
                var read = ReadSectionChunkCore(
                    in lease,
                    Header.RecordsOffset,
                    Header.RecordCount,
                    MmapProjectIndexSidecar.AssetRecordSize,
                    startIndex,
                    recordArray.AsSpan(0, batchLen));
                if (read <= 0)
                {
                    return 0;
                }

                var origins = state.Origins;
                var nameCache = state.NameCache;
                var containerCache = state.ContainerCache;
                var poolLen = Header.StringPoolLength;

                if (!_isWindowed)
                {
                    var poolPtr = lease.BasePtr + Header.StringPoolOffset;
                    for (var i = 0; i < read; i++)
                    {
                        if ((i & 0xFF) == 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                        }

                        ref readonly var rec = ref recordArray[i];
                        ValidateSlice(rec.UniqueIdOffset, rec.UniqueIdLength, poolLen);
                        var hasOrigin = (uint)rec.SourceFileIndex < (uint)origins.Length;
                        var origin = hasOrigin ? origins[rec.SourceFileIndex] : AssetHandleOrigin.Empty;
                        var name = DecodePooledString(poolPtr, poolLen, nameCache, rec.NameOffset, rec.NameLength);
                        var container = DecodePooledString(poolPtr, poolLen, containerCache, rec.ContainerOffset, rec.ContainerLength);
                        var uniqueId = rec.UniqueIdLength > 0
                            ? Encoding.UTF8.GetString(new ReadOnlySpan<byte>(poolPtr + rec.UniqueIdOffset, rec.UniqueIdLength))
                            : string.Empty;

                        destination[i] = new MmapAssetRecordData(
                            rec.SourceFileIndex,
                            rec.PathID,
                            rec.ClassID,
                            rec.ByteStart,
                            rec.ByteSize,
                            uniqueId,
                            origin.SerializedFileName,
                            origin.OriginalPath,
                            name,
                            container);
                    }
                }
                else
                {
                    var window = _namePoolWindow!;
                    lock (window.Sync)
                    {
                        for (var i = 0; i < read; i++)
                        {
                            if ((i & 0xFF) == 0)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                            }

                            ref readonly var rec = ref recordArray[i];
                            ValidateSlice(rec.UniqueIdOffset, rec.UniqueIdLength, poolLen);
                            var hasOrigin = (uint)rec.SourceFileIndex < (uint)origins.Length;
                            var origin = hasOrigin ? origins[rec.SourceFileIndex] : AssetHandleOrigin.Empty;
                            var name = DecodePooledStringWindowedLocked(window, lease.FileLength, nameCache, 21, (ulong)rec.NameOffset, (uint)rec.NameLength, poolLen);
                            var container = DecodePooledStringWindowedLocked(window, lease.FileLength, containerCache, 21, (ulong)rec.ContainerOffset, (uint)rec.ContainerLength, poolLen);
                            var uniqueId = rec.UniqueIdLength > 0
                                ? ReadPoolStringLocked(window, lease.FileLength, (ulong)rec.UniqueIdOffset, (uint)rec.UniqueIdLength, poolLen)
                                : string.Empty;

                            destination[i] = new MmapAssetRecordData(
                                rec.SourceFileIndex,
                                rec.PathID,
                                rec.ClassID,
                                rec.ByteStart,
                                rec.ByteSize,
                                uniqueId,
                                origin.SerializedFileName,
                                origin.OriginalPath,
                                name,
                                container);
                        }
                    }
                }

                return read;
            }
            finally
            {
                ArrayPool<CompactAssetRecord>.Shared.Return(recordArray);
            }
        }

        private int ReadAssetBatchV2(
            in ViewLease lease,
            SliceReadState state,
            int startIndex,
            Span<MmapAssetRecordData> destination,
            CancellationToken cancellationToken)
        {
            var batchLen = destination.Length;
            var recordArray = ArrayPool<CompactAssetRecordV2>.Shared.Rent(batchLen);
            try
            {
                var read = ReadSectionChunkCore(
                    in lease,
                    _headerV2.RecordsOffset,
                    _headerV2.RecordCount,
                    MmapProjectIndexSidecar.AssetRecordV2Size,
                    startIndex,
                    recordArray.AsSpan(0, batchLen));
                if (read <= 0)
                {
                    return 0;
                }

                var origins = state.Origins;
                var nameCache = state.NameCacheU64!;
                var dirCache = state.DirStringCache!;
                var leafCache = state.LeafStringCache!;
                var namePoolLen = _headerV2.NamePoolLength;
                var customCursor = state.CustomUidCursor;

                for (var i = 0; i < read; i++)
                {
                    if ((i & 0xFF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var globalIdx = startIndex + i;
                    ref readonly var rec = ref recordArray[i];
                    var hasOrigin = (uint)rec.SourceFileIndex < (uint)origins.Length;
                    var origin = hasOrigin ? origins[rec.SourceFileIndex] : AssetHandleOrigin.Empty;

                    var name = DecodeNameV2(in lease, nameCache, rec.NameOffset, rec.NameLength, namePoolLen);
                    var container = DecodeContainerStringV2(in lease, dirCache, leafCache, rec.ContainerDirNodeId, rec.ContainerLeafSegmentId);

                    string uniqueId;
                    if ((rec.Flags & MmapAssetRecordV2Flags.HasCustomUniqueId) != 0)
                    {
                        uniqueId = ReadCustomUniqueIdV2(in lease, globalIdx, ref customCursor);
                    }
                    else
                    {
                        uniqueId = string.Concat(origin.UniqueIdPrefix, "#", rec.PathID.ToString(CultureInfo.InvariantCulture));
                    }

                    destination[i] = new MmapAssetRecordData(
                        rec.SourceFileIndex,
                        rec.PathID,
                        rec.ClassID,
                        rec.ByteStart,
                        rec.ByteSize,
                        uniqueId,
                        origin.SerializedFileName,
                        origin.OriginalPath,
                        name,
                        container);
                }

                state.CustomUidCursor = customCursor;
                return read;
            }
            finally
            {
                ArrayPool<CompactAssetRecordV2>.Shared.Return(recordArray);
            }
        }

        private List<AssetHandle> MaterializeHandlesV2(in ViewLease lease)
        {
            var recordCount = _headerV2.RecordCount;
            var origins = LoadOriginsUnified(
                in lease,
                outSourceFiles: null,
                allowedSources: null,
                sourceAllowed: null,
                out _,
                out _,
                out _,
                out _);

            var batchLen = Math.Min(recordCount, MmapProjectIndexSidecar.RecordStreamBatchCount);
            var recordArray = ArrayPool<CompactAssetRecordV2>.Shared.Rent(batchLen);
            var nameCache = ArrayPool<DecodedStringSlotU64>.Shared.Rent(4096);
            var dirCache = new Dictionary<int, string>();
            var leafCache = new Dictionary<int, string>();
            try
            {
                var handles = new List<AssetHandle>(recordCount);
                CollectionsMarshal.SetCount(handles, recordCount);
                var handleSpan = CollectionsMarshal.AsSpan(handles);
                var customCursor = 0;
                var recOffset = 0;

                while (recOffset < recordCount)
                {
                    var read = ReadSectionChunkCore(
                        in lease,
                        _headerV2.RecordsOffset,
                        recordCount,
                        MmapProjectIndexSidecar.AssetRecordV2Size,
                        recOffset,
                        recordArray.AsSpan(0, batchLen));
                    if (read <= 0)
                    {
                        break;
                    }

                    for (var i = 0; i < read; i++)
                    {
                        var globalIdx = recOffset + i;
                        ref readonly var rec = ref recordArray[i];
                        var hasOrigin = (uint)rec.SourceFileIndex < (uint)origins.Length;
                        var origin = hasOrigin ? origins[rec.SourceFileIndex] : AssetHandleOrigin.Empty;
                        var name = DecodeNameV2(in lease, nameCache, rec.NameOffset, rec.NameLength, _headerV2.NamePoolLength);
                        var container = DecodeContainerStringV2(in lease, dirCache, leafCache, rec.ContainerDirNodeId, rec.ContainerLeafSegmentId);

                        if ((rec.Flags & MmapAssetRecordV2Flags.HasCustomUniqueId) != 0)
                        {
                            var customUniqueId = ReadCustomUniqueIdV2(in lease, globalIdx, ref customCursor);
                            handleSpan[globalIdx] = AssetHandle.CreateWithOrigin(
                                origin,
                                customUniqueId,
                                rec.PathID,
                                name,
                                (ClassIDType)rec.ClassID,
                                container,
                                rec.ByteStart,
                                rec.ByteSize);
                        }
                        else
                        {
                            handleSpan[globalIdx] = AssetHandle.CreateCanonical(
                                origin,
                                rec.PathID,
                                name,
                                (ClassIDType)rec.ClassID,
                                container,
                                rec.ByteStart,
                                rec.ByteSize);
                        }
                    }

                    recOffset += read;
                }

                return handles;
            }
            finally
            {
                ArrayPool<DecodedStringSlotU64>.Shared.Return(nameCache, clearArray: true);
                ArrayPool<CompactAssetRecordV2>.Shared.Return(recordArray);
            }
        }

        private int PopulateArenaV2(
            in ViewLease lease,
            ProjectIndex targetIndex,
            HashSet<(string SerializedFileName, string OriginalPath)>? allowedSources,
            out List<SourceFileMetadata> sourceFiles,
            out bool hasMissingOriginalPaths)
        {
            sourceFiles = new List<SourceFileMetadata>(allowedSources?.Count ?? Header.SourceFileCount);
            var sourceAllowed = allowedSources != null ? new bool[Header.SourceFileCount] : null;
            var origins = LoadOriginsUnified(
                in lease,
                sourceFiles,
                allowedSources,
                sourceAllowed,
                out var matchedSourceCount,
                out var missingPaths,
                out _,
                out _);
            hasMissingOriginalPaths = false;

            var recordCount = _headerV2.RecordCount;
            if (recordCount == 0 || (allowedSources != null && matchedSourceCount == 0))
            {
                return 0;
            }

            var arena = targetIndex.Arena;
            if (allowedSources == null)
            {
                arena.ReserveSourceRows(recordCount);
            }

            var batchLen = Math.Min(recordCount, MmapProjectIndexSidecar.RecordStreamBatchCount);
            var recordArray = ArrayPool<CompactAssetRecordV2>.Shared.Rent(batchLen);
            var nameIdCache = ArrayPool<CachedPoolIdSlotU64>.Shared.Rent(16384);
            var dirIdMap = new Dictionary<int, int>();
            var leafIdMap = new Dictionary<int, int>();
            var arenaOrigins = new SourceOriginRecord?[origins.Length];
            try
            {
                var state = new V2PopulateState(
                    lease,
                    recordArray,
                    origins,
                    missingPaths,
                    sourceAllowed,
                    arenaOrigins,
                    nameIdCache,
                    dirIdMap,
                    leafIdMap);

                var recOffset = 0;
                while (recOffset < recordCount)
                {
                    var read = ReadSectionChunkCore(
                        in lease,
                        _headerV2.RecordsOffset,
                        recordCount,
                        MmapProjectIndexSidecar.AssetRecordV2Size,
                        recOffset,
                        recordArray.AsSpan(0, batchLen));
                    if (read <= 0)
                    {
                        break;
                    }

                    state.StartRecordIndex = recOffset;
                    state.ReadCount = read;
                    arena.ExecuteWriteLocked((Snapshot: this, State: state), static (writer, ctx) =>
                    {
                        var snap = ctx.Snapshot;
                        var s = ctx.State;
                        var leaseLocal = s.Lease;
                        var records = s.Records;
                        var originsArr = s.Origins;
                        var missingArr = s.SourceMissingPath;
                        var allowedArr = s.SourceAllowed;
                        var arenaOrigArr = s.ArenaOrigins;
                        var nCache = s.NameCache;
                        var dirMap = s.DirIdMap;
                        var leafMap = s.LeafIdMap;
                        var namePoolLen = snap._headerV2.NamePoolLength;

                        var lastSourceIndex = int.MinValue;
                        var lastAllowed = false;
                        var lastArenaOrigin = SourceOriginRecord.Empty;
                        var lastOriginMissingPath = true;
                        var customCursor = s.CustomUidCursor;

                        for (var i = 0; i < s.ReadCount; i++)
                        {
                            var globalIdx = s.StartRecordIndex + i;
                            ref readonly var rec = ref records[i];
                            var srcIndex = rec.SourceFileIndex;
                            if (srcIndex != lastSourceIndex)
                            {
                                lastSourceIndex = srcIndex;
                                var hasOrigin = (uint)srcIndex < (uint)originsArr.Length;
                                lastAllowed = allowedArr == null
                                    ? true
                                    : (hasOrigin && allowedArr[srcIndex]);
                                if (lastAllowed)
                                {
                                    if (hasOrigin)
                                    {
                                        lastArenaOrigin = arenaOrigArr[srcIndex] ??= writer.GetOrAddOrigin(originsArr[srcIndex]);
                                        lastOriginMissingPath = missingArr[srcIndex];
                                    }
                                    else
                                    {
                                        lastArenaOrigin = s.EmptyOrigin ??= writer.GetOrAddOrigin(AssetHandleOrigin.Empty);
                                        lastOriginMissingPath = true;
                                    }
                                }
                                else
                                {
                                    lastArenaOrigin = SourceOriginRecord.Empty;
                                    lastOriginMissingPath = false;
                                }
                            }

                            if (!lastAllowed)
                            {
                                continue;
                            }

                            if (lastOriginMissingPath)
                            {
                                s.HasMissingPaths = true;
                            }

                            var nameId = snap.InternNameV2(in leaseLocal, writer, nCache, rec.NameOffset, rec.NameLength, namePoolLen);

                            int dirId;
                            if (rec.ContainerDirNodeId == 0)
                            {
                                dirId = 0;
                            }
                            else if (!dirMap.TryGetValue(rec.ContainerDirNodeId, out dirId))
                            {
                                dirId = snap.InternContainerDirV2(in leaseLocal, writer, rec.ContainerDirNodeId);
                                dirMap[rec.ContainerDirNodeId] = dirId;
                            }

                            int leafId;
                            if (rec.ContainerLeafSegmentId == 0)
                            {
                                leafId = 0;
                            }
                            else if (!leafMap.TryGetValue(rec.ContainerLeafSegmentId, out leafId))
                            {
                                leafId = snap.InternPathSegmentV2(in leaseLocal, writer, rec.ContainerLeafSegmentId);
                                leafMap[rec.ContainerLeafSegmentId] = leafId;
                            }

                            string? customUniqueId = null;
                            if ((rec.Flags & MmapAssetRecordV2Flags.HasCustomUniqueId) != 0)
                            {
                                customUniqueId = snap.ReadCustomUniqueIdV2(in leaseLocal, globalIdx, ref customCursor);
                            }

                            writer.AddCanonicalRecordPreInterned(
                                lastArenaOrigin,
                                rec.PathID,
                                (ClassIDType)rec.ClassID,
                                rec.ByteStart,
                                rec.ByteSize,
                                nameId,
                                dirId,
                                leafId,
                                customUniqueId: customUniqueId);
                            s.AddedCount++;
                        }

                        s.CustomUidCursor = customCursor;
                    });

                    recOffset += read;
                }

                hasMissingOriginalPaths = state.HasMissingPaths;
                arena.CompleteIndexing();
                return allowedSources == null ? recordCount : state.AddedCount;
            }
            finally
            {
                ArrayPool<CachedPoolIdSlotU64>.Shared.Return(nameIdCache, clearArray: true);
                ArrayPool<CompactAssetRecordV2>.Shared.Return(recordArray);
            }
        }

        private string DecodeNameV2(
            in ViewLease lease,
            DecodedStringSlotU64[] cache,
            ulong offset,
            uint length,
            long poolLen)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            ValidateSliceU64(offset, length, poolLen);
            var slotIndex = (int)(((uint)(offset ^ (offset >> 32)) * 2654435761u) >> 20);
            ref var slot = ref cache[slotIndex];
            if (slot.Offset == offset && slot.Length == length && slot.Value != null)
            {
                return slot.Value;
            }

            var value = !_isWindowed
                ? DecodeUtf8Direct(lease.BasePtr + _headerV2.NamePoolOffset + (long)offset, length)
                : ReadPoolStringWindowed(_namePoolWindow!, lease.FileLength, offset, length, poolLen);
            slot.Offset = offset;
            slot.Length = length;
            slot.Value = value;
            return value;
        }

        private int InternNameV2(
            in ViewLease lease,
            in AssetIndexArena.ArenaWriteView writer,
            CachedPoolIdSlotU64[] cache,
            ulong offset,
            uint length,
            long poolLen)
        {
            if (length == 0)
            {
                return 0;
            }

            ValidateSliceU64(offset, length, poolLen);
            var slotIndex = (int)(((uint)(offset ^ (offset >> 32)) * 2654435761u) >> 18);
            ref var slot = ref cache[slotIndex];
            if (slot.Offset == offset && slot.Length == length && slot.Valid)
            {
                return slot.StringId;
            }

            int id;
            if (!_isWindowed)
            {
                if (length > int.MaxValue)
                {
                    throw new InvalidDataException("Name entry exceeds supported span length in .idx sidecar.");
                }

                id = writer.InternUtf8(new ReadOnlySpan<byte>(lease.BasePtr + _headerV2.NamePoolOffset + (long)offset, (int)length));
            }
            else if (length <= int.MaxValue)
            {
                var window = _namePoolWindow!;
                lock (window.Sync)
                {
                    id = writer.InternUtf8(window.GetSpanLocked(_mmf!, _windowSizeBytes, lease.FileLength, offset, length));
                }
            }
            else
            {
                throw new InvalidDataException("Name entry exceeds supported span length in .idx sidecar.");
            }

            slot.Offset = offset;
            slot.Length = length;
            slot.StringId = id;
            slot.Valid = true;
            return id;
        }

        private int InternPathSegmentV2(in ViewLease lease, in AssetIndexArena.ArenaWriteView writer, int segmentId)
        {
            var seg = ReadPathSegmentRecordV2(in lease, segmentId);
            if (seg.Length == 0)
            {
                return 0;
            }

            ValidateSliceU64(seg.Offset, seg.Length, _headerV2.PathSegmentPoolLength);
            if (seg.Length > int.MaxValue)
            {
                throw new InvalidDataException("Path segment exceeds supported span length in .idx sidecar.");
            }

            if (!_isWindowed)
            {
                return writer.InternUtf8(new ReadOnlySpan<byte>(lease.BasePtr + _headerV2.PathSegmentPoolOffset + (long)seg.Offset, (int)seg.Length));
            }

            var window = _pathPoolWindow!;
            lock (window.Sync)
            {
                return writer.InternUtf8(window.GetSpanLocked(_mmf!, _windowSizeBytes, lease.FileLength, seg.Offset, seg.Length));
            }
        }

        private int InternContainerDirV2(in ViewLease lease, in AssetIndexArena.ArenaWriteView writer, int dirNodeId)
        {
            var dirBytes = ReconstructDirPathUtf8V2(in lease, dirNodeId, out var rented, out var length);
            try
            {
                if (length == 0)
                {
                    return 0;
                }

                writer.SplitAndInternContainerUtf8(dirBytes.Slice(0, length), out var arenaDirId, out _);
                return arenaDirId;
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private string DecodeContainerStringV2(
            in ViewLease lease,
            Dictionary<int, string> dirCache,
            Dictionary<int, string> leafCache,
            int dirNodeId,
            int leafSegId)
        {
            if (dirNodeId == 0 && leafSegId == 0)
            {
                return string.Empty;
            }

            string dirStr = string.Empty;
            if (dirNodeId != 0)
            {
                if (!dirCache.TryGetValue(dirNodeId, out dirStr!))
                {
                    var dirBytes = ReconstructDirPathUtf8V2(in lease, dirNodeId, out var rented, out var length);
                    try
                    {
                        dirStr = length > 0 ? Encoding.UTF8.GetString(dirBytes.Slice(0, length)) : string.Empty;
                    }
                    finally
                    {
                        if (rented != null)
                        {
                            ArrayPool<byte>.Shared.Return(rented);
                        }
                    }

                    dirCache[dirNodeId] = dirStr;
                }
            }

            string leafStr = string.Empty;
            if (leafSegId != 0)
            {
                if (!leafCache.TryGetValue(leafSegId, out leafStr!))
                {
                    var seg = ReadPathSegmentRecordV2(in lease, leafSegId);
                    leafStr = ReadPathSegmentStringV2(in lease, seg);
                    leafCache[leafSegId] = leafStr;
                }
            }

            if (dirStr.Length == 0)
            {
                return leafStr;
            }

            if (leafStr.Length == 0)
            {
                return dirStr;
            }

            return string.Concat(dirStr, leafStr);
        }

        private ReadOnlySpan<byte> ReconstructDirPathUtf8V2(
            in ViewLease lease,
            int dirNodeId,
            out byte[]? rentedBuffer,
            out int totalLength)
        {
            rentedBuffer = null;
            totalLength = 0;
            if (dirNodeId <= 0 || dirNodeId > _headerV2.DirNodeCount)
            {
                throw new InvalidDataException("Corrupt container directory node id in .idx sidecar.");
            }

            DirSegmentSlice[]? rentedChain = null;
            Span<DirSegmentSlice> chain = stackalloc DirSegmentSlice[64];
            var chainCount = 0;
            try
            {
                long totalLenLong = 0;
                var current = dirNodeId;
                while (current > 0)
                {
                    var node = ReadDirNodeRecordV2(in lease, current);
                    if (node.ParentId < 0 || node.ParentId >= current)
                    {
                        throw new InvalidDataException("Corrupt cyclic directory node chain in .idx sidecar.");
                    }

                    ulong segOffset = 0;
                    uint segLen = 0;
                    if (node.SegmentId != 0)
                    {
                        var seg = ReadPathSegmentRecordV2(in lease, node.SegmentId);
                        ValidateSliceU64(seg.Offset, seg.Length, _headerV2.PathSegmentPoolLength);
                        segOffset = seg.Offset;
                        segLen = seg.Length;
                    }

                    if (node.Separator != 0 && node.Separator != (byte)'/' && node.Separator != (byte)'\\')
                    {
                        throw new InvalidDataException("Corrupt directory separator byte in .idx sidecar.");
                    }

                    totalLenLong += segLen + (node.Separator != 0 ? 1L : 0L);
                    if (totalLenLong > int.MaxValue)
                    {
                        throw new InvalidDataException("Reconstructed container path exceeds maximum supported byte length.");
                    }

                    if (chainCount == chain.Length)
                    {
                        var newCap = chain.Length > Array.MaxLength / 2 ? checked(chain.Length + 1) : chain.Length * 2;
                        var grown = ArrayPool<DirSegmentSlice>.Shared.Rent(newCap);
                        chain.Slice(0, chainCount).CopyTo(grown);
                        if (rentedChain != null)
                        {
                            ArrayPool<DirSegmentSlice>.Shared.Return(rentedChain);
                        }

                        rentedChain = grown;
                        chain = grown;
                    }

                    chain[chainCount++] = new DirSegmentSlice(segOffset, segLen, node.Separator);
                    current = node.ParentId;
                }

                totalLength = (int)totalLenLong;
                if (totalLength == 0)
                {
                    return ReadOnlySpan<byte>.Empty;
                }

                rentedBuffer = ArrayPool<byte>.Shared.Rent(totalLength);
                var writePos = 0;
                for (var i = chainCount - 1; i >= 0; i--)
                {
                    ref readonly var entry = ref chain[i];
                    if (entry.Length > 0)
                    {
                        var seg = new CompactPathSegmentRecordV2(entry.Offset, entry.Length);
                        CopyPathSegmentBytesV2(in lease, in seg, rentedBuffer.AsSpan(writePos, (int)entry.Length));
                        writePos += (int)entry.Length;
                    }

                    if (entry.Separator != 0)
                    {
                        rentedBuffer[writePos++] = entry.Separator;
                    }
                }

                return rentedBuffer.AsSpan(0, totalLength);
            }
            catch
            {
                if (rentedBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedBuffer);
                    rentedBuffer = null;
                }

                totalLength = 0;
                throw;
            }
            finally
            {
                if (rentedChain != null)
                {
                    ArrayPool<DirSegmentSlice>.Shared.Return(rentedChain);
                }
            }
        }

        private CompactDirNodeRecordV2 ReadDirNodeRecordV2(in ViewLease lease, int dirNodeId)
        {
            if (dirNodeId <= 0 || dirNodeId > _headerV2.DirNodeCount)
            {
                throw new InvalidDataException("Corrupt directory node id in .idx sidecar.");
            }

            var relByteOffset = (long)(dirNodeId - 1) * MmapProjectIndexSidecar.DirNodeRecordV2Size;
            if (!_isWindowed)
            {
                return *(CompactDirNodeRecordV2*)(lease.BasePtr + _headerV2.DirNodesOffset + relByteOffset);
            }

            var window = _dirNodesWindow!;
            lock (window.Sync)
            {
                var span = window.GetSpanLocked(
                    _mmf!,
                    _windowSizeBytes,
                    lease.FileLength,
                    (ulong)relByteOffset,
                    (uint)MmapProjectIndexSidecar.DirNodeRecordV2Size);
                return MemoryMarshal.Read<CompactDirNodeRecordV2>(span);
            }
        }

        private CompactPathSegmentRecordV2 ReadPathSegmentRecordV2(in ViewLease lease, int segmentId)
        {
            if (segmentId <= 0 || segmentId > _headerV2.PathSegmentCount)
            {
                throw new InvalidDataException("Corrupt path segment id in .idx sidecar.");
            }

            var relByteOffset = (long)(segmentId - 1) * MmapProjectIndexSidecar.PathSegmentRecordV2Size;
            if (!_isWindowed)
            {
                return *(CompactPathSegmentRecordV2*)(lease.BasePtr + _headerV2.PathSegmentsOffset + relByteOffset);
            }

            var window = _pathSegmentsWindow!;
            lock (window.Sync)
            {
                var span = window.GetSpanLocked(
                    _mmf!,
                    _windowSizeBytes,
                    lease.FileLength,
                    (ulong)relByteOffset,
                    (uint)MmapProjectIndexSidecar.PathSegmentRecordV2Size);
                return MemoryMarshal.Read<CompactPathSegmentRecordV2>(span);
            }
        }

        private void CopyPathSegmentBytesV2(in ViewLease lease, in CompactPathSegmentRecordV2 seg, Span<byte> destination)
        {
            if (seg.Length == 0)
            {
                return;
            }

            ValidateSliceU64(seg.Offset, seg.Length, _headerV2.PathSegmentPoolLength);
            if (!_isWindowed)
            {
                new ReadOnlySpan<byte>(lease.BasePtr + _headerV2.PathSegmentPoolOffset + (long)seg.Offset, (int)seg.Length).CopyTo(destination);
                return;
            }

            var window = _pathPoolWindow!;
            lock (window.Sync)
            {
                window.GetSpanLocked(_mmf!, _windowSizeBytes, lease.FileLength, seg.Offset, seg.Length).CopyTo(destination);
            }
        }

        private string ReadPathSegmentStringV2(in ViewLease lease, in CompactPathSegmentRecordV2 seg)
        {
            if (seg.Length == 0)
            {
                return string.Empty;
            }

            ValidateSliceU64(seg.Offset, seg.Length, _headerV2.PathSegmentPoolLength);
            if (!_isWindowed)
            {
                return DecodeUtf8Direct(lease.BasePtr + _headerV2.PathSegmentPoolOffset + (long)seg.Offset, seg.Length);
            }

            return ReadPoolStringWindowed(_pathPoolWindow!, lease.FileLength, seg.Offset, seg.Length, _headerV2.PathSegmentPoolLength);
        }

        private string ReadMetaStringV2(in ViewLease lease, ulong offset, uint length)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            ValidateSliceU64(offset, length, _headerV2.MetaPoolLength);
            if (!_isWindowed)
            {
                return DecodeUtf8Direct(lease.BasePtr + _headerV2.MetaPoolOffset + (long)offset, length);
            }

            return ReadPoolStringWindowed(_metaPoolWindow!, lease.FileLength, offset, length, _headerV2.MetaPoolLength);
        }

        private string ReadCustomUniqueIdV2(in ViewLease lease, int recordIndex, ref int cursor)
        {
            var customCount = _headerV2.CustomUniqueIdCount;
            if (customCount <= 0)
            {
                throw new InvalidDataException("Asset record references a custom UniqueID but custom UniqueID table is empty.");
            }

            CompactCustomUniqueIdRecordV2 found;
            if (cursor >= 0 && cursor < customCount)
            {
                var entry = ReadCustomUniqueIdEntryV2(in lease, cursor);
                if (entry.RecordIndex == recordIndex)
                {
                    cursor++;
                    return ReadMetaStringV2(in lease, entry.Offset, entry.Length);
                }

                if (entry.RecordIndex < recordIndex)
                {
                    while (cursor < customCount)
                    {
                        entry = ReadCustomUniqueIdEntryV2(in lease, cursor);
                        if (entry.RecordIndex == recordIndex)
                        {
                            cursor++;
                            return ReadMetaStringV2(in lease, entry.Offset, entry.Length);
                        }

                        if (entry.RecordIndex > recordIndex)
                        {
                            throw new InvalidDataException("Custom UniqueID entry missing for flagged record index.");
                        }

                        cursor++;
                    }

                    throw new InvalidDataException("Custom UniqueID entry missing for flagged record index.");
                }
            }

            var lo = 0;
            var hi = customCount - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                found = ReadCustomUniqueIdEntryV2(in lease, mid);
                if (found.RecordIndex == recordIndex)
                {
                    cursor = mid + 1;
                    return ReadMetaStringV2(in lease, found.Offset, found.Length);
                }

                if (found.RecordIndex < recordIndex)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            throw new InvalidDataException("Custom UniqueID entry missing for flagged record index.");
        }

        private CompactCustomUniqueIdRecordV2 ReadCustomUniqueIdEntryV2(in ViewLease lease, int entryIndex)
        {
            var relByteOffset = (long)entryIndex * MmapProjectIndexSidecar.CustomUniqueIdRecordV2Size;
            if (!_isWindowed)
            {
                return *(CompactCustomUniqueIdRecordV2*)(lease.BasePtr + _headerV2.CustomUniqueIdsOffset + relByteOffset);
            }

            var window = _customUniqueIdsWindow!;
            lock (window.Sync)
            {
                var span = window.GetSpanLocked(
                    _mmf!,
                    _windowSizeBytes,
                    lease.FileLength,
                    (ulong)relByteOffset,
                    (uint)MmapProjectIndexSidecar.CustomUniqueIdRecordV2Size);
                return MemoryMarshal.Read<CompactCustomUniqueIdRecordV2>(span);
            }
        }

        private string ReadPoolStringWindowed(
            MappedRangeWindow window,
            long fileLength,
            ulong offset,
            uint length,
            long poolLen)
        {
            lock (window.Sync)
            {
                return ReadPoolStringLocked(window, fileLength, offset, length, poolLen);
            }
        }

        private string ReadPoolStringLocked(
            MappedRangeWindow window,
            long fileLength,
            ulong offset,
            uint length,
            long poolLen)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            ValidateSliceU64(offset, length, poolLen);
            return Encoding.UTF8.GetString(window.GetSpanLocked(_mmf!, _windowSizeBytes, fileLength, offset, length));
        }

        private static string DecodeUtf8Direct(byte* ptr, uint length)
        {
            if (length > int.MaxValue)
            {
                throw new InvalidDataException("String entry exceeds supported span length in .idx sidecar.");
            }

            return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, (int)length));
        }

        private AssetHandleOrigin[] LoadOriginsUnified(
            in ViewLease lease,
            List<SourceFileMetadata>? outSourceFiles,
            HashSet<(string SerializedFileName, string OriginalPath)>? allowedSources,
            bool[]? sourceAllowed,
            out int matchedSourceCount,
            out bool[] missingPaths,
            out byte[][] originPrefixUtf8,
            out bool hasMissingOriginalPaths)
        {
            var sourceCount = Header.SourceFileCount;
            var origins = new AssetHandleOrigin[sourceCount];
            originPrefixUtf8 = new byte[sourceCount][];
            missingPaths = new bool[sourceCount];
            matchedSourceCount = 0;
            hasMissingOriginalPaths = false;

            if (sourceCount == 0)
            {
                return origins;
            }

            if (_isV2)
            {
                var batchLen = Math.Min(sourceCount, MmapProjectIndexSidecar.SourceStreamBatchCount);
                var sourceArray = ArrayPool<CompactSourceFileRecordV2>.Shared.Rent(batchLen);
                try
                {
                    var srcOffset = 0;
                    while (srcOffset < sourceCount)
                    {
                        var read = ReadSectionChunkCore(
                            in lease,
                            _headerV2.SourceFilesOffset,
                            sourceCount,
                            MmapProjectIndexSidecar.SourceRecordV2Size,
                            srcOffset,
                            sourceArray.AsSpan(0, batchLen));
                        if (read <= 0)
                        {
                            break;
                        }

                        for (var i = 0; i < read; i++)
                        {
                            ref readonly var src = ref sourceArray[i];
                            var serializedFileName = ReadMetaStringV2(in lease, src.SerializedFileNameOffset, src.SerializedFileNameLength);
                            var originalPath = ReadMetaStringV2(in lease, src.OriginalPathOffset, src.OriginalPathLength);
                            if (src.UniqueIdPrefixLength > 0)
                            {
                                _ = ReadMetaStringV2(in lease, src.UniqueIdPrefixOffset, src.UniqueIdPrefixLength);
                            }

                            var idx = srcOffset + i;
                            if (allowedSources != null && sourceAllowed != null)
                            {
                                if (!allowedSources.Contains((serializedFileName, originalPath)))
                                {
                                    continue;
                                }

                                sourceAllowed[idx] = true;
                            }

                            matchedSourceCount++;
                            outSourceFiles?.Add(new SourceFileMetadata(serializedFileName, originalPath));
                            var isMissing = string.IsNullOrWhiteSpace(originalPath);
                            missingPaths[idx] = isMissing;
                            if (isMissing)
                            {
                                hasMissingOriginalPaths = true;
                            }

                            var origin = AssetHandleOrigin.Intern(serializedFileName, originalPath);
                            origins[idx] = origin;
                            originPrefixUtf8[idx] = Encoding.UTF8.GetBytes(origin.UniqueIdPrefix);
                        }

                        srcOffset += read;
                    }
                }
                finally
                {
                    ArrayPool<CompactSourceFileRecordV2>.Shared.Return(sourceArray);
                }

                return origins;
            }

            if (!_isWindowed)
            {
                var sourcePtr = (CompactSourceFileRecord*)(lease.BasePtr + Header.SourceFilesOffset);
                var poolPtr = lease.BasePtr + Header.StringPoolOffset;
                var poolLen = Header.StringPoolLength;
                for (var i = 0; i < sourceCount; i++)
                {
                    ref readonly var src = ref sourcePtr[(long)i];
                    ValidateSlice(src.SerializedFileNameOffset, src.SerializedFileNameLength, poolLen);
                    ValidateSlice(src.OriginalPathOffset, src.OriginalPathLength, poolLen);
                    var serializedFileName = src.SerializedFileNameLength > 0
                        ? Encoding.UTF8.GetString(new ReadOnlySpan<byte>(poolPtr + src.SerializedFileNameOffset, src.SerializedFileNameLength))
                        : string.Empty;
                    var originalPath = src.OriginalPathLength > 0
                        ? Encoding.UTF8.GetString(new ReadOnlySpan<byte>(poolPtr + src.OriginalPathOffset, src.OriginalPathLength))
                        : string.Empty;

                    if (allowedSources != null && sourceAllowed != null)
                    {
                        if (!allowedSources.Contains((serializedFileName, originalPath)))
                        {
                            continue;
                        }

                        sourceAllowed[i] = true;
                    }

                    matchedSourceCount++;
                    outSourceFiles?.Add(new SourceFileMetadata(serializedFileName, originalPath));
                    var isMissing = string.IsNullOrWhiteSpace(originalPath);
                    missingPaths[i] = isMissing;
                    if (isMissing)
                    {
                        hasMissingOriginalPaths = true;
                    }

                    var origin = AssetHandleOrigin.Intern(serializedFileName, originalPath);
                    origins[i] = origin;
                    originPrefixUtf8[i] = Encoding.UTF8.GetBytes(origin.UniqueIdPrefix);
                }

                return origins;
            }

            return LoadOriginsV1Windowed(
                in lease,
                outSourceFiles,
                allowedSources,
                sourceAllowed,
                out matchedSourceCount,
                out missingPaths,
                out originPrefixUtf8,
                out hasMissingOriginalPaths);
        }

        private AssetHandleOrigin[] LoadOriginsV1Windowed(
            in ViewLease lease,
            List<SourceFileMetadata>? outSourceFiles,
            HashSet<(string SerializedFileName, string OriginalPath)>? allowedSources,
            bool[]? sourceAllowed,
            out int matchedSourceCount,
            out bool[] missingPaths,
            out byte[][] originPrefixUtf8,
            out bool hasMissingOriginalPaths)
        {
            var sourceCount = Header.SourceFileCount;
            var origins = new AssetHandleOrigin[sourceCount];
            originPrefixUtf8 = new byte[sourceCount][];
            missingPaths = new bool[sourceCount];
            matchedSourceCount = 0;
            hasMissingOriginalPaths = false;

            var batchLen = Math.Min(sourceCount, MmapProjectIndexSidecar.SourceStreamBatchCount);
            var sourceBuf = ArrayPool<CompactSourceFileRecord>.Shared.Rent(batchLen);
            try
            {
                var window = _namePoolWindow!;
                var srcOffset = 0;
                while (srcOffset < sourceCount)
                {
                    var read = ReadSectionChunkCore(
                        in lease,
                        Header.SourceFilesOffset,
                        sourceCount,
                        MmapProjectIndexSidecar.SourceRecordSize,
                        srcOffset,
                        sourceBuf.AsSpan(0, batchLen));
                    if (read <= 0)
                    {
                        break;
                    }

                    for (var i = 0; i < read; i++)
                    {
                        ref readonly var src = ref sourceBuf[i];
                        ValidateSlice(src.SerializedFileNameOffset, src.SerializedFileNameLength, Header.StringPoolLength);
                        ValidateSlice(src.OriginalPathOffset, src.OriginalPathLength, Header.StringPoolLength);

                        string serializedFileName;
                        string originalPath;
                        lock (window.Sync)
                        {
                            serializedFileName = src.SerializedFileNameLength > 0
                                ? Encoding.UTF8.GetString(window.GetSpanLocked(_mmf!, _windowSizeBytes, lease.FileLength, (ulong)src.SerializedFileNameOffset, (uint)src.SerializedFileNameLength))
                                : string.Empty;
                            originalPath = src.OriginalPathLength > 0
                                ? Encoding.UTF8.GetString(window.GetSpanLocked(_mmf!, _windowSizeBytes, lease.FileLength, (ulong)src.OriginalPathOffset, (uint)src.OriginalPathLength))
                                : string.Empty;
                        }

                        var idx = srcOffset + i;
                        if (allowedSources != null && sourceAllowed != null)
                        {
                            if (!allowedSources.Contains((serializedFileName, originalPath)))
                            {
                                continue;
                            }

                            sourceAllowed[idx] = true;
                        }

                        matchedSourceCount++;
                        outSourceFiles?.Add(new SourceFileMetadata(serializedFileName, originalPath));
                        var isMissing = string.IsNullOrWhiteSpace(originalPath);
                        missingPaths[idx] = isMissing;
                        if (isMissing)
                        {
                            hasMissingOriginalPaths = true;
                        }

                        var origin = AssetHandleOrigin.Intern(serializedFileName, originalPath);
                        origins[idx] = origin;
                        originPrefixUtf8[idx] = Encoding.UTF8.GetBytes(origin.UniqueIdPrefix);
                    }

                    srcOffset += read;
                }
            }
            finally
            {
                ArrayPool<CompactSourceFileRecord>.Shared.Return(sourceBuf);
            }

            return origins;
        }

        private List<AssetHandle> MaterializeHandlesV1Direct(in ViewLease lease)
        {
            var basePtr = lease.BasePtr;
            var recordCount = Header.RecordCount;
            var recordPtr = (CompactAssetRecord*)(basePtr + Header.RecordsOffset);
            var poolPtr = basePtr + Header.StringPoolOffset;
            var poolLen = Header.StringPoolLength;

            var origins = LoadOriginsUnified(
                in lease,
                outSourceFiles: null,
                allowedSources: null,
                sourceAllowed: null,
                out _,
                out _,
                out var originPrefixUtf8,
                out _);

            var stringCache = ArrayPool<DecodedStringSlot>.Shared.Rent(2048);
            try
            {
                var handles = new List<AssetHandle>(recordCount);
                CollectionsMarshal.SetCount(handles, recordCount);
                var handleSpan = CollectionsMarshal.AsSpan(handles);
                Span<byte> pathIdUtf8Scratch = stackalloc byte[32];

                for (var i = 0; i < recordCount; i++)
                {
                    ref readonly var rec = ref recordPtr[(long)i];
                    ValidateSlice(rec.UniqueIdOffset, rec.UniqueIdLength, poolLen);

                    var name = DecodePooledString(poolPtr, poolLen, stringCache, rec.NameOffset, rec.NameLength);
                    var container = DecodePooledString(poolPtr, poolLen, stringCache, rec.ContainerOffset, rec.ContainerLength);

                    var hasOrigin = (uint)rec.SourceFileIndex < (uint)origins.Length;
                    var origin = hasOrigin ? origins[rec.SourceFileIndex] : AssetHandleOrigin.Empty;
                    var prefixBytes = hasOrigin ? originPrefixUtf8[rec.SourceFileIndex] : Array.Empty<byte>();
                    var uidBytes = rec.UniqueIdLength > 0
                        ? new ReadOnlySpan<byte>(poolPtr + rec.UniqueIdOffset, rec.UniqueIdLength)
                        : ReadOnlySpan<byte>.Empty;

                    if (hasOrigin && IsCanonicalUniqueIdUtf8(uidBytes, prefixBytes, rec.PathID, pathIdUtf8Scratch))
                    {
                        handleSpan[i] = AssetHandle.CreateCanonical(
                            origin,
                            rec.PathID,
                            name,
                            (ClassIDType)rec.ClassID,
                            container,
                            rec.ByteStart,
                            rec.ByteSize);
                    }
                    else
                    {
                        var uniqueId = uidBytes.Length > 0 ? Encoding.UTF8.GetString(uidBytes) : string.Empty;
                        handleSpan[i] = AssetHandle.CreateWithOrigin(
                            origin,
                            uniqueId,
                            rec.PathID,
                            name,
                            (ClassIDType)rec.ClassID,
                            container,
                            rec.ByteStart,
                            rec.ByteSize);
                    }
                }

                return handles;
            }
            finally
            {
                ArrayPool<DecodedStringSlot>.Shared.Return(stringCache, clearArray: true);
            }
        }

        private List<AssetHandle> MaterializeHandlesV1Windowed(in ViewLease lease)
        {
            var recordCount = Header.RecordCount;
            var origins = LoadOriginsUnified(
                in lease,
                outSourceFiles: null,
                allowedSources: null,
                sourceAllowed: null,
                out _,
                out _,
                out var originPrefixUtf8,
                out _);

            var batchLen = Math.Min(recordCount, MmapProjectIndexSidecar.RecordStreamBatchCount);
            var recordArray = ArrayPool<CompactAssetRecord>.Shared.Rent(batchLen);
            var stringCache = ArrayPool<DecodedStringSlot>.Shared.Rent(2048);
            try
            {
                var window = _namePoolWindow!;
                var handles = new List<AssetHandle>(recordCount);
                CollectionsMarshal.SetCount(handles, recordCount);
                var handleSpan = CollectionsMarshal.AsSpan(handles);
                Span<byte> pathIdUtf8Scratch = stackalloc byte[32];

                var recOffset = 0;
                while (recOffset < recordCount)
                {
                    var read = ReadSectionChunkCore(
                        in lease,
                        Header.RecordsOffset,
                        recordCount,
                        MmapProjectIndexSidecar.AssetRecordSize,
                        recOffset,
                        recordArray.AsSpan(0, batchLen));
                    if (read <= 0)
                    {
                        break;
                    }

                    for (var i = 0; i < read; i++)
                    {
                        ref readonly var rec = ref recordArray[i];
                        ValidateSlice(rec.UniqueIdOffset, rec.UniqueIdLength, Header.StringPoolLength);

                        var hasOrigin = (uint)rec.SourceFileIndex < (uint)origins.Length;
                        var origin = hasOrigin ? origins[rec.SourceFileIndex] : AssetHandleOrigin.Empty;
                        var prefixBytes = hasOrigin ? originPrefixUtf8[rec.SourceFileIndex] : Array.Empty<byte>();

                        string name;
                        string container;
                        bool isCanonical;
                        string customUniqueId = string.Empty;
                        lock (window.Sync)
                        {
                            name = DecodePooledStringWindowedLocked(window, lease.FileLength, stringCache, 21, (ulong)rec.NameOffset, (uint)rec.NameLength, Header.StringPoolLength);
                            container = DecodePooledStringWindowedLocked(window, lease.FileLength, stringCache, 21, (ulong)rec.ContainerOffset, (uint)rec.ContainerLength, Header.StringPoolLength);
                            var uidBytes = rec.UniqueIdLength > 0
                                ? window.GetSpanLocked(_mmf!, _windowSizeBytes, lease.FileLength, (ulong)rec.UniqueIdOffset, (uint)rec.UniqueIdLength)
                                : ReadOnlySpan<byte>.Empty;

                            if (hasOrigin && IsCanonicalUniqueIdUtf8(uidBytes, prefixBytes, rec.PathID, pathIdUtf8Scratch))
                            {
                                isCanonical = true;
                            }
                            else
                            {
                                isCanonical = false;
                                customUniqueId = uidBytes.Length > 0 ? Encoding.UTF8.GetString(uidBytes) : string.Empty;
                            }
                        }

                        handleSpan[recOffset + i] = isCanonical
                            ? AssetHandle.CreateCanonical(
                                origin,
                                rec.PathID,
                                name,
                                (ClassIDType)rec.ClassID,
                                container,
                                rec.ByteStart,
                                rec.ByteSize)
                            : AssetHandle.CreateWithOrigin(
                                origin,
                                customUniqueId,
                                rec.PathID,
                                name,
                                (ClassIDType)rec.ClassID,
                                container,
                                rec.ByteStart,
                                rec.ByteSize);
                    }

                    recOffset += read;
                }

                return handles;
            }
            finally
            {
                ArrayPool<DecodedStringSlot>.Shared.Return(stringCache, clearArray: true);
                ArrayPool<CompactAssetRecord>.Shared.Return(recordArray);
            }
        }

        private int PopulateArenaV1Direct(
            in ViewLease lease,
            ProjectIndex targetIndex,
            out List<SourceFileMetadata> sourceFiles,
            out bool hasMissingOriginalPaths)
        {
            var basePtr = lease.BasePtr;
            var recordPtr = (CompactAssetRecord*)(basePtr + Header.RecordsOffset);
            var poolPtr = basePtr + Header.StringPoolOffset;
            var poolLen = Header.StringPoolLength;

            sourceFiles = new List<SourceFileMetadata>(Header.SourceFileCount);
            var origins = LoadOriginsUnified(
                in lease,
                sourceFiles,
                allowedSources: null,
                sourceAllowed: null,
                out _,
                out var sourceHasMissingOriginalPath,
                out var originPrefixUtf8,
                out _);
            hasMissingOriginalPaths = false;

            var recordCount = Header.RecordCount;
            if (recordCount == 0)
            {
                return 0;
            }

            var arena = targetIndex.Arena;
            arena.ReserveSourceRows(recordCount);
            var nameIdCache = ArrayPool<CachedPoolIdSlot>.Shared.Rent(16384);
            var containerIdCache = ArrayPool<CachedContainerIdSlot>.Shared.Rent(16384);
            var arenaOrigins = new SourceOriginRecord?[origins.Length];
            var emptyArenaOrigin = (SourceOriginRecord?)null;
            try
            {
                var chunkSize = MmapProjectIndexSidecar.RecordStreamBatchCount;
                var missingPathsFlag = false;
                var state = new DirectPopulateState(
                    (nint)recordPtr,
                    (nint)poolPtr,
                    poolLen,
                    origins,
                    originPrefixUtf8,
                    sourceHasMissingOriginalPath,
                    arenaOrigins,
                    nameIdCache,
                    containerIdCache);

                for (var start = 0; start < recordCount; start += chunkSize)
                {
                    state.Start = start;
                    state.End = Math.Min(recordCount, start + chunkSize);
                    state.EmptyOrigin = emptyArenaOrigin;
                    state.HasMissingPaths = missingPathsFlag;

                    arena.ExecuteWriteLocked(state, static (writer, s) =>
                    {
                        var recPtr = (CompactAssetRecord*)s.RecordPtr;
                        var pPtr = (byte*)s.PoolPtr;
                        var pLen = s.PoolLen;
                        var originsArr = s.Origins;
                        var prefixArr = s.OriginPrefixUtf8;
                        var missingArr = s.SourceMissingPath;
                        var arenaOrigArr = s.ArenaOrigins;
                        var nCache = s.NameCache;
                        var cCache = s.ContainerCache;
                        Span<byte> pathIdUtf8Scratch = stackalloc byte[32];

                        var lastSourceIndex = int.MinValue;
                        var lastHasOrigin = false;
                        var lastArenaOrigin = SourceOriginRecord.Empty;
                        var lastPrefixBytes = Array.Empty<byte>();
                        var lastOriginMissingPath = true;

                        for (var i = s.Start; i < s.End; i++)
                        {
                            ref readonly var rec = ref recPtr[(long)i];
                            ValidateSlice(rec.UniqueIdOffset, rec.UniqueIdLength, pLen);

                            var srcIndex = rec.SourceFileIndex;
                            if (srcIndex != lastSourceIndex)
                            {
                                lastSourceIndex = srcIndex;
                                lastHasOrigin = (uint)srcIndex < (uint)originsArr.Length;
                                if (lastHasOrigin)
                                {
                                    lastArenaOrigin = arenaOrigArr[srcIndex] ??= writer.GetOrAddOrigin(originsArr[srcIndex]);
                                    lastPrefixBytes = prefixArr[srcIndex];
                                    lastOriginMissingPath = missingArr[srcIndex];
                                }
                                else
                                {
                                    lastArenaOrigin = s.EmptyOrigin ??= writer.GetOrAddOrigin(AssetHandleOrigin.Empty);
                                    lastPrefixBytes = Array.Empty<byte>();
                                    lastOriginMissingPath = true;
                                }
                            }

                            if (lastOriginMissingPath)
                            {
                                s.HasMissingPaths = true;
                            }

                            var nameId = InternPooledUtf816384(writer, pPtr, pLen, nCache, rec.NameOffset, rec.NameLength);
                            InternPooledContainerUtf816384(writer, pPtr, pLen, cCache, rec.ContainerOffset, rec.ContainerLength, out var dirId, out var leafId);

                            var uidBytes = rec.UniqueIdLength > 0
                                ? new ReadOnlySpan<byte>(pPtr + rec.UniqueIdOffset, rec.UniqueIdLength)
                                : ReadOnlySpan<byte>.Empty;

                            string? customUniqueId = null;
                            if (!lastHasOrigin || !IsCanonicalUniqueIdUtf8(uidBytes, lastPrefixBytes, rec.PathID, pathIdUtf8Scratch))
                            {
                                customUniqueId = uidBytes.Length > 0 ? Encoding.UTF8.GetString(uidBytes) : string.Empty;
                            }

                            writer.AddCanonicalRecordPreInterned(
                                lastArenaOrigin,
                                rec.PathID,
                                (ClassIDType)rec.ClassID,
                                rec.ByteStart,
                                rec.ByteSize,
                                nameId,
                                dirId,
                                leafId,
                                customUniqueId: customUniqueId);
                        }
                    });

                    emptyArenaOrigin = state.EmptyOrigin;
                    missingPathsFlag = state.HasMissingPaths;
                }

                hasMissingOriginalPaths = missingPathsFlag;
                arena.CompleteIndexing();
                return recordCount;
            }
            finally
            {
                ArrayPool<CachedPoolIdSlot>.Shared.Return(nameIdCache, clearArray: true);
                ArrayPool<CachedContainerIdSlot>.Shared.Return(containerIdCache, clearArray: true);
            }
        }

        private int PopulateArenaFilteredV1Direct(
            in ViewLease lease,
            ProjectIndex targetIndex,
            HashSet<(string SerializedFileName, string OriginalPath)> allowedSources,
            out List<SourceFileMetadata> sourceFiles)
        {
            var basePtr = lease.BasePtr;
            var recordPtr = (CompactAssetRecord*)(basePtr + Header.RecordsOffset);
            var poolPtr = basePtr + Header.StringPoolOffset;
            var poolLen = Header.StringPoolLength;

            sourceFiles = new List<SourceFileMetadata>(allowedSources.Count);
            var sourceAllowed = new bool[Header.SourceFileCount];
            var origins = LoadOriginsUnified(
                in lease,
                sourceFiles,
                allowedSources,
                sourceAllowed,
                out var matchedSourceCount,
                out _,
                out var originPrefixUtf8,
                out _);

            var recordCount = Header.RecordCount;
            if (recordCount == 0 || matchedSourceCount == 0)
            {
                return 0;
            }

            var arena = targetIndex.Arena;
            var nameIdCache = ArrayPool<CachedPoolIdSlot>.Shared.Rent(16384);
            var containerIdCache = ArrayPool<CachedContainerIdSlot>.Shared.Rent(16384);
            var arenaOrigins = new SourceOriginRecord?[origins.Length];
            try
            {
                var chunkSize = MmapProjectIndexSidecar.RecordStreamBatchCount;
                var state = new FilteredPopulateState(
                    (nint)recordPtr,
                    (nint)poolPtr,
                    poolLen,
                    origins,
                    originPrefixUtf8,
                    sourceAllowed,
                    arenaOrigins,
                    nameIdCache,
                    containerIdCache);

                for (var start = 0; start < recordCount; start += chunkSize)
                {
                    state.Start = start;
                    state.End = Math.Min(recordCount, start + chunkSize);

                    arena.ExecuteWriteLocked(state, static (writer, s) =>
                    {
                        var recPtr = (CompactAssetRecord*)s.RecordPtr;
                        var pPtr = (byte*)s.PoolPtr;
                        var pLen = s.PoolLen;
                        var originsArr = s.Origins;
                        var prefixArr = s.OriginPrefixUtf8;
                        var allowedArr = s.SourceAllowed;
                        var arenaOrigArr = s.ArenaOrigins;
                        var nCache = s.NameCache;
                        var cCache = s.ContainerCache;
                        Span<byte> pathIdUtf8Scratch = stackalloc byte[32];

                        var lastSourceIndex = int.MinValue;
                        var lastAllowed = false;
                        var lastArenaOrigin = SourceOriginRecord.Empty;
                        var lastPrefixBytes = Array.Empty<byte>();

                        for (var i = s.Start; i < s.End; i++)
                        {
                            ref readonly var rec = ref recPtr[(long)i];
                            var srcIndex = rec.SourceFileIndex;
                            if (srcIndex != lastSourceIndex)
                            {
                                lastSourceIndex = srcIndex;
                                lastAllowed = (uint)srcIndex < (uint)allowedArr.Length && allowedArr[srcIndex];
                                if (lastAllowed)
                                {
                                    lastArenaOrigin = arenaOrigArr[srcIndex] ??= writer.GetOrAddOrigin(originsArr[srcIndex]);
                                    lastPrefixBytes = prefixArr[srcIndex];
                                }
                                else
                                {
                                    lastArenaOrigin = SourceOriginRecord.Empty;
                                    lastPrefixBytes = Array.Empty<byte>();
                                }
                            }

                            if (!lastAllowed)
                            {
                                continue;
                            }

                            ValidateSlice(rec.UniqueIdOffset, rec.UniqueIdLength, pLen);

                            var nameId = InternPooledUtf816384(writer, pPtr, pLen, nCache, rec.NameOffset, rec.NameLength);
                            InternPooledContainerUtf816384(writer, pPtr, pLen, cCache, rec.ContainerOffset, rec.ContainerLength, out var dirId, out var leafId);

                            var uidBytes = rec.UniqueIdLength > 0
                                ? new ReadOnlySpan<byte>(pPtr + rec.UniqueIdOffset, rec.UniqueIdLength)
                                : ReadOnlySpan<byte>.Empty;

                            string? customUniqueId = null;
                            if (!IsCanonicalUniqueIdUtf8(uidBytes, lastPrefixBytes, rec.PathID, pathIdUtf8Scratch))
                            {
                                customUniqueId = uidBytes.Length > 0 ? Encoding.UTF8.GetString(uidBytes) : string.Empty;
                            }

                            writer.AddCanonicalRecordPreInterned(
                                lastArenaOrigin,
                                rec.PathID,
                                (ClassIDType)rec.ClassID,
                                rec.ByteStart,
                                rec.ByteSize,
                                nameId,
                                dirId,
                                leafId,
                                customUniqueId: customUniqueId);
                            s.AddedCount++;
                        }
                    });
                }

                arena.CompleteIndexing();
                return state.AddedCount;
            }
            finally
            {
                ArrayPool<CachedPoolIdSlot>.Shared.Return(nameIdCache, clearArray: true);
                ArrayPool<CachedContainerIdSlot>.Shared.Return(containerIdCache, clearArray: true);
            }
        }

        private int PopulateArenaV1Windowed(
            in ViewLease lease,
            ProjectIndex targetIndex,
            out List<SourceFileMetadata> sourceFiles,
            out bool hasMissingOriginalPaths)
        {
            sourceFiles = new List<SourceFileMetadata>(Header.SourceFileCount);
            var origins = LoadOriginsUnified(
                in lease,
                sourceFiles,
                allowedSources: null,
                sourceAllowed: null,
                out _,
                out var sourceHasMissingOriginalPath,
                out var originPrefixUtf8,
                out _);
            hasMissingOriginalPaths = false;

            var recordCount = Header.RecordCount;
            if (recordCount == 0)
            {
                return 0;
            }

            var arena = targetIndex.Arena;
            arena.ReserveSourceRows(recordCount);
            var batchLen = Math.Min(recordCount, MmapProjectIndexSidecar.RecordStreamBatchCount);
            var recordArray = ArrayPool<CompactAssetRecord>.Shared.Rent(batchLen);
            var nameIdCache = ArrayPool<CachedPoolIdSlot>.Shared.Rent(16384);
            var containerIdCache = ArrayPool<CachedContainerIdSlot>.Shared.Rent(16384);
            var arenaOrigins = new SourceOriginRecord?[origins.Length];
            try
            {
                var state = new WindowedPopulateState(
                    lease,
                    recordArray,
                    origins,
                    originPrefixUtf8,
                    sourceHasMissingOriginalPath,
                    sourceAllowed: null,
                    arenaOrigins,
                    nameIdCache,
                    containerIdCache);

                var recOffset = 0;
                while (recOffset < recordCount)
                {
                    var read = ReadSectionChunkCore(
                        in lease,
                        Header.RecordsOffset,
                        recordCount,
                        MmapProjectIndexSidecar.AssetRecordSize,
                        recOffset,
                        recordArray.AsSpan(0, batchLen));
                    if (read <= 0)
                    {
                        break;
                    }

                    state.ReadCount = read;
                    arena.ExecuteWriteLocked((Snapshot: this, State: state), static (writer, ctx) =>
                    {
                        var snap = ctx.Snapshot;
                        var s = ctx.State;
                        var window = snap._namePoolWindow!;
                        var records = s.Records;
                        var originsArr = s.Origins;
                        var prefixArr = s.OriginPrefixUtf8;
                        var missingArr = s.SourceMissingPath!;
                        var arenaOrigArr = s.ArenaOrigins;
                        var nCache = s.NameCache;
                        var cCache = s.ContainerCache;
                        var poolLen = snap.Header.StringPoolLength;
                        Span<byte> pathIdUtf8Scratch = stackalloc byte[32];

                        var lastSourceIndex = int.MinValue;
                        var lastHasOrigin = false;
                        var lastArenaOrigin = SourceOriginRecord.Empty;
                        var lastPrefixBytes = Array.Empty<byte>();
                        var lastOriginMissingPath = true;

                        lock (window.Sync)
                        {
                            for (var i = 0; i < s.ReadCount; i++)
                            {
                                ref readonly var rec = ref records[i];
                                ValidateSlice(rec.UniqueIdOffset, rec.UniqueIdLength, poolLen);

                                var srcIndex = rec.SourceFileIndex;
                                if (srcIndex != lastSourceIndex)
                                {
                                    lastSourceIndex = srcIndex;
                                    lastHasOrigin = (uint)srcIndex < (uint)originsArr.Length;
                                    if (lastHasOrigin)
                                    {
                                        lastArenaOrigin = arenaOrigArr[srcIndex] ??= writer.GetOrAddOrigin(originsArr[srcIndex]);
                                        lastPrefixBytes = prefixArr[srcIndex];
                                        lastOriginMissingPath = missingArr[srcIndex];
                                    }
                                    else
                                    {
                                        lastArenaOrigin = s.EmptyOrigin ??= writer.GetOrAddOrigin(AssetHandleOrigin.Empty);
                                        lastPrefixBytes = Array.Empty<byte>();
                                        lastOriginMissingPath = true;
                                    }
                                }

                                if (lastOriginMissingPath)
                                {
                                    s.HasMissingPaths = true;
                                }

                                var nameId = snap.InternPooledUtf8V1WindowedLocked(window, s.Lease.FileLength, writer, nCache, rec.NameOffset, rec.NameLength);
                                snap.InternPooledContainerUtf8V1WindowedLocked(window, s.Lease.FileLength, writer, cCache, rec.ContainerOffset, rec.ContainerLength, out var dirId, out var leafId);
                                var uidBytes = rec.UniqueIdLength > 0
                                    ? window.GetSpanLocked(snap._mmf!, snap._windowSizeBytes, s.Lease.FileLength, (ulong)rec.UniqueIdOffset, (uint)rec.UniqueIdLength)
                                    : ReadOnlySpan<byte>.Empty;

                                string? customUniqueId = null;
                                if (!lastHasOrigin || !IsCanonicalUniqueIdUtf8(uidBytes, lastPrefixBytes, rec.PathID, pathIdUtf8Scratch))
                                {
                                    customUniqueId = uidBytes.Length > 0 ? Encoding.UTF8.GetString(uidBytes) : string.Empty;
                                }

                                writer.AddCanonicalRecordPreInterned(
                                    lastArenaOrigin,
                                    rec.PathID,
                                    (ClassIDType)rec.ClassID,
                                    rec.ByteStart,
                                    rec.ByteSize,
                                    nameId,
                                    dirId,
                                    leafId,
                                    customUniqueId: customUniqueId);
                            }
                        }
                    });

                    recOffset += read;
                }

                hasMissingOriginalPaths = state.HasMissingPaths;
                arena.CompleteIndexing();
                return recordCount;
            }
            finally
            {
                ArrayPool<CachedPoolIdSlot>.Shared.Return(nameIdCache, clearArray: true);
                ArrayPool<CachedContainerIdSlot>.Shared.Return(containerIdCache, clearArray: true);
                ArrayPool<CompactAssetRecord>.Shared.Return(recordArray);
            }
        }

        private int PopulateArenaFilteredV1Windowed(
            in ViewLease lease,
            ProjectIndex targetIndex,
            HashSet<(string SerializedFileName, string OriginalPath)> allowedSources,
            out List<SourceFileMetadata> sourceFiles)
        {
            sourceFiles = new List<SourceFileMetadata>(allowedSources.Count);
            var sourceAllowed = new bool[Header.SourceFileCount];
            var origins = LoadOriginsUnified(
                in lease,
                sourceFiles,
                allowedSources,
                sourceAllowed,
                out var matchedSourceCount,
                out _,
                out var originPrefixUtf8,
                out _);

            var recordCount = Header.RecordCount;
            if (recordCount == 0 || matchedSourceCount == 0)
            {
                return 0;
            }

            var arena = targetIndex.Arena;
            var batchLen = Math.Min(recordCount, MmapProjectIndexSidecar.RecordStreamBatchCount);
            var recordArray = ArrayPool<CompactAssetRecord>.Shared.Rent(batchLen);
            var nameIdCache = ArrayPool<CachedPoolIdSlot>.Shared.Rent(16384);
            var containerIdCache = ArrayPool<CachedContainerIdSlot>.Shared.Rent(16384);
            var arenaOrigins = new SourceOriginRecord?[origins.Length];
            try
            {
                var state = new WindowedPopulateState(
                    lease,
                    recordArray,
                    origins,
                    originPrefixUtf8,
                    sourceMissingPath: null,
                    sourceAllowed,
                    arenaOrigins,
                    nameIdCache,
                    containerIdCache);

                var recOffset = 0;
                while (recOffset < recordCount)
                {
                    var read = ReadSectionChunkCore(
                        in lease,
                        Header.RecordsOffset,
                        recordCount,
                        MmapProjectIndexSidecar.AssetRecordSize,
                        recOffset,
                        recordArray.AsSpan(0, batchLen));
                    if (read <= 0)
                    {
                        break;
                    }

                    state.ReadCount = read;
                    arena.ExecuteWriteLocked((Snapshot: this, State: state), static (writer, ctx) =>
                    {
                        var snap = ctx.Snapshot;
                        var s = ctx.State;
                        var window = snap._namePoolWindow!;
                        var records = s.Records;
                        var originsArr = s.Origins;
                        var prefixArr = s.OriginPrefixUtf8;
                        var allowedArr = s.SourceAllowed!;
                        var arenaOrigArr = s.ArenaOrigins;
                        var nCache = s.NameCache;
                        var cCache = s.ContainerCache;
                        var poolLen = snap.Header.StringPoolLength;
                        Span<byte> pathIdUtf8Scratch = stackalloc byte[32];

                        var lastSourceIndex = int.MinValue;
                        var lastAllowed = false;
                        var lastArenaOrigin = SourceOriginRecord.Empty;
                        var lastPrefixBytes = Array.Empty<byte>();

                        lock (window.Sync)
                        {
                            for (var i = 0; i < s.ReadCount; i++)
                            {
                                ref readonly var rec = ref records[i];
                                var srcIndex = rec.SourceFileIndex;
                                if (srcIndex != lastSourceIndex)
                                {
                                    lastSourceIndex = srcIndex;
                                    lastAllowed = (uint)srcIndex < (uint)allowedArr.Length && allowedArr[srcIndex];
                                    if (lastAllowed)
                                    {
                                        lastArenaOrigin = arenaOrigArr[srcIndex] ??= writer.GetOrAddOrigin(originsArr[srcIndex]);
                                        lastPrefixBytes = prefixArr[srcIndex];
                                    }
                                    else
                                    {
                                        lastArenaOrigin = SourceOriginRecord.Empty;
                                        lastPrefixBytes = Array.Empty<byte>();
                                    }
                                }

                                if (!lastAllowed)
                                {
                                    continue;
                                }

                                ValidateSlice(rec.UniqueIdOffset, rec.UniqueIdLength, poolLen);

                                var nameId = snap.InternPooledUtf8V1WindowedLocked(window, s.Lease.FileLength, writer, nCache, rec.NameOffset, rec.NameLength);
                                snap.InternPooledContainerUtf8V1WindowedLocked(window, s.Lease.FileLength, writer, cCache, rec.ContainerOffset, rec.ContainerLength, out var dirId, out var leafId);
                                var uidBytes = rec.UniqueIdLength > 0
                                    ? window.GetSpanLocked(snap._mmf!, snap._windowSizeBytes, s.Lease.FileLength, (ulong)rec.UniqueIdOffset, (uint)rec.UniqueIdLength)
                                    : ReadOnlySpan<byte>.Empty;

                                string? customUniqueId = null;
                                if (!IsCanonicalUniqueIdUtf8(uidBytes, lastPrefixBytes, rec.PathID, pathIdUtf8Scratch))
                                {
                                    customUniqueId = uidBytes.Length > 0 ? Encoding.UTF8.GetString(uidBytes) : string.Empty;
                                }

                                writer.AddCanonicalRecordPreInterned(
                                    lastArenaOrigin,
                                    rec.PathID,
                                    (ClassIDType)rec.ClassID,
                                    rec.ByteStart,
                                    rec.ByteSize,
                                    nameId,
                                    dirId,
                                    leafId,
                                    customUniqueId: customUniqueId);
                                s.AddedCount++;
                            }
                        }
                    });

                    recOffset += read;
                }

                arena.CompleteIndexing();
                return state.AddedCount;
            }
            finally
            {
                ArrayPool<CachedPoolIdSlot>.Shared.Return(nameIdCache, clearArray: true);
                ArrayPool<CachedContainerIdSlot>.Shared.Return(containerIdCache, clearArray: true);
                ArrayPool<CompactAssetRecord>.Shared.Return(recordArray);
            }
        }

        private int ReadSectionChunkCore<T>(
            in ViewLease lease,
            long sectionOffset,
            int totalCount,
            int recordSize,
            int startIndex,
            Span<T> destination)
            where T : unmanaged
        {
            ArgumentOutOfRangeException.ThrowIfNegative(startIndex);
            if (startIndex >= totalCount || destination.IsEmpty)
            {
                return 0;
            }

            var toRead = Math.Min(destination.Length, totalCount - startIndex);
            var maxFit = int.MaxValue / recordSize;
            if (toRead > maxFit)
            {
                toRead = maxFit;
            }

            var byteOffset = sectionOffset + (long)startIndex * recordSize;
            var destBytes = MemoryMarshal.AsBytes(destination.Slice(0, toRead));
            if (!_isWindowed && lease.BasePtr != null)
            {
                new ReadOnlySpan<byte>(lease.BasePtr + byteOffset, destBytes.Length).CopyTo(destBytes);
                return toRead;
            }

            if (!MmapProjectIndexSidecar.ReadExactAt(lease.FileHandle!, byteOffset, destBytes))
            {
                throw new EndOfStreamException("Unexpected end of .idx sidecar while streaming section records.");
            }

            return toRead;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte* GetActivePointer(out long fileLength)
        {
            var current = Volatile.Read(ref _refState);
            if ((current & OwnerAliveBit) == 0)
            {
                throw new ObjectDisposedException(nameof(MmapProjectIndexSnapshot));
            }

            fileLength = _fileLength;
            return _basePtr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsCanonicalUniqueIdUtf8(
            ReadOnlySpan<byte> uidBytes,
            ReadOnlySpan<byte> prefixBytes,
            long pathId,
            Span<byte> pathIdUtf8Scratch)
        {
            if (uidBytes.Length <= prefixBytes.Length + 1 || uidBytes[prefixBytes.Length] != (byte)'#')
            {
                return false;
            }

            if (!pathId.TryFormat(pathIdUtf8Scratch, out var written, default, CultureInfo.InvariantCulture))
            {
                return false;
            }

            return uidBytes.Length == prefixBytes.Length + 1 + written
                && uidBytes.Slice(0, prefixBytes.Length).SequenceEqual(prefixBytes)
                && uidBytes.Slice(prefixBytes.Length + 1).SequenceEqual(pathIdUtf8Scratch.Slice(0, written));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ValidateSlice(int offset, int length, long poolLen)
        {
            if (offset < 0 || length < 0 || (long)offset > poolLen || (long)length > poolLen - offset)
            {
                throw new InvalidDataException("Corrupt string pool offset/length in .idx sidecar.");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ValidateSliceU64(ulong offset, uint length, long poolLen)
        {
            if (poolLen < 0 || offset > (ulong)poolLen || length > (ulong)poolLen - offset)
            {
                throw new InvalidDataException("Corrupt string pool offset/length in .idx sidecar.");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string DecodePooledString(
            byte* poolPtr,
            long poolLen,
            DecodedStringSlot[] cache,
            int offset,
            int length)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            ValidateSlice(offset, length, poolLen);
            var slotIndex = (int)(((uint)offset * 2654435761u) >> 21);
            ref var slot = ref cache[slotIndex];
            if (slot.Offset == offset && slot.Length == length && slot.Value != null)
            {
                return slot.Value;
            }

            var value = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(poolPtr + offset, length));
            slot.Offset = offset;
            slot.Length = length;
            slot.Value = value;
            return value;
        }

        private string DecodePooledStringWindowedLocked(
            MappedRangeWindow window,
            long fileLength,
            DecodedStringSlot[] cache,
            int slotShift,
            ulong offset,
            uint length,
            long poolLen)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            ValidateSliceU64(offset, length, poolLen);
            var slotIndex = (int)(((uint)offset * 2654435761u) >> slotShift);
            ref var slot = ref cache[slotIndex];
            if ((ulong)slot.Offset == offset && (uint)slot.Length == length && slot.Value != null)
            {
                return slot.Value;
            }

            var value = Encoding.UTF8.GetString(window.GetSpanLocked(_mmf!, _windowSizeBytes, fileLength, offset, length));
            slot.Offset = (int)offset;
            slot.Length = (int)length;
            slot.Value = value;
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int InternPooledUtf816384(
            in AssetIndexArena.ArenaWriteView writer,
            byte* poolPtr,
            long poolLen,
            CachedPoolIdSlot[] cache,
            int offset,
            int length)
        {
            if (length == 0)
            {
                return 0;
            }

            ValidateSlice(offset, length, poolLen);
            var slotIndex = (int)(((uint)offset * 2654435761u) >> 18);
            ref var slot = ref cache[slotIndex];
            if (slot.Offset == offset && slot.Length == length && slot.Valid)
            {
                return slot.StringId;
            }

            var id = writer.InternUtf8(new ReadOnlySpan<byte>(poolPtr + offset, length));
            slot.Offset = offset;
            slot.Length = length;
            slot.StringId = id;
            slot.Valid = true;
            return id;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void InternPooledContainerUtf816384(
            in AssetIndexArena.ArenaWriteView writer,
            byte* poolPtr,
            long poolLen,
            CachedContainerIdSlot[] cache,
            int offset,
            int length,
            out int dirId,
            out int leafId)
        {
            if (length == 0)
            {
                dirId = 0;
                leafId = 0;
                return;
            }

            ValidateSlice(offset, length, poolLen);
            var slotIndex = (int)(((uint)offset * 2654435761u) >> 18);
            ref var slot = ref cache[slotIndex];
            if (slot.Offset == offset && slot.Length == length && slot.Valid)
            {
                dirId = slot.DirId;
                leafId = slot.LeafId;
                return;
            }

            writer.SplitAndInternContainerUtf8(new ReadOnlySpan<byte>(poolPtr + offset, length), out dirId, out leafId);
            slot.Offset = offset;
            slot.Length = length;
            slot.DirId = dirId;
            slot.LeafId = leafId;
            slot.Valid = true;
        }

        private int InternPooledUtf8V1WindowedLocked(
            MappedRangeWindow window,
            long fileLength,
            in AssetIndexArena.ArenaWriteView writer,
            CachedPoolIdSlot[] cache,
            int offset,
            int length)
        {
            if (length == 0)
            {
                return 0;
            }

            ValidateSlice(offset, length, Header.StringPoolLength);
            var slotIndex = (int)(((uint)offset * 2654435761u) >> 18);
            ref var slot = ref cache[slotIndex];
            if (slot.Offset == offset && slot.Length == length && slot.Valid)
            {
                return slot.StringId;
            }

            var id = writer.InternUtf8(window.GetSpanLocked(_mmf!, _windowSizeBytes, fileLength, (ulong)offset, (uint)length));
            slot.Offset = offset;
            slot.Length = length;
            slot.StringId = id;
            slot.Valid = true;
            return id;
        }

        private void InternPooledContainerUtf8V1WindowedLocked(
            MappedRangeWindow window,
            long fileLength,
            in AssetIndexArena.ArenaWriteView writer,
            CachedContainerIdSlot[] cache,
            int offset,
            int length,
            out int dirId,
            out int leafId)
        {
            if (length == 0)
            {
                dirId = 0;
                leafId = 0;
                return;
            }

            ValidateSlice(offset, length, Header.StringPoolLength);
            var slotIndex = (int)(((uint)offset * 2654435761u) >> 18);
            ref var slot = ref cache[slotIndex];
            if (slot.Offset == offset && slot.Length == length && slot.Valid)
            {
                dirId = slot.DirId;
                leafId = slot.LeafId;
                return;
            }

            writer.SplitAndInternContainerUtf8(window.GetSpanLocked(_mmf!, _windowSizeBytes, fileLength, (ulong)offset, (uint)length), out dirId, out leafId);
            slot.Offset = offset;
            slot.Length = length;
            slot.DirId = dirId;
            slot.LeafId = leafId;
            slot.Valid = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ViewLease AcquireViewLease()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refState);
                if ((current & OwnerAliveBit) == 0)
                {
                    throw new ObjectDisposedException(nameof(MmapProjectIndexSnapshot));
                }

                if (Interlocked.CompareExchange(ref _refState, current + 1, current) == current)
                {
                    return new ViewLease(this, _basePtr, _fileLength, _fileStream?.SafeFileHandle);
                }
            }
        }

        private void ReleaseViewLease()
        {
            var remaining = Interlocked.Decrement(ref _refState);
            if (remaining == 0)
            {
                if (Volatile.Read(ref _finalizerRan) != 0)
                {
                    ReleaseUnderlyingResources(disposing: false);
                }

                lock (_disposeWaitLock)
                {
                    Monitor.PulseAll(_disposeWaitLock);
                }
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (!disposing)
            {
                Volatile.Write(ref _finalizerRan, 1);
            }

            var wonOwnership = false;
            while (true)
            {
                var current = Volatile.Read(ref _refState);
                if ((current & OwnerAliveBit) == 0)
                {
                    break;
                }

                if (Interlocked.CompareExchange(ref _refState, current & ~OwnerAliveBit, current) == current)
                {
                    wonOwnership = true;
                    break;
                }
            }

            if (disposing)
            {
                if (Volatile.Read(ref _refState) != 0)
                {
                    lock (_disposeWaitLock)
                    {
                        while (Volatile.Read(ref _refState) != 0)
                        {
                            Monitor.Wait(_disposeWaitLock);
                        }
                    }
                }

                if (wonOwnership)
                {
                    ReleaseUnderlyingResources(disposing: true);
                }
                else if (Volatile.Read(ref _releaseCompleted) == 0)
                {
                    lock (_disposeWaitLock)
                    {
                        while (Volatile.Read(ref _releaseCompleted) == 0)
                        {
                            Monitor.Wait(_disposeWaitLock);
                        }
                    }
                }
            }
            else if (wonOwnership && Volatile.Read(ref _refState) == 0)
            {
                ReleaseUnderlyingResources(disposing: false);
            }
        }

        private void ReleaseUnderlyingResources(bool disposing)
        {
            if (Interlocked.Exchange(ref _releaseStarted, 1) != 0)
            {
                return;
            }

            _basePtr = null;
            if (_ptrAcquired && _accessor != null)
            {
                try
                {
                    var handle = _accessor.SafeMemoryMappedViewHandle;
                    if (handle != null && !handle.IsClosed && !handle.IsInvalid)
                    {
                        handle.ReleasePointer();
                    }
                }
                catch
                {
                }

                _ptrAcquired = false;
            }

            _namePoolWindow?.Release(disposing);
            _pathPoolWindow?.Release(disposing);
            _metaPoolWindow?.Release(disposing);
            _pathSegmentsWindow?.Release(disposing);
            _dirNodesWindow?.Release(disposing);
            _customUniqueIdsWindow?.Release(disposing);

            if (disposing)
            {
                try { _accessor?.Dispose(); } catch { }
                _accessor = null;
                try { _mmf?.Dispose(); } catch { }
                _mmf = null;
                try { _fileStream?.Dispose(); } catch { }
                _fileStream = null;
            }

            Volatile.Write(ref _releaseCompleted, 1);
            if (disposing)
            {
                lock (_disposeWaitLock)
                {
                    Monitor.PulseAll(_disposeWaitLock);
                }
            }
        }

        private sealed unsafe class MappedRangeWindow : IDisposable
        {
            public readonly object Sync = new();
            private readonly long _sectionOffset;
            private readonly long _sectionLength;
            private MemoryMappedViewAccessor? _accessor;
            private byte* _basePtr;
            private long _startOffset;
            private long _mappedLength;
            private bool _ptrAcquired;

            public MappedRangeWindow(long sectionOffset, long sectionLength)
            {
                _sectionOffset = sectionOffset;
                _sectionLength = sectionLength;
            }

            public long MappedLength => Volatile.Read(ref _mappedLength);

            public void Dispose() => Release(disposing: true);

            public ReadOnlySpan<byte> GetSpanLocked(
                MemoryMappedFile mmf,
                long windowSizeBytes,
                long fileLength,
                ulong relativeOffset,
                uint length)
            {
                if (length == 0)
                {
                    return ReadOnlySpan<byte>.Empty;
                }

                if (_sectionLength < 0 || relativeOffset > (ulong)_sectionLength || length > (ulong)_sectionLength - relativeOffset)
                {
                    throw new InvalidDataException("Corrupt section offset/length in .idx sidecar.");
                }

                if (length > int.MaxValue)
                {
                    throw new InvalidDataException("Requested slice exceeds supported span length in .idx sidecar.");
                }

                long fileOffset = _sectionOffset + (long)relativeOffset;
                long endOffset = fileOffset + length;
                if (_accessor != null && _ptrAcquired && fileOffset >= _startOffset && endOffset <= _startOffset + _mappedLength)
                {
                    return new ReadOnlySpan<byte>(_basePtr + (fileOffset - _startOffset), (int)length);
                }

                ReleaseCore(disposing: true);

                long alignedStart = (fileOffset / MmapProjectIndexSidecar.AllocationGranularityBytes)
                    * MmapProjectIndexSidecar.AllocationGranularityBytes;
                long sectionEnd = Math.Min(fileLength, _sectionOffset + _sectionLength);
                long requiredLength = endOffset - alignedStart;
                long desiredLength = Math.Max(windowSizeBytes, requiredLength);
                long mapLength = Math.Min(desiredLength, sectionEnd - alignedStart);

                MemoryMappedViewAccessor? accessor = null;
                try
                {
                    accessor = mmf.CreateViewAccessor(alignedStart, mapLength, MemoryMappedFileAccess.Read);
                    byte* rawPtr = null;
                    accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref rawPtr);
                    _accessor = accessor;
                    _basePtr = rawPtr + accessor.PointerOffset;
                    _startOffset = alignedStart;
                    Volatile.Write(ref _mappedLength, mapLength);
                    _ptrAcquired = true;
                    return new ReadOnlySpan<byte>(_basePtr + (fileOffset - _startOffset), (int)length);
                }
                catch
                {
                    accessor?.Dispose();
                    throw;
                }
            }

            public void Release(bool disposing)
            {
                lock (Sync)
                {
                    ReleaseCore(disposing);
                }
            }

            private void ReleaseCore(bool disposing)
            {
                _basePtr = null;
                _startOffset = 0;
                Volatile.Write(ref _mappedLength, 0);

                if (_ptrAcquired && _accessor != null)
                {
                    try
                    {
                        var handle = _accessor.SafeMemoryMappedViewHandle;
                        if (handle != null && !handle.IsClosed && !handle.IsInvalid)
                        {
                            handle.ReleasePointer();
                        }
                    }
                    catch
                    {
                    }

                    _ptrAcquired = false;
                }

                if (disposing)
                {
                    try { _accessor?.Dispose(); } catch { }
                    _accessor = null;
                }
            }
        }

        private sealed class SliceReadState : IDisposable
        {
            public readonly AssetHandleOrigin[] Origins;
            public readonly byte[][] OriginPrefixUtf8;
            public readonly DecodedStringSlot[] NameCache;
            public readonly DecodedStringSlot[] ContainerCache;
            public readonly DecodedStringSlotU64[]? NameCacheU64;
            public readonly Dictionary<int, string>? DirStringCache;
            public readonly Dictionary<int, string>? LeafStringCache;
            public int CustomUidCursor;

            public SliceReadState(AssetHandleOrigin[] origins, byte[][] originPrefixUtf8, bool isV2)
            {
                Origins = origins;
                OriginPrefixUtf8 = originPrefixUtf8;
                NameCache = isV2 ? Array.Empty<DecodedStringSlot>() : ArrayPool<DecodedStringSlot>.Shared.Rent(2048);
                ContainerCache = isV2 ? Array.Empty<DecodedStringSlot>() : ArrayPool<DecodedStringSlot>.Shared.Rent(2048);
                if (isV2)
                {
                    NameCacheU64 = ArrayPool<DecodedStringSlotU64>.Shared.Rent(4096);
                    DirStringCache = new Dictionary<int, string>();
                    LeafStringCache = new Dictionary<int, string>();
                }
            }

            public void Dispose()
            {
                if (NameCache.Length > 0)
                {
                    ArrayPool<DecodedStringSlot>.Shared.Return(NameCache, clearArray: true);
                }

                if (ContainerCache.Length > 0)
                {
                    ArrayPool<DecodedStringSlot>.Shared.Return(ContainerCache, clearArray: true);
                }

                if (NameCacheU64 != null)
                {
                    ArrayPool<DecodedStringSlotU64>.Shared.Return(NameCacheU64, clearArray: true);
                }
            }
        }

        private sealed class DirectPopulateState
        {
            public readonly nint RecordPtr;
            public readonly nint PoolPtr;
            public readonly long PoolLen;
            public readonly AssetHandleOrigin[] Origins;
            public readonly byte[][] OriginPrefixUtf8;
            public readonly bool[] SourceMissingPath;
            public readonly SourceOriginRecord?[] ArenaOrigins;
            public readonly CachedPoolIdSlot[] NameCache;
            public readonly CachedContainerIdSlot[] ContainerCache;
            public SourceOriginRecord? EmptyOrigin;
            public bool HasMissingPaths;
            public int Start;
            public int End;

            public DirectPopulateState(
                nint recordPtr,
                nint poolPtr,
                long poolLen,
                AssetHandleOrigin[] origins,
                byte[][] originPrefixUtf8,
                bool[] sourceMissingPath,
                SourceOriginRecord?[] arenaOrigins,
                CachedPoolIdSlot[] nameCache,
                CachedContainerIdSlot[] containerCache)
            {
                RecordPtr = recordPtr;
                PoolPtr = poolPtr;
                PoolLen = poolLen;
                Origins = origins;
                OriginPrefixUtf8 = originPrefixUtf8;
                SourceMissingPath = sourceMissingPath;
                ArenaOrigins = arenaOrigins;
                NameCache = nameCache;
                ContainerCache = containerCache;
            }
        }

        private sealed class FilteredPopulateState
        {
            public readonly nint RecordPtr;
            public readonly nint PoolPtr;
            public readonly long PoolLen;
            public readonly AssetHandleOrigin[] Origins;
            public readonly byte[][] OriginPrefixUtf8;
            public readonly bool[] SourceAllowed;
            public readonly SourceOriginRecord?[] ArenaOrigins;
            public readonly CachedPoolIdSlot[] NameCache;
            public readonly CachedContainerIdSlot[] ContainerCache;
            public int Start;
            public int End;
            public int AddedCount;

            public FilteredPopulateState(
                nint recordPtr,
                nint poolPtr,
                long poolLen,
                AssetHandleOrigin[] origins,
                byte[][] originPrefixUtf8,
                bool[] sourceAllowed,
                SourceOriginRecord?[] arenaOrigins,
                CachedPoolIdSlot[] nameCache,
                CachedContainerIdSlot[] containerCache)
            {
                RecordPtr = recordPtr;
                PoolPtr = poolPtr;
                PoolLen = poolLen;
                Origins = origins;
                OriginPrefixUtf8 = originPrefixUtf8;
                SourceAllowed = sourceAllowed;
                ArenaOrigins = arenaOrigins;
                NameCache = nameCache;
                ContainerCache = containerCache;
            }
        }

        private sealed class WindowedPopulateState : IDisposable
        {
            public readonly ViewLease Lease;
            public readonly CompactAssetRecord[] Records;
            public readonly AssetHandleOrigin[] Origins;
            public readonly byte[][] OriginPrefixUtf8;
            public readonly bool[]? SourceMissingPath;
            public readonly bool[]? SourceAllowed;
            public readonly SourceOriginRecord?[] ArenaOrigins;
            public readonly CachedPoolIdSlot[] NameCache;
            public readonly CachedContainerIdSlot[] ContainerCache;
            public SourceOriginRecord? EmptyOrigin;
            public bool HasMissingPaths;
            public int ReadCount;
            public int AddedCount;

            public WindowedPopulateState(
                ViewLease lease,
                CompactAssetRecord[] records,
                AssetHandleOrigin[] origins,
                byte[][] originPrefixUtf8,
                bool[]? sourceMissingPath,
                bool[]? sourceAllowed,
                SourceOriginRecord?[] arenaOrigins,
                CachedPoolIdSlot[] nameCache,
                CachedContainerIdSlot[] containerCache)
            {
                Lease = lease;
                Records = records;
                Origins = origins;
                OriginPrefixUtf8 = originPrefixUtf8;
                SourceMissingPath = sourceMissingPath;
                SourceAllowed = sourceAllowed;
                ArenaOrigins = arenaOrigins;
                NameCache = nameCache;
                ContainerCache = containerCache;
            }

            // Lease is a borrowed copy whose refcount is owned by the caller's using scope.
            public void Dispose()
            {
            }
        }

        private sealed class V2PopulateState : IDisposable
        {
            public readonly ViewLease Lease;
            public readonly CompactAssetRecordV2[] Records;
            public readonly AssetHandleOrigin[] Origins;
            public readonly bool[] SourceMissingPath;
            public readonly bool[]? SourceAllowed;
            public readonly SourceOriginRecord?[] ArenaOrigins;
            public readonly CachedPoolIdSlotU64[] NameCache;
            public readonly Dictionary<int, int> DirIdMap;
            public readonly Dictionary<int, int> LeafIdMap;
            public SourceOriginRecord? EmptyOrigin;
            public bool HasMissingPaths;
            public int StartRecordIndex;
            public int ReadCount;
            public int AddedCount;
            public int CustomUidCursor;

            public V2PopulateState(
                ViewLease lease,
                CompactAssetRecordV2[] records,
                AssetHandleOrigin[] origins,
                bool[] sourceMissingPath,
                bool[]? sourceAllowed,
                SourceOriginRecord?[] arenaOrigins,
                CachedPoolIdSlotU64[] nameCache,
                Dictionary<int, int> dirIdMap,
                Dictionary<int, int> leafIdMap)
            {
                Lease = lease;
                Records = records;
                Origins = origins;
                SourceMissingPath = sourceMissingPath;
                SourceAllowed = sourceAllowed;
                ArenaOrigins = arenaOrigins;
                NameCache = nameCache;
                DirIdMap = dirIdMap;
                LeafIdMap = leafIdMap;
            }

            // Lease is a borrowed copy whose refcount is owned by the caller's using scope.
            public void Dispose()
            {
            }
        }

        private readonly struct ViewLease : IDisposable
        {
            private readonly MmapProjectIndexSnapshot? _owner;
            public readonly byte* BasePtr;
            public readonly long FileLength;
            public readonly SafeFileHandle? FileHandle;

            public ViewLease(MmapProjectIndexSnapshot owner, byte* basePtr, long fileLength, SafeFileHandle? fileHandle)
            {
                _owner = owner;
                BasePtr = basePtr;
                FileLength = fileLength;
                FileHandle = fileHandle;
            }

            public void Dispose()
            {
                _owner?.ReleaseViewLease();
            }
        }

        private struct CachedPoolIdSlot
        {
            public int Offset;
            public int Length;
            public int StringId;
            public bool Valid;
        }

        private struct CachedPoolIdSlotU64
        {
            public ulong Offset;
            public uint Length;
            public int StringId;
            public bool Valid;
        }

        private struct CachedContainerIdSlot
        {
            public int Offset;
            public int Length;
            public int DirId;
            public int LeafId;
            public bool Valid;
        }

        private struct DecodedStringSlot
        {
            public int Offset;
            public int Length;
            public string? Value;
        }

        private readonly struct DirSegmentSlice
        {
            public readonly ulong Offset;
            public readonly uint Length;
            public readonly byte Separator;

            public DirSegmentSlice(ulong offset, uint length, byte separator)
            {
                Offset = offset;
                Length = length;
                Separator = separator;
            }
        }

        private struct DecodedStringSlotU64
        {
            public ulong Offset;
            public uint Length;
            public string? Value;
        }
    }

    /// <summary>
    /// Streams FormatVersion 2 <c>.idx</c> sidecar files directly to disk without materializing the full
    /// project asset list in memory. Asset records are persisted sequentially in caller-supplied order.
    /// </summary>
    internal sealed class MmapSidecarStreamingWriter : IDisposable
    {
        private readonly string _stagedPath;
        private readonly string _signatureHash;
        private readonly int _schemaVersion;
        private readonly long _lastIndexedUtcTicks;
        private readonly long _commitGeneration;
        private readonly bool _recordsOrderedByUniqueId;

        private FileStream? _mainStream;
        private byte[] _recordWriteBuffer;
        private int _recordBufferCount;
        private int _recordFlushedCount;
        private int _recordCount;
        private bool _recordsFlushed;

        private readonly List<RegisteredSource> _sources = new();
        private readonly BufferedOrSpillPoolWriter _metaPool;
        private readonly StreamingUtf8NameDedupWriter _namePool;
        private readonly Utf8SegmentDagBuilder _pathDag;
        private readonly BufferedOrSpillPoolWriter _customUidTable;
        private int _customUniqueIdCount;

        private readonly int _signatureOffset;
        private readonly int _signatureLength;
        private readonly ulong _signatureHash64;

        private bool _completed;
        private bool _disposed;

        private MmapSidecarStreamingWriter(
            string stagedPath,
            string signatureHash,
            int schemaVersion,
            long lastIndexedUtcTicks,
            long commitGeneration,
            bool recordsOrderedByUniqueId)
        {
            _stagedPath = stagedPath;
            _signatureHash = signatureHash ?? string.Empty;
            _schemaVersion = schemaVersion;
            _lastIndexedUtcTicks = lastIndexedUtcTicks;
            _commitGeneration = commitGeneration;
            _recordsOrderedByUniqueId = recordsOrderedByUniqueId;

            var dir = Path.GetDirectoryName(stagedPath);
            MmapProjectIndexSidecar.RegisterActiveStagedPath(stagedPath);
            try
            {
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                _mainStream = new FileStream(stagedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, bufferSize: 0, FileOptions.SequentialScan);
                _recordWriteBuffer = ArrayPool<byte>.Shared.Rent(MmapProjectIndexSidecar.RecordStreamBatchCount * MmapProjectIndexSidecar.AssetRecordV2Size);
                _metaPool = new BufferedOrSpillPoolWriter(stagedPath + ".meta.tmp", 256 * 1024);
                _namePool = new StreamingUtf8NameDedupWriter(stagedPath + ".names.tmp", 1024 * 1024);
                _pathDag = new Utf8SegmentDagBuilder(stagedPath + ".paths.tmp", 512 * 1024);
                _customUidTable = new BufferedOrSpillPoolWriter(stagedPath + ".uids.tmp", 64 * 1024);

                var maxSigBytes = Encoding.UTF8.GetMaxByteCount(_signatureHash.Length);
                byte[]? rentedSig = null;
                Span<byte> sigBuf = maxSigBytes <= 256
                    ? stackalloc byte[256]
                    : (rentedSig = ArrayPool<byte>.Shared.Rent(maxSigBytes));
                try
                {
                    var sigLen = Encoding.UTF8.GetBytes(_signatureHash.AsSpan(), sigBuf);
                    var sigSpan = sigBuf.Slice(0, sigLen);
                    _signatureHash64 = MmapProjectIndexSidecar.ComputeXxHash64(sigSpan);
                    var sigOffset = _metaPool.Append(sigSpan);
                    if (sigOffset > int.MaxValue || sigLen > int.MaxValue)
                    {
                        throw new InvalidDataException("Signature metadata exceeds supported header bounds.");
                    }

                    _signatureOffset = (int)sigOffset;
                    _signatureLength = sigLen;
                }
                finally
                {
                    if (rentedSig != null)
                    {
                        ArrayPool<byte>.Shared.Return(rentedSig);
                    }
                }
            }
            catch
            {
                try { _mainStream?.Dispose(); } catch { }
                _mainStream = null;
                _metaPool?.Dispose();
                _namePool?.Dispose();
                _pathDag?.Dispose();
                _customUidTable?.Dispose();
                if (_recordWriteBuffer != null && _recordWriteBuffer.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(_recordWriteBuffer);
                    _recordWriteBuffer = Array.Empty<byte>();
                }

                MmapProjectIndexSidecar.TryDeleteFileQuietly(stagedPath);
                MmapProjectIndexSidecar.UnregisterActiveStagedPath(stagedPath);
                throw;
            }
        }

        public static MmapSidecarStreamingWriter Begin(
            string stagedPath,
            string folderPath,
            string signatureHash,
            int schemaVersion,
            long lastIndexedUtcTicks,
            long commitGeneration = 0)
        {
            _ = folderPath;
            return BeginCore(
                stagedPath,
                signatureHash,
                schemaVersion,
                lastIndexedUtcTicks,
                commitGeneration,
                recordsOrderedByUniqueId: false);
        }

        internal static MmapSidecarStreamingWriter BeginCore(
            string stagedPath,
            string signatureHash,
            int schemaVersion,
            long lastIndexedUtcTicks,
            long commitGeneration,
            bool recordsOrderedByUniqueId)
        {
            if (string.IsNullOrWhiteSpace(stagedPath))
            {
                throw new ArgumentException("Staged sidecar path must not be empty.", nameof(stagedPath));
            }

            return new MmapSidecarStreamingWriter(
                stagedPath,
                signatureHash ?? string.Empty,
                schemaVersion,
                lastIndexedUtcTicks,
                commitGeneration,
                recordsOrderedByUniqueId);
        }

        public int RegisterSourceFile(string serializedFileName, string originalPath, string uniqueIdPrefix)
        {
            EnsureActive();
            var normSfn = serializedFileName ?? string.Empty;
            var normOrig = originalPath ?? string.Empty;
            var canonicalOrigin = AssetHandleOrigin.Intern(normSfn, normOrig);
            var canonicalPrefix = canonicalOrigin.UniqueIdPrefix;
            var hasCustomPrefix = !string.IsNullOrEmpty(uniqueIdPrefix)
                && !string.Equals(uniqueIdPrefix, canonicalPrefix, StringComparison.Ordinal);

            var sfnSlice = AppendStringToMetaPool(normSfn);
            var origSlice = AppendStringToMetaPool(normOrig);
            var customPrefixSlice = hasCustomPrefix
                ? AppendStringToMetaPool(uniqueIdPrefix)
                : (Offset: 0UL, Length: 0U);

            var effectivePrefix = hasCustomPrefix ? uniqueIdPrefix : canonicalPrefix;
            var index = _sources.Count;
            _sources.Add(new RegisteredSource(
                new CompactSourceFileRecordV2(
                    sfnSlice.Offset,
                    sfnSlice.Length,
                    origSlice.Offset,
                    origSlice.Length,
                    customPrefixSlice.Offset,
                    customPrefixSlice.Length),
                Encoding.UTF8.GetBytes(canonicalPrefix),
                hasCustomPrefix ? Encoding.UTF8.GetBytes(effectivePrefix) : Array.Empty<byte>(),
                hasCustomPrefix));
            return index;
        }

        public void AddAsset(
            int sourceIndex,
            long pathId,
            int typeId,
            long byteStart,
            long byteSize,
            ReadOnlySpan<char> name,
            ReadOnlySpan<char> container,
            ReadOnlySpan<char> explicitUniqueId)
        {
            EnsureActive();
            if ((uint)sourceIndex >= (uint)_sources.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(sourceIndex), sourceIndex, "Source file index must be registered before adding assets.");
            }

            byte[]? rentedName = null;
            byte[]? rentedCont = null;
            byte[]? rentedUid = null;
            Span<byte> nameStack = stackalloc byte[256];
            Span<byte> contStack = stackalloc byte[512];
            Span<byte> uidStack = stackalloc byte[256];
            try
            {
                scoped ReadOnlySpan<byte> nameUtf8 = ReadOnlySpan<byte>.Empty;
                if (!name.IsEmpty)
                {
                    var maxName = Encoding.UTF8.GetMaxByteCount(name.Length);
                    if (maxName <= nameStack.Length)
                    {
                        nameUtf8 = nameStack.Slice(0, Encoding.UTF8.GetBytes(name, nameStack));
                    }
                    else
                    {
                        rentedName = ArrayPool<byte>.Shared.Rent(maxName);
                        nameUtf8 = rentedName.AsSpan(0, Encoding.UTF8.GetBytes(name, rentedName));
                    }
                }

                scoped ReadOnlySpan<byte> contUtf8 = ReadOnlySpan<byte>.Empty;
                if (!container.IsEmpty)
                {
                    var maxCont = Encoding.UTF8.GetMaxByteCount(container.Length);
                    if (maxCont <= contStack.Length)
                    {
                        contUtf8 = contStack.Slice(0, Encoding.UTF8.GetBytes(container, contStack));
                    }
                    else
                    {
                        rentedCont = ArrayPool<byte>.Shared.Rent(maxCont);
                        contUtf8 = rentedCont.AsSpan(0, Encoding.UTF8.GetBytes(container, rentedCont));
                    }
                }

                scoped ReadOnlySpan<byte> uidUtf8 = ReadOnlySpan<byte>.Empty;
                if (!explicitUniqueId.IsEmpty)
                {
                    var maxUid = Encoding.UTF8.GetMaxByteCount(explicitUniqueId.Length);
                    if (maxUid <= uidStack.Length)
                    {
                        uidUtf8 = uidStack.Slice(0, Encoding.UTF8.GetBytes(explicitUniqueId, uidStack));
                    }
                    else
                    {
                        rentedUid = ArrayPool<byte>.Shared.Rent(maxUid);
                        uidUtf8 = rentedUid.AsSpan(0, Encoding.UTF8.GetBytes(explicitUniqueId, rentedUid));
                    }
                }

                AddAssetUtf8(sourceIndex, pathId, typeId, byteStart, byteSize, nameUtf8, contUtf8, uidUtf8);
            }
            finally
            {
                if (rentedName != null) ArrayPool<byte>.Shared.Return(rentedName);
                if (rentedCont != null) ArrayPool<byte>.Shared.Return(rentedCont);
                if (rentedUid != null) ArrayPool<byte>.Shared.Return(rentedUid);
            }
        }

        internal void AddAssetUtf8(
            int sourceIndex,
            long pathId,
            int typeId,
            long byteStart,
            long byteSize,
            scoped ReadOnlySpan<byte> nameUtf8,
            scoped ReadOnlySpan<byte> containerUtf8,
            scoped ReadOnlySpan<byte> explicitUniqueIdUtf8)
        {
            EnsureActive();
            var source = _sources[sourceIndex];
            var (nameOffset, nameLength) = _namePool.AddOrGet(nameUtf8);
            _pathDag.SplitAndInternContainerUtf8(containerUtf8, out var dirNodeId, out var leafSegId);

            uint flags = 0;
            if (!explicitUniqueIdUtf8.IsEmpty)
            {
                Span<byte> pathIdScratch = stackalloc byte[32];
                if (!MmapProjectIndexSnapshot.IsCanonicalUniqueIdUtf8(explicitUniqueIdUtf8, source.CanonicalPrefixUtf8, pathId, pathIdScratch))
                {
                    AppendCustomUniqueId(explicitUniqueIdUtf8);
                    flags |= MmapAssetRecordV2Flags.HasCustomUniqueId;
                }
            }
            else if (source.HasCustomPrefix)
            {
                if (TryAppendCustomUniqueIdFromPrefix(source, pathId))
                {
                    flags |= MmapAssetRecordV2Flags.HasCustomUniqueId;
                }
            }

            AppendRecord(new CompactAssetRecordV2(
                pathId: pathId,
                byteStart: byteStart,
                byteSize: byteSize,
                sourceFileIndex: sourceIndex,
                classId: typeId,
                nameOffset: nameOffset,
                nameLength: nameLength,
                flags: flags,
                containerDirNodeId: dirNodeId,
                containerLeafSegmentId: leafSegId));
        }

        internal void AddAssetPreSplitUtf8(
            int sourceIndex,
            long pathId,
            int typeId,
            long byteStart,
            long byteSize,
            ulong nameOffset,
            uint nameLength,
            int dirNodeId,
            int leafSegId,
            ReadOnlySpan<byte> explicitUniqueIdUtf8)
        {
            EnsureActive();
            var source = _sources[sourceIndex];
            uint flags = 0;
            if (!explicitUniqueIdUtf8.IsEmpty)
            {
                Span<byte> pathIdScratch = stackalloc byte[32];
                if (!MmapProjectIndexSnapshot.IsCanonicalUniqueIdUtf8(explicitUniqueIdUtf8, source.CanonicalPrefixUtf8, pathId, pathIdScratch))
                {
                    AppendCustomUniqueId(explicitUniqueIdUtf8);
                    flags |= MmapAssetRecordV2Flags.HasCustomUniqueId;
                }
            }
            else if (source.HasCustomPrefix)
            {
                if (TryAppendCustomUniqueIdFromPrefix(source, pathId))
                {
                    flags |= MmapAssetRecordV2Flags.HasCustomUniqueId;
                }
            }

            AppendRecord(new CompactAssetRecordV2(
                pathId: pathId,
                byteStart: byteStart,
                byteSize: byteSize,
                sourceFileIndex: sourceIndex,
                classId: typeId,
                nameOffset: nameOffset,
                nameLength: nameLength,
                flags: flags,
                containerDirNodeId: dirNodeId,
                containerLeafSegmentId: leafSegId));
        }

        private bool TryAppendCustomUniqueIdFromPrefix(in RegisteredSource source, long pathId)
        {
            Span<byte> pathIdScratch = stackalloc byte[32];
            if (!pathId.TryFormat(pathIdScratch, out var numLen, default, CultureInfo.InvariantCulture))
            {
                return false;
            }

            var totalLen = source.EffectivePrefixUtf8.Length + 1 + numLen;
            byte[]? rented = null;
            Span<byte> uidBuf = totalLen <= 256 ? stackalloc byte[256] : (rented = ArrayPool<byte>.Shared.Rent(totalLen));
            try
            {
                source.EffectivePrefixUtf8.CopyTo(uidBuf);
                uidBuf[source.EffectivePrefixUtf8.Length] = (byte)'#';
                pathIdScratch.Slice(0, numLen).CopyTo(uidBuf.Slice(source.EffectivePrefixUtf8.Length + 1));
                AppendCustomUniqueId(uidBuf.Slice(0, totalLen));
                return true;
            }
            finally
            {
                if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            }
        }

        internal (ulong Offset, uint Length) AddOrGetNameUtf8(ReadOnlySpan<byte> nameUtf8) => _namePool.AddOrGet(nameUtf8);
        internal int AddOrGetDirPathUtf8(ReadOnlySpan<byte> dirUtf8) => _pathDag.GetOrAddPathUtf8(dirUtf8);
        internal int AddOrGetPathSegmentUtf8(ReadOnlySpan<byte> segmentUtf8) => _pathDag.GetOrAddSegmentUtf8(segmentUtf8);

        public bool TryComplete(out string? error)
        {
            return TryComplete(beforeValidateHook: null, out error);
        }

        internal bool TryComplete(Action<string>? beforeValidateHook, out string? error)
        {
            error = null;
            if (_disposed || _mainStream == null)
            {
                error = "Streaming sidecar writer has already been disposed.";
                return false;
            }

            if (_completed)
            {
                return true;
            }

            byte[]? copyBuffer = null;
            try
            {
                var fileHandle = _mainStream.SafeFileHandle;
                if (_metaPool.Length > long.MaxValue
                    || _namePool.PoolLength > long.MaxValue
                    || _pathDag.PoolLength > long.MaxValue)
                {
                    error = "Sidecar pool length exceeds signed 64-bit file offset range.";
                    return false;
                }

                long recordsOffset;
                long recordsLength;
                long sourceFilesOffset;
                long sourceFilesLength;
                long pathSegmentsOffset;
                long pathSegmentsLength;
                long dirNodesOffset;
                long dirNodesLength;
                long customIdsOffset;
                long customIdsLength;
                long metaPoolOffset;
                long metaPoolLength;
                long namePoolOffset;
                long namePoolLength;
                long pathPoolOffset;
                long pathPoolLength;
                long totalFileBytes;
                checked
                {
                    recordsOffset = MmapProjectIndexSidecar.HeaderV2Size;
                    recordsLength = (long)_recordCount * MmapProjectIndexSidecar.AssetRecordV2Size;
                    sourceFilesOffset = recordsOffset + recordsLength;
                    sourceFilesLength = (long)_sources.Count * MmapProjectIndexSidecar.SourceRecordV2Size;
                    pathSegmentsOffset = sourceFilesOffset + sourceFilesLength;
                    pathSegmentsLength = (long)_pathDag.SegmentCount * MmapProjectIndexSidecar.PathSegmentRecordV2Size;
                    dirNodesOffset = pathSegmentsOffset + pathSegmentsLength;
                    dirNodesLength = (long)_pathDag.DirNodeCount * MmapProjectIndexSidecar.DirNodeRecordV2Size;
                    customIdsOffset = dirNodesOffset + dirNodesLength;
                    customIdsLength = (long)_customUniqueIdCount * MmapProjectIndexSidecar.CustomUniqueIdRecordV2Size;
                    metaPoolOffset = customIdsOffset + customIdsLength;
                    metaPoolLength = (long)_metaPool.Length;
                    namePoolOffset = metaPoolOffset + metaPoolLength;
                    namePoolLength = (long)_namePool.PoolLength;
                    pathPoolOffset = namePoolOffset + namePoolLength;
                    pathPoolLength = (long)_pathDag.PoolLength;
                    totalFileBytes = pathPoolOffset + pathPoolLength;
                }

                uint headerFlags = _recordsOrderedByUniqueId ? MmapHeaderV2Flags.RecordsOrderedByUniqueId : 0u;
                var provisionalHeader = new MmapIndexHeaderV2(
                    magic: MmapProjectIndexSidecar.MagicValue,
                    formatVersion: MmapProjectIndexSidecar.CurrentFormatVersion,
                    schemaVersion: _schemaVersion,
                    payloadChecksum: 0UL,
                    recordCount: _recordCount,
                    sourceFileCount: _sources.Count,
                    sourceFilesOffset: sourceFilesOffset,
                    sourceFilesLength: sourceFilesLength,
                    recordsOffset: recordsOffset,
                    recordsLength: recordsLength,
                    namePoolOffset: namePoolOffset,
                    namePoolLength: namePoolLength,
                    signatureOffset: _signatureOffset,
                    signatureLength: _signatureLength,
                    signatureHash64: _signatureHash64,
                    totalFileBytes: totalFileBytes,
                    commitGeneration: _commitGeneration,
                    metaPoolOffset: metaPoolOffset,
                    metaPoolLength: metaPoolLength,
                    pathSegmentPoolOffset: pathPoolOffset,
                    pathSegmentPoolLength: pathPoolLength,
                    pathSegmentCount: _pathDag.SegmentCount,
                    dirNodeCount: _pathDag.DirNodeCount,
                    pathSegmentsOffset: pathSegmentsOffset,
                    pathSegmentsLength: pathSegmentsLength,
                    dirNodesOffset: dirNodesOffset,
                    dirNodesLength: dirNodesLength,
                    customUniqueIdCount: _customUniqueIdCount,
                    headerFlags: headerFlags,
                    customUniqueIdsOffset: customIdsOffset,
                    customUniqueIdsLength: customIdsLength,
                    lastIndexedUtcTicks: _lastIndexedUtcTicks);

                Span<byte> headerBytes = stackalloc byte[MmapProjectIndexSidecar.HeaderV2Size];
                MemoryMarshal.Write(headerBytes, in provisionalHeader);

                var allInMemory = !_recordsFlushed
                    && !_customUidTable.HasSpilled
                    && !_metaPool.HasSpilled
                    && !_namePool.HasSpilled
                    && !_pathDag.HasSpilled;

                ulong checksum;
                if (allInMemory)
                {
                    var seed = MmapProjectIndexSidecar.ComputeXxHash64(headerBytes.Slice(0, 16), 0x9E3779B97F4A7C15UL);
                    var hasher = new MmapProjectIndexSidecar.IncrementalXxHash64(seed);
                    if (headerBytes.Length > 24)
                    {
                        hasher.Append(headerBytes.Slice(24));
                    }

                    if (_recordBufferCount > 0)
                    {
                        var recSpan = _recordWriteBuffer.AsSpan(0, _recordBufferCount * MmapProjectIndexSidecar.AssetRecordV2Size);
                        hasher.Append(recSpan);
                        RandomAccess.Write(fileHandle, recSpan, recordsOffset);
                    }

                    WriteSourcesAndDag(fileHandle, sourceFilesOffset, pathSegmentsOffset, dirNodesOffset, ref hasher);
                    _customUidTable.WriteTo(fileHandle, customIdsOffset, ref hasher);
                    _metaPool.WriteTo(fileHandle, metaPoolOffset, ref hasher);
                    _namePool.WriteTo(fileHandle, namePoolOffset, ref hasher);
                    _pathDag.WritePoolTo(fileHandle, pathPoolOffset, ref hasher);
                    checksum = hasher.FinalizeHash();
                }
                else
                {
                    FlushRecordBuffer();
                    copyBuffer = ArrayPool<byte>.Shared.Rent(MmapProjectIndexSidecar.GetAdaptiveCopyBufferSize(totalFileBytes));
                    WriteSourcesAndDagNoHash(fileHandle, sourceFilesOffset, pathSegmentsOffset, dirNodesOffset);
                    _customUidTable.CopyTo(fileHandle, customIdsOffset, copyBuffer);
                    _metaPool.CopyTo(fileHandle, metaPoolOffset, copyBuffer);
                    _namePool.CopyTo(fileHandle, namePoolOffset, copyBuffer);
                    _pathDag.CopyPoolTo(fileHandle, pathPoolOffset, copyBuffer);

                    if (RandomAccess.GetLength(fileHandle) != totalFileBytes)
                    {
                        error = $"Staged sidecar length mismatch: expected {totalFileBytes} bytes, found {RandomAccess.GetLength(fileHandle)}.";
                        return false;
                    }

                    var seed = MmapProjectIndexSidecar.ComputeXxHash64(headerBytes.Slice(0, 16), 0x9E3779B97F4A7C15UL);
                    var hasher = new MmapProjectIndexSidecar.IncrementalXxHash64(seed);
                    if (headerBytes.Length > 24)
                    {
                        hasher.Append(headerBytes.Slice(24));
                    }

                    long readOffset = MmapProjectIndexSidecar.HeaderV2Size;
                    long remaining = totalFileBytes - MmapProjectIndexSidecar.HeaderV2Size;
                    while (remaining > 0)
                    {
                        var toRead = (int)Math.Min(copyBuffer.Length, remaining);
                        var read = RandomAccess.Read(fileHandle, copyBuffer.AsSpan(0, toRead), readOffset);
                        if (read <= 0)
                        {
                            error = "Unexpected end of staged sidecar while computing checksum.";
                            return false;
                        }

                        hasher.Append(copyBuffer.AsSpan(0, read));
                        readOffset += read;
                        remaining -= read;
                    }

                    checksum = hasher.FinalizeHash();
                }

                var finalHeader = new MmapIndexHeaderV2(
                    magic: MmapProjectIndexSidecar.MagicValue,
                    formatVersion: MmapProjectIndexSidecar.CurrentFormatVersion,
                    schemaVersion: _schemaVersion,
                    payloadChecksum: checksum,
                    recordCount: _recordCount,
                    sourceFileCount: _sources.Count,
                    sourceFilesOffset: sourceFilesOffset,
                    sourceFilesLength: sourceFilesLength,
                    recordsOffset: recordsOffset,
                    recordsLength: recordsLength,
                    namePoolOffset: namePoolOffset,
                    namePoolLength: namePoolLength,
                    signatureOffset: _signatureOffset,
                    signatureLength: _signatureLength,
                    signatureHash64: _signatureHash64,
                    totalFileBytes: totalFileBytes,
                    commitGeneration: _commitGeneration,
                    metaPoolOffset: metaPoolOffset,
                    metaPoolLength: metaPoolLength,
                    pathSegmentPoolOffset: pathPoolOffset,
                    pathSegmentPoolLength: pathPoolLength,
                    pathSegmentCount: _pathDag.SegmentCount,
                    dirNodeCount: _pathDag.DirNodeCount,
                    pathSegmentsOffset: pathSegmentsOffset,
                    pathSegmentsLength: pathSegmentsLength,
                    dirNodesOffset: dirNodesOffset,
                    dirNodesLength: dirNodesLength,
                    customUniqueIdCount: _customUniqueIdCount,
                    headerFlags: headerFlags,
                    customUniqueIdsOffset: customIdsOffset,
                    customUniqueIdsLength: customIdsLength,
                    lastIndexedUtcTicks: _lastIndexedUtcTicks);

                MemoryMarshal.Write(headerBytes, in finalHeader);
                RandomAccess.Write(fileHandle, headerBytes, 0);
                if (RandomAccess.GetLength(fileHandle) != totalFileBytes)
                {
                    error = "Staged sidecar length changed unexpectedly after writing header.";
                    return false;
                }

                _mainStream.Flush(flushToDisk: true);
                _mainStream.Dispose();
                _mainStream = null;

                if (beforeValidateHook != null)
                {
                    beforeValidateHook(_stagedPath);
                    if (!MmapProjectIndexSidecar.ValidateFileImage(_stagedPath, _signatureHash, _schemaVersion, out _))
                    {
                        error = $"Staged mmap .idx sidecar failed pre-publish validation: '{_stagedPath}'";
                        MmapProjectIndexSidecar.TryDeleteFileQuietly(_stagedPath);
                        return false;
                    }
                }
                else if (!MmapProjectIndexSidecar.ValidateHeaderV2Layout(in finalHeader, totalFileBytes, _signatureHash, _schemaVersion, expectedCommitGeneration: null))
                {
                    error = $"Staged mmap .idx sidecar failed header layout validation: '{_stagedPath}'";
                    MmapProjectIndexSidecar.TryDeleteFileQuietly(_stagedPath);
                    return false;
                }

                _completed = true;
                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to complete staged mmap .idx sidecar '{_stagedPath}': {ex.Message}";
                Logger.Warning(error);
                return false;
            }
            finally
            {
                if (copyBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(copyBuffer);
                }

                CleanupSpillResources();
            }
        }

        private void WriteSourcesAndDag(
            SafeFileHandle fileHandle,
            long sourceFilesOffset,
            long pathSegmentsOffset,
            long dirNodesOffset,
            ref MmapProjectIndexSidecar.IncrementalXxHash64 hasher)
        {
            if (_sources.Count > 0)
            {
                var batchLen = Math.Min(_sources.Count, 4096);
                var sourceBuf = ArrayPool<CompactSourceFileRecordV2>.Shared.Rent(batchLen);
                try
                {
                    var written = 0;
                    while (written < _sources.Count)
                    {
                        var take = Math.Min(batchLen, _sources.Count - written);
                        for (var i = 0; i < take; i++)
                        {
                            sourceBuf[i] = _sources[written + i].Record;
                        }

                        var span = MemoryMarshal.AsBytes(sourceBuf.AsSpan(0, take));
                        hasher.Append(span);
                        RandomAccess.Write(fileHandle, span, sourceFilesOffset + (long)written * MmapProjectIndexSidecar.SourceRecordV2Size);
                        written += take;
                    }
                }
                finally
                {
                    ArrayPool<CompactSourceFileRecordV2>.Shared.Return(sourceBuf);
                }
            }

            _pathDag.WriteTablesTo(fileHandle, pathSegmentsOffset, dirNodesOffset, ref hasher);
        }

        private void WriteSourcesAndDagNoHash(
            SafeFileHandle fileHandle,
            long sourceFilesOffset,
            long pathSegmentsOffset,
            long dirNodesOffset)
        {
            if (_sources.Count > 0)
            {
                var batchLen = Math.Min(_sources.Count, 4096);
                var sourceBuf = ArrayPool<CompactSourceFileRecordV2>.Shared.Rent(batchLen);
                try
                {
                    var written = 0;
                    while (written < _sources.Count)
                    {
                        var take = Math.Min(batchLen, _sources.Count - written);
                        for (var i = 0; i < take; i++)
                        {
                            sourceBuf[i] = _sources[written + i].Record;
                        }

                        var span = MemoryMarshal.AsBytes(sourceBuf.AsSpan(0, take));
                        RandomAccess.Write(fileHandle, span, sourceFilesOffset + (long)written * MmapProjectIndexSidecar.SourceRecordV2Size);
                        written += take;
                    }
                }
                finally
                {
                    ArrayPool<CompactSourceFileRecordV2>.Shared.Return(sourceBuf);
                }
            }

            _pathDag.WriteTablesToNoHash(fileHandle, pathSegmentsOffset, dirNodesOffset);
        }

        private (ulong Offset, uint Length) AppendStringToMetaPool(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return (0UL, 0U);
            }

            var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
            byte[]? rented = null;
            Span<byte> buf = maxBytes <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
            try
            {
                var written = Encoding.UTF8.GetBytes(value.AsSpan(), buf);
                var offset = _metaPool.Append(buf.Slice(0, written));
                return (offset, (uint)written);
            }
            finally
            {
                if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private void AppendCustomUniqueId(ReadOnlySpan<byte> uidUtf8)
        {
            var offset = _metaPool.Append(uidUtf8);
            Span<byte> entryBytes = stackalloc byte[16];
            var entry = new CompactCustomUniqueIdRecordV2(_recordCount, offset, (uint)uidUtf8.Length);
            MemoryMarshal.Write(entryBytes, in entry);
            _customUidTable.Append(entryBytes);
            _customUniqueIdCount++;
        }

        private void AppendRecord(in CompactAssetRecordV2 record)
        {
            var recordsSpan = MemoryMarshal.Cast<byte, CompactAssetRecordV2>(_recordWriteBuffer.AsSpan());
            recordsSpan[_recordBufferCount++] = record;
            _recordCount++;

            if (_recordBufferCount == MmapProjectIndexSidecar.RecordStreamBatchCount)
            {
                FlushRecordBuffer();
            }
        }

        private void FlushRecordBuffer()
        {
            if (_recordBufferCount <= 0 || _mainStream == null)
            {
                return;
            }

            var byteOffset = MmapProjectIndexSidecar.HeaderV2Size + (long)_recordFlushedCount * MmapProjectIndexSidecar.AssetRecordV2Size;
            var span = _recordWriteBuffer.AsSpan(0, _recordBufferCount * MmapProjectIndexSidecar.AssetRecordV2Size);
            RandomAccess.Write(_mainStream.SafeFileHandle, span, byteOffset);
            _recordFlushedCount += _recordBufferCount;
            _recordBufferCount = 0;
            _recordsFlushed = true;
        }

        private void EnsureActive()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed)
            {
                throw new InvalidOperationException("Streaming sidecar writer has already completed.");
            }
        }

        private void CleanupSpillResources()
        {
            _metaPool.Dispose();
            _namePool.Dispose();
            _pathDag.Dispose();
            _customUidTable.Dispose();

            var recBuf = Interlocked.Exchange(ref _recordWriteBuffer, Array.Empty<byte>());
            if (recBuf.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(recBuf);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _mainStream?.Dispose();
            }
            catch
            {
            }

            _mainStream = null;
            CleanupSpillResources();

            if (!_completed)
            {
                MmapProjectIndexSidecar.TryDeleteFileQuietly(_stagedPath);
                MmapProjectIndexSidecar.UnregisterActiveStagedPath(_stagedPath);
            }
        }

        private readonly struct RegisteredSource
        {
            public readonly CompactSourceFileRecordV2 Record;
            public readonly byte[] CanonicalPrefixUtf8;
            public readonly byte[] EffectivePrefixUtf8;
            public readonly bool HasCustomPrefix;

            public RegisteredSource(
                CompactSourceFileRecordV2 record,
                byte[] canonicalPrefixUtf8,
                byte[] effectivePrefixUtf8,
                bool hasCustomPrefix)
            {
                Record = record;
                CanonicalPrefixUtf8 = canonicalPrefixUtf8;
                EffectivePrefixUtf8 = effectivePrefixUtf8;
                HasCustomPrefix = hasCustomPrefix;
            }
        }
    }

    internal sealed class BufferedOrSpillPoolWriter : IDisposable
    {
        private readonly string _spillPath;
        private readonly int _bufferCapacity;
        private byte[] _buffer;
        private int _bufferPos;
        private FileStream? _spillStream;
        private ulong _flushedLength;
        private bool _disposed;

        public BufferedOrSpillPoolWriter(string spillPath, int bufferCapacity)
        {
            _spillPath = spillPath;
            _bufferCapacity = Math.Max(4096, bufferCapacity);
            _buffer = ArrayPool<byte>.Shared.Rent(_bufferCapacity);
        }

        public ulong Length => _flushedLength + (ulong)_bufferPos;
        public bool HasSpilled => _spillStream != null;
        public int RemainingBufferBytes => _bufferCapacity - _bufferPos;
        public ReadOnlySpan<byte> BufferedSpan => _buffer.AsSpan(0, _bufferPos);

        public ulong Append(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return 0UL;
            }

            var startOffset = Length;
            var byteLen = data.Length;
            if (byteLen <= _bufferCapacity - _bufferPos)
            {
                data.CopyTo(_buffer.AsSpan(_bufferPos));
                _bufferPos += byteLen;
                return startOffset;
            }

            EnsureSpillStream();
            FlushBufferToSpill();

            if (byteLen <= _bufferCapacity)
            {
                data.CopyTo(_buffer);
                _bufferPos = byteLen;
                return startOffset;
            }

            RandomAccess.Write(_spillStream!.SafeFileHandle, data, (long)_flushedLength);
            _flushedLength += (ulong)byteLen;
            return startOffset;
        }

        public bool TryReadAt(ulong offset, Span<byte> destination)
        {
            if (destination.IsEmpty)
            {
                return true;
            }

            var totalLen = Length;
            if (offset > totalLen || (ulong)destination.Length > totalLen - offset)
            {
                return false;
            }

            var copied = 0;
            if (offset < _flushedLength)
            {
                var availableDisk = (int)Math.Min((ulong)destination.Length, _flushedLength - offset);
                if (!MmapProjectIndexSidecar.ReadExactAt(_spillStream!.SafeFileHandle, (long)offset, destination.Slice(0, availableDisk)))
                {
                    return false;
                }

                copied += availableDisk;
                offset += (ulong)availableDisk;
            }

            if (copied < destination.Length)
            {
                var bufOffset = (int)(offset - _flushedLength);
                var remaining = destination.Length - copied;
                _buffer.AsSpan(bufOffset, remaining).CopyTo(destination.Slice(copied));
            }

            return true;
        }

        public void WriteTo(SafeFileHandle destHandle, long destOffset, ref MmapProjectIndexSidecar.IncrementalXxHash64 hasher)
        {
            if (_bufferPos <= 0)
            {
                return;
            }

            var span = _buffer.AsSpan(0, _bufferPos);
            hasher.Append(span);
            RandomAccess.Write(destHandle, span, destOffset);
        }

        public void CopyTo(SafeFileHandle destHandle, long destOffset, byte[] copyBuffer)
        {
            long currentDest = destOffset;
            if (_spillStream != null && _flushedLength > 0)
            {
                var spillHandle = _spillStream.SafeFileHandle;
                long readOffset = 0;
                ulong remaining = _flushedLength;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min((ulong)copyBuffer.Length, remaining);
                    if (!MmapProjectIndexSidecar.ReadExactAt(spillHandle, readOffset, copyBuffer.AsSpan(0, toRead)))
                    {
                        throw new EndOfStreamException($"Unexpected end of spill file '{_spillPath}'.");
                    }

                    RandomAccess.Write(destHandle, copyBuffer.AsSpan(0, toRead), currentDest);
                    readOffset += toRead;
                    currentDest += toRead;
                    remaining -= (ulong)toRead;
                }
            }

            if (_bufferPos > 0)
            {
                RandomAccess.Write(destHandle, _buffer.AsSpan(0, _bufferPos), currentDest);
            }
        }

        private void EnsureSpillStream()
        {
            _spillStream ??= new FileStream(
                _spillPath,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 0,
                FileOptions.SequentialScan);
        }

        private void FlushBufferToSpill()
        {
            if (_bufferPos <= 0 || _spillStream == null)
            {
                return;
            }

            RandomAccess.Write(_spillStream.SafeFileHandle, _buffer.AsSpan(0, _bufferPos), (long)_flushedLength);
            _flushedLength += (ulong)_bufferPos;
            _bufferPos = 0;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try { _spillStream?.Dispose(); } catch { }
            _spillStream = null;
            MmapProjectIndexSidecar.TryDeleteFileQuietly(_spillPath);

            var buf = Interlocked.Exchange(ref _buffer, Array.Empty<byte>());
            if (buf.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    internal sealed class StreamingUtf8NameDedupWriter : IDisposable
    {
        private const int SlotCount = 65536;
        private const int SlotShift = 16;
        private const int HotSlabCapacityBytes = 4 * 1024 * 1024;
        private const int MaxCachedEntryBytes = 256;

        private readonly BufferedOrSpillPoolWriter _pool;
        private CacheSlot[] _slots;
        private byte[] _hotSlab;
        private int _hotSlabPos;
        private int _preSpillCopiedLen;
        private bool _preSpillValid;
        private bool _disposed;

        public StreamingUtf8NameDedupWriter(string spillPath, int initialPoolBufferBytes)
        {
            _pool = new BufferedOrSpillPoolWriter(spillPath, initialPoolBufferBytes);
            _slots = ArrayPool<CacheSlot>.Shared.Rent(SlotCount);
            Array.Clear(_slots, 0, SlotCount);
            _hotSlab = Array.Empty<byte>();
        }

        public ulong PoolLength => _pool.Length;
        public bool HasSpilled => _pool.HasSpilled;

        public (ulong Offset, uint Length) AddOrGet(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty)
            {
                return (0UL, 0U);
            }

            var len = utf8.Length;
            var hash = MmapProjectIndexSidecar.ComputeXxHash64(utf8);
            var slotIndex = (int)(((uint)(hash ^ (hash >> 32)) * 2654435761u) >> SlotShift);
            ref var slot = ref _slots[slotIndex];

            if (slot.Valid && slot.Hash == hash && slot.Length == (uint)len)
            {
                if (slot.SlabLength > 0 && _hotSlab.Length > 0 && _hotSlab.AsSpan(slot.SlabOffset, slot.SlabLength).SequenceEqual(utf8))
                {
                    return (slot.Offset, slot.Length);
                }

                if (!_pool.HasSpilled && slot.Offset + (ulong)len <= _pool.Length)
                {
                    var buffered = _pool.BufferedSpan;
                    if (buffered.Slice((int)slot.Offset, len).SequenceEqual(utf8))
                    {
                        return (slot.Offset, slot.Length);
                    }
                }
                else if (_preSpillValid && slot.Offset + (ulong)len <= (ulong)_preSpillCopiedLen)
                {
                    if (_hotSlab.AsSpan((int)slot.Offset, len).SequenceEqual(utf8))
                    {
                        return (slot.Offset, slot.Length);
                    }
                }
            }

            if (!_pool.HasSpilled && len > _pool.RemainingBufferBytes)
            {
                var preSpill = _pool.BufferedSpan;
                var requiredSlab = Math.Max(HotSlabCapacityBytes, preSpill.Length);
                _hotSlab = ArrayPool<byte>.Shared.Rent(requiredSlab);
                if (!preSpill.IsEmpty)
                {
                    preSpill.CopyTo(_hotSlab);
                }

                _hotSlabPos = preSpill.Length;
                _preSpillCopiedLen = preSpill.Length;
                _preSpillValid = preSpill.Length > 0;
            }

            var offset = _pool.Append(utf8);
            if (len <= MaxCachedEntryBytes && _hotSlab.Length > 0)
            {
                if (len > _hotSlab.Length - _hotSlabPos)
                {
                    Array.Clear(_slots, 0, SlotCount);
                    _hotSlabPos = 0;
                    _preSpillCopiedLen = 0;
                    _preSpillValid = false;
                }

                var slabPos = _hotSlabPos;
                utf8.CopyTo(_hotSlab.AsSpan(slabPos, len));
                _hotSlabPos += len;
                slot = new CacheSlot
                {
                    Hash = hash,
                    Offset = offset,
                    Length = (uint)len,
                    SlabOffset = slabPos,
                    SlabLength = len,
                    Valid = true
                };
                return (offset, (uint)len);
            }

            slot = new CacheSlot
            {
                Hash = hash,
                Offset = offset,
                Length = (uint)len,
                SlabOffset = 0,
                SlabLength = 0,
                Valid = true
            };
            return (offset, (uint)len);
        }

        public void WriteTo(SafeFileHandle destHandle, long destOffset, ref MmapProjectIndexSidecar.IncrementalXxHash64 hasher)
        {
            _pool.WriteTo(destHandle, destOffset, ref hasher);
        }

        public void CopyTo(SafeFileHandle destHandle, long destOffset, byte[] copyBuffer)
        {
            _pool.CopyTo(destHandle, destOffset, copyBuffer);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pool.Dispose();
            var slots = Interlocked.Exchange(ref _slots, Array.Empty<CacheSlot>());
            if (slots.Length > 0)
            {
                ArrayPool<CacheSlot>.Shared.Return(slots, clearArray: true);
            }

            var slab = Interlocked.Exchange(ref _hotSlab, Array.Empty<byte>());
            if (slab.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(slab);
            }
        }

        private struct CacheSlot
        {
            public ulong Hash;
            public ulong Offset;
            public uint Length;
            public int SlabOffset;
            public int SlabLength;
            public bool Valid;
        }
    }

    internal sealed class Utf8SegmentDagBuilder : IDisposable
    {
        private readonly BufferedOrSpillPoolWriter _pool;

        private ulong[] _segOffsets = new ulong[64];
        private uint[] _segLengths = new uint[64];
        private int[] _segHashes = new int[64];
        private int[] _segNext = new int[64];
        private int[] _segBuckets = new int[64];
        private int _segmentCount = 1;

        private int[] _nodeParentIds = new int[64];
        private int[] _nodeSegmentIds = new int[64];
        private byte[] _nodeSeparators = new byte[64];
        private byte[] _nodeFlags = new byte[64];
        private int[] _nodeNext = new int[64];
        private int[] _nodeBuckets = new int[64];
        private int _nodeCount = 1;

        public Utf8SegmentDagBuilder(string spillPath, int initialPoolBufferBytes)
        {
            _pool = new BufferedOrSpillPoolWriter(spillPath, initialPoolBufferBytes);
            Array.Fill(_segBuckets, -1);
            _segNext[0] = -1;
            Array.Fill(_nodeBuckets, -1);
            _nodeFlags[0] = MmapDirNodeV2Flags.Ascii;
            _nodeNext[0] = -1;
        }

        public int SegmentCount => _segmentCount - 1;
        public int DirNodeCount => _nodeCount - 1;
        public ulong PoolLength => _pool.Length;
        public bool HasSpilled => _pool.HasSpilled;

        public void SplitAndInternContainerUtf8(ReadOnlySpan<byte> utf8Container, out int dirNodeId, out int leafSegId)
        {
            if (utf8Container.IsEmpty)
            {
                dirNodeId = 0;
                leafSegId = 0;
                return;
            }

            var lastSlash = utf8Container.LastIndexOfAny((byte)'/', (byte)'\\');
            if (lastSlash < 0)
            {
                dirNodeId = 0;
                leafSegId = GetOrAddSegmentUtf8(utf8Container);
                return;
            }

            dirNodeId = GetOrAddPathUtf8(utf8Container.Slice(0, lastSlash + 1));
            leafSegId = GetOrAddSegmentUtf8(utf8Container.Slice(lastSlash + 1));
        }

        public int GetOrAddPathUtf8(ReadOnlySpan<byte> utf8Path)
        {
            if (utf8Path.IsEmpty)
            {
                return 0;
            }

            var currentNode = 0;
            var offset = 0;
            var length = utf8Path.Length;
            while (offset < length)
            {
                var sepRel = utf8Path.Slice(offset).IndexOfAny((byte)'/', (byte)'\\');
                ReadOnlySpan<byte> segment;
                byte separator;
                if (sepRel >= 0)
                {
                    segment = utf8Path.Slice(offset, sepRel);
                    separator = utf8Path[offset + sepRel];
                    offset += sepRel + 1;
                }
                else
                {
                    segment = utf8Path.Slice(offset);
                    separator = 0;
                    offset = length;
                }

                var segId = segment.IsEmpty ? 0 : GetOrAddSegmentUtf8(segment);
                currentNode = GetOrAddChildNode(currentNode, segId, separator, segment);
            }

            return currentNode;
        }

        public int GetOrAddSegmentUtf8(ReadOnlySpan<byte> utf8Segment)
        {
            if (utf8Segment.IsEmpty)
            {
                return 0;
            }

            var byteLen = (uint)utf8Segment.Length;
            var hash = ComputeUtf8Hash(utf8Segment);
            var bucket = hash & (_segBuckets.Length - 1);

            byte[]? rentedScratch = null;
            Span<byte> scratch = utf8Segment.Length <= 256
                ? stackalloc byte[256]
                : (rentedScratch = ArrayPool<byte>.Shared.Rent(utf8Segment.Length));
            try
            {
                for (var id = _segBuckets[bucket]; id != -1; id = _segNext[id])
                {
                    if (_segHashes[id] != hash || _segLengths[id] != byteLen)
                    {
                        continue;
                    }

                    if (!_pool.HasSpilled)
                    {
                        if (_pool.BufferedSpan.Slice((int)_segOffsets[id], (int)byteLen).SequenceEqual(utf8Segment))
                        {
                            return id;
                        }
                    }
                    else if (_pool.TryReadAt(_segOffsets[id], scratch.Slice(0, (int)byteLen))
                        && scratch.Slice(0, (int)byteLen).SequenceEqual(utf8Segment))
                    {
                        return id;
                    }
                }
            }
            finally
            {
                if (rentedScratch != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedScratch);
                }
            }

            if (_segmentCount + 1 > ((long)_segBuckets.Length * 3) >> 2 && _segBuckets.Length <= 0x20000000)
            {
                RehashSegments(_segBuckets.Length * 2);
                bucket = hash & (_segBuckets.Length - 1);
            }

            var newId = _segmentCount++;
            EnsureSegmentCapacity(newId + 1);
            var poolOffset = _pool.Append(utf8Segment);

            _segOffsets[newId] = poolOffset;
            _segLengths[newId] = byteLen;
            _segHashes[newId] = hash;
            _segNext[newId] = _segBuckets[bucket];
            _segBuckets[bucket] = newId;
            return newId;
        }

        private int GetOrAddChildNode(int parentId, int segmentId, byte separator, ReadOnlySpan<byte> segmentBytes)
        {
            var hash = ComputeNodeHash(parentId, segmentId, separator);
            var bucket = hash & (_nodeBuckets.Length - 1);

            for (var id = _nodeBuckets[bucket]; id != -1; id = _nodeNext[id])
            {
                if (_nodeParentIds[id] == parentId
                    && _nodeSegmentIds[id] == segmentId
                    && _nodeSeparators[id] == separator)
                {
                    return id;
                }
            }

            if (_nodeCount + 1 > ((long)_nodeBuckets.Length * 3) >> 2 && _nodeBuckets.Length <= 0x20000000)
            {
                RehashNodes(_nodeBuckets.Length * 2);
                bucket = hash & (_nodeBuckets.Length - 1);
            }

            var newId = _nodeCount++;
            EnsureNodeCapacity(newId + 1);

            var parentFlags = _nodeFlags[parentId];
            var isAscii = (parentFlags & MmapDirNodeV2Flags.Ascii) != 0 && segmentBytes.IndexOfAnyInRange((byte)0x80, (byte)0xFF) < 0;
            var hasFbx = (parentFlags & MmapDirNodeV2Flags.HasFbxSegment) != 0 || SegmentEndsWithFbx(segmentBytes);
            byte flags = (byte)((isAscii ? MmapDirNodeV2Flags.Ascii : 0) | (hasFbx ? MmapDirNodeV2Flags.HasFbxSegment : 0));

            _nodeParentIds[newId] = parentId;
            _nodeSegmentIds[newId] = segmentId;
            _nodeSeparators[newId] = separator;
            _nodeFlags[newId] = flags;
            _nodeNext[newId] = _nodeBuckets[bucket];
            _nodeBuckets[bucket] = newId;
            return newId;
        }

        public void WriteTablesTo(
            SafeFileHandle destHandle,
            long pathSegmentsOffset,
            long dirNodesOffset,
            ref MmapProjectIndexSidecar.IncrementalXxHash64 hasher)
        {
            var segCount = SegmentCount;
            if (segCount > 0)
            {
                var batchLen = Math.Min(segCount, 4096);
                var segBuf = ArrayPool<CompactPathSegmentRecordV2>.Shared.Rent(batchLen);
                try
                {
                    var written = 0;
                    while (written < segCount)
                    {
                        var take = Math.Min(batchLen, segCount - written);
                        for (var i = 0; i < take; i++)
                        {
                            var id = written + i + 1;
                            segBuf[i] = new CompactPathSegmentRecordV2(_segOffsets[id], _segLengths[id]);
                        }

                        var span = MemoryMarshal.AsBytes(segBuf.AsSpan(0, take));
                        hasher.Append(span);
                        RandomAccess.Write(destHandle, span, pathSegmentsOffset + (long)written * MmapProjectIndexSidecar.PathSegmentRecordV2Size);
                        written += take;
                    }
                }
                finally
                {
                    ArrayPool<CompactPathSegmentRecordV2>.Shared.Return(segBuf);
                }
            }

            var nodeCount = DirNodeCount;
            if (nodeCount > 0)
            {
                var batchLen = Math.Min(nodeCount, 4096);
                var nodeBuf = ArrayPool<CompactDirNodeRecordV2>.Shared.Rent(batchLen);
                try
                {
                    var written = 0;
                    while (written < nodeCount)
                    {
                        var take = Math.Min(batchLen, nodeCount - written);
                        for (var i = 0; i < take; i++)
                        {
                            var id = written + i + 1;
                            nodeBuf[i] = new CompactDirNodeRecordV2(
                                _nodeParentIds[id],
                                _nodeSegmentIds[id],
                                _nodeSeparators[id],
                                _nodeFlags[id]);
                        }

                        var span = MemoryMarshal.AsBytes(nodeBuf.AsSpan(0, take));
                        hasher.Append(span);
                        RandomAccess.Write(destHandle, span, dirNodesOffset + (long)written * MmapProjectIndexSidecar.DirNodeRecordV2Size);
                        written += take;
                    }
                }
                finally
                {
                    ArrayPool<CompactDirNodeRecordV2>.Shared.Return(nodeBuf);
                }
            }
        }

        public void WriteTablesToNoHash(SafeFileHandle destHandle, long pathSegmentsOffset, long dirNodesOffset)
        {
            var segCount = SegmentCount;
            if (segCount > 0)
            {
                var batchLen = Math.Min(segCount, 4096);
                var segBuf = ArrayPool<CompactPathSegmentRecordV2>.Shared.Rent(batchLen);
                try
                {
                    var written = 0;
                    while (written < segCount)
                    {
                        var take = Math.Min(batchLen, segCount - written);
                        for (var i = 0; i < take; i++)
                        {
                            var id = written + i + 1;
                            segBuf[i] = new CompactPathSegmentRecordV2(_segOffsets[id], _segLengths[id]);
                        }

                        RandomAccess.Write(
                            destHandle,
                            MemoryMarshal.AsBytes(segBuf.AsSpan(0, take)),
                            pathSegmentsOffset + (long)written * MmapProjectIndexSidecar.PathSegmentRecordV2Size);
                        written += take;
                    }
                }
                finally
                {
                    ArrayPool<CompactPathSegmentRecordV2>.Shared.Return(segBuf);
                }
            }

            var nodeCount = DirNodeCount;
            if (nodeCount > 0)
            {
                var batchLen = Math.Min(nodeCount, 4096);
                var nodeBuf = ArrayPool<CompactDirNodeRecordV2>.Shared.Rent(batchLen);
                try
                {
                    var written = 0;
                    while (written < nodeCount)
                    {
                        var take = Math.Min(batchLen, nodeCount - written);
                        for (var i = 0; i < take; i++)
                        {
                            var id = written + i + 1;
                            nodeBuf[i] = new CompactDirNodeRecordV2(
                                _nodeParentIds[id],
                                _nodeSegmentIds[id],
                                _nodeSeparators[id],
                                _nodeFlags[id]);
                        }

                        RandomAccess.Write(
                            destHandle,
                            MemoryMarshal.AsBytes(nodeBuf.AsSpan(0, take)),
                            dirNodesOffset + (long)written * MmapProjectIndexSidecar.DirNodeRecordV2Size);
                        written += take;
                    }
                }
                finally
                {
                    ArrayPool<CompactDirNodeRecordV2>.Shared.Return(nodeBuf);
                }
            }
        }

        public void WritePoolTo(SafeFileHandle destHandle, long destOffset, ref MmapProjectIndexSidecar.IncrementalXxHash64 hasher)
        {
            _pool.WriteTo(destHandle, destOffset, ref hasher);
        }

        public void CopyPoolTo(SafeFileHandle destHandle, long destOffset, byte[] copyBuffer)
        {
            _pool.CopyTo(destHandle, destOffset, copyBuffer);
        }

        private void EnsureSegmentCapacity(int required)
        {
            if (required <= _segOffsets.Length)
            {
                return;
            }

            var newCap = Math.Max(16, _segOffsets.Length);
            while (newCap < required)
            {
                newCap = newCap > Array.MaxLength / 2 ? required : newCap * 2;
            }

            Array.Resize(ref _segOffsets, newCap);
            Array.Resize(ref _segLengths, newCap);
            Array.Resize(ref _segHashes, newCap);
            Array.Resize(ref _segNext, newCap);
        }

        private void EnsureNodeCapacity(int required)
        {
            if (required <= _nodeParentIds.Length)
            {
                return;
            }

            var newCap = Math.Max(16, _nodeParentIds.Length);
            while (newCap < required)
            {
                newCap = newCap > Array.MaxLength / 2 ? required : newCap * 2;
            }

            Array.Resize(ref _nodeParentIds, newCap);
            Array.Resize(ref _nodeSegmentIds, newCap);
            Array.Resize(ref _nodeSeparators, newCap);
            Array.Resize(ref _nodeFlags, newCap);
            Array.Resize(ref _nodeNext, newCap);
        }

        private void RehashSegments(int newBucketCount)
        {
            var newBuckets = new int[newBucketCount];
            Array.Fill(newBuckets, -1);
            var mask = newBucketCount - 1;
            for (var id = 1; id < _segmentCount; id++)
            {
                var bucket = _segHashes[id] & mask;
                _segNext[id] = newBuckets[bucket];
                newBuckets[bucket] = id;
            }

            _segBuckets = newBuckets;
        }

        private void RehashNodes(int newBucketCount)
        {
            var newBuckets = new int[newBucketCount];
            Array.Fill(newBuckets, -1);
            var mask = newBucketCount - 1;
            for (var id = 1; id < _nodeCount; id++)
            {
                var bucket = ComputeNodeHash(_nodeParentIds[id], _nodeSegmentIds[id], _nodeSeparators[id]) & mask;
                _nodeNext[id] = newBuckets[bucket];
                newBuckets[bucket] = id;
            }

            _nodeBuckets = newBuckets;
        }

        private static bool SegmentEndsWithFbx(ReadOnlySpan<byte> segment)
        {
            if (segment.Length < 4)
            {
                return false;
            }

            return segment[^4] == (byte)'.'
                && (segment[^3] | 0x20) == (byte)'f'
                && (segment[^2] | 0x20) == (byte)'b'
                && (segment[^1] | 0x20) == (byte)'x';
        }

        private static int ComputeNodeHash(int parentId, int segmentId, byte separator)
        {
            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ (uint)parentId) * 16777619u;
                h = (h ^ (uint)segmentId) * 16777619u;
                h = (h ^ separator) * 16777619u;
                h ^= h >> 16;
                h *= 0x85ebca6bu;
                h ^= h >> 13;
                return (int)(h & 0x7FFFFFFFu);
            }
        }

        private static int ComputeUtf8Hash(ReadOnlySpan<byte> bytes)
        {
            unchecked
            {
                uint hash = 2166136261u;
                var words = MemoryMarshal.Cast<byte, uint>(bytes);
                for (var i = 0; i < words.Length; i++)
                {
                    hash = (hash ^ words[i]) * 16777619u;
                }

                var tailOffset = words.Length * sizeof(uint);
                for (var i = tailOffset; i < bytes.Length; i++)
                {
                    hash = (hash ^ bytes[i]) * 16777619u;
                }

                hash ^= hash >> 16;
                hash *= 0x85ebca6bu;
                hash ^= hash >> 13;
                return (int)(hash & 0x7FFFFFFFu);
            }
        }

        public void Dispose()
        {
            _pool.Dispose();
        }
    }

    public static class MmapProjectIndexSidecar
    {
        public const ulong MagicValue = 0x3130305844495341UL;
        internal const uint LegacyFormatVersion = 1;
        public const uint CurrentFormatVersion = 2;
        internal const long DefaultFullMapThresholdBytes = 32L * 1024 * 1024;
        internal const long DefaultWindowSizeBytes = 16L * 1024 * 1024;
        internal const long AllocationGranularityBytes = 64L * 1024;
        private const int MaxSequentialCopyChunkBytes = 4 * 1024 * 1024;
        private const int MinSequentialCopyChunkBytes = 64 * 1024;
        internal const int SourceStreamBatchCount = 4096;
        internal const int RecordStreamBatchCount = 4096;

        public static readonly int HeaderSize = Unsafe.SizeOf<MmapIndexHeader>();
        internal static readonly int HeaderV2Size = Unsafe.SizeOf<MmapIndexHeaderV2>();
        public static readonly int SourceRecordSize = Unsafe.SizeOf<CompactSourceFileRecord>();
        internal static readonly int SourceRecordV2Size = Unsafe.SizeOf<CompactSourceFileRecordV2>();
        public static readonly int AssetRecordSize = Unsafe.SizeOf<CompactAssetRecord>();
        internal static readonly int AssetRecordV2Size = Unsafe.SizeOf<CompactAssetRecordV2>();
        internal static readonly int PathSegmentRecordV2Size = Unsafe.SizeOf<CompactPathSegmentRecordV2>();
        internal static readonly int DirNodeRecordV2Size = Unsafe.SizeOf<CompactDirNodeRecordV2>();
        internal static readonly int CustomUniqueIdRecordV2Size = Unsafe.SizeOf<CompactCustomUniqueIdRecordV2>();

        internal static int GetAdaptiveCopyBufferSize(long totalBytes)
        {
            if (totalBytes <= MinSequentialCopyChunkBytes)
            {
                return MinSequentialCopyChunkBytes;
            }

            if (totalBytes >= MaxSequentialCopyChunkBytes)
            {
                return MaxSequentialCopyChunkBytes;
            }

            return (int)BitOperations.RoundUpToPowerOf2((ulong)totalBytes);
        }

        internal static long NormalizeWindowSize(long windowSizeBytes)
        {
            var clamped = Math.Max(AllocationGranularityBytes, windowSizeBytes);
            var maxAligned = long.MaxValue - (long.MaxValue % AllocationGranularityBytes);
            if (clamped >= maxAligned)
            {
                return maxAligned;
            }

            var remainder = clamped % AllocationGranularityBytes;
            return remainder == 0 ? clamped : clamped + (AllocationGranularityBytes - remainder);
        }

        public static string GetSidecarPath(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                throw new ArgumentException("Database path must not be empty.", nameof(dbPath));
            }

            return Path.ChangeExtension(dbPath, ".idx");
        }

        public static string GetTempSidecarPath(string idxPath) => idxPath + ".tmp";

        public static string CreateUniqueTempSidecarPath(string idxPath) =>
            $"{idxPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

        public static void DeleteSidecarFiles(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var idxPath = GetSidecarPath(dbPath);
            TryDeleteFileQuietly(idxPath);
            CleanupOrphanedTempSidecars(idxPath);
            TryDeleteFileQuietly(dbPath + ".idx");
            CleanupOrphanedTempSidecars(dbPath + ".idx");
            UnreadableFilesSidecar.Delete(dbPath);
        }

        private static readonly ConcurrentDictionary<string, int> ActiveStagedPaths =
            new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        internal static void RegisterActiveStagedPath(string stagedPath)
        {
            if (string.IsNullOrWhiteSpace(stagedPath))
            {
                return;
            }

            var fullPath = NormalizePathKey(stagedPath);
            ActiveStagedPaths.AddOrUpdate(fullPath, 1, static (_, count) => count + 1);
        }

        internal static void UnregisterActiveStagedPath(string stagedPath)
        {
            if (string.IsNullOrWhiteSpace(stagedPath))
            {
                return;
            }

            var fullPath = NormalizePathKey(stagedPath);
            while (ActiveStagedPaths.TryGetValue(fullPath, out var current))
            {
                if (current <= 1)
                {
                    if (ActiveStagedPaths.TryRemove(new KeyValuePair<string, int>(fullPath, current)))
                    {
                        break;
                    }
                }
                else if (ActiveStagedPaths.TryUpdate(fullPath, current - 1, current))
                {
                    break;
                }
            }
        }

        private static bool IsActiveStagedOrSpillPath(string candidatePath)
        {
            if (ActiveStagedPaths.IsEmpty)
            {
                return false;
            }

            var fullPath = NormalizePathKey(candidatePath);
            if (ActiveStagedPaths.ContainsKey(fullPath))
            {
                return true;
            }

            var comparer = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            foreach (var activePath in ActiveStagedPaths.Keys)
            {
                if (fullPath.Length > activePath.Length
                    && fullPath.StartsWith(activePath, comparer)
                    && fullPath[activePath.Length] == '.')
                {
                    return true;
                }
            }

            return false;
        }

        private static string NormalizePathKey(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        private static bool TryExtractTempPid(string fileName, string baseName, out int pid)
        {
            pid = 0;
            if (fileName.Length <= baseName.Length + 2
                || !fileName.StartsWith(baseName, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                || fileName[baseName.Length] != '.')
            {
                return false;
            }

            var remainder = fileName.AsSpan(baseName.Length + 1);
            var dotIndex = remainder.IndexOf('.');
            if (dotIndex <= 0)
            {
                return false;
            }

            return int.TryParse(remainder.Slice(0, dotIndex), NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0;
        }

        private static bool IsOtherProcessAlive(int pid)
        {
            if (pid <= 0 || pid == Environment.ProcessId)
            {
                return false;
            }

            try
            {
                using var proc = Process.GetProcessById(pid);
                return !proc.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch
            {
                return true;
            }
        }

        public static void CleanupOrphanedTempSidecars(string idxPath)
        {
            if (string.IsNullOrWhiteSpace(idxPath))
            {
                return;
            }

            TryDeleteFileQuietly(GetTempSidecarPath(idxPath));
            try
            {
                var dir = Path.GetDirectoryName(idxPath);
                var baseName = Path.GetFileName(idxPath);
                if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(baseName) || !Directory.Exists(dir))
                {
                    return;
                }

                foreach (var orphan in Directory.EnumerateFiles(dir, baseName + ".*.tmp", SearchOption.TopDirectoryOnly))
                {
                    if (IsActiveStagedOrSpillPath(orphan))
                    {
                        continue;
                    }

                    var orphanName = Path.GetFileName(orphan);
                    if (TryExtractTempPid(orphanName, baseName, out var pid) && IsOtherProcessAlive(pid))
                    {
                        continue;
                    }

                    TryDeleteFileQuietly(orphan);
                }
            }
            catch
            {
            }
        }

        internal static void TryDeleteFileQuietly(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        public static bool TryWriteSidecar(
            string idxPath,
            string signatureHash,
            int schemaVersion,
            IReadOnlyCollection<AssetHandle> handles)
        {
            return TryWriteSidecar(
                idxPath,
                signatureHash,
                schemaVersion,
                handles,
                caseSensitivePaths: OperatingSystem.IsLinux(),
                beforeValidateHook: null);
        }

        internal static bool TryWriteSidecar(
            string idxPath,
            string signatureHash,
            int schemaVersion,
            IReadOnlyCollection<AssetHandle> handles,
            bool caseSensitivePaths,
            Action<string>? beforeValidateHook = null,
            long commitGeneration = 0)
        {
            if (!TryStageSidecar(idxPath, signatureHash, schemaVersion, handles, caseSensitivePaths, out var tempPath, beforeValidateHook, commitGeneration))
            {
                return false;
            }

            try
            {
                return TryPublishStagedSidecar(tempPath, idxPath, alreadyValidated: true);
            }
            finally
            {
                TryDeleteFileQuietly(tempPath);
                UnregisterActiveStagedPath(tempPath);
            }
        }

        internal static bool TryStageSidecar(
            string idxPath,
            string signatureHash,
            int schemaVersion,
            IReadOnlyCollection<AssetHandle> handles,
            bool caseSensitivePaths,
            out string stagedTempPath,
            Action<string>? beforeValidateHook = null,
            long commitGeneration = 0)
        {
            return TryStageSidecar(
                idxPath,
                signatureHash,
                schemaVersion,
                handles,
                caseSensitivePaths,
                out stagedTempPath,
                out _,
                beforeValidateHook,
                isAlreadyNormalizedAndOrdered: false,
                commitGeneration: commitGeneration);
        }

        internal static bool TryStageSidecar(
            string idxPath,
            string signatureHash,
            int schemaVersion,
            AssetIndexArena arena,
            bool caseSensitivePaths,
            out string stagedTempPath,
            Action<string>? beforeValidateHook = null,
            int[]? preOrderedArenaIndices = null,
            long commitGeneration = 0)
        {
            ArgumentNullException.ThrowIfNull(arena);
            stagedTempPath = string.Empty;
            if (string.IsNullOrWhiteSpace(idxPath))
            {
                return false;
            }

            var tempPath = CreateUniqueTempSidecarPath(idxPath);
            var staged = false;
            try
            {
                var orderedIndices = preOrderedArenaIndices ?? BuildOrderedUniqueArenaIndices(arena);
                var pairComparer = caseSensitivePaths ? SourcePairComparer.Ordinal : SourcePairComparer.OrdinalIgnoreCase;
                var sourceIndexByKey = new Dictionary<(string SerializedFileName, string OriginalPath), int>(pairComparer);
                var sourceEntries = new List<(string SerializedFileName, string OriginalPath)>();
                int[] sourceIndexByOriginId = Array.Empty<int>();

                arena.ExecuteReadLocked(
                    (orderedIndices, sourceIndexByKey, sourceEntries),
                    (view, s) =>
                    {
                        var map = new int[view.OriginCount + 1];
                        Array.Fill(map, -1);
                        var idxs = s.orderedIndices;
                        for (var i = 0; i < idxs.Length; i++)
                        {
                            var originId = view.GetOriginId(idxs[i]);
                            if ((uint)originId < (uint)map.Length && map[originId] >= 0)
                            {
                                continue;
                            }

                            var origin = view.GetOriginById(originId);
                            var key = (origin.SerializedFileName ?? string.Empty, origin.OriginalPath ?? string.Empty);
                            if (!s.sourceIndexByKey.TryGetValue(key, out var srcIdx))
                            {
                                srcIdx = s.sourceEntries.Count;
                                s.sourceIndexByKey[key] = srcIdx;
                                s.sourceEntries.Add(key);
                            }

                            if ((uint)originId < (uint)map.Length)
                            {
                                map[originId] = srcIdx;
                            }
                        }

                        sourceIndexByOriginId = map;
                    });

                using var writer = MmapSidecarStreamingWriter.BeginCore(
                    tempPath,
                    signatureHash ?? string.Empty,
                    schemaVersion,
                    lastIndexedUtcTicks: 0L,
                    commitGeneration: commitGeneration,
                    recordsOrderedByUniqueId: true);

                for (var i = 0; i < sourceEntries.Count; i++)
                {
                    var (sfn, orig) = sourceEntries[i];
                    writer.RegisterSourceFile(sfn, orig, AssetHandleOrigin.Intern(sfn, orig).UniqueIdPrefix);
                }

                if (orderedIndices.Length > 0)
                {
                    var nameMap = new Dictionary<int, (ulong Offset, uint Length)>();
                    var dirMap = new Dictionary<int, int>();
                    var leafMap = new Dictionary<int, int>();
                    const int batchCapacity = RecordStreamBatchCount;

                    for (var start = 0; start < orderedIndices.Length; start += batchCapacity)
                    {
                        var end = Math.Min(orderedIndices.Length, start + batchCapacity);
                        arena.ExecuteReadLocked(
                            (orderedIndices, start, end, sourceIndexByOriginId, writer, nameMap, dirMap, leafMap),
                            static (view, s) =>
                            {
                                Span<byte> uidStack = stackalloc byte[256];
                                Span<byte> dirStack = stackalloc byte[512];
                                for (var i = s.start; i < s.end; i++)
                                {
                                    var idx = s.orderedIndices[i];
                                    var rec = view.GetCompactRecord(idx);
                                    var srcIdx = (uint)rec.OriginId < (uint)s.sourceIndexByOriginId.Length
                                        ? s.sourceIndexByOriginId[rec.OriginId]
                                        : 0;

                                    ulong nameOff;
                                    uint nameLen;
                                    if (rec.NameId == 0)
                                    {
                                        nameOff = 0UL;
                                        nameLen = 0U;
                                    }
                                    else if (s.nameMap.TryGetValue(rec.NameId, out var cachedName))
                                    {
                                        nameOff = cachedName.Offset;
                                        nameLen = cachedName.Length;
                                    }
                                    else
                                    {
                                        (nameOff, nameLen) = s.writer.AddOrGetNameUtf8(view.GetUtf8ById(rec.NameId));
                                        s.nameMap[rec.NameId] = (nameOff, nameLen);
                                    }

                                    int dirNodeId;
                                    if (rec.ContainerDirId == 0)
                                    {
                                        dirNodeId = 0;
                                    }
                                    else if (!s.dirMap.TryGetValue(rec.ContainerDirId, out dirNodeId))
                                    {
                                        var dirUtf8Len = view.GetContainerDirUtf8Length(rec.ContainerDirId);
                                        byte[]? rentedDir = null;
                                        Span<byte> dirBuf = dirUtf8Len <= dirStack.Length
                                            ? dirStack
                                            : (rentedDir = ArrayPool<byte>.Shared.Rent(dirUtf8Len));
                                        try
                                        {
                                            var writtenDir = dirUtf8Len > 0
                                                ? view.CopyContainerDirUtf8(rec.ContainerDirId, dirBuf.Slice(0, dirUtf8Len))
                                                : 0;
                                            dirNodeId = s.writer.AddOrGetDirPathUtf8(dirBuf.Slice(0, writtenDir));
                                        }
                                        finally
                                        {
                                            if (rentedDir != null)
                                            {
                                                ArrayPool<byte>.Shared.Return(rentedDir);
                                            }
                                        }

                                        s.dirMap[rec.ContainerDirId] = dirNodeId;
                                    }

                                    int leafSegId;
                                    if (rec.ContainerLeafId == 0)
                                    {
                                        leafSegId = 0;
                                    }
                                    else if (!s.leafMap.TryGetValue(rec.ContainerLeafId, out leafSegId))
                                    {
                                        leafSegId = s.writer.AddOrGetPathSegmentUtf8(view.GetUtf8ById(rec.ContainerLeafId));
                                        s.leafMap[rec.ContainerLeafId] = leafSegId;
                                    }

                                    if (view.TryFormatUniqueIdUtf8(idx, uidStack, out var uidWritten))
                                    {
                                        s.writer.AddAssetPreSplitUtf8(
                                            srcIdx,
                                            rec.PathId,
                                            (int)rec.ClassId,
                                            rec.ByteStart,
                                            rec.ByteSize,
                                            nameOff,
                                            nameLen,
                                            dirNodeId,
                                            leafSegId,
                                            uidStack.Slice(0, uidWritten));
                                    }
                                    else
                                    {
                                        var uidStr = view.GetUniqueId(idx);
                                        var maxUid = Encoding.UTF8.GetMaxByteCount(uidStr.Length);
                                        var rentedUid = ArrayPool<byte>.Shared.Rent(maxUid);
                                        try
                                        {
                                            var uidLen = Encoding.UTF8.GetBytes(uidStr.AsSpan(), rentedUid);
                                            s.writer.AddAssetPreSplitUtf8(
                                                srcIdx,
                                                rec.PathId,
                                                (int)rec.ClassId,
                                                rec.ByteStart,
                                                rec.ByteSize,
                                                nameOff,
                                                nameLen,
                                                dirNodeId,
                                                leafSegId,
                                                rentedUid.AsSpan(0, uidLen));
                                        }
                                        finally
                                        {
                                            ArrayPool<byte>.Shared.Return(rentedUid);
                                        }
                                    }
                                }
                            });
                    }
                }

                if (!writer.TryComplete(beforeValidateHook, out var error))
                {
                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        Logger.Warning(error);
                    }

                    return false;
                }

                stagedTempPath = tempPath;
                staged = true;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to stage mmap .idx sidecar '{idxPath}': {ex.Message}");
                return false;
            }
            finally
            {
                if (!staged)
                {
                    TryDeleteFileQuietly(tempPath);
                }
            }
        }

        internal static bool TryStageSidecar(
            string idxPath,
            string signatureHash,
            int schemaVersion,
            IReadOnlyCollection<AssetHandle> handles,
            bool caseSensitivePaths,
            out string stagedTempPath,
            out List<AssetHandle> orderedHandlesOut,
            Action<string>? beforeValidateHook = null,
            bool isAlreadyNormalizedAndOrdered = false,
            long commitGeneration = 0)
        {
            stagedTempPath = string.Empty;
            orderedHandlesOut = new List<AssetHandle>();
            if (string.IsNullOrWhiteSpace(idxPath))
            {
                return false;
            }

            var tempPath = CreateUniqueTempSidecarPath(idxPath);
            var staged = false;
            try
            {
                var orderedHandles = isAlreadyNormalizedAndOrdered && handles is List<AssetHandle> preOrderedList
                    ? preOrderedList
                    : NormalizeAndDeduplicateHandles(handles);
                orderedHandlesOut = orderedHandles;

                var pairComparer = caseSensitivePaths ? SourcePairComparer.Ordinal : SourcePairComparer.OrdinalIgnoreCase;
                var sourceIndexByKey = new Dictionary<(string SerializedFileName, string OriginalPath), int>(pairComparer);
                var sourceEntries = new List<(string SerializedFileName, string OriginalPath)>();
                var handleSourceIndices = new int[orderedHandles.Count];
                string? lastSfn = null;
                string? lastOrig = null;
                int lastSourceIdx = -1;
                for (var i = 0; i < orderedHandles.Count; i++)
                {
                    var h = orderedHandles[i];
                    var sfn = h.SerializedFileName ?? string.Empty;
                    var orig = h.OriginalPath ?? string.Empty;
                    if (ReferenceEquals(sfn, lastSfn) && ReferenceEquals(orig, lastOrig))
                    {
                        handleSourceIndices[i] = lastSourceIdx;
                        continue;
                    }

                    var key = (sfn, orig);
                    if (!sourceIndexByKey.TryGetValue(key, out var srcIdx))
                    {
                        srcIdx = sourceEntries.Count;
                        sourceIndexByKey[key] = srcIdx;
                        sourceEntries.Add(key);
                    }

                    lastSfn = sfn;
                    lastOrig = orig;
                    lastSourceIdx = srcIdx;
                    handleSourceIndices[i] = srcIdx;
                }

                using var writer = MmapSidecarStreamingWriter.BeginCore(
                    tempPath,
                    signatureHash ?? string.Empty,
                    schemaVersion,
                    lastIndexedUtcTicks: 0L,
                    commitGeneration: commitGeneration,
                    recordsOrderedByUniqueId: true);

                for (var i = 0; i < sourceEntries.Count; i++)
                {
                    var (sfn, orig) = sourceEntries[i];
                    writer.RegisterSourceFile(sfn, orig, AssetHandleOrigin.Intern(sfn, orig).UniqueIdPrefix);
                }

                for (var i = 0; i < orderedHandles.Count; i++)
                {
                    var h = orderedHandles[i];
                    writer.AddAsset(
                        sourceIndex: handleSourceIndices[i],
                        pathId: h.PathID,
                        typeId: (int)h.Type,
                        byteStart: h.ByteStart,
                        byteSize: h.ByteSize,
                        name: (h.Name ?? string.Empty).AsSpan(),
                        container: (h.Container ?? string.Empty).AsSpan(),
                        explicitUniqueId: (h.UniqueID ?? string.Empty).AsSpan());
                }

                if (!writer.TryComplete(beforeValidateHook, out var error))
                {
                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        Logger.Warning(error);
                    }

                    return false;
                }

                stagedTempPath = tempPath;
                staged = true;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to stage mmap .idx sidecar '{idxPath}': {ex.Message}");
                return false;
            }
            finally
            {
                if (!staged)
                {
                    TryDeleteFileQuietly(tempPath);
                }
            }
        }

        internal static bool TryPublishStagedSidecar(string stagedTempPath, string idxPath, bool alreadyValidated = false)
        {
            if (string.IsNullOrWhiteSpace(stagedTempPath))
            {
                return false;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(idxPath) || !File.Exists(stagedTempPath))
                {
                    return false;
                }

                if (!alreadyValidated && !ValidateFileImageCore(stagedTempPath, expectedSignature: null, expectedSchemaVersion: null, expectedCommitGeneration: null, validateChecksum: true, out _, out _))
                {
                    Logger.Warning($"Refused to publish invalid mmap .idx sidecar '{stagedTempPath}' over '{idxPath}'.");
                    TryDeleteFileQuietly(stagedTempPath);
                    return false;
                }

                File.Move(stagedTempPath, idxPath, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to publish mmap .idx sidecar '{idxPath}': {ex.Message}");
                TryDeleteFileQuietly(stagedTempPath);
                return false;
            }
            finally
            {
                UnregisterActiveStagedPath(stagedTempPath);
            }
        }

        public static bool ValidateFileImage(
            string filePath,
            string expectedSignature,
            int expectedSchemaVersion,
            out MmapIndexHeader header)
        {
            return ValidateFileImageCore(
                filePath,
                expectedSignature ?? string.Empty,
                expectedSchemaVersion,
                expectedCommitGeneration: null,
                validateChecksum: true,
                out header,
                out _);
        }

        public static bool ValidateFileImage(
            ReadOnlySpan<byte> fileSpan,
            string expectedSignature,
            int expectedSchemaVersion,
            out MmapIndexHeader header)
        {
            header = default;
            if (fileSpan.Length < 16)
            {
                return false;
            }

            var magic = BinaryPrimitives.ReadUInt64LittleEndian(fileSpan.Slice(0, 8));
            var version = BinaryPrimitives.ReadUInt32LittleEndian(fileSpan.Slice(8, 4));
            if (magic != MagicValue)
            {
                return false;
            }

            var normalizedSig = expectedSignature ?? string.Empty;
            var maxSigBytes = Encoding.UTF8.GetMaxByteCount(normalizedSig.Length);
            byte[]? rentedExpectedSig = null;
            Span<byte> sigBuf = maxSigBytes <= 256
                ? stackalloc byte[256]
                : (rentedExpectedSig = ArrayPool<byte>.Shared.Rent(maxSigBytes));
            try
            {
                var sigLen = Encoding.UTF8.GetBytes(normalizedSig.AsSpan(), sigBuf);
                var expectedSigUtf8 = sigBuf.Slice(0, sigLen);

                if (version == LegacyFormatVersion)
                {
                    if (fileSpan.Length < HeaderSize)
                    {
                        return false;
                    }

                    header = MemoryMarshal.Read<MmapIndexHeader>(fileSpan);
                    if (!ValidateHeaderV1Layout(in header, fileSpan.Length, expectedSigUtf8, hasExpectedSignature: true, expectedSchemaVersion))
                    {
                        header = default;
                        return false;
                    }

                    var storedSigSpan = fileSpan.Slice((int)(header.StringPoolOffset + header.SignatureOffset), header.SignatureLength);
                    if (!storedSigSpan.SequenceEqual(expectedSigUtf8))
                    {
                        header = default;
                        return false;
                    }
                }
                else if (version == CurrentFormatVersion)
                {
                    if (fileSpan.Length < HeaderV2Size)
                    {
                        return false;
                    }

                    var headerV2 = MemoryMarshal.Read<MmapIndexHeaderV2>(fileSpan);
                    if (!ValidateHeaderV2Layout(in headerV2, fileSpan.Length, expectedSigUtf8, hasExpectedSignature: true, expectedSchemaVersion, expectedCommitGeneration: null))
                    {
                        return false;
                    }

                    var storedSigSpan = fileSpan.Slice((int)(headerV2.MetaPoolOffset + headerV2.SignatureOffset), headerV2.SignatureLength);
                    if (!storedSigSpan.SequenceEqual(expectedSigUtf8))
                    {
                        return false;
                    }

                    header = headerV2.ToPublicHeader();
                }
                else
                {
                    return false;
                }
            }
            finally
            {
                if (rentedExpectedSig != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedExpectedSig);
                }
            }

            return ComputeFileChecksum(fileSpan) == header.PayloadChecksum;
        }

        private static bool ValidateFileImageCore(
            string filePath,
            string? expectedSignature,
            int? expectedSchemaVersion,
            long? expectedCommitGeneration,
            bool validateChecksum,
            out MmapIndexHeader header,
            out MmapIndexHeaderV2 headerV2)
        {
            header = default;
            headerV2 = default;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return false;
            }

            var maxSigBytes = Encoding.UTF8.GetMaxByteCount(expectedSignature?.Length ?? 0);
            Span<byte> sigStack = stackalloc byte[256];
            byte[]? rentedExpectedSig = null;
            try
            {
                using var fs = new FileStream(filePath, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.ReadWrite | FileShare.Delete,
                    BufferSize = 0,
                    Options = FileOptions.SequentialScan
                });

                var fileHandle = fs.SafeFileHandle;
                var fileLength = RandomAccess.GetLength(fileHandle);
                var hasExpectedSig = expectedSignature != null;
                Span<byte> sigTarget = hasExpectedSig
                    ? (maxSigBytes <= sigStack.Length
                        ? sigStack
                        : (rentedExpectedSig = ArrayPool<byte>.Shared.Rent(maxSigBytes)))
                    : default;
                ReadOnlySpan<byte> expectedSigUtf8 = hasExpectedSig
                    ? sigTarget.Slice(0, Encoding.UTF8.GetBytes(expectedSignature!.AsSpan(), sigTarget))
                    : default;

                return ValidateFileHandle(
                    fileHandle,
                    fileLength,
                    expectedSigUtf8,
                    hasExpectedSig,
                    expectedSchemaVersion,
                    expectedCommitGeneration,
                    validateChecksum,
                    out header,
                    out headerV2);
            }
            catch
            {
                header = default;
                headerV2 = default;
                return false;
            }
            finally
            {
                if (rentedExpectedSig != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedExpectedSig);
                }
            }
        }

        private static bool ValidateFileHandle(
            SafeFileHandle fileHandle,
            long fileLength,
            ReadOnlySpan<byte> expectedSigUtf8,
            bool hasExpectedSig,
            int? expectedSchemaVersion,
            long? expectedCommitGeneration,
            bool validateChecksum,
            out MmapIndexHeader header,
            out MmapIndexHeaderV2 headerV2)
        {
            header = default;
            headerV2 = default;
            if (fileLength < 16)
            {
                return false;
            }

            Span<byte> prefix = stackalloc byte[16];
            if (!ReadExactAt(fileHandle, 0, prefix))
            {
                return false;
            }

            var magic = BinaryPrimitives.ReadUInt64LittleEndian(prefix.Slice(0, 8));
            var formatVersion = BinaryPrimitives.ReadUInt32LittleEndian(prefix.Slice(8, 4));
            if (magic != MagicValue)
            {
                return false;
            }

            if (formatVersion == LegacyFormatVersion)
            {
                if (expectedCommitGeneration.HasValue && expectedCommitGeneration.Value != 0)
                {
                    return false;
                }

                if (fileLength < HeaderSize)
                {
                    return false;
                }

                var headerBytes = ArrayPool<byte>.Shared.Rent(HeaderSize);
                try
                {
                    if (!ReadExactAt(fileHandle, 0, headerBytes.AsSpan(0, HeaderSize)))
                    {
                        return false;
                    }

                    header = MemoryMarshal.Read<MmapIndexHeader>(headerBytes.AsSpan(0, HeaderSize));
                    if (!ValidateHeaderV1Layout(in header, fileLength, expectedSigUtf8, hasExpectedSig, expectedSchemaVersion))
                    {
                        header = default;
                        return false;
                    }

                    var sigFileOffset = header.StringPoolOffset + header.SignatureOffset;
                    if (!VerifySignatureAndChecksum(
                        fileHandle,
                        fileLength,
                        headerBytes.AsSpan(0, HeaderSize),
                        header.PayloadChecksum,
                        sigFileOffset,
                        header.SignatureLength,
                        header.SignatureHash64,
                        expectedSigUtf8,
                        hasExpectedSig,
                        validateChecksum))
                    {
                        header = default;
                        return false;
                    }

                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(headerBytes);
                }
            }

            if (formatVersion == CurrentFormatVersion)
            {
                if (fileLength < HeaderV2Size)
                {
                    return false;
                }

                var headerBytes = ArrayPool<byte>.Shared.Rent(HeaderV2Size);
                try
                {
                    if (!ReadExactAt(fileHandle, 0, headerBytes.AsSpan(0, HeaderV2Size)))
                    {
                        return false;
                    }

                    headerV2 = MemoryMarshal.Read<MmapIndexHeaderV2>(headerBytes.AsSpan(0, HeaderV2Size));
                    if (!ValidateHeaderV2Layout(in headerV2, fileLength, expectedSigUtf8, hasExpectedSig, expectedSchemaVersion, expectedCommitGeneration))
                    {
                        headerV2 = default;
                        return false;
                    }

                    var sigFileOffset = headerV2.MetaPoolOffset + headerV2.SignatureOffset;
                    if (!VerifySignatureAndChecksum(
                        fileHandle,
                        fileLength,
                        headerBytes.AsSpan(0, HeaderV2Size),
                        headerV2.PayloadChecksum,
                        sigFileOffset,
                        headerV2.SignatureLength,
                        headerV2.SignatureHash64,
                        expectedSigUtf8,
                        hasExpectedSig,
                        validateChecksum))
                    {
                        headerV2 = default;
                        return false;
                    }

                    header = headerV2.ToPublicHeader();
                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(headerBytes);
                }
            }

            return false;
        }

        private static bool VerifySignatureAndChecksum(
            SafeFileHandle fileHandle,
            long fileLength,
            ReadOnlySpan<byte> headerBytes,
            ulong expectedChecksum,
            long sigFileOffset,
            int sigLength,
            ulong expectedSigHash64,
            ReadOnlySpan<byte> expectedSigUtf8,
            bool hasExpectedSig,
            bool validateChecksum)
        {
            if (!validateChecksum)
            {
                if (sigLength <= 0)
                {
                    return true;
                }

                var sigBufOnly = ArrayPool<byte>.Shared.Rent(sigLength);
                try
                {
                    var sigSpan = sigBufOnly.AsSpan(0, sigLength);
                    if (!ReadExactAt(fileHandle, sigFileOffset, sigSpan))
                    {
                        return false;
                    }

                    return hasExpectedSig
                        ? sigSpan.SequenceEqual(expectedSigUtf8)
                        : ComputeXxHash64(sigSpan) == expectedSigHash64;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(sigBufOnly);
                }
            }

            var headerSize = headerBytes.Length;
            var seed = ComputeXxHash64(headerBytes.Slice(0, 16), 0x9E3779B97F4A7C15UL);
            var streamHasher = new IncrementalXxHash64(seed);
            if (headerSize > 24)
            {
                streamHasher.Append(headerBytes.Slice(24, headerSize - 24));
            }

            byte[]? rentedSig = sigLength > 0 ? ArrayPool<byte>.Shared.Rent(sigLength) : null;
            var sigEndOffset = sigFileOffset + sigLength;
            var sigCaptured = 0;

            long remaining = fileLength - headerSize;
            byte[]? chunk = remaining > 0 ? ArrayPool<byte>.Shared.Rent(GetAdaptiveCopyBufferSize(remaining)) : null;
            try
            {
                long readOffset = headerSize;
                while (remaining > 0 && chunk != null)
                {
                    var toRead = (int)Math.Min(chunk.Length, remaining);
                    var read = RandomAccess.Read(fileHandle, chunk.AsSpan(0, toRead), readOffset);
                    if (read <= 0)
                    {
                        return false;
                    }

                    var dataSpan = chunk.AsSpan(0, read);
                    streamHasher.Append(dataSpan);

                    if (rentedSig != null && sigCaptured < sigLength)
                    {
                        var chunkEnd = readOffset + read;
                        var overlapStart = Math.Max(readOffset, sigFileOffset);
                        var overlapEnd = Math.Min(chunkEnd, sigEndOffset);
                        if (overlapEnd > overlapStart)
                        {
                            var srcStart = (int)(overlapStart - readOffset);
                            var dstStart = (int)(overlapStart - sigFileOffset);
                            var count = (int)(overlapEnd - overlapStart);
                            dataSpan.Slice(srcStart, count).CopyTo(rentedSig.AsSpan(dstStart, count));
                            sigCaptured += count;
                        }
                    }

                    readOffset += read;
                    remaining -= read;
                }

                if (rentedSig != null)
                {
                    if (sigCaptured != sigLength)
                    {
                        return false;
                    }

                    var capturedSpan = rentedSig.AsSpan(0, sigLength);
                    if (hasExpectedSig)
                    {
                        if (!capturedSpan.SequenceEqual(expectedSigUtf8))
                        {
                            return false;
                        }
                    }
                    else if (ComputeXxHash64(capturedSpan) != expectedSigHash64)
                    {
                        return false;
                    }
                }

                return streamHasher.FinalizeHash() == expectedChecksum;
            }
            finally
            {
                if (chunk != null)
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }

                if (rentedSig != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedSig);
                }
            }
        }

        internal static bool ValidateHeaderV2Layout(
            in MmapIndexHeaderV2 header,
            long fileLength,
            string? expectedSignature,
            int? expectedSchemaVersion,
            long? expectedCommitGeneration)
        {
            if (expectedSignature == null)
            {
                return ValidateHeaderV2Layout(in header, fileLength, ReadOnlySpan<byte>.Empty, hasExpectedSignature: false, expectedSchemaVersion, expectedCommitGeneration);
            }

            var maxBytes = Encoding.UTF8.GetMaxByteCount(expectedSignature.Length);
            byte[]? rented = null;
            Span<byte> utf8Buf = maxBytes <= 256 ? stackalloc byte[256] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
            try
            {
                var written = Encoding.UTF8.GetBytes(expectedSignature.AsSpan(), utf8Buf);
                return ValidateHeaderV2Layout(in header, fileLength, utf8Buf.Slice(0, written), hasExpectedSignature: true, expectedSchemaVersion, expectedCommitGeneration);
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private static bool ValidateHeaderV2Layout(
            in MmapIndexHeaderV2 header,
            long fileLength,
            ReadOnlySpan<byte> expectedSigUtf8,
            bool hasExpectedSignature,
            int? expectedSchemaVersion,
            long? expectedCommitGeneration)
        {
            if (header.Magic != MagicValue
                || header.FormatVersion != CurrentFormatVersion
                || (expectedSchemaVersion.HasValue && header.SchemaVersion != expectedSchemaVersion.Value)
                || (expectedCommitGeneration.HasValue && header.CommitGeneration != expectedCommitGeneration.Value)
                || header.TotalFileBytes != fileLength
                || header.RecordCount < 0
                || header.SourceFileCount < 0
                || header.PathSegmentCount < 0
                || header.DirNodeCount < 0
                || header.CustomUniqueIdCount < 0)
            {
                return false;
            }

            if (!TryValidateContiguousSection(HeaderV2Size, header.RecordCount, AssetRecordV2Size, fileLength, header.RecordsOffset, header.RecordsLength, out var next))
            {
                return false;
            }

            if (!TryValidateContiguousSection(next, header.SourceFileCount, SourceRecordV2Size, fileLength, header.SourceFilesOffset, header.SourceFilesLength, out next))
            {
                return false;
            }

            if (!TryValidateContiguousSection(next, header.PathSegmentCount, PathSegmentRecordV2Size, fileLength, header.PathSegmentsOffset, header.PathSegmentsLength, out next))
            {
                return false;
            }

            if (!TryValidateContiguousSection(next, header.DirNodeCount, DirNodeRecordV2Size, fileLength, header.DirNodesOffset, header.DirNodesLength, out next))
            {
                return false;
            }

            if (!TryValidateContiguousSection(next, header.CustomUniqueIdCount, CustomUniqueIdRecordV2Size, fileLength, header.CustomUniqueIdsOffset, header.CustomUniqueIdsLength, out next))
            {
                return false;
            }

            if (header.MetaPoolOffset != next || header.MetaPoolLength < 0 || header.MetaPoolLength > fileLength - next)
            {
                return false;
            }

            next += header.MetaPoolLength;
            if (header.NamePoolOffset != next || header.NamePoolLength < 0 || header.NamePoolLength > fileLength - next)
            {
                return false;
            }

            next += header.NamePoolLength;
            if (header.PathSegmentPoolOffset != next || header.PathSegmentPoolLength < 0 || header.PathSegmentPoolLength != fileLength - next)
            {
                return false;
            }

            if (header.SignatureOffset < 0
                || header.SignatureLength < 0
                || header.SignatureOffset > header.MetaPoolLength
                || header.SignatureLength > header.MetaPoolLength - header.SignatureOffset)
            {
                return false;
            }

            if (hasExpectedSignature)
            {
                return header.SignatureLength == expectedSigUtf8.Length
                    && header.SignatureHash64 == ComputeXxHash64(expectedSigUtf8);
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryValidateContiguousSection(
            long expectedOffset,
            int count,
            int recordSize,
            long fileLength,
            long actualOffset,
            long actualLength,
            out long nextOffset)
        {
            nextOffset = expectedOffset;
            if (count < 0 || recordSize <= 0 || expectedOffset > fileLength || count > (fileLength - expectedOffset) / recordSize)
            {
                return false;
            }

            var expectedLength = (long)count * recordSize;
            if (actualOffset != expectedOffset || actualLength != expectedLength)
            {
                return false;
            }

            nextOffset = expectedOffset + expectedLength;
            return true;
        }

        private static bool ValidateHeaderV1Layout(
            in MmapIndexHeader header,
            long fileLength,
            ReadOnlySpan<byte> expectedSigUtf8,
            bool hasExpectedSignature,
            int? expectedSchemaVersion)
        {
            if (header.Magic != MagicValue
                || header.FormatVersion != LegacyFormatVersion
                || (expectedSchemaVersion.HasValue && header.SchemaVersion != expectedSchemaVersion.Value)
                || header.TotalFileBytes != fileLength
                || header.RecordCount < 0
                || header.SourceFileCount < 0)
            {
                return false;
            }

            if (!TryValidateContiguousSection(HeaderSize, header.SourceFileCount, SourceRecordSize, fileLength, header.SourceFilesOffset, header.SourceFilesLength, out var next))
            {
                return false;
            }

            if (!TryValidateContiguousSection(next, header.RecordCount, AssetRecordSize, fileLength, header.RecordsOffset, header.RecordsLength, out next))
            {
                return false;
            }

            if (header.StringPoolOffset != next || header.StringPoolLength < 0 || header.StringPoolLength != fileLength - next)
            {
                return false;
            }

            if (header.SignatureOffset < 0
                || header.SignatureLength < 0
                || header.SignatureOffset > header.StringPoolLength
                || header.SignatureLength > header.StringPoolLength - header.SignatureOffset)
            {
                return false;
            }

            if (hasExpectedSignature)
            {
                return header.SignatureLength == expectedSigUtf8.Length
                    && header.SignatureHash64 == ComputeXxHash64(expectedSigUtf8);
            }

            return true;
        }

        internal static bool ReadExactAt(SafeFileHandle handle, long offset, Span<byte> destination)
        {
            var total = 0;
            while (total < destination.Length)
            {
                var read = RandomAccess.Read(handle, destination.Slice(total), offset + total);
                if (read <= 0)
                {
                    return false;
                }

                total += read;
            }

            return true;
        }

        [InlineArray(32)]
        private struct HashBuffer32
        {
            private byte _element0;
        }

        internal ref struct IncrementalXxHash64
        {
            private const ulong Prime64_1 = 11400714785074694791UL;
            private const ulong Prime64_2 = 14029467366897019727UL;
            private const ulong Prime64_3 = 1609587929392839161UL;
            private const ulong Prime64_4 = 9650029242287828579UL;
            private const ulong Prime64_5 = 2870177450012600261UL;

            private readonly ulong _seed;
            private ulong _v1;
            private ulong _v2;
            private ulong _v3;
            private ulong _v4;
            private ulong _totalLength;
            private HashBuffer32 _mem;
            private int _memSize;

            public IncrementalXxHash64(ulong seed)
            {
                _seed = seed;
                _v1 = seed + Prime64_1 + Prime64_2;
                _v2 = seed + Prime64_2;
                _v3 = seed;
                _v4 = seed - Prime64_1;
                _totalLength = 0;
                _mem = default;
                _memSize = 0;
            }

            public void Append(scoped ReadOnlySpan<byte> data)
            {
                var offset = 0;
                var length = data.Length;
                _totalLength += (ulong)length;
                Span<byte> mem = _mem;

                if (_memSize + length < 32)
                {
                    data.CopyTo(mem.Slice(_memSize));
                    _memSize += length;
                    return;
                }

                if (_memSize > 0)
                {
                    var fill = 32 - _memSize;
                    data.Slice(0, fill).CopyTo(mem.Slice(_memSize));
                    ProcessStripe(mem);
                    offset += fill;
                    _memSize = 0;
                }

                while (offset + 32 <= length)
                {
                    ProcessStripe(data.Slice(offset, 32));
                    offset += 32;
                }

                if (offset < length)
                {
                    var rem = length - offset;
                    data.Slice(offset, rem).CopyTo(mem);
                    _memSize = rem;
                }
            }

            public ulong FinalizeHash()
            {
                ulong h64;
                if (_totalLength >= 32)
                {
                    h64 = BitOperations.RotateLeft(_v1, 1)
                        + BitOperations.RotateLeft(_v2, 7)
                        + BitOperations.RotateLeft(_v3, 12)
                        + BitOperations.RotateLeft(_v4, 18);
                    h64 = MergeRound(h64, _v1);
                    h64 = MergeRound(h64, _v2);
                    h64 = MergeRound(h64, _v3);
                    h64 = MergeRound(h64, _v4);
                }
                else
                {
                    h64 = _seed + Prime64_5;
                }

                h64 += _totalLength;

                var offset = 0;
                ReadOnlySpan<byte> mem = _mem;
                var rem = mem.Slice(0, _memSize);
                while (offset + 8 <= rem.Length)
                {
                    var k1 = Round(0UL, BinaryPrimitives.ReadUInt64LittleEndian(rem.Slice(offset, 8)));
                    h64 ^= k1;
                    h64 = (BitOperations.RotateLeft(h64, 27) * Prime64_1) + Prime64_4;
                    offset += 8;
                }

                if (offset + 4 <= rem.Length)
                {
                    h64 ^= BinaryPrimitives.ReadUInt32LittleEndian(rem.Slice(offset, 4)) * Prime64_1;
                    h64 = (BitOperations.RotateLeft(h64, 23) * Prime64_2) + Prime64_3;
                    offset += 4;
                }

                while (offset < rem.Length)
                {
                    h64 ^= rem[offset] * Prime64_5;
                    h64 = BitOperations.RotateLeft(h64, 11) * Prime64_1;
                    offset++;
                }

                h64 ^= h64 >> 33;
                h64 *= Prime64_2;
                h64 ^= h64 >> 29;
                h64 *= Prime64_3;
                h64 ^= h64 >> 32;
                return h64;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void ProcessStripe(scoped ReadOnlySpan<byte> stripe)
            {
                _v1 = Round(_v1, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(0, 8)));
                _v2 = Round(_v2, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(8, 8)));
                _v3 = Round(_v3, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(16, 8)));
                _v4 = Round(_v4, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(24, 8)));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ulong Round(ulong acc, ulong input)
            {
                acc += input * Prime64_2;
                acc = BitOperations.RotateLeft(acc, 31);
                acc *= Prime64_1;
                return acc;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ulong MergeRound(ulong acc, ulong val)
            {
                val = Round(0UL, val);
                acc ^= val;
                acc = (acc * Prime64_1) + Prime64_4;
                return acc;
            }
        }

        public static bool TryLoadHandles(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            out List<AssetHandle> handles)
        {
            return TryLoadHandles(
                idxPath,
                expectedSignature,
                expectedSchemaVersion,
                DefaultFullMapThresholdBytes,
                out handles,
                DefaultWindowSizeBytes);
        }

        internal static bool TryLoadHandles(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            long fullMapThresholdBytes,
            out List<AssetHandle> handles,
            long windowSizeBytes = DefaultWindowSizeBytes)
        {
            handles = new List<AssetHandle>();
            if (!TryOpenSnapshot(
                idxPath,
                expectedSignature,
                expectedSchemaVersion,
                fullMapThresholdBytes,
                out var snapshot,
                windowSizeBytes) || snapshot == null)
            {
                return false;
            }

            try
            {
                using (snapshot)
                {
                    handles = snapshot.MaterializeHandles();
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: idxPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to materialize handles from mmap sidecar '{idxPath}'; falling back to SQLite: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                handles = new List<AssetHandle>();
                return false;
            }
        }

        public static bool TryLoadIntoArena(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            ProjectIndex targetIndex,
            out List<SourceFileMetadata>? sourceFiles)
        {
            return TryLoadIntoArena(idxPath, expectedSignature, expectedSchemaVersion, targetIndex, out sourceFiles, out _);
        }

        internal static bool TryLoadIntoArena(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            ProjectIndex targetIndex,
            out List<SourceFileMetadata>? sourceFiles,
            out bool hasMissingOriginalPaths)
        {
            return TryLoadIntoArena(
                idxPath,
                expectedSignature,
                expectedSchemaVersion,
                targetIndex,
                DefaultFullMapThresholdBytes,
                out sourceFiles,
                out hasMissingOriginalPaths,
                DefaultWindowSizeBytes);
        }

        internal static bool TryLoadIntoArena(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            ProjectIndex targetIndex,
            long fullMapThresholdBytes,
            out List<SourceFileMetadata>? sourceFiles,
            out bool hasMissingOriginalPaths,
            long windowSizeBytes = DefaultWindowSizeBytes,
            long? expectedCommitGeneration = null)
        {
            ArgumentNullException.ThrowIfNull(targetIndex);
            sourceFiles = null;
            hasMissingOriginalPaths = false;

            if (!TryOpenSnapshot(
                idxPath,
                expectedSignature,
                expectedSchemaVersion,
                fullMapThresholdBytes,
                out var snapshot,
                windowSizeBytes,
                expectedCommitGeneration) || snapshot == null)
            {
                return false;
            }

            try
            {
                using (snapshot)
                {
                    snapshot.PopulateArena(targetIndex, out var loadedSources, out hasMissingOriginalPaths);
                    sourceFiles = loadedSources;
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: idxPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to load mmap sidecar '{idxPath}' into arena; falling back to SQLite: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                targetIndex.Clear();
                sourceFiles = null;
                hasMissingOriginalPaths = false;
                return false;
            }
        }

        internal static bool TryLoadFilteredIntoArena(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            HashSet<(string SerializedFileName, string OriginalPath)> allowedSources,
            ProjectIndex targetIndex,
            out List<SourceFileMetadata>? sourceFiles)
        {
            return TryLoadFilteredIntoArena(
                idxPath,
                expectedSignature,
                expectedSchemaVersion,
                allowedSources,
                targetIndex,
                DefaultFullMapThresholdBytes,
                out sourceFiles,
                DefaultWindowSizeBytes);
        }

        internal static bool TryLoadFilteredIntoArena(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            HashSet<(string SerializedFileName, string OriginalPath)> allowedSources,
            ProjectIndex targetIndex,
            long fullMapThresholdBytes,
            out List<SourceFileMetadata>? sourceFiles,
            long windowSizeBytes = DefaultWindowSizeBytes,
            long? expectedCommitGeneration = null)
        {
            ArgumentNullException.ThrowIfNull(targetIndex);
            sourceFiles = null;

            if (string.IsNullOrWhiteSpace(expectedSignature)
                || allowedSources == null
                || allowedSources.Count == 0
                || !TryOpenSnapshot(
                    idxPath,
                    expectedSignature,
                    expectedSchemaVersion,
                    fullMapThresholdBytes,
                    out var snapshot,
                    windowSizeBytes,
                    expectedCommitGeneration)
                || snapshot == null)
            {
                return false;
            }

            try
            {
                using (snapshot)
                {
                    var added = snapshot.PopulateArenaFiltered(targetIndex, allowedSources, out var loadedSources);
                    if (added <= 0)
                    {
                        targetIndex.Clear();
                        sourceFiles = null;
                        return false;
                    }

                    sourceFiles = loadedSources;
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: idxPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to load filtered mmap sidecar '{idxPath}' into arena; falling back to SQLite: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                targetIndex.Clear();
                sourceFiles = null;
                return false;
            }
        }

        public static bool TryOpenSnapshot(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            out MmapProjectIndexSnapshot? snapshot)
        {
            return TryOpenSnapshot(
                idxPath,
                expectedSignature,
                expectedSchemaVersion,
                DefaultFullMapThresholdBytes,
                out snapshot,
                DefaultWindowSizeBytes);
        }

        public static bool TryOpenSnapshot(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            out MmapProjectIndexSnapshot? snapshot,
            long? expectedCommitGeneration)
        {
            return TryOpenSnapshot(
                idxPath,
                expectedSignature,
                expectedSchemaVersion,
                DefaultFullMapThresholdBytes,
                out snapshot,
                DefaultWindowSizeBytes,
                expectedCommitGeneration);
        }

        internal static unsafe bool TryOpenSnapshot(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            long fullMapThresholdBytes,
            out MmapProjectIndexSnapshot? snapshot,
            long windowSizeBytes = DefaultWindowSizeBytes,
            long? expectedCommitGeneration = null,
            bool validateChecksum = true)
        {
            snapshot = null;
            if (string.IsNullOrWhiteSpace(idxPath) || !File.Exists(idxPath))
            {
                return false;
            }

            FileStream? fileStream = null;
            MemoryMappedFile? mmf = null;
            MemoryMappedViewAccessor? accessor = null;
            var ptrAcquired = false;
            byte[]? rentedExpectedSig = null;

            try
            {
                fileStream = new FileStream(idxPath, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read | FileShare.Delete,
                    BufferSize = 0,
                    Options = FileOptions.SequentialScan
                });

                var fileHandle = fileStream.SafeFileHandle;
                var fileLengthLong = RandomAccess.GetLength(fileHandle);
                if (fileLengthLong < 16)
                {
                    fileStream.Dispose();
                    return false;
                }

                var normalizedSig = expectedSignature ?? string.Empty;
                var maxSigBytes = Encoding.UTF8.GetMaxByteCount(normalizedSig.Length);
                Span<byte> sigBuf = maxSigBytes <= 256
                    ? stackalloc byte[256]
                    : (rentedExpectedSig = ArrayPool<byte>.Shared.Rent(maxSigBytes));
                var sigLen = Encoding.UTF8.GetBytes(normalizedSig.AsSpan(), sigBuf);
                if (!ValidateFileHandle(
                    fileHandle,
                    fileLengthLong,
                    sigBuf.Slice(0, sigLen),
                    hasExpectedSig: true,
                    expectedSchemaVersion,
                    expectedCommitGeneration,
                    validateChecksum,
                    out var header,
                    out var headerV2))
                {
                    fileStream.Dispose();
                    return false;
                }

                mmf = MemoryMappedFile.CreateFromFile(
                    fileStream,
                    mapName: null,
                    capacity: fileLengthLong,
                    MemoryMappedFileAccess.Read,
                    HandleInheritability.None,
                    leaveOpen: true);

                var threshold = Math.Max(0L, fullMapThresholdBytes);
                if (fileLengthLong > threshold)
                {
                    snapshot = header.FormatVersion == CurrentFormatVersion
                        ? new MmapProjectIndexSnapshot(fileStream, mmf, fileLengthLong, headerV2, normalizedSig, windowSizeBytes)
                        : new MmapProjectIndexSnapshot(fileStream, mmf, fileLengthLong, header, normalizedSig, windowSizeBytes);
                    return true;
                }

                accessor = mmf.CreateViewAccessor(0, fileLengthLong, MemoryMappedFileAccess.Read);
                byte* rawPtr = null;
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref rawPtr);
                ptrAcquired = true;
                var basePtr = rawPtr + accessor.PointerOffset;

                snapshot = header.FormatVersion == CurrentFormatVersion
                    ? new MmapProjectIndexSnapshot(fileStream, mmf, accessor, basePtr, fileLengthLong, headerV2, normalizedSig)
                    : new MmapProjectIndexSnapshot(fileStream, mmf, accessor, basePtr, fileLengthLong, header, normalizedSig);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: idxPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to open mmap sidecar snapshot '{idxPath}'; falling back to SQLite: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                ReleaseResources(ref ptrAcquired, ref accessor, ref mmf, ref fileStream);
                snapshot = null;
                return false;
            }
            finally
            {
                if (rentedExpectedSig != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedExpectedSig);
                }
            }
        }

        private static void ReleaseResources(
            ref bool ptrAcquired,
            ref MemoryMappedViewAccessor? accessor,
            ref MemoryMappedFile? mmf,
            ref FileStream? fileStream)
        {
            if (ptrAcquired && accessor != null)
            {
                try { accessor.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
                ptrAcquired = false;
            }

            try { accessor?.Dispose(); } catch { }
            accessor = null;
            try { mmf?.Dispose(); } catch { }
            mmf = null;
            try { fileStream?.Dispose(); } catch { }
            fileStream = null;
        }

        public static ulong ComputeFileChecksum(ReadOnlySpan<byte> fileSpan)
        {
            var seed = ComputeXxHash64(fileSpan.Slice(0, 16), 0x9E3779B97F4A7C15UL);
            return ComputeXxHash64(fileSpan.Slice(24), seed);
        }

        public static ulong ComputeXxHash64(ReadOnlySpan<byte> data, ulong seed = 0)
        {
            return XxHash64.Compute(data, seed);
        }

        internal static int[] BuildOrderedUniqueArenaIndices(AssetIndexArena arena)
        {
            ArgumentNullException.ThrowIfNull(arena);
            int[] result = Array.Empty<int>();
            arena.ExecuteReadLocked(0, (view, _) =>
            {
                var count = view.Count;
                if (count == 0)
                {
                    result = Array.Empty<int>();
                    return;
                }

                var indices = new int[count];
                for (var i = 0; i < count; i++)
                {
                    indices[i] = i;
                }

                if (count > 1)
                {
                    var depthLimit = 2 * BitOperations.Log2((uint)count);
                    IntroSortArenaIndices(in view, indices, 0, count - 1, depthLimit);

                    var write = 0;
                    for (var read = 1; read < count; read++)
                    {
                        if (CompareArenaUniqueId(in view, indices[write], indices[read]) == 0)
                        {
                            indices[write] = indices[read];
                        }
                        else
                        {
                            indices[++write] = indices[read];
                        }
                    }

                    var uniqueCount = write + 1;
                    if (uniqueCount < count)
                    {
                        Array.Resize(ref indices, uniqueCount);
                    }
                }

                result = indices;
            });

            return result;
        }

        private static void IntroSortArenaIndices(
            in AssetIndexArena.ArenaReadView view,
            int[] indices,
            int lo,
            int hi,
            int depthLimit)
        {
            while (hi - lo > 16)
            {
                if (depthLimit == 0)
                {
                    HeapSortArenaIndices(in view, indices, lo, hi);
                    return;
                }

                depthLimit--;
                var mid = lo + ((hi - lo) >> 1);
                if (CompareArenaEntry(in view, indices[mid], indices[lo]) < 0) (indices[lo], indices[mid]) = (indices[mid], indices[lo]);
                if (CompareArenaEntry(in view, indices[hi], indices[lo]) < 0) (indices[lo], indices[hi]) = (indices[hi], indices[lo]);
                if (CompareArenaEntry(in view, indices[hi], indices[mid]) < 0) (indices[mid], indices[hi]) = (indices[hi], indices[mid]);

                var pivot = indices[mid];
                var i = lo;
                var j = hi;
                while (true)
                {
                    while (CompareArenaEntry(in view, indices[i], pivot) < 0) i++;
                    while (CompareArenaEntry(in view, indices[j], pivot) > 0) j--;
                    if (i >= j) break;
                    (indices[i], indices[j]) = (indices[j], indices[i]);
                    i++;
                    j--;
                }

                if (j - lo < hi - j)
                {
                    IntroSortArenaIndices(in view, indices, lo, j, depthLimit);
                    lo = j + 1;
                }
                else
                {
                    IntroSortArenaIndices(in view, indices, j + 1, hi, depthLimit);
                    hi = j;
                }
            }

            for (var i = lo + 1; i <= hi; i++)
            {
                var key = indices[i];
                var j = i - 1;
                while (j >= lo && CompareArenaEntry(in view, indices[j], key) > 0)
                {
                    indices[j + 1] = indices[j];
                    j--;
                }

                indices[j + 1] = key;
            }
        }

        private static void HeapSortArenaIndices(
            in AssetIndexArena.ArenaReadView view,
            int[] indices,
            int lo,
            int hi)
        {
            var n = hi - lo + 1;
            for (var i = n / 2 - 1; i >= 0; i--)
            {
                SiftDownArena(in view, indices, lo, i, n);
            }

            for (var i = n - 1; i > 0; i--)
            {
                (indices[lo], indices[lo + i]) = (indices[lo + i], indices[lo]);
                SiftDownArena(in view, indices, lo, 0, i);
            }
        }

        private static void SiftDownArena(
            in AssetIndexArena.ArenaReadView view,
            int[] indices,
            int lo,
            int root,
            int count)
        {
            while (true)
            {
                var child = root * 2 + 1;
                if (child >= count) break;
                if (child + 1 < count && CompareArenaEntry(in view, indices[lo + child], indices[lo + child + 1]) < 0)
                {
                    child++;
                }

                if (CompareArenaEntry(in view, indices[lo + root], indices[lo + child]) >= 0) break;
                (indices[lo + root], indices[lo + child]) = (indices[lo + child], indices[lo + root]);
                root = child;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int CompareArenaEntry(in AssetIndexArena.ArenaReadView view, int leftIndex, int rightIndex)
        {
            var cmp = CompareArenaUniqueId(in view, leftIndex, rightIndex);
            return cmp != 0 ? cmp : leftIndex.CompareTo(rightIndex);
        }

        private static int CompareArenaUniqueId(in AssetIndexArena.ArenaReadView view, int leftIndex, int rightIndex)
        {
            if (leftIndex == rightIndex)
            {
                return 0;
            }

            Span<byte> leftBuf = stackalloc byte[256];
            Span<byte> rightBuf = stackalloc byte[256];
            if (view.TryFormatUniqueIdUtf8(leftIndex, leftBuf, out var leftWritten)
                && view.TryFormatUniqueIdUtf8(rightIndex, rightBuf, out var rightWritten))
            {
                var leftUtf8 = leftBuf.Slice(0, leftWritten);
                var rightUtf8 = rightBuf.Slice(0, rightWritten);
                if (leftUtf8.IndexOfAnyInRange((byte)0x80, (byte)0xFF) < 0
                    && rightUtf8.IndexOfAnyInRange((byte)0x80, (byte)0xFF) < 0)
                {
                    return leftUtf8.SequenceCompareTo(rightUtf8);
                }

                return CompareUtf8AsOrdinalUtf16(leftUtf8, rightUtf8);
            }

            return string.CompareOrdinal(view.GetUniqueId(leftIndex), view.GetUniqueId(rightIndex));
        }

        private static int CompareUtf8AsOrdinalUtf16(ReadOnlySpan<byte> leftUtf8, ReadOnlySpan<byte> rightUtf8)
        {
            char[]? rentedLeft = null;
            char[]? rentedRight = null;
            Span<char> leftStack = stackalloc char[256];
            Span<char> rightStack = stackalloc char[256];
            try
            {
                Span<char> leftChars = leftUtf8.Length <= leftStack.Length
                    ? leftStack
                    : (rentedLeft = ArrayPool<char>.Shared.Rent(leftUtf8.Length));
                Span<char> rightChars = rightUtf8.Length <= rightStack.Length
                    ? rightStack
                    : (rentedRight = ArrayPool<char>.Shared.Rent(rightUtf8.Length));
                var leftLen = Encoding.UTF8.GetChars(leftUtf8, leftChars);
                var rightLen = Encoding.UTF8.GetChars(rightUtf8, rightChars);
                return leftChars.Slice(0, leftLen).SequenceCompareTo(rightChars.Slice(0, rightLen));
            }
            finally
            {
                if (rentedLeft != null) ArrayPool<char>.Shared.Return(rentedLeft);
                if (rentedRight != null) ArrayPool<char>.Shared.Return(rentedRight);
            }
        }

        internal static List<AssetHandle> NormalizeAndDeduplicateHandles(IReadOnlyCollection<AssetHandle> handles)
        {
            if (handles == null || handles.Count == 0)
            {
                return new List<AssetHandle>();
            }

            var lastById = new Dictionary<string, AssetHandle>(handles.Count, StringComparer.Ordinal);
            foreach (var h in handles)
            {
                if (h != null)
                {
                    lastById[h.UniqueID ?? string.Empty] = h;
                }
            }

            var count = lastById.Count;
            string[]? keys = null;
            AssetHandle[]? values = null;
            try
            {
                keys = ArrayPool<string>.Shared.Rent(count);
                values = ArrayPool<AssetHandle>.Shared.Rent(count);
                var i = 0;
                foreach (var kvp in lastById)
                {
                    keys[i] = kvp.Key;
                    values[i] = kvp.Value;
                    i++;
                }

                Array.Sort(keys, values, 0, count, StringComparer.Ordinal);
                var ordered = new List<AssetHandle>(count);
                CollectionsMarshal.SetCount(ordered, count);
                values.AsSpan(0, count).CopyTo(CollectionsMarshal.AsSpan(ordered));
                return ordered;
            }
            finally
            {
                if (keys != null) ArrayPool<string>.Shared.Return(keys, clearArray: true);
                if (values != null) ArrayPool<AssetHandle>.Shared.Return(values, clearArray: true);
            }
        }

        private sealed class SourcePairComparer : IEqualityComparer<(string SerializedFileName, string OriginalPath)>
        {
            public static readonly SourcePairComparer Ordinal = new(StringComparer.Ordinal);
            public static readonly SourcePairComparer OrdinalIgnoreCase = new(StringComparer.OrdinalIgnoreCase);

            private readonly StringComparer _comparer;

            private SourcePairComparer(StringComparer comparer) => _comparer = comparer;

            public bool Equals((string SerializedFileName, string OriginalPath) x, (string SerializedFileName, string OriginalPath) y) =>
                _comparer.Equals(x.SerializedFileName, y.SerializedFileName)
                && _comparer.Equals(x.OriginalPath, y.OriginalPath);

            public int GetHashCode((string SerializedFileName, string OriginalPath) obj) =>
                HashCode.Combine(_comparer.GetHashCode(obj.SerializedFileName), _comparer.GetHashCode(obj.OriginalPath));
        }
    }
}
