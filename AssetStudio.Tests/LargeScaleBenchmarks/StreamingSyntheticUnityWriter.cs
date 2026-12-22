#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Editing;
using K4os.Compression.LZ4;

namespace AssetStudio.Tests.LargeScaleBenchmarks
{
    public struct DeterministicPrng
    {
        private ulong _state;

        public DeterministicPrng(ulong seed)
        {
            _state = seed;
        }

        public ulong NextUInt64()
        {
            _state += 0x9E3779B97F4A7C15UL;
            ulong z = _state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        public int NextInt(int minInclusive, int maxExclusive)
        {
            if (maxExclusive <= minInclusive)
            {
                throw new ArgumentOutOfRangeException(nameof(maxExclusive), "Upper bound must be greater than lower bound.");
            }

            ulong range = (ulong)((long)maxExclusive - minInclusive);
            ulong threshold = unchecked(0UL - range) % range;
            while (true)
            {
                ulong value = NextUInt64();
                if (value >= threshold)
                {
                    return (int)(minInclusive + (long)(value % range));
                }
            }
        }

        public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

        public void FillBytes(Span<byte> dest)
        {
            int offset = 0;
            while (offset + 8 <= dest.Length)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(offset, 8), NextUInt64());
                offset += 8;
            }

            if (offset < dest.Length)
            {
                Span<byte> tail = stackalloc byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(tail, NextUInt64());
                tail[..(dest.Length - offset)].CopyTo(dest[offset..]);
            }
        }
    }

    public readonly record struct SyntheticObjectDescriptor(
        long PathId,
        SyntheticAssetKind Kind,
        string Name,
        string? ContainerPath = null,
        string? ResourceSource = null,
        long ResourceOffset = 0,
        long ResourceSize = 0,
        int ExtraPayloadBytes = 0,
        (int FileId, long PathId)[]? ExternalRefs = null,
        long OwnerGameObjectPathId = 0,
        long ScriptPathId = 0);

    public readonly record struct BundleEntryDescriptor(
        string EntryName,
        string? SourceFilePath,
        long LogicalSize,
        uint Flags = 4u,
        long SourceCopyBytes = -1L);

    public static class StreamingSyntheticUnityWriter
    {
        private const int SerializedHeaderSize = 48;
        private const uint SerializedFormatVersion22 = 22u;
        private const int ObjectTableEntrySizeV22 = 24;
        private const int PooledIoBufferBytes = 64 * 1024;
        private const int MaxTableBatchEntries = PooledIoBufferBytes / ObjectTableEntrySizeV22;
        private const int DefaultUnityFsVersion = 7;
        private const int DefaultMaxUncompressedBlockBytes = 1024 * 1024 * 1024;
        private const int DefaultCompressedBlockBytes = 128 * 1024;
        private const int ContainerInlineLimit = 4096;
        private const long DefaultAssetBundlePathId = 900_000_000_000_000_000L;
        private const uint UnityFsNodeFlagSerializedFile = 4u;
        private const int UnityTextureFormatRgba32 = 4;
        private const long MaxLzmaBlockSize = 64L * 1024 * 1024;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly byte[] UnityFsSignatureBytes = Encoding.ASCII.GetBytes("UnityFS\0");
        private static readonly byte[] UnityFsVersionTextBytes = Encoding.ASCII.GetBytes("5.x.x\0");
        private static readonly byte[] WebFileSignatureBytes = Encoding.ASCII.GetBytes("UnityWebData1.0\0");

        private readonly record struct SerializedTypeKey(int ClassId, byte ScriptKindTag);

        private readonly record struct ContainerRecord(long PathId, string ContainerPath);

        public static long WriteSerializedFileStreaming(
            string path,
            IReadOnlyList<SyntheticObjectDescriptor> objects,
            IReadOnlyList<string>? externalPaths = null,
            bool includeAssetBundleManifest = false,
            string unityVersion = "2022.3.20f1",
            long targetLogicalFileSizeBytes = 0L,
            bool useSparseFile = false,
            ulong seed = 0x51A7_E5ED_0001_2026UL,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(objects);
            return WriteSerializedFileStreaming(
                path,
                objects.Count,
                index => objects[(int)index],
                externalPaths,
                includeAssetBundleManifest,
                unityVersion,
                targetLogicalFileSizeBytes,
                useSparseFile,
                seed,
                cancellationToken);
        }

        public static long WriteSerializedFileStreaming(
            string path,
            long objectCount,
            Func<long, SyntheticObjectDescriptor> describeObject,
            IReadOnlyList<string>? externalPaths = null,
            bool includeAssetBundleManifest = false,
            string unityVersion = "2022.3.20f1",
            long targetLogicalFileSizeBytes = 0L,
            bool useSparseFile = false,
            ulong seed = 0x51A7_E5ED_0001_2026UL,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentNullException.ThrowIfNull(describeObject);
            if (objectCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(objectCount), "Object count must be non-negative.");
            }

            long totalObjectsLong = checked(objectCount + (includeAssetBundleManifest ? 1L : 0L));
            if (totalObjectsLong > int.MaxValue)
            {
                throw new OverflowException($"Format 22 serialized file object count {totalObjectsLong} exceeds the 32-bit object table count field.");
            }

            int totalObjectCount = (int)totalObjectsLong;
            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var types = new List<SerializedTypeKey>();
            var typeIndexByKey = new Dictionary<SerializedTypeKey, int>();

            for (long i = 0; i < objectCount; i++)
            {
                if ((i & 0x3FFL) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var desc = describeObject(i);
                var key = BuildTypeKey(desc.Kind);
                if (!typeIndexByKey.ContainsKey(key))
                {
                    typeIndexByKey[key] = types.Count;
                    types.Add(key);
                }
            }

            int bundleTypeIndex = -1;
            if (includeAssetBundleManifest)
            {
                var bundleKey = new SerializedTypeKey((int)ClassIDType.AssetBundle, 0);
                if (!typeIndexByKey.TryGetValue(bundleKey, out bundleTypeIndex))
                {
                    bundleTypeIndex = types.Count;
                    typeIndexByKey[bundleKey] = bundleTypeIndex;
                    types.Add(bundleKey);
                }
            }

            byte[] versionBytes = Encoding.ASCII.GetBytes(unityVersion + "\0");
            IReadOnlyList<string> externals = externalPaths ?? Array.Empty<string>();
            byte[] headerAndMetaPrefix = BuildSerializedMetaPrefix(versionBytes, types, totalObjectCount);
            long rawObjectTableStart = SerializedHeaderSize + headerAndMetaPrefix.Length;
            long objectTableStart = totalObjectCount > 0 ? AlignUp(rawObjectTableStart, 4) : rawObjectTableStart;
            long objectTableBytes = (long)totalObjectCount * ObjectTableEntrySizeV22;
            byte[] metaSuffix = BuildSerializedMetaSuffix(externals);
            long metadataEnd = checked(objectTableStart + objectTableBytes + metaSuffix.Length);
            uint metadataSize = checked((uint)(metadataEnd - SerializedHeaderSize));
            long dataOffset = AlignUp(metadataEnd, 16);

            using var fs = new FileStream(
                fullPath,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: PooledIoBufferBytes,
                FileOptions.RandomAccess);

            if (useSparseFile && !SparseFileSupport.TrySetSparse(fs.SafeFileHandle, out int sparseErr))
            {
                throw new IOException($"Filesystem for '{fullPath}' does not support sparse files (error {sparseErr}).");
            }

            byte[] zeroHeader = new byte[SerializedHeaderSize];
            fs.Write(zeroHeader);
            fs.Write(headerAndMetaPrefix);
            WritePaddingZeros(fs, (int)(objectTableStart - fs.Position));

            fs.Position = checked(objectTableStart + objectTableBytes);
            fs.Write(metaSuffix);
            WritePaddingZeros(fs, (int)(dataOffset - fs.Position));

            long tableWritePos = objectTableStart;
            byte[] tableBatchBuffer = ArrayPool<byte>.Shared.Rent(MaxTableBatchEntries * ObjectTableEntrySizeV22);
            byte[] scratchIoBuffer = ArrayPool<byte>.Shared.Rent(PooledIoBufferBytes);
            int tableBatchCount = 0;

            var inlineContainers = includeAssetBundleManifest ? new List<ContainerRecord>() : null;
            string? containerSpillPath = null;
            FileStream? containerSpillStream = null;
            long containerCount = 0L;
            long maxPathId = 0L;
            bool defaultBundlePathIdTaken = false;

            try
            {
                var rng = new DeterministicPrng(seed);
                fs.Position = dataOffset;

                for (long i = 0; i < objectCount; i++)
                {
                    if ((i & 0x3FFL) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var desc = describeObject(i);
                    if (desc.PathId > maxPathId)
                    {
                        maxPathId = desc.PathId;
                    }

                    if (desc.PathId == DefaultAssetBundlePathId)
                    {
                        defaultBundlePathIdTaken = true;
                    }

                    long relativeStart = fs.Position - dataOffset;
                    WriteObjectPayload(fs, desc, ref rng, scratchIoBuffer);
                    long byteSizeLong = (fs.Position - dataOffset) - relativeStart;
                    if (byteSizeLong < 0 || byteSizeLong > uint.MaxValue)
                    {
                        throw new OverflowException($"Serialized object payload for PathID {desc.PathId} has invalid size {byteSizeLong}.");
                    }

                    int payloadAlignPad = (int)((8L - ((fs.Position - dataOffset) & 7L)) & 7L);
                    if (payloadAlignPad > 0)
                    {
                        WritePaddingZeros(fs, payloadAlignPad);
                    }

                    int typeIdx = typeIndexByKey[BuildTypeKey(desc.Kind)];
                    AppendObjectTableEntry(
                        fs.SafeFileHandle,
                        tableBatchBuffer,
                        ref tableBatchCount,
                        ref tableWritePos,
                        desc.PathId,
                        relativeStart,
                        (uint)byteSizeLong,
                        typeIdx);

                    if (includeAssetBundleManifest && !string.IsNullOrEmpty(desc.ContainerPath))
                    {
                        RecordContainerEntry(
                            desc.PathId,
                            desc.ContainerPath,
                            inlineContainers!,
                            ref containerSpillPath,
                            ref containerSpillStream,
                            fullPath,
                            ref containerCount);
                    }
                }

                if (includeAssetBundleManifest)
                {
                    containerSpillStream?.Flush();
                    long bundlePathId = defaultBundlePathIdTaken
                        ? (maxPathId == long.MaxValue ? long.MinValue + 1 : maxPathId + 1)
                        : DefaultAssetBundlePathId;
                    if (bundlePathId == 0)
                    {
                        bundlePathId = 1;
                    }

                    long relativeStart = fs.Position - dataOffset;
                    string bundleName = Path.GetFileNameWithoutExtension(fullPath);
                    if (string.IsNullOrEmpty(bundleName))
                    {
                        bundleName = "synthetic_bundle";
                    }

                    WriteAssetBundlePayload(
                        fs,
                        bundleName,
                        inlineContainers!,
                        containerSpillStream,
                        containerCount,
                        scratchIoBuffer);

                    long byteSizeLong = (fs.Position - dataOffset) - relativeStart;
                    if (byteSizeLong < 0 || byteSizeLong > uint.MaxValue)
                    {
                        throw new OverflowException($"AssetBundle manifest payload size {byteSizeLong} exceeds uint32.");
                    }

                    int payloadAlignPad = (int)((8L - ((fs.Position - dataOffset) & 7L)) & 7L);
                    if (payloadAlignPad > 0)
                    {
                        WritePaddingZeros(fs, payloadAlignPad);
                    }

                    AppendObjectTableEntry(
                        fs.SafeFileHandle,
                        tableBatchBuffer,
                        ref tableBatchCount,
                        ref tableWritePos,
                        bundlePathId,
                        relativeStart,
                        (uint)byteSizeLong,
                        bundleTypeIndex);
                }

                FlushObjectTableBatch(fs.SafeFileHandle, tableBatchBuffer, ref tableBatchCount, ref tableWritePos);

                long dataEnd = fs.Position;
                long finalLogicalSize = targetLogicalFileSizeBytes > dataEnd ? targetLogicalFileSizeBytes : dataEnd;
                if (finalLogicalSize > dataEnd)
                {
                    fs.SetLength(finalLogicalSize);
                }

                Span<byte> header = stackalloc byte[SerializedHeaderSize];
                header.Clear();
                BinaryPrimitives.WriteUInt32BigEndian(header[8..12], SerializedFormatVersion22);
                BinaryPrimitives.WriteUInt32BigEndian(header[20..24], metadataSize);
                BinaryPrimitives.WriteInt64BigEndian(header[24..32], finalLogicalSize);
                BinaryPrimitives.WriteInt64BigEndian(header[32..40], dataOffset);
                RandomAccess.Write(fs.SafeFileHandle, header, 0L);

                fs.Flush(flushToDisk: false);
                return finalLogicalSize;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tableBatchBuffer);
                ArrayPool<byte>.Shared.Return(scratchIoBuffer);

                if (containerSpillStream != null)
                {
                    containerSpillStream.Dispose();
                }

                if (containerSpillPath != null)
                {
                    TryDeleteQuietly(containerSpillPath);
                }
            }
        }

        public static long WriteUnityFsBundleStreaming(
            string path,
            IReadOnlyList<(string EntryName, string SourceFilePath, uint Flags)> entries,
            UnityFsCompressionMode compression = UnityFsCompressionMode.None,
            int blockSizeBytes = DefaultCompressedBlockBytes,
            bool useSparseFile = false,
            long targetLogicalTotalSizeBytes = 0L,
            string unityVersion = "2022.3.20f1",
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(entries);
            var descriptors = new BundleEntryDescriptor[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                long length = new FileInfo(Path.GetFullPath(entry.SourceFilePath)).Length;
                descriptors[i] = new BundleEntryDescriptor(entry.EntryName, entry.SourceFilePath, length, entry.Flags, -1L);
            }

            int effectiveBlockSize = compression == UnityFsCompressionMode.None && useSparseFile
                ? DefaultMaxUncompressedBlockBytes
                : blockSizeBytes;

            return WriteUnityFsBundleStreaming(
                path,
                descriptors,
                compression,
                effectiveBlockSize,
                useSparseFile,
                targetLogicalTotalSizeBytes,
                unityVersion,
                cancellationToken);
        }

        public static long WriteUnityFsBundleStreaming(
            string path,
            IReadOnlyList<BundleEntryDescriptor> entries,
            UnityFsCompressionMode compression = UnityFsCompressionMode.None,
            int blockSizeBytes = DefaultCompressedBlockBytes,
            bool useSparseFile = false,
            long targetLogicalTotalSizeBytes = 0L,
            string unityVersion = "2022.3.20f1",
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentNullException.ThrowIfNull(entries);

            if (blockSizeBytes <= 0 || blockSizeBytes > DefaultMaxUncompressedBlockBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(blockSizeBytes), $"Block size must be between 1 and {DefaultMaxUncompressedBlockBytes} bytes.");
            }

            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (compression == UnityFsCompressionMode.None)
            {
                int effectiveBlockSize = useSparseFile && blockSizeBytes == DefaultCompressedBlockBytes
                    ? DefaultMaxUncompressedBlockBytes
                    : blockSizeBytes;

                return WriteUncompressedUnityFsBundle(
                    fullPath,
                    entries,
                    effectiveBlockSize,
                    useSparseFile,
                    targetLogicalTotalSizeBytes,
                    unityVersion,
                    cancellationToken);
            }

            return WriteCompressedUnityFsBundle(
                fullPath,
                entries,
                compression,
                blockSizeBytes,
                unityVersion,
                cancellationToken);
        }

        public static long WriteWebFile(
            string path,
            IReadOnlyList<(string EntryName, string SourceFilePath)> entries,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentNullException.ThrowIfNull(entries);

            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var encodedNames = new byte[entries.Count][];
            var lengths = new long[entries.Count];
            long headerLength = WebFileSignatureBytes.Length + sizeof(int);

            for (int i = 0; i < entries.Count; i++)
            {
                encodedNames[i] = Utf8NoBom.GetBytes(entries[i].EntryName);
                lengths[i] = new FileInfo(Path.GetFullPath(entries[i].SourceFilePath)).Length;
                headerLength = checked(headerLength + 12L + encodedNames[i].Length);
            }

            if (headerLength > int.MaxValue)
            {
                throw new OverflowException($"UnityWebData1.0 header size {headerLength} exceeds int32.");
            }

            long totalSize = headerLength;
            for (int i = 0; i < lengths.Length; i++)
            {
                totalSize = checked(totalSize + lengths[i]);
            }

            if (totalSize > int.MaxValue)
            {
                throw new OverflowException($"UnityWebData1.0 archive size {totalSize} exceeds the format's 32-bit offset limit.");
            }

            using var fs = new FileStream(
                fullPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: PooledIoBufferBytes,
                FileOptions.SequentialScan);

            fs.Write(WebFileSignatureBytes);
            WriteInt32LE(fs, (int)headerLength);

            long cursor = headerLength;
            for (int i = 0; i < entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteInt32LE(fs, checked((int)cursor));
                WriteInt32LE(fs, checked((int)lengths[i]));
                WriteInt32LE(fs, encodedNames[i].Length);
                fs.Write(encodedNames[i]);
                cursor += lengths[i];
            }

            byte[] ioBuffer = ArrayPool<byte>.Shared.Rent(PooledIoBufferBytes);
            try
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var src = new FileStream(
                        Path.GetFullPath(entries[i].SourceFilePath),
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        bufferSize: PooledIoBufferBytes,
                        FileOptions.SequentialScan);
                    CopyExactBytes(src, fs, lengths[i], ioBuffer, cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(ioBuffer);
            }

            fs.Flush(flushToDisk: false);
            return totalSize;
        }

        public static long WriteStoredZipFile(
            string path,
            IReadOnlyList<(string EntryName, string SourceFilePath)> entries,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentNullException.ThrowIfNull(entries);

            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            byte[] ioBuffer = ArrayPool<byte>.Shared.Rent(PooledIoBufferBytes);
            try
            {
                using var fs = new FileStream(
                    fullPath,
                    FileMode.Create,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: PooledIoBufferBytes,
                    FileOptions.SequentialScan);

                using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var entry = archive.CreateEntry(entries[i].EntryName, CompressionLevel.NoCompression);
                        using var entryStream = entry.Open();
                        using var src = new FileStream(
                            Path.GetFullPath(entries[i].SourceFilePath),
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite,
                            bufferSize: PooledIoBufferBytes,
                            FileOptions.SequentialScan);
                        CopyStreamToEnd(src, entryStream, ioBuffer, cancellationToken);
                    }
                }

                fs.Flush(flushToDisk: false);
                return fs.Length;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(ioBuffer);
            }
        }

        public static IReadOnlyList<string> WriteSplitNFiles(
            string sourceFilePath,
            string destBasePath,
            int partCount,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
            ArgumentException.ThrowIfNullOrWhiteSpace(destBasePath);
            if (partCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(partCount), "Split part count must be positive.");
            }

            string fullSource = Path.GetFullPath(sourceFilePath);
            string fullDestBase = Path.GetFullPath(destBasePath);
            string? dir = Path.GetDirectoryName(fullDestBase);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var outputPaths = new List<string>(partCount);
            byte[] ioBuffer = ArrayPool<byte>.Shared.Rent(PooledIoBufferBytes);

            try
            {
                using var src = new FileStream(
                    fullSource,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: PooledIoBufferBytes,
                    FileOptions.SequentialScan);

                long totalLength = src.Length;
                if (totalLength < partCount)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(partCount),
                        partCount,
                        $"Split part count ({partCount}) cannot exceed source file length ({totalLength} bytes).");
                }

                long basePartSize = totalLength / partCount;
                long remainder = totalLength % partCount;

                for (int i = 0; i < partCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long partLength = basePartSize + (i < remainder ? 1L : 0L);
                    string partPath = $"{fullDestBase}.split{i}";
                    using (var dst = new FileStream(
                        partPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: PooledIoBufferBytes,
                        FileOptions.SequentialScan))
                    {
                        CopyExactBytes(src, dst, partLength, ioBuffer, cancellationToken);
                        dst.Flush(flushToDisk: false);
                    }

                    outputPaths.Add(partPath);
                }

                return outputPaths;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(ioBuffer);
            }
        }

        private static long WriteUncompressedUnityFsBundle(
            string fullPath,
            IReadOnlyList<BundleEntryDescriptor> entries,
            int maxBlockSizeBytes,
            bool useSparseFile,
            long targetLogicalTotalSizeBytes,
            string unityVersion,
            CancellationToken cancellationToken)
        {
            long entriesTotalSize = 0L;
            var nodes = new (string Path, long Offset, long Size, uint Flags)[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.LogicalSize < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(entries), $"Entry '{entry.EntryName}' has negative logical size.");
                }

                nodes[i] = (entry.EntryName, entriesTotalSize, entry.LogicalSize, entry.Flags);
                entriesTotalSize = checked(entriesTotalSize + entry.LogicalSize);
            }

            byte[] revisionBytes = Encoding.ASCII.GetBytes(unityVersion + "\0");
            int headerBaseLength = UnityFsSignatureBytes.Length + sizeof(uint) + UnityFsVersionTextBytes.Length + revisionBytes.Length + 20;
            long headerAlignedLength = AlignUp(headerBaseLength, 16);

            long minPayloadSize = entriesTotalSize;
            byte[] initialBlocksInfo = BuildUnityFsBlocksAndDirectoryBytes(
                ComputeDirectoryHash(nodes),
                minPayloadSize,
                maxBlockSizeBytes,
                nodes,
                UnityFsCompressionMode.None,
                out _);

            long minFileSize = checked(AlignUp(headerAlignedLength + initialBlocksInfo.Length, 16) + minPayloadSize);
            long payloadSize = minPayloadSize;
            byte[] blocksInfoBytes = initialBlocksInfo;

            if (targetLogicalTotalSizeBytes > minFileSize)
            {
                long extra = targetLogicalTotalSizeBytes - minFileSize;
                payloadSize = checked(minPayloadSize + extra);
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    blocksInfoBytes = BuildUnityFsBlocksAndDirectoryBytes(
                        ComputeDirectoryHash(nodes),
                        payloadSize,
                        maxBlockSizeBytes,
                        nodes,
                        UnityFsCompressionMode.None,
                        out _);
                    long candidateDataStart = AlignUp(headerAlignedLength + blocksInfoBytes.Length, 16);
                    long candidateTotal = checked(candidateDataStart + payloadSize);
                    if (candidateTotal == targetLogicalTotalSizeBytes)
                    {
                        break;
                    }

                    payloadSize = Math.Max(minPayloadSize, checked(targetLogicalTotalSizeBytes - candidateDataStart));
                }
            }

            long dataStart = AlignUp(headerAlignedLength + blocksInfoBytes.Length, 16);
            long totalFileSize = checked(dataStart + payloadSize);
            var archiveFlags = ArchiveFlags.BlocksAndDirectoryInfoCombined | ArchiveFlags.BlockInfoNeedPaddingAtStart;

            using var fs = new FileStream(
                fullPath,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: PooledIoBufferBytes,
                FileOptions.RandomAccess);

            if (useSparseFile && !SparseFileSupport.TrySetSparse(fs.SafeFileHandle, out int sparseErr))
            {
                throw new IOException($"Filesystem for '{fullPath}' does not support sparse files (error {sparseErr}).");
            }

            if (totalFileSize > 0)
            {
                fs.SetLength(totalFileSize);
            }

            WriteUnityFsHeader(
                fs,
                revisionBytes,
                totalFileSize,
                (uint)blocksInfoBytes.Length,
                (uint)blocksInfoBytes.Length,
                archiveFlags);

            fs.Position = headerAlignedLength;
            fs.Write(blocksInfoBytes);
            WritePaddingZeros(fs, (int)(dataStart - fs.Position));

            byte[] ioBuffer = ArrayPool<byte>.Shared.Rent(PooledIoBufferBytes);
            try
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = entries[i];
                    if (string.IsNullOrEmpty(entry.SourceFilePath) || entry.LogicalSize == 0)
                    {
                        continue;
                    }

                    string sourcePath = Path.GetFullPath(entry.SourceFilePath);
                    long copyLength = entry.SourceCopyBytes >= 0
                        ? Math.Min(entry.SourceCopyBytes, entry.LogicalSize)
                        : entry.LogicalSize;
                    if (copyLength <= 0)
                    {
                        continue;
                    }

                    using var src = new FileStream(
                        sourcePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        bufferSize: PooledIoBufferBytes,
                        FileOptions.SequentialScan);

                    long actualCopy = Math.Min(copyLength, src.Length);
                    fs.Position = checked(dataStart + nodes[i].Offset);
                    CopyExactBytes(src, fs, actualCopy, ioBuffer, cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(ioBuffer);
            }

            fs.Flush(flushToDisk: false);
            return totalFileSize;
        }

        private static long WriteCompressedUnityFsBundle(
            string fullPath,
            IReadOnlyList<BundleEntryDescriptor> entries,
            UnityFsCompressionMode compression,
            int blockSizeBytes,
            string unityVersion,
            CancellationToken cancellationToken)
        {
            int effectiveChunkSize = compression == UnityFsCompressionMode.Lzma
                ? (int)Math.Min(Math.Max(blockSizeBytes, DefaultCompressedBlockBytes), MaxLzmaBlockSize)
                : blockSizeBytes;

            var nodes = new (string Path, long Offset, long Size, uint Flags)[entries.Count];
            long totalUncompressed = 0L;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.LogicalSize < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(entries), $"Entry '{entry.EntryName}' has negative logical size.");
                }

                nodes[i] = (entry.EntryName, totalUncompressed, entry.LogicalSize, entry.Flags);
                totalUncompressed = checked(totalUncompressed + entry.LogicalSize);
            }

            string tempBlocksPath = Path.Combine(
                Path.GetDirectoryName(fullPath)!,
                $".unityfs-blocks-{Guid.NewGuid():N}.tmp");

            var writtenBlocks = new List<(uint UncompressedSize, uint CompressedSize, ushort Flags)>();
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

            try
            {
                using (var tempBlocks = new FileStream(
                    tempBlocksPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: PooledIoBufferBytes,
                    FileOptions.SequentialScan))
                {
                    StreamEntriesToCompressedBlocks(
                        entries,
                        tempBlocks,
                        compression,
                        effectiveChunkSize,
                        writtenBlocks,
                        md5,
                        cancellationToken);
                    tempBlocks.Flush(flushToDisk: false);
                }

                byte[] hash = md5.GetHashAndReset();
                byte[] tableBytes = BuildUnityFsTableFromBlocks(hash, writtenBlocks, nodes);
                UnityFsCompressionMode tableCompression = compression == UnityFsCompressionMode.Lzma
                    ? UnityFsCompressionMode.Lz4HC
                    : compression;

                byte[]? encodedTable = null;
                try
                {
                    int encodedTableLength = tableBytes.Length;
                    ReadOnlySpan<byte> tablePayload = tableBytes;
                    if (tableCompression != UnityFsCompressionMode.None)
                    {
                        int maxEncoded = GetMaxCompressedSize(tableBytes.Length, tableCompression);
                        encodedTable = ArrayPool<byte>.Shared.Rent(maxEncoded);
                        encodedTableLength = EncodeChunk(tableBytes, encodedTable, tableCompression, zstdEncoder: null);
                        tablePayload = encodedTable.AsSpan(0, encodedTableLength);
                    }

                    byte[] revisionBytes = Encoding.ASCII.GetBytes(unityVersion + "\0");
                    int headerBaseLength = UnityFsSignatureBytes.Length + sizeof(uint) + UnityFsVersionTextBytes.Length + revisionBytes.Length + 20;
                    long headerAlignedLength = AlignUp(headerBaseLength, 16);
                    long dataStart = AlignUp(headerAlignedLength + encodedTableLength, 16);
                    long blocksLength = new FileInfo(tempBlocksPath).Length;
                    long totalFileSize = checked(dataStart + blocksLength);

                    var archiveFlags = (ArchiveFlags)tableCompression
                        | ArchiveFlags.BlocksAndDirectoryInfoCombined
                        | ArchiveFlags.BlockInfoNeedPaddingAtStart;

                    using var fs = new FileStream(
                        fullPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: PooledIoBufferBytes,
                        FileOptions.SequentialScan);

                    WriteUnityFsHeader(
                        fs,
                        revisionBytes,
                        totalFileSize,
                        (uint)encodedTableLength,
                        (uint)tableBytes.Length,
                        archiveFlags);
                    WritePaddingZeros(fs, (int)(headerAlignedLength - fs.Position));
                    fs.Write(tablePayload);
                    WritePaddingZeros(fs, (int)(dataStart - fs.Position));

                    byte[] ioBuffer = ArrayPool<byte>.Shared.Rent(PooledIoBufferBytes);
                    try
                    {
                        using var src = new FileStream(
                            tempBlocksPath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read,
                            bufferSize: PooledIoBufferBytes,
                            FileOptions.SequentialScan);
                        CopyStreamToEnd(src, fs, ioBuffer, cancellationToken);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(ioBuffer);
                    }

                    fs.Flush(flushToDisk: false);
                    return totalFileSize;
                }
                finally
                {
                    if (encodedTable != null)
                    {
                        ArrayPool<byte>.Shared.Return(encodedTable);
                    }
                }
            }
            finally
            {
                TryDeleteQuietly(tempBlocksPath);
            }
        }

        private static void StreamEntriesToCompressedBlocks(
            IReadOnlyList<BundleEntryDescriptor> entries,
            Stream destination,
            UnityFsCompressionMode compression,
            int chunkSize,
            List<(uint UncompressedSize, uint CompressedSize, ushort Flags)> blocks,
            IncrementalHash md5,
            CancellationToken cancellationToken)
        {
            if (compression == UnityFsCompressionMode.Lzma)
            {
                using var payload = new BundleEntryConcatStream(entries, md5, cancellationToken);
                long remaining = payload.TotalLength;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long blockUncompressed = Math.Min(remaining, Math.Min((long)chunkSize, MaxLzmaBlockSize));
                    long compressedBytes = SevenZipHelper.StreamCompress(
                        payload,
                        destination,
                        inSize: blockUncompressed,
                        dictionarySize: SevenZipHelper.DefaultDictionarySize,
                        cancellationToken: cancellationToken);
                    if (compressedBytes <= 0 || compressedBytes > uint.MaxValue)
                    {
                        throw new OverflowException($"Compressed LZMA block size {compressedBytes} exceeds uint32.");
                    }

                    blocks.Add((
                        checked((uint)blockUncompressed),
                        checked((uint)compressedBytes),
                        (ushort)((ushort)UnityFsCompressionMode.Lzma | (ushort)StorageBlockFlags.Streamed)));
                    remaining -= blockUncompressed;
                }

                return;
            }

            using var zstdEncoder = compression == UnityFsCompressionMode.Zstd
                ? new ZstandardEncoder(quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2)
                : null;

            byte[] chunkBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            byte[] encodedBuffer = ArrayPool<byte>.Shared.Rent(GetMaxCompressedSize(chunkSize, compression));
            int buffered = 0;

            try
            {
                using var payload = new BundleEntryConcatStream(entries, md5, cancellationToken);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = payload.Read(chunkBuffer, buffered, chunkSize - buffered);
                    if (read == 0)
                    {
                        break;
                    }

                    buffered += read;
                    if (buffered == chunkSize)
                    {
                        int written = EncodeChunk(chunkBuffer.AsSpan(0, buffered), encodedBuffer, compression, zstdEncoder);
                        destination.Write(encodedBuffer, 0, written);
                        blocks.Add(((uint)buffered, (uint)written, (ushort)compression));
                        buffered = 0;
                    }
                }

                if (buffered > 0)
                {
                    int written = EncodeChunk(chunkBuffer.AsSpan(0, buffered), encodedBuffer, compression, zstdEncoder);
                    destination.Write(encodedBuffer, 0, written);
                    blocks.Add(((uint)buffered, (uint)written, (ushort)compression));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunkBuffer);
                ArrayPool<byte>.Shared.Return(encodedBuffer);
            }
        }

        private static int GetMaxCompressedSize(int uncompressedSize, UnityFsCompressionMode mode) => mode switch
        {
            UnityFsCompressionMode.Lz4 or UnityFsCompressionMode.Lz4HC => LZ4Codec.MaximumOutputSize(uncompressedSize),
            UnityFsCompressionMode.Zstd => checked((int)ZstandardEncoder.GetMaxCompressedLength(uncompressedSize)),
            _ => uncompressedSize
        };

        private static int EncodeChunk(
            ReadOnlySpan<byte> source,
            Span<byte> destination,
            UnityFsCompressionMode mode,
            ZstandardEncoder? zstdEncoder)
        {
            if (mode == UnityFsCompressionMode.Zstd)
            {
                if (zstdEncoder != null)
                {
                    zstdEncoder.Reset();
                    zstdEncoder.SetSourceLength(source.Length);
                    var status = zstdEncoder.Compress(source, destination, out int consumed, out int written, isFinalBlock: true);
                    if (status != OperationStatus.Done || consumed != source.Length || written <= 0)
                    {
                        throw new InvalidDataException($"Failed to encode Zstd block of {source.Length} bytes (status={status}).");
                    }

                    return written;
                }

                if (!ZstandardEncoder.TryCompress(source, destination, out int compressedLength, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2)
                    || compressedLength <= 0)
                {
                    throw new InvalidDataException($"Failed to encode Zstd block of {source.Length} bytes.");
                }

                return compressedLength;
            }

            var level = mode == UnityFsCompressionMode.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
            int encoded = LZ4Codec.Encode(source, destination, level);
            if (encoded <= 0)
            {
                throw new InvalidDataException($"Failed to encode {mode} block of {source.Length} bytes.");
            }

            return encoded;
        }

        private static void WriteUnityFsHeader(
            Stream stream,
            ReadOnlySpan<byte> revisionBytes,
            long totalFileSize,
            uint compressedBlocksInfoSize,
            uint uncompressedBlocksInfoSize,
            ArchiveFlags flags)
        {
            stream.Write(UnityFsSignatureBytes);
            WriteUInt32BE(stream, DefaultUnityFsVersion);
            stream.Write(UnityFsVersionTextBytes);
            stream.Write(revisionBytes);
            WriteInt64BE(stream, totalFileSize);
            WriteUInt32BE(stream, compressedBlocksInfoSize);
            WriteUInt32BE(stream, uncompressedBlocksInfoSize);
            WriteUInt32BE(stream, (uint)flags);
            WritePaddingZeros(stream, (int)(AlignUp(stream.Position, 16) - stream.Position));
        }

        private static byte[] BuildUnityFsBlocksAndDirectoryBytes(
            byte[] hash,
            long totalPayloadBytes,
            int maxBlockSizeBytes,
            (string Path, long Offset, long Size, uint Flags)[] nodes,
            UnityFsCompressionMode blockMode,
            out long blockCount)
        {
            blockCount = CalculateBlockCount(totalPayloadBytes, maxBlockSizeBytes);
            var blocks = new List<(uint UncompressedSize, uint CompressedSize, ushort Flags)>((int)Math.Min(blockCount, int.MaxValue));
            long remaining = totalPayloadBytes;
            while (remaining > 0)
            {
                uint size = (uint)Math.Min(remaining, maxBlockSizeBytes);
                blocks.Add((size, size, (ushort)blockMode));
                remaining -= size;
            }

            return BuildUnityFsTableFromBlocks(hash, blocks, nodes);
        }

        private static byte[] BuildUnityFsTableFromBlocks(
            byte[] hash,
            IReadOnlyList<(uint UncompressedSize, uint CompressedSize, ushort Flags)> blocks,
            (string Path, long Offset, long Size, uint Flags)[] nodes)
        {
            long tableLength = 16L + 4L + ((long)blocks.Count * 10L) + 4L;
            foreach (var node in nodes)
            {
                tableLength = checked(tableLength + 21L + Utf8NoBom.GetByteCount(node.Path));
            }

            byte[] table = GC.AllocateUninitializedArray<byte>(checked((int)tableLength));
            using var ms = new MemoryStream(table, writable: true);
            ms.Write(hash);
            WriteInt32BE(ms, blocks.Count);
            for (int i = 0; i < blocks.Count; i++)
            {
                WriteUInt32BE(ms, blocks[i].UncompressedSize);
                WriteUInt32BE(ms, blocks[i].CompressedSize);
                WriteUInt16BE(ms, blocks[i].Flags);
            }

            WriteInt32BE(ms, nodes.Length);
            for (int i = 0; i < nodes.Length; i++)
            {
                WriteInt64BE(ms, nodes[i].Offset);
                WriteInt64BE(ms, nodes[i].Size);
                WriteUInt32BE(ms, nodes[i].Flags);
                byte[] pathBytes = Utf8NoBom.GetBytes(nodes[i].Path);
                ms.Write(pathBytes);
                ms.WriteByte(0);
            }

            return table;
        }

        private static long CalculateBlockCount(long totalBytes, int maxBlockSizeBytes) =>
            totalBytes <= 0 ? 0 : ((totalBytes - 1) / maxBlockSizeBytes) + 1;

        private static byte[] ComputeDirectoryHash((string Path, long Offset, long Size, uint Flags)[] nodes)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            Span<byte> buf = stackalloc byte[20];
            for (int i = 0; i < nodes.Length; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(buf[0..8], nodes[i].Offset);
                BinaryPrimitives.WriteInt64LittleEndian(buf[8..16], nodes[i].Size);
                BinaryPrimitives.WriteUInt32LittleEndian(buf[16..20], nodes[i].Flags);
                hash.AppendData(buf);
                hash.AppendData(Utf8NoBom.GetBytes(nodes[i].Path));
            }

            return hash.GetHashAndReset();
        }

        private static SerializedTypeKey BuildTypeKey(SyntheticAssetKind kind) => kind switch
        {
            SyntheticAssetKind.MonoBehaviour => new SerializedTypeKey((int)ClassIDType.MonoBehaviour, 1),
            SyntheticAssetKind.ScriptableObject => new SerializedTypeKey((int)ClassIDType.MonoBehaviour, 2),
            _ => new SerializedTypeKey((int)kind.ToClassIdType(), 0)
        };

        private static byte[] BuildSerializedMetaPrefix(
            byte[] versionBytes,
            List<SerializedTypeKey> types,
            int totalObjectCount)
        {
            using var ms = new MemoryStream();
            ms.Write(versionBytes);
            WriteInt32LE(ms, (int)BuildTarget.StandaloneWindows64);
            ms.WriteByte(0);
            WriteInt32LE(ms, types.Count);

            Span<byte> hash16 = stackalloc byte[16];
            for (int i = 0; i < types.Count; i++)
            {
                var key = types[i];
                WriteInt32LE(ms, key.ClassId);
                ms.WriteByte(0);
                WriteInt16LE(ms, -1);

                if (key.ClassId == (int)ClassIDType.MonoBehaviour)
                {
                    FillDeterministicHash16(hash16, (ulong)key.ClassId, key.ScriptKindTag, 0xA11CE5EEDu);
                    ms.Write(hash16);
                }

                FillDeterministicHash16(hash16, (ulong)key.ClassId, key.ScriptKindTag, 0x79FE0B1Du);
                ms.Write(hash16);
            }

            WriteInt32LE(ms, totalObjectCount);
            return ms.ToArray();
        }

        private static byte[] BuildSerializedMetaSuffix(IReadOnlyList<string> externalPaths)
        {
            using var ms = new MemoryStream();
            WriteInt32LE(ms, 0);
            WriteInt32LE(ms, externalPaths.Count);

            Span<byte> guid = stackalloc byte[16];
            for (int i = 0; i < externalPaths.Count; i++)
            {
                ms.WriteByte(0);
                FillDeterministicGuid(guid, externalPaths[i]);
                ms.Write(guid);
                WriteInt32LE(ms, 0);
                ms.Write(Utf8NoBom.GetBytes(externalPaths[i]));
                ms.WriteByte(0);
            }

            WriteInt32LE(ms, 0);
            ms.WriteByte(0);
            return ms.ToArray();
        }

        private static void WriteObjectPayload(
            Stream stream,
            SyntheticObjectDescriptor desc,
            ref DeterministicPrng rng,
            byte[] scratchIoBuffer)
        {
            switch (desc.Kind)
            {
                case SyntheticAssetKind.GameObject:
                    WriteGameObjectPayload(stream, desc);
                    break;
                case SyntheticAssetKind.Transform:
                    WriteTransformPayload(stream, desc);
                    break;
                case SyntheticAssetKind.MonoBehaviour:
                    WriteMonoBehaviourPayload(stream, desc, isScriptableObject: false);
                    break;
                case SyntheticAssetKind.ScriptableObject:
                    WriteMonoBehaviourPayload(stream, desc, isScriptableObject: true);
                    break;
                case SyntheticAssetKind.Live2D:
                    WriteLive2DPayload(stream, desc, ref rng, scratchIoBuffer);
                    break;
                case SyntheticAssetKind.TextAsset:
                    WriteTextAssetPayload(stream, desc, ref rng, scratchIoBuffer);
                    break;
                case SyntheticAssetKind.Texture2D:
                    WriteTexture2DPayload(stream, desc, ref rng);
                    break;
                case SyntheticAssetKind.AudioClip:
                    WriteAudioClipPayload(stream, desc, ref rng, scratchIoBuffer);
                    break;
                case SyntheticAssetKind.VideoClip:
                    WriteVideoClipPayload(stream, desc);
                    break;
                case SyntheticAssetKind.Shader:
                    WriteShaderPayload(stream, desc);
                    break;
                case SyntheticAssetKind.SkinnedMesh:
                    WritePPtr(stream, 0, desc.OwnerGameObjectPathId);
                    break;
                case SyntheticAssetKind.Animator:
                    WritePPtr(stream, 0, desc.OwnerGameObjectPathId);
                    stream.WriteByte(1);
                    WritePaddingZeros(stream, 3);
                    WritePPtr(stream, 0, 0);
                    WritePPtr(stream, 0, 0);
                    WriteInt32LE(stream, 0);
                    WriteInt32LE(stream, 0);
                    WritePaddingZeros(stream, 4);
                    stream.WriteByte(1);
                    WritePaddingZeros(stream, 3);
                    break;
                case SyntheticAssetKind.ParticleSystem:
                    WritePPtr(stream, 0, desc.OwnerGameObjectPathId);
                    break;
                default:
                    WriteAlignedUtf8String(stream, desc.Name);
                    if (desc.ExtraPayloadBytes > 0)
                    {
                        WriteDeterministicBytes(stream, desc.ExtraPayloadBytes, ref rng, scratchIoBuffer);
                        AlignStream4(stream);
                    }
                    break;
            }
        }

        private static void WriteGameObjectPayload(Stream stream, SyntheticObjectDescriptor desc)
        {
            if (desc.ExternalRefs is { Length: > 0 } refs)
            {
                WriteInt32LE(stream, refs.Length);
                for (int i = 0; i < refs.Length; i++)
                {
                    WritePPtr(stream, refs[i].FileId, refs[i].PathId);
                }
            }
            else
            {
                WriteInt32LE(stream, 0);
            }

            WriteInt32LE(stream, 0);
            WriteAlignedUtf8String(stream, desc.Name);
            WriteUInt16LE(stream, 0);
            stream.WriteByte(1);
            AlignStream4(stream);
        }

        private static void WriteTransformPayload(Stream stream, SyntheticObjectDescriptor desc)
        {
            WritePPtr(stream, 0, desc.OwnerGameObjectPathId);
            WriteSingleLE(stream, 0f);
            WriteSingleLE(stream, 0f);
            WriteSingleLE(stream, 0f);
            WriteSingleLE(stream, 1f);
            WriteSingleLE(stream, 0f);
            WriteSingleLE(stream, 0f);
            WriteSingleLE(stream, 0f);
            WriteSingleLE(stream, 1f);
            WriteSingleLE(stream, 1f);
            WriteSingleLE(stream, 1f);
            WriteInt32LE(stream, 0);
            WritePPtr(stream, 0, 0);
        }

        private static void WriteMonoBehaviourPayload(Stream stream, SyntheticObjectDescriptor desc, bool isScriptableObject)
        {
            long gameObjectPathId = isScriptableObject
                ? 0L
                : (desc.OwnerGameObjectPathId != 0 ? desc.OwnerGameObjectPathId : 1L);

            WritePPtr(stream, 0, gameObjectPathId);
            stream.WriteByte(1);
            WritePaddingZeros(stream, 3);
            WritePPtr(stream, 0, desc.ScriptPathId);
            WriteAlignedUtf8String(stream, desc.Name);
        }

        private static void WriteLive2DPayload(
            Stream stream,
            SyntheticObjectDescriptor desc,
            ref DeterministicPrng rng,
            byte[] scratchIoBuffer)
        {
            string mocName = desc.Name.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase)
                ? desc.Name
                : desc.Name + ".moc3";
            WriteAlignedUtf8String(stream, mocName);

            int extraBytes = Math.Max(0, desc.ExtraPayloadBytes);
            int totalLength = checked(64 + extraBytes);
            WriteInt32LE(stream, totalLength);

            Span<byte> header = stackalloc byte[64];
            header.Clear();
            header[0] = (byte)'M';
            header[1] = (byte)'O';
            header[2] = (byte)'C';
            header[3] = (byte)'3';
            header[4] = 4;
            header[5] = 0;
            rng.FillBytes(header[8..]);
            stream.Write(header);

            if (extraBytes > 0)
            {
                WriteDeterministicBytes(stream, extraBytes, ref rng, scratchIoBuffer);
            }

            AlignStream4(stream);
        }

        private static void WriteTextAssetPayload(
            Stream stream,
            SyntheticObjectDescriptor desc,
            ref DeterministicPrng rng,
            byte[] scratchIoBuffer)
        {
            WriteAlignedUtf8String(stream, desc.Name);
            int length = desc.ExtraPayloadBytes > 0 ? desc.ExtraPayloadBytes : 16;
            WriteInt32LE(stream, length);
            WriteDeterministicBytes(stream, length, ref rng, scratchIoBuffer);
            AlignStream4(stream);
        }

        private static void WriteTexture2DPayload(Stream stream, SyntheticObjectDescriptor desc, ref DeterministicPrng rng)
        {
            const int width = 4;
            const int height = 4;
            const int inlinePixelBytes = width * height * 4;
            bool hasExternalResource = !string.IsNullOrEmpty(desc.ResourceSource);

            WriteAlignedUtf8String(stream, desc.Name);
            WriteInt32LE(stream, UnityTextureFormatRgba32);
            stream.WriteByte(0);
            stream.WriteByte(0);
            WritePaddingZeros(stream, 2);

            WriteInt32LE(stream, width);
            WriteInt32LE(stream, height);
            WriteInt32LE(stream, hasExternalResource ? (int)Math.Clamp(desc.ResourceSize, 0L, int.MaxValue) : inlinePixelBytes);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, UnityTextureFormatRgba32);
            WriteInt32LE(stream, 1);
            stream.WriteByte(0);
            stream.WriteByte(0);
            stream.WriteByte(0);
            stream.WriteByte(0);
            WriteAlignedUtf8String(stream, string.Empty);
            stream.WriteByte(0);
            WritePaddingZeros(stream, 3);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 1);
            WriteInt32LE(stream, 2);
            WriteInt32LE(stream, 1);
            WriteInt32LE(stream, 1);
            WriteSingleLE(stream, 0f);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 1);
            WriteInt32LE(stream, 0);

            if (hasExternalResource)
            {
                WriteInt32LE(stream, 0);
                WriteInt64LE(stream, desc.ResourceOffset);
                WriteUInt32LE(stream, checked((uint)Math.Clamp(desc.ResourceSize, 0L, uint.MaxValue)));
                WriteAlignedUtf8String(stream, desc.ResourceSource!);
            }
            else
            {
                WriteInt32LE(stream, inlinePixelBytes);
                Span<byte> pixels = stackalloc byte[inlinePixelBytes];
                rng.FillBytes(pixels);
                stream.Write(pixels);
                AlignStream4(stream);
            }
        }

        private static void WriteAudioClipPayload(
            Stream stream,
            SyntheticObjectDescriptor desc,
            ref DeterministicPrng rng,
            byte[] scratchIoBuffer)
        {
            bool hasExternalResource = !string.IsNullOrEmpty(desc.ResourceSource);
            long size = hasExternalResource ? desc.ResourceSize : Math.Max(0, desc.ExtraPayloadBytes);

            WriteAlignedUtf8String(stream, desc.Name);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 2);
            WriteInt32LE(stream, 44100);
            WriteInt32LE(stream, 16);
            WriteSingleLE(stream, 1.0f);
            stream.WriteByte(0);
            WritePaddingZeros(stream, 3);
            WriteInt32LE(stream, 0);
            stream.WriteByte(1);
            stream.WriteByte(0);
            stream.WriteByte(0);
            stream.WriteByte(0);
            WriteAlignedUtf8String(stream, desc.ResourceSource ?? string.Empty);
            WriteInt64LE(stream, desc.ResourceOffset);
            WriteInt64LE(stream, size);
            WriteInt32LE(stream, 0);

            if (!hasExternalResource && desc.ExtraPayloadBytes > 0)
            {
                WriteDeterministicBytes(stream, desc.ExtraPayloadBytes, ref rng, scratchIoBuffer);
                AlignStream4(stream);
            }
        }

        private static void WriteVideoClipPayload(Stream stream, SyntheticObjectDescriptor desc)
        {
            bool hasExternalResource = !string.IsNullOrEmpty(desc.ResourceSource);
            long size = hasExternalResource ? desc.ResourceSize : 0L;

            WriteAlignedUtf8String(stream, desc.Name);
            WriteAlignedUtf8String(stream, string.Empty);
            WriteUInt32LE(stream, 16u);
            WriteUInt32LE(stream, 16u);
            WriteUInt32LE(stream, 16u);
            WriteUInt32LE(stream, 16u);
            WriteUInt32LE(stream, 1u);
            WriteUInt32LE(stream, 1u);
            WriteDoubleLE(stream, 30.0);
            WriteUInt64LE(stream, 1UL);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteAlignedUtf8String(stream, desc.ResourceSource ?? string.Empty);
            WriteInt64LE(stream, desc.ResourceOffset);
            WriteInt64LE(stream, size);
            stream.WriteByte(0);
            stream.WriteByte(1);
            WritePaddingZeros(stream, 2);
        }

        private static void WriteShaderPayload(Stream stream, SyntheticObjectDescriptor desc)
        {
            WriteAlignedUtf8String(stream, desc.Name);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteAlignedUtf8String(stream, desc.Name);
            WriteAlignedUtf8String(stream, string.Empty);
            WriteAlignedUtf8String(stream, string.Empty);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            stream.WriteByte(0);
            WritePaddingZeros(stream, 3);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);

            if (desc.ExternalRefs is { Length: > 0 } refs)
            {
                WriteInt32LE(stream, refs.Length);
                for (int i = 0; i < refs.Length; i++)
                {
                    WritePPtr(stream, refs[i].FileId, refs[i].PathId);
                }
            }
            else
            {
                WriteInt32LE(stream, 0);
            }

            WriteInt32LE(stream, 0);
            stream.WriteByte(0);
            WritePaddingZeros(stream, 3);
        }

        private static void RecordContainerEntry(
            long pathId,
            string containerPath,
            List<ContainerRecord> inlineContainers,
            ref string? spillPath,
            ref FileStream? spillStream,
            string ownerOutputPath,
            ref long containerCount)
        {
            if (spillStream == null && inlineContainers.Count < ContainerInlineLimit)
            {
                inlineContainers.Add(new ContainerRecord(pathId, containerPath));
                containerCount++;
                return;
            }

            if (spillStream == null)
            {
                string dir = Path.GetDirectoryName(ownerOutputPath) ?? Path.GetTempPath();
                spillPath = Path.Combine(dir, $".containers-{Guid.NewGuid():N}.tmp");
                spillStream = new FileStream(
                    spillPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: PooledIoBufferBytes,
                    FileOptions.SequentialScan);

                for (int i = 0; i < inlineContainers.Count; i++)
                {
                    WriteSpillContainerRecord(spillStream, inlineContainers[i]);
                }

                inlineContainers.Clear();
            }

            WriteSpillContainerRecord(spillStream, new ContainerRecord(pathId, containerPath));
            containerCount++;
        }

        private static void WriteSpillContainerRecord(Stream spillStream, ContainerRecord record)
        {
            byte[] pathBytes = Utf8NoBom.GetBytes(record.ContainerPath);
            WriteInt64LE(spillStream, record.PathId);
            WriteInt32LE(spillStream, pathBytes.Length);
            spillStream.Write(pathBytes);
        }

        private static void WriteAssetBundlePayload(
            Stream stream,
            string bundleName,
            List<ContainerRecord> inlineContainers,
            FileStream? spillStream,
            long containerCount,
            byte[] scratchIoBuffer)
        {
            int count32 = checked((int)containerCount);
            WriteAlignedUtf8String(stream, bundleName);
            WriteInt32LE(stream, count32);

            if (spillStream == null)
            {
                for (int i = 0; i < inlineContainers.Count; i++)
                {
                    WritePPtr(stream, 0, inlineContainers[i].PathId);
                }

                WriteInt32LE(stream, count32);
                for (int i = 0; i < inlineContainers.Count; i++)
                {
                    WriteAlignedUtf8String(stream, inlineContainers[i].ContainerPath);
                    WriteInt32LE(stream, i);
                    WriteInt32LE(stream, 1);
                    WritePPtr(stream, 0, inlineContainers[i].PathId);
                }
            }
            else
            {
                Span<byte> recHeader = stackalloc byte[12];
                spillStream.Position = 0L;
                for (long i = 0; i < containerCount; i++)
                {
                    ReadExactSpan(spillStream, recHeader);
                    long pathId = BinaryPrimitives.ReadInt64LittleEndian(recHeader[0..8]);
                    int nameLen = BinaryPrimitives.ReadInt32LittleEndian(recHeader[8..12]);
                    spillStream.Seek(nameLen, SeekOrigin.Current);
                    WritePPtr(stream, 0, pathId);
                }

                WriteInt32LE(stream, count32);
                spillStream.Position = 0L;
                for (int i = 0; i < count32; i++)
                {
                    ReadExactSpan(spillStream, recHeader);
                    long pathId = BinaryPrimitives.ReadInt64LittleEndian(recHeader[0..8]);
                    int nameLen = BinaryPrimitives.ReadInt32LittleEndian(recHeader[8..12]);
                    byte[] nameBuf = nameLen <= scratchIoBuffer.Length ? scratchIoBuffer : new byte[nameLen];
                    ReadExactSpan(spillStream, nameBuf.AsSpan(0, nameLen));

                    WriteAlignedUtf8Bytes(stream, nameBuf.AsSpan(0, nameLen));
                    WriteInt32LE(stream, i);
                    WriteInt32LE(stream, 1);
                    WritePPtr(stream, 0, pathId);
                }
            }

            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WritePPtr(stream, 0, 0);
            WriteUInt32LE(stream, 1u);
            WriteAlignedUtf8String(stream, bundleName);
            WriteInt32LE(stream, 0);
            stream.WriteByte(0);
            WritePaddingZeros(stream, 3);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
            WriteInt32LE(stream, 0);
        }

        private static void AppendObjectTableEntry(
            Microsoft.Win32.SafeHandles.SafeFileHandle handle,
            byte[] batchBuffer,
            ref int batchCount,
            ref long writePosition,
            long pathId,
            long relativeByteStart,
            uint byteSize,
            int typeIndex)
        {
            Span<byte> entry = batchBuffer.AsSpan(batchCount * ObjectTableEntrySizeV22, ObjectTableEntrySizeV22);
            BinaryPrimitives.WriteInt64LittleEndian(entry[0..8], pathId);
            BinaryPrimitives.WriteInt64LittleEndian(entry[8..16], relativeByteStart);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[16..20], byteSize);
            BinaryPrimitives.WriteInt32LittleEndian(entry[20..24], typeIndex);
            batchCount++;

            if (batchCount >= MaxTableBatchEntries)
            {
                FlushObjectTableBatch(handle, batchBuffer, ref batchCount, ref writePosition);
            }
        }

        private static void FlushObjectTableBatch(
            Microsoft.Win32.SafeHandles.SafeFileHandle handle,
            byte[] batchBuffer,
            ref int batchCount,
            ref long writePosition)
        {
            if (batchCount <= 0)
            {
                return;
            }

            int byteLength = batchCount * ObjectTableEntrySizeV22;
            RandomAccess.Write(handle, batchBuffer.AsSpan(0, byteLength), writePosition);
            writePosition += byteLength;
            batchCount = 0;
        }

        private static void WriteDeterministicBytes(Stream stream, int byteCount, ref DeterministicPrng rng, byte[] scratchIoBuffer)
        {
            int remaining = byteCount;
            while (remaining > 0)
            {
                int chunk = Math.Min(remaining, scratchIoBuffer.Length);
                var span = scratchIoBuffer.AsSpan(0, chunk);
                rng.FillBytes(span);
                stream.Write(span);
                remaining -= chunk;
            }
        }

        private static void CopyExactBytes(Stream source, Stream destination, long byteCount, byte[] buffer, CancellationToken cancellationToken)
        {
            long remaining = byteCount;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(remaining, buffer.Length);
                int read = source.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of stream ({remaining} bytes remaining).");
                }

                destination.Write(buffer, 0, read);
                remaining -= read;
            }
        }

        private static void CopyStreamToEnd(Stream source, Stream destination, byte[] buffer, CancellationToken cancellationToken)
        {
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                destination.Write(buffer, 0, read);
            }
        }

        private static void ReadExactSpan(Stream stream, Span<byte> destination)
        {
            int offset = 0;
            while (offset < destination.Length)
            {
                int read = stream.Read(destination[offset..]);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of stream ({destination.Length - offset} bytes remaining).");
                }

                offset += read;
            }
        }

        private static void FillDeterministicHash16(Span<byte> destination, ulong a, ulong b, ulong c)
        {
            var rng = new DeterministicPrng(a ^ (b * 0x9E3779B97F4A7C15UL) ^ c);
            rng.FillBytes(destination);
        }

        private static void FillDeterministicGuid(Span<byte> destination, string value)
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(Utf8NoBom.GetBytes(value), digest);
            digest[..16].CopyTo(destination);
        }

        private static void WritePPtr(Stream stream, int fileId, long pathId)
        {
            WriteInt32LE(stream, fileId);
            WriteInt64LE(stream, pathId);
        }

        private static void WriteAlignedUtf8String(Stream stream, string value)
        {
            byte[] bytes = Utf8NoBom.GetBytes(value ?? string.Empty);
            WriteAlignedUtf8Bytes(stream, bytes);
        }

        private static void WriteAlignedUtf8Bytes(Stream stream, ReadOnlySpan<byte> bytes)
        {
            WriteInt32LE(stream, bytes.Length);
            if (!bytes.IsEmpty)
            {
                stream.Write(bytes);
            }

            int pad = (4 - (bytes.Length & 3)) & 3;
            if (pad > 0)
            {
                WritePaddingZeros(stream, pad);
            }
        }

        private static void AlignStream4(Stream stream)
        {
            int pad = (int)((4L - (stream.Position & 3L)) & 3L);
            if (pad > 0)
            {
                WritePaddingZeros(stream, pad);
            }
        }

        private static long AlignUp(long value, long alignment)
        {
            long remainder = value % alignment;
            return remainder == 0 ? value : checked(value + (alignment - remainder));
        }

        private static void WritePaddingZeros(Stream stream, int count)
        {
            if (count <= 0)
            {
                return;
            }

            if (count <= 64)
            {
                Span<byte> zeros = stackalloc byte[count];
                zeros.Clear();
                stream.Write(zeros);
                return;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(count);
            try
            {
                Array.Clear(rented, 0, count);
                stream.Write(rented, 0, count);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static void WriteInt16LE(Stream stream, short value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteUInt16LE(Stream stream, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteUInt16BE(Stream stream, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteInt32LE(Stream stream, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteUInt32LE(Stream stream, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteInt32BE(Stream stream, int value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteUInt32BE(Stream stream, uint value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteInt64LE(Stream stream, long value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteUInt64LE(Stream stream, ulong value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteInt64BE(Stream stream, long value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteSingleLE(Stream stream, float value)
        {
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void WriteDoubleLE(Stream stream, double value)
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleLittleEndian(buf, value);
            stream.Write(buf);
        }

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        private sealed class BundleEntryConcatStream : Stream
        {
            private readonly IReadOnlyList<BundleEntryDescriptor> _entries;
            private readonly IncrementalHash _md5;
            private readonly CancellationToken _cancellationToken;
            private int _entryIndex;
            private long _entryOffset;
            private FileStream? _activeSource;

            public long TotalLength { get; }

            public BundleEntryConcatStream(
                IReadOnlyList<BundleEntryDescriptor> entries,
                IncrementalHash md5,
                CancellationToken cancellationToken)
            {
                _entries = entries;
                _md5 = md5;
                _cancellationToken = cancellationToken;

                long total = 0L;
                for (int i = 0; i < entries.Count; i++)
                {
                    total = checked(total + entries[i].LogicalSize);
                }

                TotalLength = total;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => TotalLength;

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (count <= 0)
                {
                    return 0;
                }

                while (_entryIndex < _entries.Count)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var entry = _entries[_entryIndex];
                    long remaining = entry.LogicalSize - _entryOffset;
                    if (remaining <= 0)
                    {
                        AdvanceEntry();
                        continue;
                    }

                    int toRead = (int)Math.Min(remaining, count);
                    int actualRead;
                    long copyCap = entry.SourceCopyBytes >= 0 ? Math.Min(entry.SourceCopyBytes, entry.LogicalSize) : entry.LogicalSize;
                    if (string.IsNullOrEmpty(entry.SourceFilePath) || _entryOffset >= copyCap)
                    {
                        actualRead = (int)Math.Min(toRead, entry.LogicalSize - _entryOffset);
                        Array.Clear(buffer, offset, actualRead);
                    }
                    else
                    {
                        if (_activeSource == null)
                        {
                            _activeSource = new FileStream(
                                Path.GetFullPath(entry.SourceFilePath),
                                FileMode.Open,
                                FileAccess.Read,
                                FileShare.ReadWrite,
                                bufferSize: PooledIoBufferBytes,
                                FileOptions.SequentialScan);
                        }

                        int fileLimit = (int)Math.Min(toRead, copyCap - _entryOffset);
                        actualRead = _activeSource.Read(buffer, offset, fileLimit);
                        if (actualRead == 0)
                        {
                            Array.Clear(buffer, offset, fileLimit);
                            actualRead = fileLimit;
                        }
                    }

                    _entryOffset += actualRead;
                    _md5.AppendData(buffer, offset, actualRead);
                    return actualRead;
                }

                return 0;
            }

            private void AdvanceEntry()
            {
                _activeSource?.Dispose();
                _activeSource = null;
                _entryIndex++;
                _entryOffset = 0L;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _activeSource?.Dispose();
                    _activeSource = null;
                }

                base.Dispose(disposing);
            }

            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
