#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using K4os.Compression.LZ4;

namespace AssetStudio.Editing;

public enum UnityFsCompressionMode
{
    None = 0,
    Lz4 = 2,
    Lz4HC = 3
}

public sealed record UnityFsEntryMutation(
    string EntryPath,
    byte[] NewBytes,
    uint? FlagsIfAdded = null)
{
    internal bool RemovesUnusedResource { get; private init; }
    internal static UnityFsEntryMutation RemoveUnusedResource(string name) =>
        new(name, Array.Empty<byte>()) { RemovesUnusedResource = true };
}

public sealed class UnityFsStreamEntryMutation
{
    private readonly Func<Stream> _openReadStream;

    private UnityFsStreamEntryMutation(
        string entryPath,
        long byteLength,
        Func<Stream> openReadStream,
        uint? flagsIfAdded, bool removeUnusedResource = false)
    {
        if (string.IsNullOrEmpty(entryPath) || entryPath.Contains('\uFFFD') || entryPath.Length >= 32767)
        {
            throw new InvalidDataException($"Invalid UnityFS entry name '{entryPath}'.");
        }
        if (byteLength <= 0 && !removeUnusedResource)
        {
            throw new InvalidDataException($"UnityFS entry '{entryPath}' replacement payload cannot be empty.");
        }

        EntryPath = entryPath;
        ByteLength = byteLength;
        _openReadStream = openReadStream ?? throw new ArgumentNullException(nameof(openReadStream));
        FlagsIfAdded = flagsIfAdded;
        RemovesUnusedResource = removeUnusedResource;
    }

    internal bool RemovesUnusedResource { get; }
    internal static UnityFsStreamEntryMutation RemoveUnusedResource(string name) =>
        new(name, 0, () => throw new InvalidOperationException("A deleted entry has no stream."), null, removeUnusedResource: true);

    public string EntryPath { get; }
    public long ByteLength { get; }
    public uint? FlagsIfAdded { get; }

    public Stream OpenReadStream()
    {
        var stream = _openReadStream() ?? throw new InvalidOperationException($"Stream factory for '{EntryPath}' returned null.");
        if (!stream.CanRead)
        {
            stream.Dispose();
            throw new InvalidOperationException($"Stream for '{EntryPath}' must be readable.");
        }
        if (stream.CanSeek && stream.Position != 0)
        {
            stream.Position = 0;
        }
        return stream;
    }

    public static UnityFsStreamEntryMutation FromBytes(string entryPath, byte[] newBytes, uint? flagsIfAdded = null)
    {
        ArgumentNullException.ThrowIfNull(newBytes);
        return new UnityFsStreamEntryMutation(
            entryPath,
            newBytes.LongLength,
            () => new MemoryStream(newBytes, writable: false),
            flagsIfAdded);
    }

    public static UnityFsStreamEntryMutation FromFile(string entryPath, string sourceFilePath, uint? flagsIfAdded = null)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            throw new ArgumentException("Source file path is required.", nameof(sourceFilePath));
        }

        string fullPath = Path.GetFullPath(sourceFilePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Mutation source file not found: '{fullPath}'.", fullPath);
        }

        long length = new FileInfo(fullPath).Length;
        return new UnityFsStreamEntryMutation(
            entryPath,
            length,
            () => new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan),
            flagsIfAdded);
    }

    public static UnityFsStreamEntryMutation FromStreamFactory(
        string entryPath,
        long byteLength,
        Func<Stream> openReadStream,
        uint? flagsIfAdded = null)
    {
        ArgumentNullException.ThrowIfNull(openReadStream);
        return new UnityFsStreamEntryMutation(entryPath, byteLength, openReadStream, flagsIfAdded);
    }
}

public sealed record UnityFsRepackResult(
    string OutputPath,
    UnityFsCompressionMode CompressionMode,
    long CompressedFileSize,
    long UncompressedPayloadSize,
    int StorageBlockCount,
    uint UncompressedPayloadCrc32,
    uint FileCrc32)
{
    public string? ReEncryptedProfileId { get; init; }
    public string? UncompressedPayloadMd5Hex { get; init; }
    public bool UsedStreamingPipeline { get; init; }
}

/// <summary>
/// Repacks standalone UnityFS v6-v8 bundles with verified streaming read-back supporting None, LZ4,
/// and LZ4HC chunk-based storage compression (128 KiB pooled chunks) and multi-entry mutations without
/// materializing whole bundles in memory.
/// </summary>
public static class UnityFsBundleRepacker
{
    public const int DefaultChunkSize = 128 * 1024;
    public const int SizeLimit = SerializedFileObjectPatcher.DefaultSizeLimit;

    private static readonly AssetReaderLimits UnlimitedReaderLimits = new(
        maxBlockDecompressedBytes: long.MaxValue,
        maxBundleTotalDecompressedBytes: long.MaxValue,
        maxTypeTreeDepth: AssetReaderLimits.DefaultMaxTypeTreeDepth,
        maxCollectionElements: null,
        maxEmptyStructElements: null,
        maxObjectCount: int.MaxValue,
        maxContainerNestingDepth: AssetReaderLimits.DefaultMaxContainerNestingDepth,
        maxNestedContainerExtractedBytes: long.MaxValue);

    public static bool TryParseCompressionMode(string? raw, out UnityFsCompressionMode mode)
    {
        switch ((raw ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "":
            case "none":
            case "uncompressed":
                mode = UnityFsCompressionMode.None;
                return true;
            case "lz4":
                mode = UnityFsCompressionMode.Lz4;
                return true;
            case "lz4hc":
            case "lz4-hc":
            case "hc":
                mode = UnityFsCompressionMode.Lz4HC;
                return true;
            default:
                mode = UnityFsCompressionMode.None;
                return false;
        }
    }

    public static UnityFsRepackResult RepackBundleStreaming(
        string sourcePath,
        string outputPath,
        IReadOnlyList<UnityFsStreamEntryMutation> mutations,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None,
        int chunkSize = DefaultChunkSize,
        bool overwriteOutput = false)
    {
        ArgumentNullException.ThrowIfNull(mutations);
        return RepackBundleStreaming(
            sourcePath,
            outputPath,
            _ => mutations,
            compression,
            chunkSize,
            overwriteOutput);
    }

    public static UnityFsRepackResult RepackBundleStreaming(
        string sourcePath,
        string outputPath,
        Func<BundleFile, IReadOnlyList<UnityFsStreamEntryMutation>> buildMutations,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None,
        int chunkSize = DefaultChunkSize,
        bool overwriteOutput = false)
    {
        ArgumentNullException.ThrowIfNull(buildMutations);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (!overwriteOutput && File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }
        ValidateChunkSize(chunkSize);

        long sourceLength;
        string? verifiedTempContainer = null;
        UnityFsRepackResult? stagedResult = null;
        bool handledPlain = false;
        using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, DefaultChunkSize, FileOptions.SequentialScan))
        {
            sourceLength = source.Length;
            using var plainReader = FileReader.OpenPlain(sourcePath, source);
            if (plainReader.FileType == FileType.BundleFile)
            {
                using var bundle = OpenStreamingBundle(plainReader, sourceLength);
                var mutations = buildMutations(bundle);
                if (mutations == null || mutations.Count == 0)
                {
                    throw new InvalidDataException("At least one UnityFS directory entry mutation is required.");
                }

                stagedResult = RepackPlainBundleToVerifiedTempStreaming(
                    bundle,
                    mutations,
                    outputPath,
                    compression,
                    chunkSize,
                    allowEmptyMutations: false,
                    out verifiedTempContainer);
                handledPlain = true;
            }
        }

