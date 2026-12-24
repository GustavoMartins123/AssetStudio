#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using K4os.Compression.LZ4;

namespace AssetStudio.Editing;

public enum UnityFsCompressionMode
{
    None = 0,
    Lzma = 1,
    Lz4 = 2,
    Lz4HC = 3,
    Zstd = 5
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
        if (string.IsNullOrEmpty(entryPath) || entryPath.Contains('\uFFFD') || entryPath.Contains('\0'))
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
            () => new ReadOnlyMemoryStream(newBytes),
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
            () => new FileStream(fullPath, StorageVolumeProfiler.CreateReadFileStreamOptions(fullPath, FileAccessPattern.Sequential)),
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
    public string? ContainerSignature { get; init; }
    public uint? ContainerFormatVersion { get; init; }
}

/// <summary>
/// Repacks standalone UnityFS v6-v9 bundles with verified streaming read-back supporting None, LZ4,
/// and LZ4HC chunk-based storage compression (128 KiB pooled chunks) and multi-entry mutations without
/// materializing whole bundles in memory.
/// </summary>
public static partial class UnityFsBundleRepacker
{
    public const int DefaultChunkSize = 128 * 1024;
    public const int SizeLimit = SerializedFileObjectPatcher.DefaultSizeLimit;

    internal static readonly AssetReaderLimits UnlimitedReaderLimits = new(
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
            case "lzma":
                mode = UnityFsCompressionMode.Lzma;
                return true;
            case "lz4":
                mode = UnityFsCompressionMode.Lz4;
                return true;
            case "lz4hc":
            case "lz4-hc":
            case "hc":
                mode = UnityFsCompressionMode.Lz4HC;
                return true;
            case "zstd":
            case "zstandard":
                mode = UnityFsCompressionMode.Zstd;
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
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutations);
        return RepackBundleStreaming(
            sourcePath,
            outputPath,
            _ => mutations,
            compression,
            chunkSize,
            overwriteOutput,
            cancellationToken);
    }

    public static UnityFsRepackResult RepackBundleStreaming(
        string sourcePath,
        string outputPath,
        Func<BundleFile, IReadOnlyList<UnityFsStreamEntryMutation>> buildMutations,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None,
        int chunkSize = DefaultChunkSize,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(buildMutations);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (!overwriteOutput && File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        ValidateCompressionAndChunkSize(compression, chunkSize);

        long sourceLength;
        string? verifiedTempContainer = null;
        UnityFsRepackResult? stagedResult = null;
        bool handledPlain = false;
        using (var source = new FileStream(sourcePath, StorageVolumeProfiler.CreateReadFileStreamOptions(sourcePath, FileAccessPattern.Sequential)))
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
                    out verifiedTempContainer,
                    cancellationToken);
                handledPlain = true;
            }
        }

        if (handledPlain)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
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
            overwriteOutput,
            cancellationToken);
    }

    public static UnityFsRepackResult RepackBundle(
        string sourcePath,
        string outputPath,
        Func<BundleFile, ReadOnlySpan<byte>, IReadOnlyList<UnityFsEntryMutation>> buildMutations,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None,
        int chunkSize = DefaultChunkSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(buildMutations);
        return RepackBundleStreaming(sourcePath, outputPath, bundle =>
        {
            var mutations = buildMutations(bundle, GetBundlePayload(bundle, cancellationToken));
            if (mutations == null || mutations.Count == 0)
                throw new InvalidDataException("At least one UnityFS directory entry mutation is required.");
            return ConvertToStreamMutations(mutations);
        }, compression, chunkSize, cancellationToken: cancellationToken);
    }

    internal static byte[] BuildAndVerifyRepackedBundleBytes(
        BundleFile bundle,
        IReadOnlyList<UnityFsEntryMutation> mutations,
        UnityFsCompressionMode compression,
        int chunkSize,
        out long uncompressedPayloadSize,
        out int storageBlockCount,
        out uint uncompressedCrc32,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateCompressionAndChunkSize(compression, chunkSize);
        var streamMutations = ConvertToStreamMutations(mutations);
        string tempDir = AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(subFolder: "AssetStudioRepack", requireFreeSpace: false);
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
                cancellationToken,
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
        CancellationToken cancellationToken,
        bool allowEmptyMutations = false)
    {
        var result = RepackPlainBundleToVerifiedTempStreaming(
            bundle,
            mutations,
            outputPath,
            compression,
            chunkSize,
            allowEmptyMutations,
            out string containerTempPath,
            cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(containerTempPath, outputPath, overwrite: overwriteOutput);
            return result;
        }
        finally
        {
            TryDeleteQuietly(containerTempPath);
        }
    }

    internal static UnityFsRepackResult RepackPlainBundleToVerifiedTempStreaming(
        BundleFile bundle,
        IReadOnlyList<UnityFsStreamEntryMutation> mutations,
        string outputPath,
        UnityFsCompressionMode compression,
        int chunkSize,
        bool allowEmptyMutations,
        out string verifiedContainerTempPath,
        CancellationToken cancellationToken) =>
        RepackPlainBundleToVerifiedTempStreamingCore(
            bundle,
            mutations,
            outputPath,
            compression,
            chunkSize,
            allowEmptyMutations,
            out verifiedContainerTempPath,
            out _,
            out _,
            cancellationToken);

    private static UnityFsRepackResult RepackPlainBundleToVerifiedTempStreamingCore(
        BundleFile bundle,
        IReadOnlyList<UnityFsStreamEntryMutation> mutations,
        string outputPath,
        UnityFsCompressionMode compression,
        int chunkSize,
        bool allowEmptyMutations,
        out string verifiedContainerTempPath,
        out List<PlannedNode> verifiedNodes,
        out Dictionary<string, string> verifiedNodeSha256,
        CancellationToken cancellationToken)
    {
        if (bundle.IsLegacyWebOrRawBundle)
        {
            verifiedNodes = new List<PlannedNode>();
            verifiedNodeSha256 = new Dictionary<string, string>(StringComparer.Ordinal);
            return LegacyBundleRepacker.RepackPlainBundleToVerifiedTempStreaming(
                bundle,
                mutations,
                outputPath,
                compression,
                allowEmptyMutations,
                out verifiedContainerTempPath,
                cancellationToken);
        }

        verifiedContainerTempPath = string.Empty;
        verifiedNodes = new List<PlannedNode>();
        verifiedNodeSha256 = new Dictionary<string, string>(StringComparer.Ordinal);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateCompressionAndChunkSize(compression, chunkSize);
        var layout = bundle.EditLayout ?? throw new InvalidOperationException("UnityFS layout was not captured for editing.");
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
            byte[] sourceMd5 = ComputeStreamMd5(bundle.BlocksStream, 0, originalPayloadLength, cancellationToken);
            if (!sourceMd5.AsSpan().SequenceEqual(bundle.UncompressedDataHash))
            {
                throw new NotSupportedException("Unrecognized UnityFS block hash.");
            }
        }

        if (!allowEmptyMutations && mutations.Count == 0)
        {
            throw new InvalidDataException("At least one UnityFS directory entry mutation is required.");
        }

        Dictionary<string, UnityFsStreamEntryMutation> mutationMap = [with(capacity: mutations.Count, comparer: StringComparer.Ordinal)];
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
        List<PayloadSegment> segments = [with(capacity: orderedExisting.Count * 2 + mutations.Count + 2)];
        Dictionary<string, PlannedNode> updatedNodeByPath = [with(capacity: nodes.Count + mutations.Count, comparer: StringComparer.Ordinal)];
        List<string> addedNodeOrder = [];

        long virtualPos = 0;
        long prevOrigEnd = 0;
        bool prevRemoved = false;
        foreach (var node in orderedExisting)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mutationMap.Remove(node.path, out var mut) && mut.RemovesUnusedResource)
            {
                if ((node.flags & 4) != 0 || !node.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Cannot remove non-resource entry '{node.path}'.");
                prevOrigEnd = node.offset + node.size;
                prevRemoved = true;
                continue;
            }

            if (!prevRemoved && node.offset > prevOrigEnd)
            {
                long gap = node.offset - prevOrigEnd;
                segments.Add(PayloadSegment.FromSource(prevOrigEnd, gap, nodePath: null));
                virtualPos = checked(virtualPos + gap);
            }
            if (virtualPos % 16 != 0 && node.offset % 16 == 0)
            {
                int pad = UnityFsEditLayout.Padding16(virtualPos);
                segments.Add(PayloadSegment.FromZeroPad(pad));
                virtualPos = checked(virtualPos + pad);
            }

            long newOffset = virtualPos;
            if (mut != null)
            {
                segments.Add(PayloadSegment.FromMutation(mut, node.path, node));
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

        if (!prevRemoved && prevOrigEnd < originalPayloadLength)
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
        List<PlannedNode> finalNodeList = [with(capacity: updatedNodeByPath.Count)];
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
            List<WrittenBlock> blocks = [with(capacity: bundle.StorageBlocks.Count)];
            Dictionary<string, string> expectedNodeSha256 = [with(capacity: finalNodeList.Count, comparer: StringComparer.Ordinal)];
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
                    bundle,
                    segments,
                    blocksFs,
                    compression,
                    chunkSize,
                    blocks,
                    uncompressedCrc,
                    uncompressedMd5,
                    expectedNodeSha256,
                    cancellationToken);
                blocksFs.Flush();
            }

            uint uncompressedCrc32 = uncompressedCrc.GetDigest();
            byte[] computedMd5Bytes = uncompressedMd5.GetHashAndReset();
            string md5Hex = Convert.ToHexStringLower(computedMd5Bytes);
            long compressedBlocksLength = new FileInfo(blocksTempPath).Length;

            cancellationToken.ThrowIfCancellationRequested();
            var table = BuildBlocksAndDirectoryTable(
                bundle, hashed ? computedMd5Bytes : new byte[16], blocks, finalNodeList, cancellationToken);
            uint fileCrc32 = WriteContainer(
                containerTempPath, blocksTempPath, bundle.m_Header.flags, layout, table, compression,
                compressedBlocksLength, cancellationToken, out long totalFileLength);

            TryDeleteQuietly(blocksTempPath);

            // Mandatory streaming read-back verification before atomic replacement.
            VerifyRepackedBundleFileStreaming(
                containerTempPath,
                totalFileLength,
                totalUncompressedPayloadSize,
                uncompressedCrc32,
                hashed ? computedMd5Bytes : null,
                finalNodeList,
                expectedNodeSha256,
                bundle,
                blocks,
                compression,
                cancellationToken);

            verifiedContainerTempPath = containerTempPath;
            verifiedNodes = finalNodeList;
            verifiedNodeSha256 = expectedNodeSha256;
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
                UsedStreamingPipeline = true,
                ContainerSignature = bundle.m_Header.signature,
                ContainerFormatVersion = bundle.m_Header.version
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

    private static void VerifyRepackedBundleFileStreaming(
        string bundlePath,
        long expectedFileSize,
        long expectedUncompressedSize,
        uint expectedUncompressedCrc32,
        byte[]? expectedUncompressedMd5,
        List<PlannedNode> expectedNodes,
        Dictionary<string, string> expectedNodeSha256,
        BundleFile source,
        List<WrittenBlock> expectedBlocks,
        UnityFsCompressionMode compression,
        CancellationToken cancellationToken)
    {
        using var checkFs = new FileStream(bundlePath, StorageVolumeProfiler.CreateReadFileStreamOptions(bundlePath, FileAccessPattern.Sequential));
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
        VerifyLayout(source, checkBundle, expectedBlocks, compression, expectedUncompressedMd5);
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
            expectedNodeSha256,
            cancellationToken);
    }

    private static void VerifyBundlePayloadStream(
        Stream payloadStream,
        long expectedUncompressedSize,
        uint expectedUncompressedCrc32,
        byte[]? expectedUncompressedMd5,
        List<PlannedNode> expectedNodes,
        Dictionary<string, string> expectedNodeSha256,
        CancellationToken cancellationToken)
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
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length, expectedUncompressedSize - pos);
                int read = payloadStream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new InvalidDataException("Repacked UnityFS payload stream ended prematurely during read-back verification.");
                }

                crc.Update(buffer.AsSpan(0, read));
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

    internal static BundleFile OpenStreamingBundle(FileReader plainReader, long streamLength)
    {
        if (streamLength != plainReader.BaseStream.Length)
            throw new InvalidDataException("UnityFS input length changed during editing.");

        var bundle = BundleFile.OpenForStreamingEdit(plainReader, UnlimitedReaderLimits);
        try
        {
            if (bundle.BlocksStream == null)
                throw new InvalidDataException("UnityFS bundle payload stream is unavailable.");
            ValidateDirectoryNodes(bundle.DirectoryNodes, bundle.BlocksStream.Length);
            return bundle;
        }
        catch
        {
            bundle.Dispose();
            throw;
        }
    }

    internal static BundleFile OpenMetadataProbe(FileReader plainReader, long streamLength)
    {
        if (streamLength != plainReader.BaseStream.Length)
            throw new InvalidDataException("UnityFS input length changed during probing.");

        var bundle = BundleFile.OpenForMetadataProbe(plainReader, UnlimitedReaderLimits, validateEditLayout: true);
        try
        {
            ValidateDirectoryNodes(bundle.DirectoryNodes, bundle.TotalUncompressedBytes);
            return bundle;
        }
        catch
        {
            bundle.Dispose();
            throw;
        }
    }

    internal static UnityFsRepackResult RepackEncryptedBundleStreaming(
        string sourcePath,
        string outputPath,
        long sourceLength,
        Func<BundleFile, IReadOnlyList<UnityFsStreamEntryMutation>> buildMutations,
        UnityFsCompressionMode? compression,
        int chunkSize,
        bool overwriteOutput,
        CancellationToken cancellationToken,
        bool allowEmptyMutations = false)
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
            DecryptSourceToTempFile(sourcePath, matchedProfile, originalEncryptedPrefix, decryptedTempPath, cancellationToken);

            UnityFsRepackResult plainResult;
            List<PlannedNode> expectedNodes;
            Dictionary<string, string> expectedNodeSha;
            string expectedSignature;
            bool capturedInlineHashes = false;
            using (var decFs = new FileStream(decryptedTempPath, StorageVolumeProfiler.CreateReadFileStreamOptions(decryptedTempPath, FileAccessPattern.Sequential)))
            using (var decReader = FileReader.OpenPlain(sourcePath, decFs))
            {
                if (decReader.FileType != FileType.BundleFile)
                {
                    throw new NotSupportedException("Decrypted source file is not a valid Unity bundle.");
                }

                using var bundle = OpenStreamingBundle(decReader, decFs.Length);
                expectedSignature = bundle.m_Header.signature;
                var mutations = buildMutations(bundle);
                if (!allowEmptyMutations && (mutations == null || mutations.Count == 0))
                {
                    throw new InvalidDataException("At least one bundle directory entry mutation is required.");
                }

                UnityFsCompressionMode effectiveCompression = compression ?? BundleRepackDispatcher.ResolveDefaultCompression(bundle);
                var effectiveMutations = mutations ?? Array.Empty<UnityFsStreamEntryMutation>();
                string stagedPlainTemp;
                if (bundle.IsLegacyWebOrRawBundle)
                {
                    expectedNodes = new List<PlannedNode>();
                    expectedNodeSha = new Dictionary<string, string>(StringComparer.Ordinal);
                    plainResult = LegacyBundleRepacker.RepackPlainBundleToVerifiedTempStreaming(
                        bundle,
                        effectiveMutations,
                        repackedPlainTempPath,
                        effectiveCompression,
                        allowEmptyMutations,
                        out stagedPlainTemp,
                        cancellationToken);
                }
                else
                {
                    ValidateCompressionAndChunkSize(effectiveCompression, chunkSize);
                    plainResult = RepackPlainBundleToVerifiedTempStreamingCore(
                        bundle,
                        effectiveMutations,
                        repackedPlainTempPath,
                        effectiveCompression,
                        chunkSize,
                        allowEmptyMutations,
                        out stagedPlainTemp,
                        out expectedNodes,
                        out expectedNodeSha,
                        cancellationToken);
                    capturedInlineHashes = true;
                }
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(stagedPlainTemp, repackedPlainTempPath, overwrite: true);
                }
                finally
                {
                    TryDeleteQuietly(stagedPlainTemp);
                }
            }

            if (!capturedInlineHashes)
            {
                CaptureBundleNodeHashes(repackedPlainTempPath, out expectedNodes, out expectedNodeSha, cancellationToken);
            }

            string encTempPath = $"{outputPath}.{runId}.enc.tmp";
            long encryptedFileSize;
            uint encryptedFileCrc32;
            try
            {
                using (var plainFs = new FileStream(repackedPlainTempPath, StorageVolumeProfiler.CreateReadFileStreamOptions(repackedPlainTempPath, FileAccessPattern.Sequential)))
                using (var encFs = new FileStream(encTempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, DefaultChunkSize, FileOptions.SequentialScan))
                using (var crcStream = new Crc32WriteStream(encFs))
                {
                    if (!SymmetricBundleEncryptor.TryEncryptStream(
                            plainFs,
                            crcStream,
                            matchedProfile,
                            outputPath,
                            originalEncryptedPrefix,
                            out encryptedFileSize,
                            out string? encryptError,
                            cancellationToken))
                    {
                        throw new InvalidDataException(
                            $"Failed to re-encrypt repacked bundle with profile '{matchedProfile.Id}': {encryptError}");
                    }

                    encFs.Flush(flushToDisk: true);
                    encryptedFileCrc32 = crcStream.GetDigest();
                }

                VerifyEncryptedBundleRoundtripStreaming(
                    encTempPath,
                    outputPath,
                    expectedSignature,
                    plainResult.UncompressedPayloadSize,
                    plainResult.UncompressedPayloadCrc32,
                    expectedNodes,
                    expectedNodeSha,
                    cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(encTempPath, outputPath, overwrite: overwriteOutput);
            }
            finally
            {
                TryDeleteQuietly(encTempPath);
            }

            return new UnityFsRepackResult(
                OutputPath: outputPath,
                CompressionMode: plainResult.CompressionMode,
                CompressedFileSize: encryptedFileSize,
                UncompressedPayloadSize: plainResult.UncompressedPayloadSize,
                StorageBlockCount: plainResult.StorageBlockCount,
                UncompressedPayloadCrc32: plainResult.UncompressedPayloadCrc32,
                FileCrc32: encryptedFileCrc32)
            {
                ReEncryptedProfileId = matchedProfile.Id,
                UncompressedPayloadMd5Hex = plainResult.UncompressedPayloadMd5Hex,
                UsedStreamingPipeline = true,
                ContainerSignature = plainResult.ContainerSignature,
                ContainerFormatVersion = plainResult.ContainerFormatVersion
            };
        }
        finally
        {
            TryDeleteQuietly(decryptedTempPath);
            TryDeleteQuietly(repackedPlainTempPath);
        }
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
        string decryptedTempPath,
        CancellationToken cancellationToken)
    {
        var sourceKey = ResourceAccessCoordinator.FileKey(sourcePath);
        using var readLease = ResourceAccessCoordinator.Shared.AcquireReadIfNotOwnedInFlow(sourceKey, cancellationToken);
        using var ownedScope = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(sourceKey);
        using var encryptedStream = new FileStream(sourcePath, StorageVolumeProfiler.CreateReadFileStreamOptions(sourcePath, FileAccessPattern.Sequential));
        encryptedStream.ReadExactly(originalEncryptedPrefix);
        encryptedStream.Position = 0;

        Stream? transformed = DecryptionHelper.CheckAndDecryptStream(encryptedStream, sourcePath, out _, out _);
        if (transformed == null || ReferenceEquals(transformed, encryptedStream))
        {
            throw new NotSupportedException(
                $"Failed to decrypt bundle '{Path.GetFileName(sourcePath)}' using profile '{matchedProfile.Id}'.");
        }

        int copyBufferSize = Math.Max(DefaultChunkSize, StorageVolumeProfiler.GetProfileForPath(sourcePath).SequentialBufferBytes);
        using (transformed)
        using (var dst = new FileStream(decryptedTempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, copyBufferSize, FileOptions.SequentialScan))
        {
            transformed.Position = 0;
            byte[] buf = ArrayPool<byte>.Shared.Rent(copyBufferSize);
            try
            {
                int read;
                while ((read = transformed.Read(buf, 0, buf.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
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
        out Dictionary<string, string> nodeSha256,
        CancellationToken cancellationToken)
    {
        using var fs = new FileStream(plainBundlePath, StorageVolumeProfiler.CreateReadFileStreamOptions(plainBundlePath, FileAccessPattern.Sequential));
        using var reader = FileReader.OpenPlain(plainBundlePath, fs);
        using var bundle = OpenStreamingBundle(reader, fs.Length);
        plannedNodes = new List<PlannedNode>(bundle.DirectoryNodes.Count);
        nodeSha256 = new Dictionary<string, string>(bundle.DirectoryNodes.Count, StringComparer.Ordinal);
        foreach (var n in bundle.DirectoryNodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            plannedNodes.Add(new PlannedNode(n.path, n.flags, n.offset, n.size));
            nodeSha256[n.path] = ExternalResourceStreamPatcher.ComputeRangeSha256(bundle.BlocksStream!, n.offset, n.size);
        }
    }

    private static void VerifyEncryptedBundleRoundtripStreaming(
        string encryptedFilePath,
        string logicalOutputPath,
        string expectedSignature,
        long expectedUncompressedSize,
        uint expectedUncompressedCrc32,
        List<PlannedNode> expectedNodes,
        Dictionary<string, string> expectedNodeSha256,
        CancellationToken cancellationToken)
    {
        using var fs = new FileStream(encryptedFilePath, StorageVolumeProfiler.CreateReadFileStreamOptions(encryptedFilePath, FileAccessPattern.Sequential));
        Stream? decrypted = DecryptionHelper.CheckAndDecryptStream(fs, logicalOutputPath, out string? providerId, out _);
        if (decrypted == null || ReferenceEquals(decrypted, fs) || string.IsNullOrEmpty(providerId))
        {
            throw new InvalidDataException(
                $"Re-encrypted bundle '{Path.GetFileName(logicalOutputPath)}' failed round-trip decryption verification.");
        }

        using var reader = FileReader.OpenPlain(logicalOutputPath, decrypted);
        if (reader.FileType != FileType.BundleFile)
        {
            throw new InvalidDataException("Re-encrypted bundle did not decrypt back into a Unity bundle.");
        }

        using var checkBundle = OpenStreamingBundle(reader, decrypted.Length);
        if (!string.Equals(checkBundle.m_Header.signature, expectedSignature, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Re-encrypted bundle signature mismatch: expected '{expectedSignature}', found '{checkBundle.m_Header.signature}'.");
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
            expectedNodeSha256,
            cancellationToken);
    }

    internal static List<UnityFsStreamEntryMutation> ConvertToStreamMutations(IReadOnlyList<UnityFsEntryMutation> rawMutations)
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

    private static byte[] ComputeStreamMd5(Stream stream, long offset, long length, CancellationToken cancellationToken)
    {
        stream.Position = offset;
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultChunkSize);
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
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

    internal static ReadOnlySpan<byte> GetBundlePayload(BundleFile bundle, CancellationToken cancellationToken = default)
    {
        if (bundle.BlocksStream is MemoryStream ms && ms.TryGetBuffer(out var buffer))
        {
            return buffer.AsSpan();
        }

        if (bundle.BlocksStream == null)
        {
            throw new InvalidDataException("UnityFS bundle payload stream is unavailable.");
        }

        long len = bundle.BlocksStream.Length;
        if (len > Array.MaxLength)
        {
            throw new NotSupportedException("Bundle payload exceeds contiguous array limit; use RepackBundleStreaming.");
        }

        byte[] bytes = new byte[(int)len];
        bundle.BlocksStream.Position = 0;
        for (int offset = 0; offset < bytes.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(DefaultChunkSize, bytes.Length - offset);
            bundle.BlocksStream.ReadExactly(bytes.AsSpan(offset, count));
            offset += count;
        }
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
            if (string.IsNullOrEmpty(node.path) || node.path.Contains('\uFFFD') || node.path.Contains('\0'))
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

    public static uint ComputeCrc32(ReadOnlySpan<byte> data) => SevenZip.CRC.CalculateDigest(data);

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
                crc.Update(buffer.AsSpan(0, read));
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
        using (var fs = new FileStream(bundlePath, StorageVolumeProfiler.CreateReadFileStreamOptions(bundlePath, FileAccessPattern.Sequential)))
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

    internal static void ValidateCompressionAndChunkSize(UnityFsCompressionMode compression, int chunkSize)
    {
        if (compression is not (UnityFsCompressionMode.None or UnityFsCompressionMode.Lzma or UnityFsCompressionMode.Lz4 or UnityFsCompressionMode.Lz4HC or UnityFsCompressionMode.Zstd))
            throw new ArgumentOutOfRangeException(nameof(compression), "Unsupported UnityFS compression mode.");
        if (chunkSize < 4096 || chunkSize > 16 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be between 4 KiB and 16 MiB.");
        }
    }

    private sealed class Crc32WriteStream(Stream inner) : Stream
    {
        private readonly SevenZip.CRC _crc = new();

        public uint GetDigest() => _crc.GetDigest();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Write(buffer.AsSpan(offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return;
            }
            inner.Write(buffer);
            _crc.Update(buffer);
        }

        public override void WriteByte(byte value)
        {
            inner.WriteByte(value);
            _crc.UpdateByte(value);
        }
    }

    internal static void TryDeleteQuietly(string path)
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
        private PayloadSegment(PayloadSegmentKind kind, long sourceOffset, long length, UnityFsStreamEntryMutation? mutation, string? nodePath, long originalLength = 0)
        {
            Kind = kind;
            SourceOffset = sourceOffset;
            OriginalLength = originalLength;
            Length = length;
            Mutation = mutation;
            NodePath = nodePath;
        }

        public PayloadSegmentKind Kind { get; }
        public long SourceOffset { get; }
        public long OriginalLength { get; }
        public long Length { get; }
        public UnityFsStreamEntryMutation? Mutation { get; }
        public string? NodePath { get; }

        public static PayloadSegment FromSource(long sourceOffset, long length, string? nodePath) =>
            new(PayloadSegmentKind.SourceRange, sourceOffset, length, null, nodePath, length);

        public static PayloadSegment FromZeroPad(int padLength) =>
            new(PayloadSegmentKind.ZeroPad, 0, padLength, null, null);

        public static PayloadSegment FromMutation(UnityFsStreamEntryMutation mutation, string nodePath, BundleFile.Node? source = null) =>
            new(PayloadSegmentKind.Mutation, source?.offset ?? 0, mutation.ByteLength, mutation, nodePath, source?.size ?? 0);
    }
}
