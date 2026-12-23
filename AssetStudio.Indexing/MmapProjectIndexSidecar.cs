using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AssetStudio.Indexing
{
    public readonly record struct SourceFileMetadata(string SerializedFileName, string OriginalPath);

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

    public sealed unsafe class MmapProjectIndexSnapshot : IDisposable
    {
        private const long OwnerAliveBit = 1L << 62;
        private readonly object _disposeWaitLock = new();
        private readonly object _windowLock = new();
        private readonly bool _isWindowed;
        private readonly long _windowSizeBytes;
        private FileStream? _fileStream;
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;
        private byte* _basePtr;
        private MemoryMappedViewAccessor? _windowAccessor;
        private byte* _windowBasePtr;
        private long _windowStartOffset;
        private long _windowLength;
        private bool _windowPtrAcquired;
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
            _windowSizeBytes = MmapProjectIndexSidecar.NormalizeWindowSize(windowSizeBytes);
            _fileStream = fileStream;
            _mmf = mmf;
            _fileLength = fileLength;
            Header = header;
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
        internal bool IsWindowed => _isWindowed;
        internal long MappedWindowBytes => _isWindowed
            ? Volatile.Read(ref _windowLength)
            : (Volatile.Read(ref _releaseStarted) == 0 && _accessor != null ? _fileLength : 0L);

        /// <summary>
        /// Zero-copy view over the mapped file bytes. Caller must ensure the snapshot is not disposed
        /// concurrently while the returned span is in use.
        /// </summary>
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

        /// <summary>
        /// Zero-copy view over source file records. Caller must ensure the snapshot is not disposed
        /// concurrently while the returned span is in use.
        /// </summary>
        public ReadOnlySpan<CompactSourceFileRecord> SourceFiles
        {
            get
            {
                var basePtr = GetActivePointer(out _);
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

        /// <summary>
        /// Zero-copy view over asset records. Caller must ensure the snapshot is not disposed
        /// concurrently while the returned span is in use.
        /// </summary>
        public ReadOnlySpan<CompactAssetRecord> Records
        {
            get
            {
                var basePtr = GetActivePointer(out _);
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

        /// <summary>
        /// Zero-copy view over the UTF-8 string pool. Caller must ensure the snapshot is not disposed
        /// concurrently while the returned span is in use.
        /// </summary>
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

        /// <summary>
        /// Zero-copy UTF-8 slice into the string pool. Caller must ensure the snapshot is not disposed
        /// concurrently while the returned span is in use.
        /// </summary>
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

            var poolPtr = basePtr + Header.StringPoolOffset;
            ValidateSlice(offset, length, Header.StringPoolLength);
            return new ReadOnlySpan<byte>(poolPtr + offset, length);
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

            lock (_windowLock)
            {
                GetWindowedStringSpanLocked(offset, length).CopyTo(destination);
                return true;
            }
        }

        internal int ReadSourceFilesChunk(int startIndex, Span<CompactSourceFileRecord> destination)
        {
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
            using var lease = AcquireViewLease();
            return ReadSectionChunkCore(
                in lease,
                Header.RecordsOffset,
                Header.RecordCount,
                MmapProjectIndexSidecar.AssetRecordSize,
                startIndex,
                destination);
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

        public TResult ReadWithLease<TResult>(Func<MmapProjectIndexSnapshot, TResult> reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            using var lease = AcquireViewLease();
            return reader(this);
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
                var poolPtr = lease.BasePtr + Header.StringPoolOffset;
                return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(poolPtr + offset, length));
            }

            lock (_windowLock)
            {
                return Encoding.UTF8.GetString(GetWindowedStringSpanLocked(offset, length));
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

            if (_isWindowed)
            {
                return MaterializeHandlesWindowed(in lease);
            }

            var basePtr = lease.BasePtr;
            var sourcePtr = (CompactSourceFileRecord*)(basePtr + Header.SourceFilesOffset);
            var sourceCount = Header.SourceFileCount;
            var recordPtr = (CompactAssetRecord*)(basePtr + Header.RecordsOffset);
            var poolPtr = basePtr + Header.StringPoolOffset;
            var poolLen = Header.StringPoolLength;

            var origins = new AssetHandleOrigin[sourceCount];
            var originPrefixUtf8 = new byte[sourceCount][];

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
                var origin = AssetHandleOrigin.Intern(serializedFileName, originalPath);
                origins[i] = origin;
                originPrefixUtf8[i] = Encoding.UTF8.GetBytes(origin.UniqueIdPrefix);
            }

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
                        var uniqueId = uidBytes.Length > 0
                            ? Encoding.UTF8.GetString(uidBytes)
                            : string.Empty;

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

            if (_isWindowed)
            {
                return PopulateArenaWindowed(in lease, targetIndex, out sourceFiles, out hasMissingOriginalPaths);
            }

            var basePtr = lease.BasePtr;
            var sourcePtr = (CompactSourceFileRecord*)(basePtr + Header.SourceFilesOffset);
            var sourceCount = Header.SourceFileCount;
            var recordPtr = (CompactAssetRecord*)(basePtr + Header.RecordsOffset);
            var poolPtr = basePtr + Header.StringPoolOffset;
            var poolLen = Header.StringPoolLength;

            sourceFiles = new List<SourceFileMetadata>(sourceCount);
            hasMissingOriginalPaths = false;

            var recordCount = Header.RecordCount;
            var origins = new AssetHandleOrigin[sourceCount];
            var originPrefixUtf8 = new byte[sourceCount][];
            var sourceHasMissingOriginalPath = new bool[sourceCount];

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

                sourceFiles.Add(new SourceFileMetadata(serializedFileName, originalPath));
                sourceHasMissingOriginalPath[i] = string.IsNullOrWhiteSpace(originalPath);
                var origin = AssetHandleOrigin.Intern(serializedFileName, originalPath);
                origins[i] = origin;
                originPrefixUtf8[i] = Encoding.UTF8.GetBytes(origin.UniqueIdPrefix);
            }

            if (recordCount == 0)
            {
                return 0;
            }

            var arena = targetIndex.Arena;
            arena.ReserveSourceRows(recordCount);
            var nameIdCache = ArrayPool<CachedPoolIdSlot>.Shared.Rent(16384);
            var containerIdCache = ArrayPool<CachedContainerIdSlot>.Shared.Rent(16384);
            var arenaOrigins = new SourceOriginRecord?[sourceCount];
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
                    var end = Math.Min(recordCount, start + chunkSize);
                    state.Start = start;
                    state.End = end;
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

        internal int PopulateArenaFiltered(
            ProjectIndex targetIndex,
            HashSet<(string SerializedFileName, string OriginalPath)> allowedSources,
            out List<SourceFileMetadata> sourceFiles)
        {
            ArgumentNullException.ThrowIfNull(targetIndex);
            ArgumentNullException.ThrowIfNull(allowedSources);
            using var lease = AcquireViewLease();

            if (_isWindowed)
            {
                return PopulateArenaFilteredWindowed(in lease, targetIndex, allowedSources, out sourceFiles);
            }

            var basePtr = lease.BasePtr;
            var sourcePtr = (CompactSourceFileRecord*)(basePtr + Header.SourceFilesOffset);
            var sourceCount = Header.SourceFileCount;
            var recordPtr = (CompactAssetRecord*)(basePtr + Header.RecordsOffset);
            var poolPtr = basePtr + Header.StringPoolOffset;
            var poolLen = Header.StringPoolLength;

            sourceFiles = new List<SourceFileMetadata>(allowedSources.Count);

            var recordCount = Header.RecordCount;
            var origins = new AssetHandleOrigin[sourceCount];
            var originPrefixUtf8 = new byte[sourceCount][];
            var sourceAllowed = new bool[sourceCount];
            var matchedSourceCount = 0;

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

                if (!allowedSources.Contains((serializedFileName, originalPath)))
                {
                    continue;
                }

                sourceAllowed[i] = true;
                matchedSourceCount++;
                sourceFiles.Add(new SourceFileMetadata(serializedFileName, originalPath));
                var origin = AssetHandleOrigin.Intern(serializedFileName, originalPath);
                origins[i] = origin;
                originPrefixUtf8[i] = Encoding.UTF8.GetBytes(origin.UniqueIdPrefix);
            }

            if (recordCount == 0 || matchedSourceCount == 0)
            {
                return 0;
            }

            var arena = targetIndex.Arena;
            var nameIdCache = ArrayPool<CachedPoolIdSlot>.Shared.Rent(16384);
            var containerIdCache = ArrayPool<CachedContainerIdSlot>.Shared.Rent(16384);
            var arenaOrigins = new SourceOriginRecord?[sourceCount];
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsCanonicalUniqueIdUtf8(
            ReadOnlySpan<byte> uidBytes,
            ReadOnlySpan<byte> prefixBytes,
            long pathId,
            Span<byte> pathIdUtf8Scratch)
        {
            if (uidBytes.Length <= prefixBytes.Length + 1 || uidBytes[prefixBytes.Length] != (byte)'#')
            {
                return false;
            }

            if (!pathId.TryFormat(pathIdUtf8Scratch, out var written, default, System.Globalization.CultureInfo.InvariantCulture))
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string DecodePooledString16384(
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

            var slotIndex = (int)(((uint)offset * 2654435761u) >> 18);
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

        private ReadOnlySpan<byte> GetWindowedStringSpanLocked(int offset, int length)
        {
            long fileOffset = Header.StringPoolOffset + offset;
            EnsureWindowLocked(fileOffset, length);
            return new ReadOnlySpan<byte>(_windowBasePtr + (fileOffset - _windowStartOffset), length);
        }

        private void EnsureWindowLocked(long fileOffset, int length)
        {
            if (fileOffset < 0 || length < 0 || fileOffset > _fileLength - length)
            {
                throw new InvalidDataException("Corrupt string pool offset/length in .idx sidecar.");
            }

            long endOffset = fileOffset + length;
            if (_windowAccessor != null
                && _windowPtrAcquired
                && fileOffset >= _windowStartOffset
                && endOffset <= _windowStartOffset + _windowLength)
            {
                return;
            }

            ReleaseWindowResources(disposing: true);

            long alignedStart = (fileOffset / MmapProjectIndexSidecar.AllocationGranularityBytes)
                * MmapProjectIndexSidecar.AllocationGranularityBytes;
            long requiredLength = endOffset - alignedStart;
            long desiredLength = Math.Max(_windowSizeBytes, requiredLength);
            long mapLength = Math.Min(desiredLength, _fileLength - alignedStart);

            MemoryMappedViewAccessor? accessor = null;
            try
            {
                accessor = _mmf!.CreateViewAccessor(alignedStart, mapLength, MemoryMappedFileAccess.Read);
                byte* rawPtr = null;
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref rawPtr);
                _windowAccessor = accessor;
                _windowBasePtr = rawPtr + accessor.PointerOffset;
                _windowStartOffset = alignedStart;
                Volatile.Write(ref _windowLength, mapLength);
                _windowPtrAcquired = true;
            }
            catch
            {
                accessor?.Dispose();
                throw;
            }
        }

        private void ReleaseWindowResources(bool disposing)
        {
            _windowBasePtr = null;
            _windowStartOffset = 0;
            Volatile.Write(ref _windowLength, 0);

            if (_windowPtrAcquired && _windowAccessor != null)
            {
                try
                {
                    var handle = _windowAccessor.SafeMemoryMappedViewHandle;
                    if (handle != null && !handle.IsClosed && !handle.IsInvalid)
                    {
                        handle.ReleasePointer();
                    }
                }
                catch
                {
                }

                _windowPtrAcquired = false;
            }

            if (disposing)
            {
                try
                {
                    _windowAccessor?.Dispose();
                }
                catch
                {
                }

                _windowAccessor = null;
            }
        }

        private string DecodePooledStringWindowedLocked(
            DecodedStringSlot[] cache,
            int slotShift,
            int offset,
            int length)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            ValidateSlice(offset, length, Header.StringPoolLength);

            var slotIndex = (int)(((uint)offset * 2654435761u) >> slotShift);
            ref var slot = ref cache[slotIndex];
            if (slot.Offset == offset && slot.Length == length && slot.Value != null)
            {
                return slot.Value;
            }

            var value = Encoding.UTF8.GetString(GetWindowedStringSpanLocked(offset, length));
            slot.Offset = offset;
            slot.Length = length;
            slot.Value = value;
            return value;
        }

        private (AssetHandleOrigin[] Origins, byte[][] OriginPrefixUtf8, bool[] MissingOriginalPaths) LoadOriginsWindowed(
            in ViewLease lease,
            List<SourceFileMetadata>? outSourceFiles,
            HashSet<(string SerializedFileName, string OriginalPath)>? allowedSources,
            bool[]? sourceAllowed,
            out int matchedSourceCount,
            out bool hasMissingOriginalPaths)
        {
            var sourceCount = Header.SourceFileCount;
            var origins = new AssetHandleOrigin[sourceCount];
            var originPrefixUtf8 = new byte[sourceCount][];
            var missingPaths = new bool[sourceCount];
            matchedSourceCount = 0;
            hasMissingOriginalPaths = false;

            if (sourceCount == 0)
            {
                return (origins, originPrefixUtf8, missingPaths);
            }

            var batchLen = Math.Min(sourceCount, MmapProjectIndexSidecar.SourceStreamBatchCount);
            var sourceBuf = ArrayPool<byte>.Shared.Rent(batchLen * MmapProjectIndexSidecar.SourceRecordSize);
            try
            {
                var sourceSpan = MemoryMarshal.Cast<byte, CompactSourceFileRecord>(
                    sourceBuf.AsSpan(0, batchLen * MmapProjectIndexSidecar.SourceRecordSize));
                var srcOffset = 0;
                while (srcOffset < sourceCount)
                {
                    var read = ReadSectionChunkCore(
                        in lease,
                        Header.SourceFilesOffset,
                        sourceCount,
                        MmapProjectIndexSidecar.SourceRecordSize,
                        srcOffset,
                        sourceSpan);
                    if (read <= 0)
                    {
                        break;
                    }

                    for (var i = 0; i < read; i++)
                    {
                        ref readonly var src = ref sourceSpan[i];
                        ValidateSlice(src.SerializedFileNameOffset, src.SerializedFileNameLength, Header.StringPoolLength);
                        ValidateSlice(src.OriginalPathOffset, src.OriginalPathLength, Header.StringPoolLength);

                        string serializedFileName;
                        string originalPath;
                        lock (_windowLock)
                        {
                            serializedFileName = src.SerializedFileNameLength > 0
                                ? Encoding.UTF8.GetString(GetWindowedStringSpanLocked(src.SerializedFileNameOffset, src.SerializedFileNameLength))
                                : string.Empty;
                            originalPath = src.OriginalPathLength > 0
                                ? Encoding.UTF8.GetString(GetWindowedStringSpanLocked(src.OriginalPathOffset, src.OriginalPathLength))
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
                ArrayPool<byte>.Shared.Return(sourceBuf);
            }

            return (origins, originPrefixUtf8, missingPaths);
        }

        private List<AssetHandle> MaterializeHandlesWindowed(in ViewLease lease)
        {
            var recordCount = Header.RecordCount;
            var (origins, originPrefixUtf8, _) = LoadOriginsWindowed(
                in lease,
                outSourceFiles: null,
                allowedSources: null,
                sourceAllowed: null,
                out _,
                out _);

            var batchLen = Math.Min(recordCount, MmapProjectIndexSidecar.RecordStreamBatchCount);
            var recordBuf = ArrayPool<byte>.Shared.Rent(batchLen * MmapProjectIndexSidecar.AssetRecordSize);
            var stringCache = ArrayPool<DecodedStringSlot>.Shared.Rent(2048);
            try
            {
                var recordSpan = MemoryMarshal.Cast<byte, CompactAssetRecord>(
                    recordBuf.AsSpan(0, batchLen * MmapProjectIndexSidecar.AssetRecordSize));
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
                        recordSpan);
                    if (read <= 0)
                    {
                        break;
                    }

                    for (var i = 0; i < read; i++)
                    {
                        ref readonly var rec = ref recordSpan[i];
                        ValidateSlice(rec.UniqueIdOffset, rec.UniqueIdLength, Header.StringPoolLength);

                        var hasOrigin = (uint)rec.SourceFileIndex < (uint)origins.Length;
                        var origin = hasOrigin ? origins[rec.SourceFileIndex] : AssetHandleOrigin.Empty;
                        var prefixBytes = hasOrigin ? originPrefixUtf8[rec.SourceFileIndex] : Array.Empty<byte>();

                        string name;
                        string container;
                        bool isCanonical;
                        string customUniqueId = string.Empty;
                        lock (_windowLock)
                        {
                            name = DecodePooledStringWindowedLocked(stringCache, 21, rec.NameOffset, rec.NameLength);
                            container = DecodePooledStringWindowedLocked(stringCache, 21, rec.ContainerOffset, rec.ContainerLength);
                            var uidBytes = rec.UniqueIdLength > 0
                                ? GetWindowedStringSpanLocked(rec.UniqueIdOffset, rec.UniqueIdLength)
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
                ArrayPool<byte>.Shared.Return(recordBuf);
            }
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

        private int InternPooledUtf8WindowedLocked(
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

            var id = writer.InternUtf8(GetWindowedStringSpanLocked(offset, length));
            slot.Offset = offset;
            slot.Length = length;
            slot.StringId = id;
            slot.Valid = true;
            return id;
        }

        private void InternPooledContainerUtf8WindowedLocked(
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

            writer.SplitAndInternContainerUtf8(GetWindowedStringSpanLocked(offset, length), out dirId, out leafId);
            slot.Offset = offset;
            slot.Length = length;
            slot.DirId = dirId;
            slot.LeafId = leafId;
            slot.Valid = true;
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

        private sealed class WindowedPopulateState
        {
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
                CompactAssetRecord[] records,
                AssetHandleOrigin[] origins,
                byte[][] originPrefixUtf8,
                bool[]? sourceMissingPath,
                bool[]? sourceAllowed,
                SourceOriginRecord?[] arenaOrigins,
                CachedPoolIdSlot[] nameCache,
                CachedContainerIdSlot[] containerCache)
            {
                Records = records;
                Origins = origins;
                OriginPrefixUtf8 = originPrefixUtf8;
                SourceMissingPath = sourceMissingPath;
                SourceAllowed = sourceAllowed;
                ArenaOrigins = arenaOrigins;
                NameCache = nameCache;
                ContainerCache = containerCache;
            }
        }

        private struct CachedPoolIdSlot
        {
            public int Offset;
            public int Length;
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

        private int PopulateArenaWindowed(
            in ViewLease lease,
            ProjectIndex targetIndex,
            out List<SourceFileMetadata> sourceFiles,
            out bool hasMissingOriginalPaths)
        {
            sourceFiles = new List<SourceFileMetadata>(Header.SourceFileCount);
            var (origins, originPrefixUtf8, sourceHasMissingOriginalPath) = LoadOriginsWindowed(
                in lease,
                sourceFiles,
                allowedSources: null,
                sourceAllowed: null,
                out _,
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

                        lock (snap._windowLock)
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

                                var nameId = snap.InternPooledUtf8WindowedLocked(writer, nCache, rec.NameOffset, rec.NameLength);
                                snap.InternPooledContainerUtf8WindowedLocked(writer, cCache, rec.ContainerOffset, rec.ContainerLength, out var dirId, out var leafId);
                                var uidBytes = rec.UniqueIdLength > 0
                                    ? snap.GetWindowedStringSpanLocked(rec.UniqueIdOffset, rec.UniqueIdLength)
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

        private int PopulateArenaFilteredWindowed(
            in ViewLease lease,
            ProjectIndex targetIndex,
            HashSet<(string SerializedFileName, string OriginalPath)> allowedSources,
            out List<SourceFileMetadata> sourceFiles)
        {
            sourceFiles = new List<SourceFileMetadata>(allowedSources.Count);
            var sourceAllowed = new bool[Header.SourceFileCount];
            var (origins, originPrefixUtf8, _) = LoadOriginsWindowed(
                in lease,
                sourceFiles,
                allowedSources,
                sourceAllowed,
                out var matchedSourceCount,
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

                        lock (snap._windowLock)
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

                                var nameId = snap.InternPooledUtf8WindowedLocked(writer, nCache, rec.NameOffset, rec.NameLength);
                                snap.InternPooledContainerUtf8WindowedLocked(writer, cCache, rec.ContainerOffset, rec.ContainerLength, out var dirId, out var leafId);
                                var uidBytes = rec.UniqueIdLength > 0
                                    ? snap.GetWindowedStringSpanLocked(rec.UniqueIdOffset, rec.UniqueIdLength)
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

            ReleaseWindowResources(disposing);

            if (disposing)
            {
                try
                {
                    _accessor?.Dispose();
                }
                catch
                {
                }

                _accessor = null;

                try
                {
                    _mmf?.Dispose();
                }
                catch
                {
                }

                _mmf = null;

                try
                {
                    _fileStream?.Dispose();
                }
                catch
                {
                }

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

        private struct DecodedStringSlot
        {
            public int Offset;
            public int Length;
            public string? Value;
        }
    }

    public static class MmapProjectIndexSidecar
    {
        // Little-endian "ASIDX001"
        public const ulong MagicValue = 0x3130305844495341UL;
        public const uint CurrentFormatVersion = 1;
        internal const long DefaultFullMapThresholdBytes = 32L * 1024 * 1024;
        internal const long DefaultWindowSizeBytes = 4L * 1024 * 1024;
        internal const long AllocationGranularityBytes = 64L * 1024;
        private const int SequentialChecksumChunkBytes = 256 * 1024;
        internal const int SourceStreamBatchCount = 4096;
        internal const int RecordStreamBatchCount = 4096;
        public static readonly int HeaderSize = Unsafe.SizeOf<MmapIndexHeader>();
        public static readonly int SourceRecordSize = Unsafe.SizeOf<CompactSourceFileRecord>();
        public static readonly int AssetRecordSize = Unsafe.SizeOf<CompactAssetRecord>();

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

        public static string GetTempSidecarPath(string idxPath)
        {
            return idxPath + ".tmp";
        }

        public static string CreateUniqueTempSidecarPath(string idxPath)
        {
            return $"{idxPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        }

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
            Action<string>? beforeValidateHook = null)
        {
            if (!TryStageSidecar(idxPath, signatureHash, schemaVersion, handles, caseSensitivePaths, out var tempPath, beforeValidateHook))
            {
                CleanupOrphanedTempSidecars(idxPath);
                return false;
            }

            try
            {
                return TryPublishStagedSidecar(tempPath, idxPath, alreadyValidated: true);
            }
            finally
            {
                TryDeleteFileQuietly(tempPath);
                CleanupOrphanedTempSidecars(idxPath);
            }
        }

        internal static bool TryStageSidecar(
            string idxPath,
            string signatureHash,
            int schemaVersion,
            IReadOnlyCollection<AssetHandle> handles,
            bool caseSensitivePaths,
            out string stagedTempPath,
            Action<string>? beforeValidateHook = null)
        {
            return TryStageSidecar(
                idxPath,
                signatureHash,
                schemaVersion,
                handles,
                caseSensitivePaths,
                out stagedTempPath,
                out _,
                beforeValidateHook);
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

        internal static bool TryStageSidecar(
            string idxPath,
            string signatureHash,
            int schemaVersion,
            AssetIndexArena arena,
            bool caseSensitivePaths,
            out string stagedTempPath,
            Action<string>? beforeValidateHook = null,
            int[]? preOrderedArenaIndices = null)
        {
            ArgumentNullException.ThrowIfNull(arena);
            stagedTempPath = string.Empty;
            if (string.IsNullOrWhiteSpace(idxPath))
            {
                return false;
            }

            var tempPath = CreateUniqueTempSidecarPath(idxPath);
            var staged = false;
            byte[]? sourceBuf = null;
            byte[]? recordBuf = null;
            byte[]? sigPoolBuf = null;
            try
            {
                var dir = Path.GetDirectoryName(idxPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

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

                long sourceFilesOffset = HeaderSize;
                long sourceFilesLength = (long)sourceEntries.Count * SourceRecordSize;
                long recordsOffset = sourceFilesOffset + sourceFilesLength;
                long recordsLength = (long)orderedIndices.Length * AssetRecordSize;
                long stringPoolOffset = recordsOffset + recordsLength;

                int sigOffset;
                int sigLength;
                ulong signatureHash64;
                long stringPoolLength;
                long totalFileBytes;
                MmapIndexHeader finalHeader;

                var normalizedSig = signatureHash ?? string.Empty;
                var maxSigBytes = Encoding.UTF8.GetMaxByteCount(normalizedSig.Length);
                if (maxSigBytes <= 128)
                {
                    Span<byte> sigStack = stackalloc byte[128];
                    var written = Encoding.UTF8.GetBytes(normalizedSig.AsSpan(), sigStack);
                    signatureHash64 = ComputeXxHash64(sigStack.Slice(0, written));
                }
                else
                {
                    sigPoolBuf = ArrayPool<byte>.Shared.Rent(maxSigBytes);
                    var written = Encoding.UTF8.GetBytes(normalizedSig.AsSpan(), sigPoolBuf);
                    signatureHash64 = ComputeXxHash64(sigPoolBuf.AsSpan(0, written));
                }

                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, bufferSize: 0, FileOptions.SequentialScan))
                {
                    var fileHandle = fs.SafeFileHandle;
                    const int sourceBatchCapacity = 1024;
                    const int recordBatchCapacity = 4096;

                    var sourceBatchLen = Math.Min(sourceEntries.Count, sourceBatchCapacity);
                    var recordBatchLen = Math.Min(orderedIndices.Length, recordBatchCapacity);
                    if (sourceBatchLen > 0)
                    {
                        sourceBuf = ArrayPool<byte>.Shared.Rent(sourceBatchLen * SourceRecordSize);
                    }

                    if (recordBatchLen > 0)
                    {
                        recordBuf = ArrayPool<byte>.Shared.Rent(recordBatchLen * AssetRecordSize);
                    }

                    var sourceFlushedCount = 0;
                    var sourceBatchCount = 0;
                    var recordFlushedCount = 0;
                    var recordBatchCount = 0;
                    var anyTableFlushed = false;

                    using (var stringPool = new StreamingStringPoolWriter(fileHandle, stringPoolOffset))
                    {
                        if (!stringPool.TryAddDeduplicated(normalizedSig, out sigOffset, out sigLength))
                        {
                            return false;
                        }

                        if (sourceEntries.Count > 0 && sourceBuf != null)
                        {
                            for (var i = 0; i < sourceEntries.Count; i++)
                            {
                                var (sfn, orig) = sourceEntries[i];
                                if (!stringPool.TryAddDeduplicated(sfn, out var sfnOff, out var sfnLen)
                                    || !stringPool.TryAddDeduplicated(orig, out var origOff, out var origLen))
                                {
                                    return false;
                                }

                                var sourceBatch = MemoryMarshal.Cast<byte, CompactSourceFileRecord>(sourceBuf.AsSpan(0, sourceBatchLen * SourceRecordSize));
                                sourceBatch[sourceBatchCount++] = new CompactSourceFileRecord(sfnOff, sfnLen, origOff, origLen);
                                if (sourceBatchCount == sourceBatchLen && i + 1 < sourceEntries.Count)
                                {
                                    RandomAccess.Write(
                                        fileHandle,
                                        sourceBuf.AsSpan(0, sourceBatchCount * SourceRecordSize),
                                        sourceFilesOffset + (long)sourceFlushedCount * SourceRecordSize);
                                    sourceFlushedCount += sourceBatchCount;
                                    sourceBatchCount = 0;
                                    anyTableFlushed = true;
                                }
                            }
                        }

                        if (orderedIndices.Length > 0 && recordBuf != null)
                        {
                            var activeRecordBuf = recordBuf;
                            var nameMap = new Dictionary<int, (int Offset, int Length)>();
                            var containerMap = new Dictionary<(int DirId, int LeafId), (int Offset, int Length)>();
                            var failed = false;

                            for (var start = 0; start < orderedIndices.Length && !failed; start += recordBatchCapacity)
                            {
                                var end = Math.Min(orderedIndices.Length, start + recordBatchCapacity);
                                arena.ExecuteReadLocked(
                                    (orderedIndices, start, end, sourceIndexByOriginId, stringPool, nameMap, containerMap, activeRecordBuf, recordBatchLen, fileHandle, recordsOffset),
                                    (view, s) =>
                                    {
                                        Span<byte> uidStack = stackalloc byte[256];
                                        Span<byte> dirStack = stackalloc byte[512];
                                        var recordBatch = MemoryMarshal.Cast<byte, CompactAssetRecord>(s.activeRecordBuf.AsSpan(0, s.recordBatchLen * AssetRecordSize));
                                        for (var i = s.start; i < s.end; i++)
                                        {
                                            var idx = s.orderedIndices[i];
                                            var rec = view.GetCompactRecord(idx);
                                            var srcIdx = (uint)rec.OriginId < (uint)s.sourceIndexByOriginId.Length
                                                ? s.sourceIndexByOriginId[rec.OriginId]
                                                : 0;

                                            int uidOff;
                                            int uidLen;
                                            if (view.TryFormatUniqueIdUtf8(idx, uidStack, out var uidWritten))
                                            {
                                                if (!s.stringPool.TryAddDirectUtf8(uidStack.Slice(0, uidWritten), out uidOff, out uidLen))
                                                {
                                                    failed = true;
                                                    return;
                                                }
                                            }
                                            else
                                            {
                                                var uidStr = view.GetUniqueId(idx);
                                                if (!s.stringPool.TryAddDirect(uidStr, out uidOff, out uidLen))
                                                {
                                                    failed = true;
                                                    return;
                                                }
                                            }

                                            int nameOff;
                                            int nameLen;
                                            if (rec.NameId == 0)
                                            {
                                                nameOff = 0;
                                                nameLen = 0;
                                            }
                                            else if (s.nameMap.TryGetValue(rec.NameId, out var cachedName))
                                            {
                                                nameOff = cachedName.Offset;
                                                nameLen = cachedName.Length;
                                            }
                                            else
                                            {
                                                if (!s.stringPool.TryAddDirectUtf8(view.GetUtf8ById(rec.NameId), out nameOff, out nameLen))
                                                {
                                                    failed = true;
                                                    return;
                                                }

                                                s.nameMap[rec.NameId] = (nameOff, nameLen);
                                            }

                                            int contOff;
                                            int contLen;
                                            if (rec.ContainerDirId == 0 && rec.ContainerLeafId == 0)
                                            {
                                                contOff = 0;
                                                contLen = 0;
                                            }
                                            else if (s.containerMap.TryGetValue((rec.ContainerDirId, rec.ContainerLeafId), out var cachedCont))
                                            {
                                                contOff = cachedCont.Offset;
                                                contLen = cachedCont.Length;
                                            }
                                            else
                                            {
                                                int dirUtf8Len = view.GetContainerDirUtf8Length(rec.ContainerDirId);
                                                byte[]? rentedDir = null;
                                                Span<byte> dirBuf = dirUtf8Len <= dirStack.Length
                                                    ? dirStack
                                                    : (rentedDir = ArrayPool<byte>.Shared.Rent(dirUtf8Len));
                                                try
                                                {
                                                    int writtenDir = dirUtf8Len > 0
                                                        ? view.CopyContainerDirUtf8(rec.ContainerDirId, dirBuf.Slice(0, dirUtf8Len))
                                                        : 0;
                                                    if (!s.stringPool.TryAddTwoPartDirectUtf8(
                                                        dirBuf.Slice(0, writtenDir),
                                                        view.GetUtf8ById(rec.ContainerLeafId),
                                                        out contOff,
                                                        out contLen))
                                                    {
                                                        failed = true;
                                                        return;
                                                    }
                                                }
                                                finally
                                                {
                                                    if (rentedDir != null)
                                                    {
                                                        ArrayPool<byte>.Shared.Return(rentedDir);
                                                    }
                                                }

                                                s.containerMap[(rec.ContainerDirId, rec.ContainerLeafId)] = (contOff, contLen);
                                            }

                                            recordBatch[recordBatchCount++] = new CompactAssetRecord(
                                                pathId: rec.PathId,
                                                byteStart: rec.ByteStart,
                                                byteSize: rec.ByteSize,
                                                sourceFileIndex: srcIdx,
                                                classId: (int)rec.ClassId,
                                                uniqueIdOffset: uidOff,
                                                uniqueIdLength: uidLen,
                                                nameOffset: nameOff,
                                                nameLength: nameLen,
                                                containerOffset: contOff,
                                                containerLength: contLen);

                                            if (recordBatchCount == s.recordBatchLen && i + 1 < s.orderedIndices.Length)
                                            {
                                                RandomAccess.Write(
                                                    s.fileHandle,
                                                    s.activeRecordBuf.AsSpan(0, recordBatchCount * AssetRecordSize),
                                                    s.recordsOffset + (long)recordFlushedCount * AssetRecordSize);
                                                recordFlushedCount += recordBatchCount;
                                                recordBatchCount = 0;
                                                anyTableFlushed = true;
                                            }
                                        }
                                    });
                            }

                            if (failed)
                            {
                                return false;
                            }
                        }

                        stringPoolLength = stringPool.Length;
                        totalFileBytes = stringPoolOffset + stringPoolLength;

                        Span<byte> headerBytes = stackalloc byte[HeaderSize];
                        var provisionalHeader = new MmapIndexHeader(
                            magic: MagicValue,
                            formatVersion: CurrentFormatVersion,
                            schemaVersion: schemaVersion,
                            payloadChecksum: 0UL,
                            recordCount: orderedIndices.Length,
                            sourceFileCount: sourceEntries.Count,
                            sourceFilesOffset: sourceFilesOffset,
                            sourceFilesLength: sourceFilesLength,
                            recordsOffset: recordsOffset,
                            recordsLength: recordsLength,
                            stringPoolOffset: stringPoolOffset,
                            stringPoolLength: stringPoolLength,
                            signatureOffset: sigOffset,
                            signatureLength: sigLength,
                            signatureHash64: signatureHash64,
                            totalFileBytes: totalFileBytes);

                        MemoryMarshal.Write(headerBytes, in provisionalHeader);
                        var seed = ComputeXxHash64(headerBytes.Slice(0, 16), 0x9E3779B97F4A7C15UL);
                        var streamHasher = new IncrementalXxHash64(seed);
                        if (HeaderSize > 24)
                        {
                            streamHasher.Append(headerBytes.Slice(24, HeaderSize - 24));
                        }

                        ulong checksum;
                        if (!anyTableFlushed && !stringPool.HasFlushed)
                        {
                            if (sourceBatchCount > 0 && sourceBuf != null)
                            {
                                var sourceSpan = sourceBuf.AsSpan(0, sourceBatchCount * SourceRecordSize);
                                streamHasher.Append(sourceSpan);
                                RandomAccess.Write(fileHandle, sourceSpan, sourceFilesOffset);
                            }

                            if (recordBatchCount > 0 && recordBuf != null)
                            {
                                var recordSpan = recordBuf.AsSpan(0, recordBatchCount * AssetRecordSize);
                                streamHasher.Append(recordSpan);
                                RandomAccess.Write(fileHandle, recordSpan, recordsOffset);
                            }

                            var poolSpan = stringPool.BufferedSpan;
                            if (!poolSpan.IsEmpty)
                            {
                                streamHasher.Append(poolSpan);
                            }

                            stringPool.Flush();
                            checksum = streamHasher.FinalizeHash();
                        }
                        else
                        {
                            if (sourceBatchCount > 0 && sourceBuf != null)
                            {
                                RandomAccess.Write(
                                    fileHandle,
                                    sourceBuf.AsSpan(0, sourceBatchCount * SourceRecordSize),
                                    sourceFilesOffset + (long)sourceFlushedCount * SourceRecordSize);
                            }

                            if (recordBatchCount > 0 && recordBuf != null)
                            {
                                RandomAccess.Write(
                                    fileHandle,
                                    recordBuf.AsSpan(0, recordBatchCount * AssetRecordSize),
                                    recordsOffset + (long)recordFlushedCount * AssetRecordSize);
                            }

                            stringPool.Flush();
                            if (RandomAccess.GetLength(fileHandle) != totalFileBytes)
                            {
                                return false;
                            }

                            var hashChunk = ArrayPool<byte>.Shared.Rent(SequentialChecksumChunkBytes);
                            try
                            {
                                long readOffset = HeaderSize;
                                long remaining = totalFileBytes - HeaderSize;
                                while (remaining > 0)
                                {
                                    int toRead = (int)Math.Min(hashChunk.Length, remaining);
                                    int read = RandomAccess.Read(fileHandle, hashChunk.AsSpan(0, toRead), readOffset);
                                    if (read <= 0)
                                    {
                                        return false;
                                    }

                                    streamHasher.Append(hashChunk.AsSpan(0, read));
                                    readOffset += read;
                                    remaining -= read;
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(hashChunk);
                            }

                            checksum = streamHasher.FinalizeHash();
                        }

                        finalHeader = new MmapIndexHeader(
                            magic: MagicValue,
                            formatVersion: CurrentFormatVersion,
                            schemaVersion: schemaVersion,
                            payloadChecksum: checksum,
                            recordCount: orderedIndices.Length,
                            sourceFileCount: sourceEntries.Count,
                            sourceFilesOffset: sourceFilesOffset,
                            sourceFilesLength: sourceFilesLength,
                            recordsOffset: recordsOffset,
                            recordsLength: recordsLength,
                            stringPoolOffset: stringPoolOffset,
                            stringPoolLength: stringPoolLength,
                            signatureOffset: sigOffset,
                            signatureLength: sigLength,
                            signatureHash64: signatureHash64,
                            totalFileBytes: totalFileBytes);

                        MemoryMarshal.Write(headerBytes, in finalHeader);
                        RandomAccess.Write(fileHandle, headerBytes, 0);
                        if (RandomAccess.GetLength(fileHandle) != totalFileBytes)
                        {
                            return false;
                        }
                    }

                    fs.Flush(flushToDisk: true);
                }

                if (beforeValidateHook != null)
                {
                    beforeValidateHook(tempPath);
                    if (!ValidateFileImage(tempPath, normalizedSig, schemaVersion, out _))
                    {
                        Logger.Warning($"Staged mmap .idx sidecar failed pre-publish validation: '{tempPath}'");
                        TryDeleteFileQuietly(tempPath);
                        return false;
                    }
                }
                else if (!ValidateHeaderLayout(in finalHeader, totalFileBytes, normalizedSig, schemaVersion))
                {
                    Logger.Warning($"Staged mmap .idx sidecar failed in-process header validation: '{tempPath}'");
                    TryDeleteFileQuietly(tempPath);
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
                if (sourceBuf != null)
                {
                    ArrayPool<byte>.Shared.Return(sourceBuf);
                }

                if (recordBuf != null)
                {
                    ArrayPool<byte>.Shared.Return(recordBuf);
                }

                if (sigPoolBuf != null)
                {
                    ArrayPool<byte>.Shared.Return(sigPoolBuf);
                }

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
            bool isAlreadyNormalizedAndOrdered = false)
        {
            stagedTempPath = string.Empty;
            orderedHandlesOut = new List<AssetHandle>();
            if (string.IsNullOrWhiteSpace(idxPath))
            {
                return false;
            }

            var tempPath = CreateUniqueTempSidecarPath(idxPath);
            var staged = false;
            byte[]? sourceBuf = null;
            byte[]? recordBuf = null;
            byte[]? sigPoolBuf = null;
            try
            {
                var dir = Path.GetDirectoryName(idxPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // Order by UniqueID (Ordinal) and collapse duplicate UniqueIDs to match SQLite PRIMARY KEY (ProjectId, UniqueID)
                var orderedHandles = isAlreadyNormalizedAndOrdered && handles is List<AssetHandle> preOrderedList
                    ? preOrderedList
                    : NormalizeAndDeduplicateHandles(handles);
                orderedHandlesOut = orderedHandles;

                // Intern source files using OS-aware path comparison without allocating interpolated strings per handle.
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

                long sourceFilesOffset = HeaderSize;
                long sourceFilesLength = (long)sourceEntries.Count * SourceRecordSize;
                long recordsOffset = sourceFilesOffset + sourceFilesLength;
                long recordsLength = (long)orderedHandles.Count * AssetRecordSize;
                long stringPoolOffset = recordsOffset + recordsLength;

                int sigOffset;
                int sigLength;
                ulong signatureHash64;
                long stringPoolLength;
                long totalFileBytes;
                MmapIndexHeader finalHeader;

                var normalizedSig = signatureHash ?? string.Empty;
                var maxSigBytes = Encoding.UTF8.GetMaxByteCount(normalizedSig.Length);
                if (maxSigBytes <= 128)
                {
                    Span<byte> sigStack = stackalloc byte[128];
                    var written = Encoding.UTF8.GetBytes(normalizedSig.AsSpan(), sigStack);
                    signatureHash64 = ComputeXxHash64(sigStack.Slice(0, written));
                }
                else
                {
                    sigPoolBuf = ArrayPool<byte>.Shared.Rent(maxSigBytes);
                    var written = Encoding.UTF8.GetBytes(normalizedSig.AsSpan(), sigPoolBuf);
                    signatureHash64 = ComputeXxHash64(sigPoolBuf.AsSpan(0, written));
                }

                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, bufferSize: 0, FileOptions.SequentialScan))
                {
                    var fileHandle = fs.SafeFileHandle;
                    const int sourceBatchCapacity = 1024;
                    const int recordBatchCapacity = 1024;

                    var sourceBatchLen = Math.Min(sourceEntries.Count, sourceBatchCapacity);
                    var recordBatchLen = Math.Min(orderedHandles.Count, recordBatchCapacity);
                    if (sourceBatchLen > 0)
                    {
                        sourceBuf = ArrayPool<byte>.Shared.Rent(sourceBatchLen * SourceRecordSize);
                    }

                    if (recordBatchLen > 0)
                    {
                        recordBuf = ArrayPool<byte>.Shared.Rent(recordBatchLen * AssetRecordSize);
                    }

                    var sourceFlushedCount = 0;
                    var sourceBatchCount = 0;
                    var recordFlushedCount = 0;
                    var recordBatchCount = 0;
                    var anyTableFlushed = false;

                    using (var stringPool = new StreamingStringPoolWriter(fileHandle, stringPoolOffset))
                    {
                        if (!stringPool.TryAddDeduplicated(normalizedSig, out sigOffset, out sigLength))
                        {
                            return false;
                        }

                        if (sourceEntries.Count > 0 && sourceBuf != null)
                        {
                            for (var i = 0; i < sourceEntries.Count; i++)
                            {
                                var (sfn, orig) = sourceEntries[i];
                                if (!stringPool.TryAddDeduplicated(sfn, out var sfnOff, out var sfnLen)
                                    || !stringPool.TryAddDeduplicated(orig, out var origOff, out var origLen))
                                {
                                    return false;
                                }

                                var sourceBatch = MemoryMarshal.Cast<byte, CompactSourceFileRecord>(sourceBuf.AsSpan(0, sourceBatchLen * SourceRecordSize));
                                sourceBatch[sourceBatchCount++] = new CompactSourceFileRecord(sfnOff, sfnLen, origOff, origLen);
                                if (sourceBatchCount == sourceBatchLen && i + 1 < sourceEntries.Count)
                                {
                                    RandomAccess.Write(
                                        fileHandle,
                                        sourceBuf.AsSpan(0, sourceBatchCount * SourceRecordSize),
                                        sourceFilesOffset + (long)sourceFlushedCount * SourceRecordSize);
                                    sourceFlushedCount += sourceBatchCount;
                                    sourceBatchCount = 0;
                                    anyTableFlushed = true;
                                }
                            }
                        }

                        if (orderedHandles.Count > 0 && recordBuf != null)
                        {
                            for (var i = 0; i < orderedHandles.Count; i++)
                            {
                                var h = orderedHandles[i];
                                var sourceIdx = handleSourceIndices[i];

                                // UniqueID is unique per record after deduplication; write directly without dictionary overhead
                                if (!stringPool.TryAddDirect(h.UniqueID ?? string.Empty, out var uidOff, out var uidLen)
                                    || !stringPool.TryAddDeduplicated(h.Name ?? string.Empty, out var nameOff, out var nameLen)
                                    || !stringPool.TryAddDeduplicated(h.Container ?? string.Empty, out var contOff, out var contLen))
                                {
                                    return false;
                                }

                                var recordBatch = MemoryMarshal.Cast<byte, CompactAssetRecord>(recordBuf.AsSpan(0, recordBatchLen * AssetRecordSize));
                                recordBatch[recordBatchCount++] = new CompactAssetRecord(
                                    pathId: h.PathID,
                                    byteStart: h.ByteStart,
                                    byteSize: h.ByteSize,
                                    sourceFileIndex: sourceIdx,
                                    classId: (int)h.Type,
                                    uniqueIdOffset: uidOff,
                                    uniqueIdLength: uidLen,
                                    nameOffset: nameOff,
                                    nameLength: nameLen,
                                    containerOffset: contOff,
                                    containerLength: contLen);

                                if (recordBatchCount == recordBatchLen && i + 1 < orderedHandles.Count)
                                {
                                    RandomAccess.Write(
                                        fileHandle,
                                        recordBuf.AsSpan(0, recordBatchCount * AssetRecordSize),
                                        recordsOffset + (long)recordFlushedCount * AssetRecordSize);
                                    recordFlushedCount += recordBatchCount;
                                    recordBatchCount = 0;
                                    anyTableFlushed = true;
                                }
                            }
                        }

                        stringPoolLength = stringPool.Length;
                        totalFileBytes = stringPoolOffset + stringPoolLength;

                        Span<byte> headerBytes = stackalloc byte[HeaderSize];
                        var provisionalHeader = new MmapIndexHeader(
                            magic: MagicValue,
                            formatVersion: CurrentFormatVersion,
                            schemaVersion: schemaVersion,
                            payloadChecksum: 0UL,
                            recordCount: orderedHandles.Count,
                            sourceFileCount: sourceEntries.Count,
                            sourceFilesOffset: sourceFilesOffset,
                            sourceFilesLength: sourceFilesLength,
                            recordsOffset: recordsOffset,
                            recordsLength: recordsLength,
                            stringPoolOffset: stringPoolOffset,
                            stringPoolLength: stringPoolLength,
                            signatureOffset: sigOffset,
                            signatureLength: sigLength,
                            signatureHash64: signatureHash64,
                            totalFileBytes: totalFileBytes);

                        MemoryMarshal.Write(headerBytes, in provisionalHeader);
                        var seed = ComputeXxHash64(headerBytes.Slice(0, 16), 0x9E3779B97F4A7C15UL);
                        var streamHasher = new IncrementalXxHash64(seed);
                        if (HeaderSize > 24)
                        {
                            streamHasher.Append(headerBytes.Slice(24, HeaderSize - 24));
                        }

                        ulong checksum;
                        if (!anyTableFlushed && !stringPool.HasFlushed)
                        {
                            if (sourceBatchCount > 0 && sourceBuf != null)
                            {
                                var sourceSpan = sourceBuf.AsSpan(0, sourceBatchCount * SourceRecordSize);
                                streamHasher.Append(sourceSpan);
                                RandomAccess.Write(fileHandle, sourceSpan, sourceFilesOffset);
                            }

                            if (recordBatchCount > 0 && recordBuf != null)
                            {
                                var recordSpan = recordBuf.AsSpan(0, recordBatchCount * AssetRecordSize);
                                streamHasher.Append(recordSpan);
                                RandomAccess.Write(fileHandle, recordSpan, recordsOffset);
                            }

                            var poolSpan = stringPool.BufferedSpan;
                            if (!poolSpan.IsEmpty)
                            {
                                streamHasher.Append(poolSpan);
                            }

                            stringPool.Flush();
                            checksum = streamHasher.FinalizeHash();
                        }
                        else
                        {
                            if (sourceBatchCount > 0 && sourceBuf != null)
                            {
                                RandomAccess.Write(
                                    fileHandle,
                                    sourceBuf.AsSpan(0, sourceBatchCount * SourceRecordSize),
                                    sourceFilesOffset + (long)sourceFlushedCount * SourceRecordSize);
                            }

                            if (recordBatchCount > 0 && recordBuf != null)
                            {
                                RandomAccess.Write(
                                    fileHandle,
                                    recordBuf.AsSpan(0, recordBatchCount * AssetRecordSize),
                                    recordsOffset + (long)recordFlushedCount * AssetRecordSize);
                            }

                            stringPool.Flush();
                            if (RandomAccess.GetLength(fileHandle) != totalFileBytes)
                            {
                                return false;
                            }

                            var hashChunk = ArrayPool<byte>.Shared.Rent(SequentialChecksumChunkBytes);
                            try
                            {
                                long readOffset = HeaderSize;
                                long remaining = totalFileBytes - HeaderSize;
                                while (remaining > 0)
                                {
                                    int toRead = (int)Math.Min(hashChunk.Length, remaining);
                                    int read = RandomAccess.Read(fileHandle, hashChunk.AsSpan(0, toRead), readOffset);
                                    if (read <= 0)
                                    {
                                        return false;
                                    }

                                    streamHasher.Append(hashChunk.AsSpan(0, read));
                                    readOffset += read;
                                    remaining -= read;
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(hashChunk);
                            }

                            checksum = streamHasher.FinalizeHash();
                        }

                        finalHeader = new MmapIndexHeader(
                            magic: MagicValue,
                            formatVersion: CurrentFormatVersion,
                            schemaVersion: schemaVersion,
                            payloadChecksum: checksum,
                            recordCount: orderedHandles.Count,
                            sourceFileCount: sourceEntries.Count,
                            sourceFilesOffset: sourceFilesOffset,
                            sourceFilesLength: sourceFilesLength,
                            recordsOffset: recordsOffset,
                            recordsLength: recordsLength,
                            stringPoolOffset: stringPoolOffset,
                            stringPoolLength: stringPoolLength,
                            signatureOffset: sigOffset,
                            signatureLength: sigLength,
                            signatureHash64: signatureHash64,
                            totalFileBytes: totalFileBytes);

                        MemoryMarshal.Write(headerBytes, in finalHeader);
                        RandomAccess.Write(fileHandle, headerBytes, 0);
                        if (RandomAccess.GetLength(fileHandle) != totalFileBytes)
                        {
                            return false;
                        }
                    }

                    fs.Flush(flushToDisk: true);
                }

                if (beforeValidateHook != null)
                {
                    beforeValidateHook(tempPath);
                    if (!ValidateFileImage(tempPath, normalizedSig, schemaVersion, out _))
                    {
                        Logger.Warning($"Staged mmap .idx sidecar failed pre-publish validation: '{tempPath}'");
                        TryDeleteFileQuietly(tempPath);
                        return false;
                    }
                }
                else if (!ValidateHeaderLayout(in finalHeader, totalFileBytes, normalizedSig, schemaVersion))
                {
                    Logger.Warning($"Staged mmap .idx sidecar failed in-process header validation: '{tempPath}'");
                    TryDeleteFileQuietly(tempPath);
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
                if (sourceBuf != null)
                {
                    ArrayPool<byte>.Shared.Return(sourceBuf);
                }

                if (recordBuf != null)
                {
                    ArrayPool<byte>.Shared.Return(recordBuf);
                }

                if (sigPoolBuf != null)
                {
                    ArrayPool<byte>.Shared.Return(sigPoolBuf);
                }

                if (!staged)
                {
                    TryDeleteFileQuietly(tempPath);
                }
            }
        }

        internal static bool TryPublishStagedSidecar(string stagedTempPath, string idxPath, bool alreadyValidated = false)
        {
            if (string.IsNullOrWhiteSpace(stagedTempPath) || string.IsNullOrWhiteSpace(idxPath) || !File.Exists(stagedTempPath))
            {
                return false;
            }

            try
            {
                if (!alreadyValidated && !ValidateFileImageCore(stagedTempPath, expectedSignature: null, expectedSchemaVersion: null, out _))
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
        }

        public static bool ValidateFileImage(
            string filePath,
            string expectedSignature,
            int expectedSchemaVersion,
            out MmapIndexHeader header)
        {
            return ValidateFileImageCore(filePath, expectedSignature ?? string.Empty, expectedSchemaVersion, out header);
        }

        private static bool ValidateFileImageCore(
            string filePath,
            string? expectedSignature,
            int? expectedSchemaVersion,
            out MmapIndexHeader header)
        {
            header = default;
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
                long fileLength = RandomAccess.GetLength(fileHandle);
                if (fileLength < HeaderSize)
                {
                    return false;
                }

                bool hasExpectedSig = expectedSignature != null;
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
                    out header);
            }
            catch
            {
                header = default;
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
            out MmapIndexHeader header)
        {
            header = default;
            if (fileLength < HeaderSize)
            {
                return false;
            }

            byte[] headerBytes = ArrayPool<byte>.Shared.Rent(HeaderSize);
            try
            {
                if (!ReadExactAt(fileHandle, 0, headerBytes.AsSpan(0, HeaderSize)))
                {
                    return false;
                }

                header = MemoryMarshal.Read<MmapIndexHeader>(headerBytes.AsSpan(0, HeaderSize));
                if (!ValidateHeaderLayout(in header, fileLength, expectedSigUtf8, hasExpectedSig, expectedSchemaVersion))
                {
                    header = default;
                    return false;
                }

                if (header.SignatureLength > 0)
                {
                    byte[] sigBuf = ArrayPool<byte>.Shared.Rent(header.SignatureLength);
                    try
                    {
                        var sigSpan = sigBuf.AsSpan(0, header.SignatureLength);
                        if (!ReadExactAt(fileHandle, header.StringPoolOffset + header.SignatureOffset, sigSpan))
                        {
                            header = default;
                            return false;
                        }

                        if (hasExpectedSig)
                        {
                            if (!sigSpan.SequenceEqual(expectedSigUtf8))
                            {
                                header = default;
                                return false;
                            }
                        }
                        else if (ComputeXxHash64(sigSpan) != header.SignatureHash64)
                        {
                            header = default;
                            return false;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(sigBuf);
                    }
                }

                ulong seed = ComputeXxHash64(headerBytes.AsSpan(0, 16), 0x9E3779B97F4A7C15UL);
                var streamHasher = new IncrementalXxHash64(seed);
                if (HeaderSize > 24)
                {
                    streamHasher.Append(headerBytes.AsSpan(24, HeaderSize - 24));
                }

                byte[] chunk = ArrayPool<byte>.Shared.Rent(SequentialChecksumChunkBytes);
                try
                {
                    long readOffset = HeaderSize;
                    long remaining = fileLength - HeaderSize;
                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(SequentialChecksumChunkBytes, remaining);
                        int read = RandomAccess.Read(fileHandle, chunk.AsSpan(0, toRead), readOffset);
                        if (read <= 0)
                        {
                            header = default;
                            return false;
                        }

                        streamHasher.Append(chunk.AsSpan(0, read));
                        readOffset += read;
                        remaining -= read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }

                if (streamHasher.FinalizeHash() != header.PayloadChecksum)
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

        private static bool ValidateHeaderLayout(
            in MmapIndexHeader header,
            long fileLength,
            string? expectedSignature,
            int? expectedSchemaVersion)
        {
            if (expectedSignature == null)
            {
                return ValidateHeaderLayout(in header, fileLength, ReadOnlySpan<byte>.Empty, hasExpectedSignature: false, expectedSchemaVersion);
            }

            int maxBytes = Encoding.UTF8.GetMaxByteCount(expectedSignature.Length);
            byte[]? rented = null;
            Span<byte> utf8Buf = maxBytes <= 256
                ? stackalloc byte[256]
                : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
            try
            {
                int written = Encoding.UTF8.GetBytes(expectedSignature.AsSpan(), utf8Buf);
                return ValidateHeaderLayout(in header, fileLength, utf8Buf.Slice(0, written), hasExpectedSignature: true, expectedSchemaVersion);
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private static bool ValidateHeaderLayout(
            in MmapIndexHeader header,
            long fileLength,
            ReadOnlySpan<byte> expectedSigUtf8,
            bool hasExpectedSignature,
            int? expectedSchemaVersion)
        {
            if (header.Magic != MagicValue
                || header.FormatVersion != CurrentFormatVersion
                || (expectedSchemaVersion.HasValue && header.SchemaVersion != expectedSchemaVersion.Value)
                || header.TotalFileBytes != fileLength
                || header.RecordCount < 0
                || header.SourceFileCount < 0)
            {
                return false;
            }

            long expectedSourceFilesOffset = HeaderSize;
            long expectedSourceFilesLength = (long)header.SourceFileCount * SourceRecordSize;
            if (expectedSourceFilesOffset > fileLength
                || expectedSourceFilesLength < 0
                || expectedSourceFilesLength > fileLength - expectedSourceFilesOffset)
            {
                return false;
            }

            long expectedRecordsOffset = expectedSourceFilesOffset + expectedSourceFilesLength;
            long expectedRecordsLength = (long)header.RecordCount * AssetRecordSize;
            if (expectedRecordsLength < 0
                || expectedRecordsLength > fileLength - expectedRecordsOffset)
            {
                return false;
            }

            long expectedStringPoolOffset = expectedRecordsOffset + expectedRecordsLength;
            if (header.SourceFilesOffset != expectedSourceFilesOffset
                || header.SourceFilesLength != expectedSourceFilesLength
                || header.RecordsOffset != expectedRecordsOffset
                || header.RecordsLength != expectedRecordsLength
                || header.StringPoolOffset != expectedStringPoolOffset
                || header.StringPoolLength < 0
                || header.StringPoolLength != fileLength - expectedStringPoolOffset)
            {
                return false;
            }

            if (header.SignatureOffset < 0
                || header.SignatureLength < 0
                || (long)header.SignatureOffset > header.StringPoolLength
                || (long)header.SignatureLength > header.StringPoolLength - header.SignatureOffset)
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
            int total = 0;
            while (total < destination.Length)
            {
                int read = RandomAccess.Read(handle, destination.Slice(total), offset + total);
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

        private ref struct IncrementalXxHash64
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
                int offset = 0;
                int length = data.Length;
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
                    int fill = 32 - _memSize;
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
                    int rem = length - offset;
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

                int offset = 0;
                ReadOnlySpan<byte> mem = _mem;
                ReadOnlySpan<byte> rem = mem.Slice(0, _memSize);
                while (offset + 8 <= rem.Length)
                {
                    ulong k1 = Round(0UL, BinaryPrimitives.ReadUInt64LittleEndian(rem.Slice(offset, 8)));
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
            long windowSizeBytes = DefaultWindowSizeBytes)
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
                windowSizeBytes) || snapshot == null)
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
            long windowSizeBytes = DefaultWindowSizeBytes)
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
                    windowSizeBytes)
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

        internal static unsafe bool TryOpenSnapshot(
            string idxPath,
            string expectedSignature,
            int expectedSchemaVersion,
            long fullMapThresholdBytes,
            out MmapProjectIndexSnapshot? snapshot,
            long windowSizeBytes = DefaultWindowSizeBytes)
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
                if (fileLengthLong < HeaderSize)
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
                    out var header))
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
                    snapshot = new MmapProjectIndexSnapshot(
                        fileStream,
                        mmf,
                        fileLengthLong,
                        header,
                        normalizedSig,
                        windowSizeBytes);
                    return true;
                }

                accessor = mmf.CreateViewAccessor(0, fileLengthLong, MemoryMappedFileAccess.Read);
                byte* rawPtr = null;
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref rawPtr);
                ptrAcquired = true;
                var basePtr = rawPtr + accessor.PointerOffset;

                snapshot = new MmapProjectIndexSnapshot(
                    fileStream,
                    mmf,
                    accessor,
                    basePtr,
                    fileLengthLong,
                    header,
                    normalizedSig);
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
                try
                {
                    accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                }
                catch
                {
                }

                ptrAcquired = false;
            }

            try
            {
                accessor?.Dispose();
            }
            catch
            {
            }

            accessor = null;

            try
            {
                mmf?.Dispose();
            }
            catch
            {
            }

            mmf = null;

            try
            {
                fileStream?.Dispose();
            }
            catch
            {
            }

            fileStream = null;
        }

        public static bool ValidateFileImage(
            ReadOnlySpan<byte> fileSpan,
            string expectedSignature,
            int expectedSchemaVersion,
            out MmapIndexHeader header)
        {
            header = default;
            if (fileSpan.Length < HeaderSize)
            {
                return false;
            }

            header = MemoryMarshal.Read<MmapIndexHeader>(fileSpan);
            int maxSigBytes = Encoding.UTF8.GetMaxByteCount(expectedSignature.Length);
            byte[]? rentedExpectedSig = null;
            Span<byte> sigBuf = maxSigBytes <= 256
                ? stackalloc byte[256]
                : (rentedExpectedSig = ArrayPool<byte>.Shared.Rent(maxSigBytes));
            try
            {
                int sigLen = Encoding.UTF8.GetBytes(expectedSignature.AsSpan(), sigBuf);
                ReadOnlySpan<byte> expectedSigUtf8 = sigBuf.Slice(0, sigLen);
                if (!ValidateHeaderLayout(in header, fileSpan.Length, expectedSigUtf8, hasExpectedSignature: true, expectedSchemaVersion))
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
            finally
            {
                if (rentedExpectedSig != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedExpectedSig);
                }
            }

            var actualChecksum = ComputeFileChecksum(fileSpan);
            return actualChecksum == header.PayloadChecksum;
        }

        public static ulong ComputeFileChecksum(ReadOnlySpan<byte> fileSpan)
        {
            // PayloadChecksum sits at bytes 16..24 inside MmapIndexHeader.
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
                int count = view.Count;
                if (count == 0)
                {
                    result = Array.Empty<int>();
                    return;
                }

                var indices = new int[count];
                for (int i = 0; i < count; i++)
                {
                    indices[i] = i;
                }

                if (count > 1)
                {
                    int depthLimit = 2 * BitOperations.Log2((uint)count);
                    IntroSortArenaIndices(in view, indices, 0, count - 1, depthLimit);

                    int write = 0;
                    for (int read = 1; read < count; read++)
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

                    int uniqueCount = write + 1;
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
                int mid = lo + ((hi - lo) >> 1);
                if (CompareArenaEntry(in view, indices[mid], indices[lo]) < 0) (indices[lo], indices[mid]) = (indices[mid], indices[lo]);
                if (CompareArenaEntry(in view, indices[hi], indices[lo]) < 0) (indices[lo], indices[hi]) = (indices[hi], indices[lo]);
                if (CompareArenaEntry(in view, indices[hi], indices[mid]) < 0) (indices[mid], indices[hi]) = (indices[hi], indices[mid]);

                int pivot = indices[mid];
                int i = lo;
                int j = hi;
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

            for (int i = lo + 1; i <= hi; i++)
            {
                int key = indices[i];
                int j = i - 1;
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
            int n = hi - lo + 1;
            for (int i = n / 2 - 1; i >= 0; i--)
            {
                SiftDownArena(in view, indices, lo, i, n);
            }

            for (int i = n - 1; i > 0; i--)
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
                int child = root * 2 + 1;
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
            int cmp = CompareArenaUniqueId(in view, leftIndex, rightIndex);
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
            if (view.TryFormatUniqueIdUtf8(leftIndex, leftBuf, out int leftWritten)
                && view.TryFormatUniqueIdUtf8(rightIndex, rightBuf, out int rightWritten))
            {
                ReadOnlySpan<byte> leftUtf8 = leftBuf.Slice(0, leftWritten);
                ReadOnlySpan<byte> rightUtf8 = rightBuf.Slice(0, rightWritten);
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
                int leftLen = Encoding.UTF8.GetChars(leftUtf8, leftChars);
                int rightLen = Encoding.UTF8.GetChars(rightUtf8, rightChars);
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
                if (keys != null)
                {
                    ArrayPool<string>.Shared.Return(keys, clearArray: true);
                }

                if (values != null)
                {
                    ArrayPool<AssetHandle>.Shared.Return(values, clearArray: true);
                }
            }
        }

        private sealed class StreamingStringPoolWriter : IDisposable
        {
            private const int DefaultBufferSize = 65536;
            private readonly SafeFileHandle _fileHandle;
            private readonly long _baseOffset;
            private readonly Dictionary<string, (int Offset, int Length)> _internMap = new(StringComparer.Ordinal);
            private byte[] _writeBuffer;
            private int _bufferPos;
            private long _flushedLength;
            private long _length;
            private bool _hasFlushed;

            public StreamingStringPoolWriter(SafeFileHandle fileHandle, long baseOffset)
            {
                _fileHandle = fileHandle;
                _baseOffset = baseOffset;
                _writeBuffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
            }

            public long Length => _length;
            public bool HasFlushed => _hasFlushed;
            public ReadOnlySpan<byte> BufferedSpan => _writeBuffer.AsSpan(0, _bufferPos);

            public bool TryAddDeduplicated(string value, out int offset, out int length)
            {
                if (string.IsNullOrEmpty(value))
                {
                    offset = 0;
                    length = 0;
                    return true;
                }

                if (_internMap.TryGetValue(value, out var existing))
                {
                    offset = existing.Offset;
                    length = existing.Length;
                    return true;
                }

                if (!TryAddDirect(value, out offset, out length))
                {
                    return false;
                }

                _internMap[value] = (offset, length);
                return true;
            }

            public bool TryAddDirectUtf8(ReadOnlySpan<byte> utf8, out int offset, out int length)
            {
                if (utf8.IsEmpty)
                {
                    offset = 0;
                    length = 0;
                    return true;
                }

                int byteLen = utf8.Length;
                if (_length > int.MaxValue - byteLen)
                {
                    offset = 0;
                    length = 0;
                    return false;
                }

                if (byteLen <= _writeBuffer.Length - _bufferPos)
                {
                    utf8.CopyTo(_writeBuffer.AsSpan(_bufferPos));
                    offset = (int)_length;
                    length = byteLen;
                    _bufferPos += byteLen;
                    _length += byteLen;
                    return true;
                }

                if (byteLen <= _writeBuffer.Length)
                {
                    FlushBuffer();
                    utf8.CopyTo(_writeBuffer);
                    offset = (int)_length;
                    length = byteLen;
                    _bufferPos = byteLen;
                    _length += byteLen;
                    return true;
                }

                FlushBuffer();
                RandomAccess.Write(_fileHandle, utf8, _baseOffset + _flushedLength);
                _flushedLength += byteLen;
                _hasFlushed = true;
                offset = (int)_length;
                length = byteLen;
                _length += byteLen;
                return true;
            }

            public bool TryAddTwoPartDirectUtf8(ReadOnlySpan<byte> part1, ReadOnlySpan<byte> part2, out int offset, out int length)
            {
                if (part1.IsEmpty)
                {
                    return TryAddDirectUtf8(part2, out offset, out length);
                }

                if (part2.IsEmpty)
                {
                    return TryAddDirectUtf8(part1, out offset, out length);
                }

                if (part1.Length > int.MaxValue - part2.Length)
                {
                    offset = 0;
                    length = 0;
                    return false;
                }

                int totalLen = part1.Length + part2.Length;
                if (_length > int.MaxValue - totalLen)
                {
                    offset = 0;
                    length = 0;
                    return false;
                }

                if (totalLen <= _writeBuffer.Length - _bufferPos)
                {
                    part1.CopyTo(_writeBuffer.AsSpan(_bufferPos));
                    part2.CopyTo(_writeBuffer.AsSpan(_bufferPos + part1.Length));
                    offset = (int)_length;
                    length = totalLen;
                    _bufferPos += totalLen;
                    _length += totalLen;
                    return true;
                }

                if (totalLen <= _writeBuffer.Length)
                {
                    FlushBuffer();
                    part1.CopyTo(_writeBuffer);
                    part2.CopyTo(_writeBuffer.AsSpan(part1.Length));
                    offset = (int)_length;
                    length = totalLen;
                    _bufferPos = totalLen;
                    _length += totalLen;
                    return true;
                }

                FlushBuffer();
                var largeBuffer = ArrayPool<byte>.Shared.Rent(totalLen);
                try
                {
                    part1.CopyTo(largeBuffer);
                    part2.CopyTo(largeBuffer.AsSpan(part1.Length));
                    RandomAccess.Write(_fileHandle, largeBuffer.AsSpan(0, totalLen), _baseOffset + _flushedLength);
                    _flushedLength += totalLen;
                    _hasFlushed = true;
                    offset = (int)_length;
                    length = totalLen;
                    _length += totalLen;
                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(largeBuffer);
                }
            }

            public bool TryAddDirect(string value, out int offset, out int length)
            {
                if (string.IsNullOrEmpty(value))
                {
                    offset = 0;
                    length = 0;
                    return true;
                }

                var maxByteCount = Encoding.UTF8.GetMaxByteCount(value.Length);
                if (maxByteCount <= _writeBuffer.Length - _bufferPos)
                {
                    var bytesWritten = Encoding.UTF8.GetBytes(value.AsSpan(), _writeBuffer.AsSpan(_bufferPos));
                    if (_length > int.MaxValue - bytesWritten)
                    {
                        offset = 0;
                        length = 0;
                        return false;
                    }

                    offset = (int)_length;
                    length = bytesWritten;
                    _bufferPos += bytesWritten;
                    _length += bytesWritten;
                    return true;
                }

                if (maxByteCount <= _writeBuffer.Length)
                {
                    FlushBuffer();
                    var bytesWritten = Encoding.UTF8.GetBytes(value.AsSpan(), _writeBuffer);
                    if (_length > int.MaxValue - bytesWritten)
                    {
                        offset = 0;
                        length = 0;
                        return false;
                    }

                    offset = (int)_length;
                    length = bytesWritten;
                    _bufferPos = bytesWritten;
                    _length += bytesWritten;
                    return true;
                }

                var exactByteCount = Encoding.UTF8.GetByteCount(value.AsSpan());
                if (_length > int.MaxValue - exactByteCount)
                {
                    offset = 0;
                    length = 0;
                    return false;
                }

                if (exactByteCount <= _writeBuffer.Length)
                {
                    if (exactByteCount > _writeBuffer.Length - _bufferPos)
                    {
                        FlushBuffer();
                    }

                    var bytesWritten = Encoding.UTF8.GetBytes(value.AsSpan(), _writeBuffer.AsSpan(_bufferPos));
                    offset = (int)_length;
                    length = bytesWritten;
                    _bufferPos += bytesWritten;
                    _length += bytesWritten;
                    return true;
                }

                FlushBuffer();
                var largeBuffer = ArrayPool<byte>.Shared.Rent(exactByteCount);
                try
                {
                    var bytesWritten = Encoding.UTF8.GetBytes(value.AsSpan(), largeBuffer);
                    RandomAccess.Write(_fileHandle, largeBuffer.AsSpan(0, bytesWritten), _baseOffset + _flushedLength);
                    _flushedLength += bytesWritten;
                    _hasFlushed = true;
                    offset = (int)_length;
                    length = bytesWritten;
                    _length += bytesWritten;
                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(largeBuffer);
                }
            }

            public void Flush()
            {
                FlushBuffer();
            }

            private void FlushBuffer()
            {
                if (_bufferPos <= 0)
                {
                    return;
                }

                RandomAccess.Write(_fileHandle, _writeBuffer.AsSpan(0, _bufferPos), _baseOffset + _flushedLength);
                _flushedLength += _bufferPos;
                _bufferPos = 0;
                _hasFlushed = true;
            }

            public void Dispose()
            {
                var buffer = Interlocked.Exchange(ref _writeBuffer, Array.Empty<byte>());
                if (buffer.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
    }
}