        if (handledPlain)
        {
            try
            {
                File.Move(verifiedTempContainer!, outputPath, overwrite: overwriteOutput);
                return stagedResult!;
            }
            finally
            {
                TryDeleteQuietly(verifiedTempContainer!);
            }
        }

        return RepackEncryptedBundleStreaming(
            sourcePath,
            outputPath,
            sourceLength,
            buildMutations,
            compression,
            chunkSize,
            overwriteOutput);
    }

    public static UnityFsRepackResult RepackBundle(
        string sourcePath,
        string outputPath,
        Func<BundleFile, ReadOnlySpan<byte>, IReadOnlyList<UnityFsEntryMutation>> buildMutations,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None,
        int chunkSize = DefaultChunkSize)
    {
        ArgumentNullException.ThrowIfNull(buildMutations);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }
        ValidateChunkSize(chunkSize);

        long sourceLength;
        using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultChunkSize, FileOptions.SequentialScan))
        {
            sourceLength = source.Length;
            using var plainReader = FileReader.OpenPlain(sourcePath, source);
            if (plainReader.FileType == FileType.BundleFile)
            {
                using var bundle = OpenStreamingBundle(plainReader, sourceLength);
                var originalPayload = GetBundlePayload(bundle);
                ValidateDirectoryNodes(bundle.DirectoryNodes, originalPayload.Length);

                var rawMutations = buildMutations(bundle, originalPayload);
                if (rawMutations == null || rawMutations.Count == 0)
                {
                    throw new InvalidDataException("At least one UnityFS directory entry mutation is required.");
                }

                var streamMutations = ConvertToStreamMutations(rawMutations);
                return RepackPlainBundleToFileStreaming(
                    bundle,
                    streamMutations,
                    outputPath,
                    compression,
                    chunkSize,
                    overwriteOutput: false);
            }
        }

        return RepackEncryptedBundle(
            sourcePath,
            outputPath,
            sourceLength,
            buildMutations,
            compression,
            chunkSize);
    }

    internal static byte[] BuildAndVerifyRepackedBundleBytes(
        BundleFile bundle,
        ReadOnlySpan<byte> originalPayload,
        IReadOnlyList<UnityFsEntryMutation> mutations,
        UnityFsCompressionMode compression,
        int chunkSize,
        out long uncompressedPayloadSize,
        out int storageBlockCount,
        out uint uncompressedCrc32)
    {
        ValidateChunkSize(chunkSize);
        var streamMutations = ConvertToStreamMutations(mutations);
        string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudioRepack");
        Directory.CreateDirectory(tempDir);
        string tempOut = Path.Combine(tempDir, $"{Guid.NewGuid():N}.bundle");
        try
        {
            var result = RepackPlainBundleToFileStreaming(
                bundle,
                streamMutations,
                tempOut,
                compression,
                chunkSize,
                overwriteOutput: true,
                allowEmptyMutations: mutations.Count == 0);
            uncompressedPayloadSize = result.UncompressedPayloadSize;
            storageBlockCount = result.StorageBlockCount;
            uncompressedCrc32 = result.UncompressedPayloadCrc32;
            return File.ReadAllBytes(tempOut);
        }
        finally
        {
            TryDeleteQuietly(tempOut);
        }
    }

    private static UnityFsRepackResult RepackPlainBundleToFileStreaming(
        BundleFile bundle,
        IReadOnlyList<UnityFsStreamEntryMutation> mutations,
        string outputPath,
        UnityFsCompressionMode compression,
        int chunkSize,
        bool overwriteOutput,
        bool allowEmptyMutations = false)
    {
        var result = RepackPlainBundleToVerifiedTempStreaming(
            bundle,
            mutations,
            outputPath,
            compression,
            chunkSize,
            allowEmptyMutations,
            out string containerTempPath);
        try
        {
            File.Move(containerTempPath, outputPath, overwrite: overwriteOutput);
            return result;
        }
        finally
        {
            TryDeleteQuietly(containerTempPath);
        }
    }

    private static UnityFsRepackResult RepackPlainBundleToVerifiedTempStreaming(
        BundleFile bundle,
        IReadOnlyList<UnityFsStreamEntryMutation> mutations,
        string outputPath,
        UnityFsCompressionMode compression,
        int chunkSize,
        bool allowEmptyMutations,
        out string verifiedContainerTempPath)
    {
        verifiedContainerTempPath = string.Empty;
        if (bundle.BlocksStream == null || !bundle.BlocksStream.CanSeek)
        {
            throw new InvalidDataException("Source UnityFS bundle does not expose a seekable payload stream.");
        }

        long originalPayloadLength = bundle.BlocksStream.Length;
        var nodes = bundle.DirectoryNodes;
        ValidateDirectoryNodes(nodes, originalPayloadLength);

        bool hashed = bundle.UncompressedDataHash.AsSpan().ContainsAnyExcept((byte)0);
        if (hashed)
        {
            byte[] sourceMd5 = ComputeStreamMd5(bundle.BlocksStream, 0, originalPayloadLength);
            if (!sourceMd5.AsSpan().SequenceEqual(bundle.UncompressedDataHash))
            {
                throw new NotSupportedException("Unrecognized UnityFS block hash.");
            }
        }

        if (!allowEmptyMutations && mutations.Count == 0)
        {
            throw new InvalidDataException("At least one UnityFS directory entry mutation is required.");
        }

        var mutationMap = new Dictionary<string, UnityFsStreamEntryMutation>(StringComparer.Ordinal);
        foreach (var m in mutations)
        {
            if (m == null)
            {
                throw new InvalidDataException("UnityFS entry mutation cannot be null.");
            }
            if (!mutationMap.TryAdd(m.EntryPath, m))
            {
                throw new InvalidDataException($"Duplicate mutation for UnityFS entry '{m.EntryPath}'.");
            }
        }

        // Build virtual payload segment plan (no payload bytes materialized in RAM).
        var orderedExisting = nodes.OrderBy(static n => n.offset).ToList();
        var segments = new List<PayloadSegment>(orderedExisting.Count * 2 + mutations.Count + 2);
        var updatedNodeByPath = new Dictionary<string, PlannedNode>(nodes.Count + mutations.Count, StringComparer.Ordinal);
        var addedNodeOrder = new List<string>();

        long virtualPos = 0;
        long prevOrigEnd = 0;
        bool prevRemoved = false;
        foreach (var node in orderedExisting)
        {
            if (mutationMap.Remove(node.path, out var mut) && mut.RemovesUnusedResource)
            {
                if ((node.flags & 4) != 0 || !node.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Cannot remove non-resource entry '{node.path}'.");
                prevOrigEnd = node.offset + node.size;
                prevRemoved = true;
                continue;
            }

            if (prevRemoved)
            {
                if (virtualPos % 16 != 0 && node.offset % 16 == 0)
                {
                    int pad = (int)(16 - (virtualPos % 16));
                    segments.Add(PayloadSegment.FromZeroPad(pad));
                    virtualPos = checked(virtualPos + pad);
                }
            }
            else if (node.offset > prevOrigEnd)
            {
                long gap = node.offset - prevOrigEnd;
                segments.Add(PayloadSegment.FromSource(prevOrigEnd, gap, nodePath: null));
                virtualPos = checked(virtualPos + gap);
            }
            else if (virtualPos % 16 != 0 && node.offset % 16 == 0)
            {
                int pad = (int)(16 - (virtualPos % 16));
                segments.Add(PayloadSegment.FromZeroPad(pad));
                virtualPos = checked(virtualPos + pad);
            }

            long newOffset = virtualPos;
            if (mut != null)
            {
                segments.Add(PayloadSegment.FromMutation(mut, node.path));
                virtualPos = checked(virtualPos + mut.ByteLength);
                updatedNodeByPath[node.path] = new PlannedNode(node.path, node.flags, newOffset, mut.ByteLength);
            }
            else
            {
                segments.Add(PayloadSegment.FromSource(node.offset, node.size, node.path));
                virtualPos = checked(virtualPos + node.size);
                updatedNodeByPath[node.path] = new PlannedNode(node.path, node.flags, newOffset, node.size);
            }

            prevOrigEnd = node.offset + node.size;
            prevRemoved = false;
        }

        if (prevOrigEnd < originalPayloadLength)
        {
            long trailing = originalPayloadLength - prevOrigEnd;
            segments.Add(PayloadSegment.FromSource(prevOrigEnd, trailing, nodePath: null));
            virtualPos = checked(virtualPos + trailing);
        }

        foreach (var added in mutationMap.Values)
        {
            if (added.RemovesUnusedResource)
                throw new InvalidDataException($"Cannot remove missing resource '{added.EntryPath}'.");
            if (virtualPos % 16 != 0)
            {
                int pad = (int)(16 - (virtualPos % 16));
                segments.Add(PayloadSegment.FromZeroPad(pad));
                virtualPos = checked(virtualPos + pad);
            }

            long newOffset = virtualPos;
            segments.Add(PayloadSegment.FromMutation(added, added.EntryPath));
            virtualPos = checked(virtualPos + added.ByteLength);
            updatedNodeByPath[added.EntryPath] = new PlannedNode(added.EntryPath, added.FlagsIfAdded ?? 0u, newOffset, added.ByteLength);
            addedNodeOrder.Add(added.EntryPath);
        }

        long totalUncompressedPayloadSize = virtualPos;
        if (totalUncompressedPayloadSize <= 0)
        {
            throw new InvalidDataException("Repacked UnityFS payload cannot be empty.");
        }

        // Preserve original directory listing order, appending newly added entries at the end.
        var finalNodeList = new List<PlannedNode>(updatedNodeByPath.Count);
        foreach (var orig in nodes)
        {
            if (updatedNodeByPath.TryGetValue(orig.path, out var retained)) finalNodeList.Add(retained);
        }
        foreach (var addedPath in addedNodeOrder)
        {
            finalNodeList.Add(updatedNodeByPath[addedPath]);
        }

        string parentDir = Path.GetDirectoryName(outputPath)
            ?? throw new ArgumentException($"Invalid output path: '{outputPath}'.", nameof(outputPath));
        Directory.CreateDirectory(parentDir);

        string runId = Guid.NewGuid().ToString("N");
        string blocksTempPath = $"{outputPath}.{runId}.blocks.tmp";
        string containerTempPath = $"{outputPath}.{runId}.tmp";

        try
        {
            var blocks = new List<(uint UncompressedSize, uint CompressedSize, ushort Flags)>();
            var expectedNodeSha256 = new Dictionary<string, string>(finalNodeList.Count, StringComparer.Ordinal);
            var uncompressedCrc = new SevenZip.CRC();
            using var uncompressedMd5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

            // Stream virtual payload through pooled 128 KiB chunk buffer directly into blocksTempPath on disk.
            using (var blocksFs = new FileStream(
                blocksTempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                DefaultChunkSize,
                FileOptions.SequentialScan))
            {
                StreamPayloadToCompressedBlocks(
                    bundle.BlocksStream,
                    segments,
                    blocksFs,
                    compression,
                    chunkSize,
                    blocks,
                    uncompressedCrc,
                    uncompressedMd5,
                    expectedNodeSha256);
                blocksFs.Flush();
            }

            uint uncompressedCrc32 = uncompressedCrc.GetDigest();
            byte[] computedMd5Bytes = uncompressedMd5.GetHashAndReset();
            string md5Hex = Convert.ToHexStringLower(computedMd5Bytes);
            long compressedBlocksLength = new FileInfo(blocksTempPath).Length;

            // Build blocks-info and directory table.
            byte[] uncompressedTable = BuildBlocksAndDirectoryTable(
                hashed ? computedMd5Bytes : new byte[16],
                blocks,
                finalNodeList);

            byte[] finalTable = uncompressedTable;
            ArchiveFlags tableCompressionFlag = ArchiveFlags.BlocksAndDirectoryInfoCombined;
            if (compression != UnityFsCompressionMode.None)
            {
                var lz4Level = compression == UnityFsCompressionMode.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
                int maxCompLen = LZ4Codec.MaximumOutputSize(uncompressedTable.Length);
                byte[] compBuf = ArrayPool<byte>.Shared.Rent(maxCompLen);
                try
                {
                    int compTableLen = LZ4Codec.Encode(uncompressedTable.AsSpan(), compBuf.AsSpan(0, maxCompLen), lz4Level);
                    if (compTableLen > 0 && compTableLen < uncompressedTable.Length)
                    {
                        finalTable = compBuf.AsSpan(0, compTableLen).ToArray();
                        tableCompressionFlag |= (ArchiveFlags)compression;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(compBuf);
                }
            }

            // Assemble final UnityFS container header + table + streamed storage blocks into containerTempPath.
            uint fileCrc32;
            long totalFileLength;
            using (var containerFs = new FileStream(
                containerTempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                DefaultChunkSize,
                FileOptions.SequentialScan))
            {
                byte[] headerBytes = BuildUnityFsHeaderBytes(
                    bundle.m_Header,
                    finalTable.Length,
                    uncompressedTable.Length,
                    tableCompressionFlag,
                    compressedBlocksLength,
                    out totalFileLength);

                var fileCrc = new SevenZip.CRC();
                containerFs.Write(headerBytes, 0, headerBytes.Length);
                fileCrc.Update(headerBytes, 0, (uint)headerBytes.Length);

                containerFs.Write(finalTable, 0, finalTable.Length);
                fileCrc.Update(finalTable, 0, (uint)finalTable.Length);

                using (var blocksReadFs = new FileStream(
                    blocksTempPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    DefaultChunkSize,
                    FileOptions.SequentialScan))
                {
                    byte[] copyBuf = ArrayPool<byte>.Shared.Rent(DefaultChunkSize);
                    try
                    {
                        int read;
                        while ((read = blocksReadFs.Read(copyBuf, 0, copyBuf.Length)) > 0)
                        {
                            containerFs.Write(copyBuf, 0, read);
                            fileCrc.Update(copyBuf, 0, (uint)read);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(copyBuf);
                    }
                }

                containerFs.Flush(flushToDisk: true);
                fileCrc32 = fileCrc.GetDigest();
            }

            TryDeleteQuietly(blocksTempPath);

            // Mandatory streaming read-back verification before atomic replacement.
            VerifyRepackedBundleFileStreaming(
                containerTempPath,
                totalFileLength,
                totalUncompressedPayloadSize,
                uncompressedCrc32,
                hashed ? computedMd5Bytes : null,
                finalNodeList,
                expectedNodeSha256);

            verifiedContainerTempPath = containerTempPath;
            return new UnityFsRepackResult(
                OutputPath: outputPath,
                CompressionMode: compression,
                CompressedFileSize: totalFileLength,
                UncompressedPayloadSize: totalUncompressedPayloadSize,
                StorageBlockCount: blocks.Count,
                UncompressedPayloadCrc32: uncompressedCrc32,
                FileCrc32: fileCrc32)
            {
                UncompressedPayloadMd5Hex = md5Hex,
                UsedStreamingPipeline = true
            };
        }
        catch
        {
            TryDeleteQuietly(containerTempPath);
            throw;
        }
        finally
        {
            TryDeleteQuietly(blocksTempPath);
        }
    }

    private static void StreamPayloadToCompressedBlocks(
        Stream sourcePayloadStream,
        List<PayloadSegment> segments,
        Stream blocksDestination,
        UnityFsCompressionMode compression,
        int chunkSize,
        List<(uint UncompressedSize, uint CompressedSize, ushort Flags)> blocks,
        SevenZip.CRC uncompressedCrc,
        IncrementalHash uncompressedMd5,
        Dictionary<string, string> expectedNodeSha256)
    {
        byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(chunkSize);
        byte[]? encodeScratch = compression != UnityFsCompressionMode.None
            ? ArrayPool<byte>.Shared.Rent(LZ4Codec.MaximumOutputSize(chunkSize))
            : null;
        byte[]? zeroBuf = null;

        int buffered = 0;
        var lz4Level = compression == UnityFsCompressionMode.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
        ushort blockCompressionFlag = (ushort)compression;

        void FlushChunk(int count)
        {
            if (count <= 0)
            {
                return;
            }

            uncompressedCrc.Update(chunkBuf, 0, (uint)count);
            uncompressedMd5.AppendData(chunkBuf, 0, count);

            if (compression == UnityFsCompressionMode.None)
            {
                blocks.Add((checked((uint)count), checked((uint)count), 0));
                blocksDestination.Write(chunkBuf, 0, count);
                return;
            }

            int encodedLen = LZ4Codec.Encode(
                chunkBuf.AsSpan(0, count),
                encodeScratch!.AsSpan(),
                lz4Level);

            if (encodedLen > 0 && encodedLen < count)
            {
                blocks.Add((checked((uint)count), checked((uint)encodedLen), blockCompressionFlag));
                blocksDestination.Write(encodeScratch!, 0, encodedLen);
            }
            else
            {
                blocks.Add((checked((uint)count), checked((uint)count), 0));
                blocksDestination.Write(chunkBuf, 0, count);
            }
        }

        void FeedStream(Stream input, long expectedLength, IncrementalHash? nodeHasher)
        {
            long remaining = expectedLength;
            while (remaining > 0)
            {
                int space = chunkSize - buffered;
                int toRead = (int)Math.Min(space, remaining);
                int read = input.Read(chunkBuf, buffered, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of stream while repacking UnityFS payload ({remaining} bytes remaining).");
                }

                nodeHasher?.AppendData(chunkBuf, buffered, read);
                buffered += read;
                remaining -= read;

                if (buffered == chunkSize)
                {
                    FlushChunk(buffered);
                    buffered = 0;
                }
            }
        }

        try
        {
            for (int s = 0; s < segments.Count; s++)
            {
                var seg = segments[s];
                IncrementalHash? nodeHasher = seg.NodePath != null
                    ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                    : null;

                try
                {
                    if (seg.Kind == PayloadSegmentKind.ZeroPad)
                    {
                        zeroBuf ??= new byte[16];
                        int remaining = checked((int)seg.Length);
                        while (remaining > 0)
                        {
                            int space = chunkSize - buffered;
                            int toCopy = Math.Min(space, Math.Min(remaining, zeroBuf.Length));
                            Array.Clear(chunkBuf, buffered, toCopy);
                            buffered += toCopy;
                            remaining -= toCopy;
                            if (buffered == chunkSize)
                            {
                                FlushChunk(buffered);
                                buffered = 0;
                            }
                        }
                    }
                    else if (seg.Kind == PayloadSegmentKind.SourceRange)
                    {
                        sourcePayloadStream.Position = seg.SourceOffset;
                        FeedStream(sourcePayloadStream, seg.Length, nodeHasher);
                    }
                    else
                    {
                        using var mutStream = seg.Mutation!.OpenReadStream();
                        FeedStream(mutStream, seg.Length, nodeHasher);
                    }

                    if (nodeHasher != null && seg.NodePath != null)
                    {
                        expectedNodeSha256[seg.NodePath] = Convert.ToHexStringLower(nodeHasher.GetHashAndReset());
                    }
                }
                finally
                {
                    nodeHasher?.Dispose();
                }
            }

            if (buffered > 0)
            {
                FlushChunk(buffered);
                buffered = 0;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkBuf);
            if (encodeScratch != null)
            {
                ArrayPool<byte>.Shared.Return(encodeScratch);
            }
        }
    }

    private static void VerifyRepackedBundleFileStreaming(
        string bundlePath,
        long expectedFileSize,
        long expectedUncompressedSize,
        uint expectedUncompressedCrc32,
        byte[]? expectedUncompressedMd5,
        List<PlannedNode> expectedNodes,
        Dictionary<string, string> expectedNodeSha256)
    {
        using var checkFs = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultChunkSize, FileOptions.SequentialScan);
        if (checkFs.Length != expectedFileSize)
        {
            throw new InvalidDataException($"Repacked UnityFS file size mismatch: expected {expectedFileSize}, found {checkFs.Length}.");
        }

        using var checkReader = FileReader.OpenPlain("repacked.bundle", checkFs);
        if (checkReader.FileType != FileType.BundleFile)
        {
            throw new InvalidDataException("Repacked UnityFS container header failed read-back recognition.");
        }

        using var checkBundle = OpenStreamingBundle(checkReader, expectedFileSize);
        if (checkBundle.DirectoryNodes.Count != expectedNodes.Count)
        {
            throw new InvalidDataException($"Repacked UnityFS directory node count mismatch: expected {expectedNodes.Count}, found {checkBundle.DirectoryNodes.Count}.");
        }

        for (int i = 0; i < expectedNodes.Count; i++)
        {
            var expected = expectedNodes[i];
            var actual = checkBundle.DirectoryNodes[i];
            if (!string.Equals(expected.Path, actual.path, StringComparison.Ordinal)
                || expected.Flags != actual.flags
                || expected.Offset != actual.offset
                || expected.Size != actual.size)
            {
                throw new InvalidDataException($"Repacked UnityFS directory entry '{expected.Path}' metadata failed read-back verification.");
            }
        }

        VerifyBundlePayloadStream(
            checkBundle.BlocksStream!,
            expectedUncompressedSize,
            expectedUncompressedCrc32,
            expectedUncompressedMd5,
            expectedNodes,
            expectedNodeSha256);
    }

    private static void VerifyBundlePayloadStream(
        Stream payloadStream,
        long expectedUncompressedSize,
        uint expectedUncompressedCrc32,
        byte[]? expectedUncompressedMd5,
        List<PlannedNode> expectedNodes,
        Dictionary<string, string> expectedNodeSha256)
    {
        if (payloadStream.Length != expectedUncompressedSize)
        {
            throw new InvalidDataException($"Repacked UnityFS uncompressed payload length mismatch: expected {expectedUncompressedSize}, found {payloadStream.Length}.");
        }

        var orderedNodes = expectedNodes.OrderBy(static n => n.Offset).ToArray();
        int nextNodeIdx = 0;
        IncrementalHash? activeNodeHasher = null;
        string? activeNodePath = null;
        long activeNodeEnd = -1;

        var crc = new SevenZip.CRC();
        using var md5 = expectedUncompressedMd5 != null ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultChunkSize);
        long pos = 0;

        try
        {
            payloadStream.Position = 0;
            while (pos < expectedUncompressedSize)
            {
                int toRead = (int)Math.Min(buffer.Length, expectedUncompressedSize - pos);
                int read = payloadStream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new InvalidDataException("Repacked UnityFS payload stream ended prematurely during read-back verification.");
                }

                crc.Update(buffer, 0, (uint)read);
                md5?.AppendData(buffer, 0, read);

                int bufCursor = 0;
                long chunkStartPos = pos;
                long chunkEndPos = pos + read;

                while (bufCursor < read)
                {
                    long globalPos = chunkStartPos + bufCursor;
                    if (activeNodeHasher == null)
                    {
                        while (nextNodeIdx < orderedNodes.Length && orderedNodes[nextNodeIdx].Offset + orderedNodes[nextNodeIdx].Size <= globalPos)
                        {
                            nextNodeIdx++;
                        }

                        if (nextNodeIdx >= orderedNodes.Length)
                        {
                            break;
                        }

                        var nextNode = orderedNodes[nextNodeIdx];
                        if (nextNode.Offset >= chunkEndPos)
                        {
                            break;
                        }

                        if (nextNode.Offset > globalPos)
                        {
                            bufCursor = (int)(nextNode.Offset - chunkStartPos);
                            globalPos = nextNode.Offset;
                        }

                        activeNodeHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        activeNodePath = nextNode.Path;
                        activeNodeEnd = nextNode.Offset + nextNode.Size;
                        nextNodeIdx++;
                    }

                    long takeLong = Math.Min(activeNodeEnd - globalPos, chunkEndPos - globalPos);
                    int take = (int)takeLong;
                    activeNodeHasher.AppendData(buffer, bufCursor, take);
                    bufCursor += take;

                    if (globalPos + take == activeNodeEnd)
                    {
                        string actualSha = Convert.ToHexStringLower(activeNodeHasher.GetHashAndReset());
                        activeNodeHasher.Dispose();
                        activeNodeHasher = null;

                        if (!expectedNodeSha256.TryGetValue(activeNodePath!, out string? expectedSha)
                            || !string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
                        {
                            throw new InvalidDataException($"Repacked UnityFS entry '{activeNodePath}' failed SHA-256 read-back verification.");
                        }

                        activeNodePath = null;
                        activeNodeEnd = -1;
                    }
                }

                pos = chunkEndPos;
            }

            if (activeNodeHasher != null || nextNodeIdx != orderedNodes.Length)
            {
                throw new InvalidDataException("Not all UnityFS directory entries completed read-back verification.");
            }

            if (crc.GetDigest() != expectedUncompressedCrc32)
            {
                throw new InvalidDataException("Repacked UnityFS payload failed CRC32 read-back verification.");
            }

            if (md5 != null && !md5.GetHashAndReset().AsSpan().SequenceEqual(expectedUncompressedMd5))
            {
                throw new InvalidDataException("Repacked UnityFS payload failed MD5 read-back verification.");
            }
        }
        finally
        {
            activeNodeHasher?.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static BundleFile OpenStreamingBundle(FileReader plainReader, long streamLength)
    {
        var bundle = new BundleFile(
            plainReader,
            decompressionCache: null,
            allowParallelDecompression: false,
            lowMemoryThresholdOverride: 0L,
            serializedFilesOnly: false,
            lazyBlockDecompression: true,
            limits: UnlimitedReaderLimits);
        try
        {
            if (bundle.m_Header.signature != "UnityFS" || bundle.m_Header.version is < 6 or > 8)
            {
                throw new NotSupportedException("Editing requires a UnityFS version 6, 7 or 8 container.");
            }

            if (bundle.m_Header.size != streamLength
                || (bundle.m_Header.flags & ArchiveFlags.BlocksAndDirectoryInfoCombined) == 0
                || (bundle.m_Header.flags & ~(ArchiveFlags.CompressionTypeMask
                    | ArchiveFlags.BlocksAndDirectoryInfoCombined
                    | ArchiveFlags.BlocksInfoAtTheEnd
                    | ArchiveFlags.BlockInfoNeedPaddingAtStart)) != 0)
            {
                throw new NotSupportedException("Unsupported UnityFS flags, metadata size or multi-bundle input.");
            }

            if (bundle.BlocksStream == null)
            {
                throw new InvalidDataException("UnityFS bundle payload stream is unavailable.");
            }

            return bundle;
        }
        catch
        {
            bundle.Dispose();
            throw;
        }
    }

    private static UnityFsRepackResult RepackEncryptedBundleStreaming(
        string sourcePath,
        string outputPath,
        long sourceLength,
        Func<BundleFile, IReadOnlyList<UnityFsStreamEntryMutation>> buildMutations,
        UnityFsCompressionMode compression,
        int chunkSize,
        bool overwriteOutput)
    {
        DecryptionProfile matchedProfile = ResolveReversibleProfileOrThrow(sourcePath);

        int prefixLength = (int)Math.Min(sourceLength, Math.Max(256L, matchedProfile.SkipBytes + 64L));
        byte[] originalEncryptedPrefix = new byte[prefixLength];

        string parentDir = Path.GetDirectoryName(outputPath)
            ?? throw new ArgumentException($"Invalid output path: '{outputPath}'.", nameof(outputPath));
        Directory.CreateDirectory(parentDir);

        string runId = Guid.NewGuid().ToString("N");
        string decryptedTempPath = Path.Combine(parentDir, $".as-dec-{runId}.tmp");
        string repackedPlainTempPath = Path.Combine(parentDir, $".as-plain-{runId}.tmp");

        try
        {
            DecryptSourceToTempFile(sourcePath, matchedProfile, originalEncryptedPrefix, decryptedTempPath);

            UnityFsRepackResult plainResult;
            List<PlannedNode> expectedNodes;
            Dictionary<string, string> expectedNodeSha;
            using (var decFs = new FileStream(decryptedTempPath, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultChunkSize, FileOptions.SequentialScan))
            using (var decReader = FileReader.OpenPlain(sourcePath, decFs))
            {
                if (decReader.FileType != FileType.BundleFile)
                {
                    throw new NotSupportedException("Decrypted source file is not a valid UnityFS bundle.");
                }

                using var bundle = OpenStreamingBundle(decReader, decFs.Length);
                var mutations = buildMutations(bundle);
                if (mutations == null || mutations.Count == 0)
                {
                    throw new InvalidDataException("At least one UnityFS directory entry mutation is required.");
                }

                plainResult = RepackPlainBundleToFileStreaming(
                    bundle,
                    mutations,
                    repackedPlainTempPath,
                    compression,
                    chunkSize,
                    overwriteOutput: true);
            }

            CaptureBundleNodeHashes(repackedPlainTempPath, out expectedNodes, out expectedNodeSha);

            byte[] repackedPlainBytes = File.ReadAllBytes(repackedPlainTempPath);
            if (!SymmetricBundleEncryptor.TryEncrypt(
                    repackedPlainBytes,
                    matchedProfile,
                    outputPath,
                    originalEncryptedPrefix,
                    out byte[] reEncryptedBytes,
                    out string? encryptError))
            {
                throw new InvalidDataException(
                    $"Failed to re-encrypt repacked bundle with profile '{matchedProfile.Id}': {encryptError}");
            }

            string encTempPath = $"{outputPath}.{runId}.enc.tmp";
            try
            {
                using (var fs = new FileStream(encTempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, DefaultChunkSize, FileOptions.SequentialScan))
                {
                    fs.Write(reEncryptedBytes);
                    fs.Flush(flushToDisk: true);
                }

                VerifyEncryptedBundleRoundtripStreaming(
                    encTempPath,
                    outputPath,
                    plainResult.UncompressedPayloadSize,
                    plainResult.UncompressedPayloadCrc32,
                    expectedNodes,
                    expectedNodeSha);

                File.Move(encTempPath, outputPath, overwrite: overwriteOutput);
            }
            finally
            {
                TryDeleteQuietly(encTempPath);
            }

            return new UnityFsRepackResult(
                OutputPath: outputPath,
                CompressionMode: compression,
                CompressedFileSize: reEncryptedBytes.LongLength,
                UncompressedPayloadSize: plainResult.UncompressedPayloadSize,
                StorageBlockCount: plainResult.StorageBlockCount,
                UncompressedPayloadCrc32: plainResult.UncompressedPayloadCrc32,
                FileCrc32: ComputeCrc32(reEncryptedBytes))
            {
                ReEncryptedProfileId = matchedProfile.Id,
                UncompressedPayloadMd5Hex = plainResult.UncompressedPayloadMd5Hex,
                UsedStreamingPipeline = true
            };
        }
        finally
        {
            TryDeleteQuietly(decryptedTempPath);
            TryDeleteQuietly(repackedPlainTempPath);
        }
    }

    private static UnityFsRepackResult RepackEncryptedBundle(
        string sourcePath,
        string outputPath,
        long sourceLength,
        Func<BundleFile, ReadOnlySpan<byte>, IReadOnlyList<UnityFsEntryMutation>> buildMutations,
        UnityFsCompressionMode compression,
        int chunkSize)
    {
        return RepackEncryptedBundleStreaming(
            sourcePath,
            outputPath,
            sourceLength,
            bundle =>
            {
                var originalPayload = GetBundlePayload(bundle);
                ValidateDirectoryNodes(bundle.DirectoryNodes, originalPayload.Length);
                var rawMutations = buildMutations(bundle, originalPayload);
                if (rawMutations == null || rawMutations.Count == 0)
                {
                    throw new InvalidDataException("At least one UnityFS directory entry mutation is required.");
                }
                return ConvertToStreamMutations(rawMutations);
            },
            compression,
            chunkSize,
            overwriteOutput: false);
    }

    private static DecryptionProfile ResolveReversibleProfileOrThrow(string sourcePath)
    {
        if (!DecryptionHelper.TryFindMatchingProfile(sourcePath, out DecryptionProfile? matchedProfile, out string? appliedProviderId)
            || matchedProfile == null)
        {
            if (!string.IsNullOrEmpty(appliedProviderId))
            {
                throw new NotSupportedException(
                    $"Bundle '{Path.GetFileName(sourcePath)}' is decrypted by read-only provider '{appliedProviderId}', which does not support reversible re-encryption.");
            }

            throw new NotSupportedException(
                $"Bundle '{Path.GetFileName(sourcePath)}' is encrypted and no matching reversible decryption profile is registered.");
        }

        if (!SymmetricBundleEncryptor.CanEncrypt(matchedProfile, out string? unsupportedReason))
        {
            throw new NotSupportedException(
                $"Decryption profile '{matchedProfile.Id}' cannot re-encrypt bundle '{Path.GetFileName(sourcePath)}': {unsupportedReason}");
        }

        return matchedProfile;
    }

    private static void DecryptSourceToTempFile(
        string sourcePath,
        DecryptionProfile matchedProfile,
        byte[] originalEncryptedPrefix,
        string decryptedTempPath)
    {
        using var encryptedStream = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        encryptedStream.ReadExactly(originalEncryptedPrefix);
        encryptedStream.Position = 0;

        Stream? transformed = DecryptionHelper.CheckAndDecryptStream(encryptedStream, sourcePath, out _, out _);
        if (transformed == null || ReferenceEquals(transformed, encryptedStream))
        {
            throw new NotSupportedException(
                $"Failed to decrypt bundle '{Path.GetFileName(sourcePath)}' using profile '{matchedProfile.Id}'.");
        }

        using (transformed)
        using (var dst = new FileStream(decryptedTempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, DefaultChunkSize, FileOptions.SequentialScan))
        {
            transformed.Position = 0;
            byte[] buf = ArrayPool<byte>.Shared.Rent(DefaultChunkSize);
            try
            {
                int read;
                while ((read = transformed.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
            dst.Flush();
        }
    }

    private static void CaptureBundleNodeHashes(
        string plainBundlePath,
        out List<PlannedNode> plannedNodes,
        out Dictionary<string, string> nodeSha256)
    {
        using var fs = new FileStream(plainBundlePath, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultChunkSize, FileOptions.SequentialScan);
        using var reader = FileReader.OpenPlain(plainBundlePath, fs);
        using var bundle = OpenStreamingBundle(reader, fs.Length);
        plannedNodes = new List<PlannedNode>(bundle.DirectoryNodes.Count);
        nodeSha256 = new Dictionary<string, string>(bundle.DirectoryNodes.Count, StringComparer.Ordinal);
        foreach (var n in bundle.DirectoryNodes)
        {
            plannedNodes.Add(new PlannedNode(n.path, n.flags, n.offset, n.size));
            nodeSha256[n.path] = ExternalResourceStreamPatcher.ComputeRangeSha256(bundle.BlocksStream!, n.offset, n.size);
        }
    }

    private static void VerifyEncryptedBundleRoundtripStreaming(
        string encryptedFilePath,
        string logicalOutputPath,
        long expectedUncompressedSize,
        uint expectedUncompressedCrc32,
        List<PlannedNode> expectedNodes,
        Dictionary<string, string> expectedNodeSha256)
    {
        using var fs = File.Open(encryptedFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Stream? decrypted = DecryptionHelper.CheckAndDecryptStream(fs, logicalOutputPath, out string? providerId, out _);
        if (decrypted == null || ReferenceEquals(decrypted, fs) || string.IsNullOrEmpty(providerId))
        {
            throw new InvalidDataException(
                $"Re-encrypted bundle '{Path.GetFileName(logicalOutputPath)}' failed round-trip decryption verification.");
        }

        using var reader = FileReader.OpenPlain(logicalOutputPath, decrypted);
        if (reader.FileType != FileType.BundleFile)
        {
            throw new InvalidDataException("Re-encrypted bundle did not decrypt back into a UnityFS bundle.");
        }

        using var checkBundle = OpenStreamingBundle(reader, decrypted.Length);
        if (!string.Equals(checkBundle.m_Header.signature, "UnityFS", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Re-encrypted bundle signature mismatch: expected 'UnityFS', found '{checkBundle.m_Header.signature}'.");
        }

        if (checkBundle.DirectoryNodes.Count != expectedNodes.Count)
        {
            throw new InvalidDataException("Re-encrypted UnityFS directory node count failed round-trip verification.");
        }

        for (int i = 0; i < expectedNodes.Count; i++)
        {
            var expected = expectedNodes[i];
            var actual = checkBundle.DirectoryNodes[i];
            if (!string.Equals(expected.Path, actual.path, StringComparison.Ordinal)
                || expected.Flags != actual.flags
                || expected.Offset != actual.offset
                || expected.Size != actual.size)
            {
                throw new InvalidDataException($"Re-encrypted UnityFS entry '{expected.Path}' metadata failed round-trip verification.");
            }
        }

        VerifyBundlePayloadStream(
            checkBundle.BlocksStream!,
            expectedUncompressedSize,
            expectedUncompressedCrc32,
            expectedUncompressedMd5: null,
            expectedNodes,
            expectedNodeSha256);
    }

    private static byte[] BuildBlocksAndDirectoryTable(
        byte[] hash16Bytes,
        List<(uint UncompressedSize, uint CompressedSize, ushort Flags)> blocks,
        List<PlannedNode> finalNodeList)
    {
        using var tableMs = new MemoryStream(16 + 8 + blocks.Count * 10 + finalNodeList.Count * 64);
        tableMs.Write(hash16Bytes, 0, 16);
        WriteInt32BE(tableMs, blocks.Count);
        foreach (var blk in blocks)
        {
            WriteUInt32BE(tableMs, blk.UncompressedSize);
            WriteUInt32BE(tableMs, blk.CompressedSize);
            WriteUInt16BE(tableMs, blk.Flags);
        }

        WriteInt32BE(tableMs, finalNodeList.Count);
        foreach (var node in finalNodeList)
        {
            WriteInt64BE(tableMs, node.Offset);
            WriteInt64BE(tableMs, node.Size);
            WriteUInt32BE(tableMs, node.Flags);
            WriteNullTerminatedUtf8(tableMs, node.Path);
        }

        return tableMs.ToArray();
    }

    private static byte[] BuildUnityFsHeaderBytes(
        BundleFile.Header sourceHeader,
        int finalTableLength,
        int uncompressedTableLength,
        ArchiveFlags tableCompressionFlag,
        long compressedBlocksLength,
        out long totalFileLength)
    {
        using var headerMs = new MemoryStream(128);
        headerMs.Write("UnityFS\0"u8);
        WriteUInt32BE(headerMs, sourceHeader.version);
        WriteNullTerminatedUtf8(headerMs, sourceHeader.unityVersion);
        WriteNullTerminatedUtf8(headerMs, sourceHeader.unityRevision);
        long sizeFieldPos = headerMs.Position;
        WriteInt64BE(headerMs, 0);
        WriteUInt32BE(headerMs, checked((uint)finalTableLength));
        WriteUInt32BE(headerMs, checked((uint)uncompressedTableLength));
        WriteUInt32BE(headerMs, (uint)tableCompressionFlag);

        if (sourceHeader.version >= 7)
        {
            while (headerMs.Position % 16 != 0)
            {
                headerMs.WriteByte(0);
            }
        }

        totalFileLength = checked(headerMs.Length + finalTableLength + compressedBlocksLength);
        headerMs.Position = sizeFieldPos;
        WriteInt64BE(headerMs, totalFileLength);
        return headerMs.ToArray();
    }

    private static List<UnityFsStreamEntryMutation> ConvertToStreamMutations(IReadOnlyList<UnityFsEntryMutation> rawMutations)
    {
        var result = new List<UnityFsStreamEntryMutation>(rawMutations.Count);
        foreach (var m in rawMutations)
        {
            if (m == null)
            {
                throw new InvalidDataException("UnityFS entry mutation cannot be null.");
            }
            if (m.RemovesUnusedResource)
            {
                result.Add(UnityFsStreamEntryMutation.RemoveUnusedResource(m.EntryPath));
                continue;
            }
            if (m.NewBytes == null || m.NewBytes.Length == 0)
            {
                throw new InvalidDataException($"UnityFS entry '{m.EntryPath}' replacement payload cannot be empty.");
            }
            result.Add(UnityFsStreamEntryMutation.FromBytes(m.EntryPath, m.NewBytes, m.FlagsIfAdded));
        }
        return result;
    }

    private static byte[] ComputeStreamMd5(Stream stream, long offset, long length)
    {
        stream.Position = offset;
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultChunkSize);
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = stream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream while computing UnityFS MD5.");
                }
                md5.AppendData(buffer, 0, read);
                remaining -= read;
            }
            return md5.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static ReadOnlySpan<byte> GetBundlePayload(BundleFile bundle)
    {
        if (bundle.BlocksStream is MemoryStream ms)
        {
            return ms.GetBuffer().AsSpan(0, checked((int)ms.Length));
        }

        if (bundle.BlocksStream == null)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        long len = bundle.BlocksStream.Length;
        if (len > Array.MaxLength)
        {
            throw new NotSupportedException("Bundle payload exceeds contiguous array limit; use RepackBundleStreaming.");
        }

        byte[] bytes = new byte[(int)len];
        bundle.BlocksStream.Position = 0;
        bundle.BlocksStream.ReadExactly(bytes);
        return bytes;
    }

    internal static void ValidateDirectoryNodes(IReadOnlyList<BundleFile.Node> nodes, long payloadLength)
    {
        var seen = new HashSet<string>(nodes.Count, StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (!seen.Add(node.path))
            {
                throw new InvalidDataException("Duplicate UnityFS directory entry.");
            }
        }

        long previousEnd = 0;
        foreach (var node in nodes.OrderBy(static n => n.offset))
        {
            if (string.IsNullOrEmpty(node.path) || node.path.Contains('\uFFFD') || node.path.Length >= 32767)
            {
                throw new InvalidDataException("Invalid UnityFS entry name.");
            }
            if (node.size <= 0 || node.offset < previousEnd || node.offset > payloadLength - node.size)
            {
                throw new InvalidDataException("Empty, overlapping, or invalid UnityFS directory node.");
            }
            previousEnd = node.offset + node.size;
        }
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = new SevenZip.CRC();
        int bufLen = Math.Min(DefaultChunkSize, Math.Max(1, data.Length));
        byte[] chunk = ArrayPool<byte>.Shared.Rent(bufLen);
        try
        {
            int offset = 0;
            while (offset < data.Length)
            {
                int count = Math.Min(bufLen, data.Length - offset);
                data.Slice(offset, count).CopyTo(chunk);
                crc.Update(chunk, 0, (uint)count);
                offset += count;
            }
            return crc.GetDigest();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    public static uint ComputeCrc32(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        var crc = new SevenZip.CRC();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultChunkSize);
        try
        {
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                crc.Update(buffer, 0, (uint)read);
            }
            return crc.GetDigest();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static uint ComputeBundleUncompressedCrc32(string bundlePath)
    {
        bundlePath = Path.GetFullPath(bundlePath);
        using (var fs = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultChunkSize, FileOptions.SequentialScan))
        using (var plainReader = FileReader.OpenPlain(bundlePath, fs))
        {
            if (plainReader.FileType == FileType.BundleFile)
            {
                using var bundle = OpenStreamingBundle(plainReader, fs.Length);
                return ComputeCrc32(bundle.BlocksStream!);
            }
        }

        using var decryptedReader = new FileReader(bundlePath);
        if (decryptedReader.FileType != FileType.BundleFile)
        {
            throw new NotSupportedException("Expected an unencrypted UnityFS bundle file or an encrypted bundle with a matching decryption profile.");
        }

        using var decryptedBundle = OpenStreamingBundle(decryptedReader, decryptedReader.BaseStream.Length);
        return ComputeCrc32(decryptedBundle.BlocksStream!);
    }

    private static void ValidateChunkSize(int chunkSize)
    {
        if (chunkSize < 4096 || chunkSize > 16 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be between 4 KiB and 16 MiB.");
        }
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
        catch
        {
        }
    }

    private static void WriteNullTerminatedUtf8(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        stream.Write(bytes);
        stream.WriteByte(0);
    }

    private static void WriteUInt16BE(Stream stream, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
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

    private static void WriteInt64BE(Stream stream, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        stream.Write(buf);
    }

    private sealed record PlannedNode(string Path, uint Flags, long Offset, long Size);

    private enum PayloadSegmentKind
    {
        SourceRange,
        ZeroPad,
        Mutation
    }

    private readonly struct PayloadSegment
    {
        private PayloadSegment(PayloadSegmentKind kind, long sourceOffset, long length, UnityFsStreamEntryMutation? mutation, string? nodePath)
        {
            Kind = kind;
            SourceOffset = sourceOffset;
            Length = length;
            Mutation = mutation;
            NodePath = nodePath;
        }

        public PayloadSegmentKind Kind { get; }
        public long SourceOffset { get; }
        public long Length { get; }
        public UnityFsStreamEntryMutation? Mutation { get; }
        public string? NodePath { get; }

        public static PayloadSegment FromSource(long sourceOffset, long length, string? nodePath) =>
            new(PayloadSegmentKind.SourceRange, sourceOffset, length, null, nodePath);

        public static PayloadSegment FromZeroPad(int padLength) =>
            new(PayloadSegmentKind.ZeroPad, 0, padLength, null, null);

        public static PayloadSegment FromMutation(UnityFsStreamEntryMutation mutation, string nodePath) =>
            new(PayloadSegmentKind.Mutation, 0, mutation.ByteLength, mutation, nodePath);
    }
}
