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

namespace AssetStudio.Editing;

/// <summary>
/// Streaming, pooled-buffer, cancelable repacker for legacy UnityRaw (v1-v4, uncompressed only)
/// and UnityWeb (v1-v4, LZMA-alone only) bundle containers with checked 32-bit bounds and full
/// read-back verification.
/// </summary>
public static class LegacyBundleRepacker
{
    private const int DefaultBufferSize = UnityFsBundleRepacker.DefaultChunkSize;

    public static UnityFsCompressionMode GetRequiredCompression(string signature) => signature switch
    {
        "UnityRaw" => UnityFsCompressionMode.None,
        "UnityWeb" => UnityFsCompressionMode.Lzma,
        _ => throw new NotSupportedException($"Unsupported legacy bundle signature '{signature}'.")
    };

    public static UnityFsRepackResult RepackBundleStreaming(
        string sourcePath,
        string outputPath,
        IReadOnlyList<UnityFsStreamEntryMutation> mutations,
        UnityFsCompressionMode? compression = null,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutations);
        return RepackBundleStreaming(
            sourcePath,
            outputPath,
            _ => mutations,
            compression,
            overwriteOutput,
            cancellationToken);
    }

    public static UnityFsRepackResult RepackBundleStreaming(
        string sourcePath,
        string outputPath,
        Func<BundleFile, IReadOnlyList<UnityFsStreamEntryMutation>> buildMutations,
        UnityFsCompressionMode? compression = null,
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

        string? verifiedTempContainer = null;
        UnityFsRepackResult? stagedResult = null;
        using (ResourceAccessCoordinator.Shared.AcquireReadIfNotOwnedInFlow(ResourceAccessCoordinator.FileKey(sourcePath), cancellationToken))
        using (var source = new FileStream(sourcePath, StorageVolumeProfiler.CreateReadFileStreamOptions(sourcePath, FileAccessPattern.Sequential)))
        {
            long sourceLength = source.Length;
            using var plainReader = FileReader.OpenPlain(sourcePath, source);
            if (plainReader.FileType != FileType.BundleFile)
            {
                throw new NotSupportedException($"Source file '{Path.GetFileName(sourcePath)}' is not a plain legacy Unity bundle.");
            }

            using var bundle = UnityFsBundleRepacker.OpenStreamingBundle(plainReader, sourceLength);
            if (!bundle.IsLegacyWebOrRawBundle)
            {
                throw new NotSupportedException($"LegacyBundleRepacker only supports legacy UnityWeb/UnityRaw v1-v4 bundles (got {bundle.m_Header.signature} v{bundle.m_Header.version}).");
            }

            var mutations = buildMutations(bundle);
            if (mutations == null || mutations.Count == 0)
            {
                throw new InvalidDataException("At least one legacy bundle directory entry mutation is required.");
            }

            stagedResult = RepackPlainBundleToVerifiedTempStreaming(
                bundle,
                mutations,
                outputPath,
                compression,
                allowEmptyMutations: false,
                out verifiedTempContainer,
                cancellationToken);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(verifiedTempContainer!, outputPath, overwrite: overwriteOutput);
            return stagedResult!;
        }
        finally
        {
            UnityFsBundleRepacker.TryDeleteQuietly(verifiedTempContainer!);
        }
    }

    public static UnityFsRepackResult RepackBundle(
        string sourcePath,
        string outputPath,
        Func<BundleFile, ReadOnlySpan<byte>, IReadOnlyList<UnityFsEntryMutation>> buildMutations,
        UnityFsCompressionMode? compression = null,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(buildMutations);
        return RepackBundleStreaming(
            sourcePath,
            outputPath,
            bundle =>
            {
                var mutations = buildMutations(bundle, UnityFsBundleRepacker.GetBundlePayload(bundle, cancellationToken));
                if (mutations == null || mutations.Count == 0)
                {
                    throw new InvalidDataException("At least one legacy bundle directory entry mutation is required.");
                }
                return UnityFsBundleRepacker.ConvertToStreamMutations(mutations);
            },
            compression,
            overwriteOutput,
            cancellationToken);
    }

    internal static UnityFsRepackResult RepackPlainBundleToVerifiedTempStreaming(
        BundleFile bundle,
        IReadOnlyList<UnityFsStreamEntryMutation> mutations,
        string outputPath,
        UnityFsCompressionMode? requestedCompression,
        bool allowEmptyMutations,
        out string verifiedContainerTempPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(mutations);
        verifiedContainerTempPath = string.Empty;
        cancellationToken.ThrowIfCancellationRequested();

        if (!bundle.IsLegacyWebOrRawBundle || bundle.LegacyEditLayout is not { } layout)
        {
            throw new NotSupportedException($"LegacyBundleRepacker requires an editable legacy UnityWeb/UnityRaw v1-v4 bundle (got {bundle.m_Header.signature} v{bundle.m_Header.version}).");
        }
        if (layout.Version is < 1 or > 4 || !EditFormatCapabilities.SupportsUnityWebOrRaw(layout.Version))
        {
            throw new NotSupportedException($"Legacy bundle {layout.Signature} v{layout.Version} is not supported for repacking.");
        }

        UnityFsCompressionMode requiredCompression = GetRequiredCompression(layout.Signature);
        if (requestedCompression.HasValue && requestedCompression.Value != requiredCompression)
        {
            throw new NotSupportedException(
                $"Legacy {layout.Signature} v{layout.Version} bundles only support {requiredCompression} compression (requested {requestedCompression.Value}). Refusing to convert container signature or format version.");
        }

        if (layout.Levels.Length != 1)
        {
            throw new NotSupportedException(
                $"Multi-level streaming legacy {layout.Signature} v{layout.Version} bundles ({layout.Levels.Length} levels) are not supported for repacking.");
        }

        if (bundle.BlocksStream == null || !bundle.BlocksStream.CanSeek)
        {
            throw new InvalidDataException($"Source legacy {layout.Signature} bundle does not expose a seekable payload stream.");
        }

        long originalPayloadLength = bundle.BlocksStream.Length;
        var nodes = bundle.DirectoryNodes;
        UnityFsBundleRepacker.ValidateDirectoryNodes(nodes, originalPayloadLength);
        foreach (var node in nodes)
        {
            if (node.offset < layout.OriginalDirectoryTableEnd)
            {
                throw new InvalidDataException($"Legacy {layout.Signature} entry '{node.path}' overlaps the internal directory header.");
            }
        }

        if (!allowEmptyMutations && mutations.Count == 0)
        {
            throw new InvalidDataException("At least one legacy bundle directory entry mutation is required.");
        }

        var mutationMap = new Dictionary<string, UnityFsStreamEntryMutation>(mutations.Count, StringComparer.Ordinal);
        foreach (var mutation in mutations)
        {
            if (mutation == null)
            {
                throw new InvalidDataException("Legacy bundle entry mutation cannot be null.");
            }
            if (!mutationMap.TryAdd(mutation.EntryPath, mutation))
            {
                throw new InvalidDataException($"Duplicate mutation for legacy bundle entry '{mutation.EntryPath}'.");
            }
        }

        // Determine final directory listing order before computing offsets because the directory table
        // sits at byte 0 of the uncompressed payload and every entry offset sits after it.
        var existingPathSet = new HashSet<string>(nodes.Count, StringComparer.Ordinal);
        var finalPathOrder = new List<string>(nodes.Count + mutations.Count);
        foreach (var node in nodes)
        {
            existingPathSet.Add(node.path);
            if (mutationMap.TryGetValue(node.path, out var mut) && mut.RemovesUnusedResource)
            {
                if (!node.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Cannot remove non-resource entry '{node.path}'.");
                }
                continue;
            }
            finalPathOrder.Add(node.path);
        }

        var addedMutations = new List<UnityFsStreamEntryMutation>();
        foreach (var mutation in mutations)
        {
            if (!existingPathSet.Contains(mutation.EntryPath))
            {
                if (mutation.RemovesUnusedResource)
                {
                    throw new InvalidDataException($"Cannot remove missing resource '{mutation.EntryPath}'.");
                }
                addedMutations.Add(mutation);
                finalPathOrder.Add(mutation.EntryPath);
            }
        }

        if (finalPathOrder.Count == 0)
        {
            throw new InvalidDataException("Repacked legacy bundle cannot have an empty directory.");
        }

        long newDirTableLength = 4;
        foreach (string path in finalPathOrder)
        {
            newDirTableLength = checked(newDirTableLength + Encoding.UTF8.GetByteCount(path) + 1L + 8L);
        }

        var orderedExisting = nodes.OrderBy(static n => n.offset).ToList();
        long origFirstOffset = orderedExisting.Count > 0 ? orderedExisting[0].offset : layout.OriginalDirectoryTableEnd;
        int firstEntryAlign = origFirstOffset > layout.OriginalDirectoryTableEnd && origFirstOffset % 16 == 0 ? 16 : 4;
        long firstEntryOffset = AlignUp(newDirTableLength, firstEntryAlign);

        var segments = new List<LegacyPayloadSegment>(orderedExisting.Count * 2 + addedMutations.Count + 4);
        var updatedNodeByPath = new Dictionary<string, PlannedLegacyNode>(finalPathOrder.Count, StringComparer.Ordinal);

        if (firstEntryOffset > newDirTableLength)
        {
            segments.Add(LegacyPayloadSegment.FromZeroPad(checked((int)(firstEntryOffset - newDirTableLength))));
        }

        long virtualPos = firstEntryOffset;
        long prevOrigEnd = 0;
        bool prevRemoved = false;

        foreach (var node in orderedExisting)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mutationMap.Remove(node.path, out var mut) && mut.RemovesUnusedResource)
            {
                prevOrigEnd = node.offset + node.size;
                prevRemoved = true;
                continue;
            }

            if (!prevRemoved && prevOrigEnd > 0 && node.offset > prevOrigEnd)
            {
                long gap = node.offset - prevOrigEnd;
                segments.Add(LegacyPayloadSegment.FromSource(prevOrigEnd, gap, nodePath: null));
                virtualPos = checked(virtualPos + gap);
            }

            if (virtualPos % 16 != 0 && node.offset % 16 == 0)
            {
                int pad = checked((int)(16 - (virtualPos % 16)));
                segments.Add(LegacyPayloadSegment.FromZeroPad(pad));
                virtualPos = checked(virtualPos + pad);
            }
            else if (virtualPos % 4 != 0 && node.offset % 4 == 0)
            {
                int pad = checked((int)(4 - (virtualPos % 4)));
                segments.Add(LegacyPayloadSegment.FromZeroPad(pad));
                virtualPos = checked(virtualPos + pad);
            }

            long newOffset = virtualPos;
            long newSize;
            if (mut != null)
            {
                newSize = mut.ByteLength;
                segments.Add(LegacyPayloadSegment.FromMutation(mut, node.path));
            }
            else
            {
                newSize = node.size;
                segments.Add(LegacyPayloadSegment.FromSource(node.offset, node.size, node.path));
            }

            uint offset32 = CheckedUInt32(newOffset, $"Legacy {layout.Signature} entry '{node.path}' offset");
            uint size32 = CheckedUInt32(newSize, $"Legacy {layout.Signature} entry '{node.path}' size");
            _ = CheckedUInt32(checked(newOffset + newSize), $"Legacy {layout.Signature} entry '{node.path}' end offset");

            updatedNodeByPath[node.path] = new PlannedLegacyNode(node.path, offset32, size32);
            virtualPos = checked(newOffset + newSize);
            prevOrigEnd = node.offset + node.size;
            prevRemoved = false;
        }

        if (!prevRemoved && prevOrigEnd > 0 && prevOrigEnd < originalPayloadLength)
        {
            long trailing = originalPayloadLength - prevOrigEnd;
            segments.Add(LegacyPayloadSegment.FromSource(prevOrigEnd, trailing, nodePath: null));
            virtualPos = checked(virtualPos + trailing);
        }

        foreach (var added in addedMutations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (virtualPos % firstEntryAlign != 0)
            {
                int pad = checked((int)(firstEntryAlign - (virtualPos % firstEntryAlign)));
                segments.Add(LegacyPayloadSegment.FromZeroPad(pad));
                virtualPos = checked(virtualPos + pad);
            }

            long newOffset = virtualPos;
            long newSize = added.ByteLength;
            uint offset32 = CheckedUInt32(newOffset, $"Legacy {layout.Signature} entry '{added.EntryPath}' offset");
            uint size32 = CheckedUInt32(newSize, $"Legacy {layout.Signature} entry '{added.EntryPath}' size");
            _ = CheckedUInt32(checked(newOffset + newSize), $"Legacy {layout.Signature} entry '{added.EntryPath}' end offset");

            segments.Add(LegacyPayloadSegment.FromMutation(added, added.EntryPath));
            updatedNodeByPath[added.EntryPath] = new PlannedLegacyNode(added.EntryPath, offset32, size32);
            virtualPos = checked(newOffset + newSize);
        }

        long totalUncompressedPayloadSize = virtualPos;
        if (totalUncompressedPayloadSize <= newDirTableLength)
        {
            throw new InvalidDataException($"Repacked legacy {layout.Signature} payload cannot be empty.");
        }

        uint uncompressedSize32 = CheckedUInt32(
            totalUncompressedPayloadSize,
            $"Legacy {layout.Signature} v{layout.Version} uncompressed payload size");

        long headerFieldsLength = ComputeLegacyHeaderFieldsLength(layout);
        long totalHeaderLength = checked(headerFieldsLength + layout.HeaderPaddingBytes.Length);
        uint newHeaderSize = CheckedUInt32(totalHeaderLength, $"Legacy {layout.Signature} v{layout.Version} header size");

        uint newFileInfoHeaderSize = layout.HasFileInfoHeaderSize && layout.FileInfoHeaderSize == layout.OriginalDirectoryTableEnd
            ? CheckedUInt32(newDirTableLength, $"Legacy {layout.Signature} v{layout.Version} fileInfoHeaderSize")
            : CheckedUInt32(firstEntryOffset, $"Legacy {layout.Signature} v{layout.Version} fileInfoHeaderSize");

        if (requiredCompression == UnityFsCompressionMode.None)
        {
            _ = CheckedUInt32(
                checked(totalHeaderLength + totalUncompressedPayloadSize),
                $"Legacy {layout.Signature} v{layout.Version} complete file size");
        }

        var finalNodes = new List<PlannedLegacyNode>(finalPathOrder.Count);
        foreach (string path in finalPathOrder)
        {
            finalNodes.Add(updatedNodeByPath[path]);
        }

        byte[] dirTableBytes = BuildDirectoryTableBytes(finalNodes, checked((int)newDirTableLength));

        string parentDir = Path.GetDirectoryName(outputPath)
            ?? throw new ArgumentException($"Invalid output path: '{outputPath}'.", nameof(outputPath));
        Directory.CreateDirectory(parentDir);

        string runId = Guid.NewGuid().ToString("N");
        string payloadTempPath = $"{outputPath}.{runId}.legacy-payload.tmp";
        string containerTempPath = $"{outputPath}.{runId}.tmp";

        try
        {
            var expectedNodeSha256 = new Dictionary<string, string>(finalNodes.Count, StringComparer.Ordinal);
            var uncompressedCrc = new SevenZip.CRC();
            using var uncompressedMd5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

            uint compressedSize32;
            uint completeFileSize32;
            uint minimumStreamedBytes32;
            byte[] v4HashBytes;
            uint v4Crc32;
            uint uncompressedCrc32;
            byte[] uncompressedMd5Bytes;
            uint fileCrc32;

            if (requiredCompression == UnityFsCompressionMode.None)
            {
                compressedSize32 = uncompressedSize32;
                completeFileSize32 = CheckedUInt32(
                    checked(totalHeaderLength + totalUncompressedPayloadSize),
                    $"Legacy {layout.Signature} v{layout.Version} complete file size");
                minimumStreamedBytes32 = completeFileSize32;

                using (var containerFs = new FileStream(
                    containerTempPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    DefaultBufferSize,
                    FileOptions.SequentialScan))
                {
                    WriteZeroBytes(containerFs, newHeaderSize, cancellationToken);
                    StreamUncompressedPayload(
                        bundle.BlocksStream,
                        dirTableBytes,
                        segments,
                        containerFs,
                        uncompressedCrc,
                        uncompressedMd5,
                        expectedNodeSha256,
                        cancellationToken);

                    if (containerFs.Position != completeFileSize32)
                    {
                        throw new InvalidDataException($"Legacy {layout.Signature} stream length mismatch: expected {completeFileSize32}, wrote {containerFs.Position}.");
                    }

                    uncompressedCrc32 = uncompressedCrc.GetDigest();
                    uncompressedMd5Bytes = uncompressedMd5.GetHashAndReset();
                    v4HashBytes = layout.HasHashAndCrc ? uncompressedMd5Bytes : Array.Empty<byte>();
                    v4Crc32 = layout.HasHashAndCrc ? uncompressedCrc32 : 0u;

                    containerFs.Position = 0;
                    WriteLegacyHeader(
                        containerFs,
                        layout,
                        v4HashBytes,
                        v4Crc32,
                        minimumStreamedBytes32,
                        newHeaderSize,
                        compressedSize32,
                        uncompressedSize32,
                        completeFileSize32,
                        newFileInfoHeaderSize);
                    if (containerFs.Position != newHeaderSize)
                    {
                        throw new InvalidDataException($"Legacy {layout.Signature} header length mismatch: expected {newHeaderSize}, wrote {containerFs.Position}.");
                    }

                    containerFs.Flush(flushToDisk: true);
                    containerFs.Position = 0;
                    fileCrc32 = UnityFsBundleRepacker.ComputeCrc32(containerFs);
                }
            }
            else
            {
                using (var payloadFs = new FileStream(
                    payloadTempPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    DefaultBufferSize,
                    FileOptions.SequentialScan))
                {
                    StreamUncompressedPayload(
                        bundle.BlocksStream,
                        dirTableBytes,
                        segments,
                        payloadFs,
                        uncompressedCrc,
                        uncompressedMd5,
                        expectedNodeSha256,
                        cancellationToken);

                    if (payloadFs.Position != totalUncompressedPayloadSize)
                    {
                        throw new InvalidDataException($"Legacy {layout.Signature} uncompressed payload length mismatch: expected {totalUncompressedPayloadSize}, wrote {payloadFs.Position}.");
                    }

                    uncompressedCrc32 = uncompressedCrc.GetDigest();
                    uncompressedMd5Bytes = uncompressedMd5.GetHashAndReset();

                    payloadFs.Flush();
                    payloadFs.Position = 0;

                    using var containerFs = new FileStream(
                        containerTempPath,
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        DefaultBufferSize,
                        FileOptions.SequentialScan);

                    WriteZeroBytes(containerFs, newHeaderSize, cancellationToken);

                    long compressedBytesWritten;
                    uint compressedCrc32;
                    byte[] compressedMd5Bytes;
                    using (var hashingStream = new HashingWriteStream(containerFs))
                    {
                        compressedBytesWritten = SevenZipHelper.StreamCompressAlone(
                            payloadFs,
                            hashingStream,
                            totalUncompressedPayloadSize,
                            SevenZipHelper.DefaultDictionarySize,
                            cancellationToken);
                        compressedCrc32 = hashingStream.GetCrc32();
                        compressedMd5Bytes = hashingStream.GetMd5();
                    }

                    compressedSize32 = CheckedUInt32(
                        compressedBytesWritten,
                        $"Legacy {layout.Signature} v{layout.Version} compressed level size");
                    completeFileSize32 = CheckedUInt32(
                        checked(totalHeaderLength + compressedBytesWritten),
                        $"Legacy {layout.Signature} v{layout.Version} complete file size");
                    minimumStreamedBytes32 = completeFileSize32;

                    if (containerFs.Position != completeFileSize32)
                    {
                        throw new InvalidDataException($"Legacy {layout.Signature} container length mismatch: expected {completeFileSize32}, wrote {containerFs.Position}.");
                    }

                    v4HashBytes = layout.HasHashAndCrc ? compressedMd5Bytes : Array.Empty<byte>();
                    v4Crc32 = layout.HasHashAndCrc ? compressedCrc32 : 0u;

                    containerFs.Position = 0;
                    WriteLegacyHeader(
                        containerFs,
                        layout,
                        v4HashBytes,
                        v4Crc32,
                        minimumStreamedBytes32,
                        newHeaderSize,
                        compressedSize32,
                        uncompressedSize32,
                        completeFileSize32,
                        newFileInfoHeaderSize);
                    if (containerFs.Position != newHeaderSize)
                    {
                        throw new InvalidDataException($"Legacy {layout.Signature} header length mismatch: expected {newHeaderSize}, wrote {containerFs.Position}.");
                    }

                    containerFs.Flush(flushToDisk: true);
                    containerFs.Position = 0;
                    fileCrc32 = UnityFsBundleRepacker.ComputeCrc32(containerFs);
                }

                UnityFsBundleRepacker.TryDeleteQuietly(payloadTempPath);
            }

            cancellationToken.ThrowIfCancellationRequested();

            VerifyRepackedLegacyBundleStreaming(
                containerTempPath,
                layout,
                completeFileSize32,
                newHeaderSize,
                minimumStreamedBytes32,
                compressedSize32,
                uncompressedSize32,
                newFileInfoHeaderSize,
                v4HashBytes,
                v4Crc32,
                uncompressedCrc32,
                uncompressedMd5Bytes,
                finalNodes,
                expectedNodeSha256,
                cancellationToken);

            verifiedContainerTempPath = containerTempPath;
            return new UnityFsRepackResult(
                OutputPath: outputPath,
                CompressionMode: requiredCompression,
                CompressedFileSize: completeFileSize32,
                UncompressedPayloadSize: totalUncompressedPayloadSize,
                StorageBlockCount: 1,
                UncompressedPayloadCrc32: uncompressedCrc32,
                FileCrc32: fileCrc32)
            {
                UncompressedPayloadMd5Hex = Convert.ToHexStringLower(uncompressedMd5Bytes),
                UsedStreamingPipeline = true,
                ContainerSignature = layout.Signature,
                ContainerFormatVersion = layout.Version
            };
        }
        catch
        {
            UnityFsBundleRepacker.TryDeleteQuietly(containerTempPath);
            throw;
        }
        finally
        {
            UnityFsBundleRepacker.TryDeleteQuietly(payloadTempPath);
        }
    }

    private static void StreamUncompressedPayload(
        Stream sourcePayload,
        byte[] dirTableBytes,
        List<LegacyPayloadSegment> segments,
        Stream destination,
        SevenZip.CRC uncompressedCrc,
        IncrementalHash uncompressedMd5,
        Dictionary<string, string> expectedNodeSha256,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        destination.Write(dirTableBytes);
        uncompressedCrc.Update(dirTableBytes);
        uncompressedMd5.AppendData(dirTableBytes);

        int bufferSize = sourcePayload is FileStream srcFs
            ? Math.Max(DefaultBufferSize, StorageVolumeProfiler.GetProfileForPath(srcFs.Name).SequentialBufferBytes)
            : destination is FileStream dstFs
                ? Math.Max(DefaultBufferSize, StorageVolumeProfiler.GetProfileForPath(dstFs.Name).SequentialBufferBytes)
                : DefaultBufferSize;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            foreach (var segment in segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var nodeHasher = segment.NodePath == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var mutationStream = segment.Mutation?.OpenReadStream();
                if (segment.Kind == LegacySegmentKind.SourceRange)
                {
                    sourcePayload.Position = segment.SourceOffset;
                }

                long remaining = segment.Length;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int count;
                    if (segment.Kind == LegacySegmentKind.ZeroPad)
                    {
                        buffer.AsSpan(0, toRead).Clear();
                        count = toRead;
                    }
                    else
                    {
                        Stream input = segment.Kind == LegacySegmentKind.Mutation ? mutationStream! : sourcePayload;
                        count = input.Read(buffer, 0, toRead);
                        if (count <= 0)
                        {
                            throw new EndOfStreamException($"Unexpected end of legacy bundle payload ({remaining} bytes remaining).");
                        }
                    }

                    destination.Write(buffer, 0, count);
                    uncompressedCrc.Update(buffer.AsSpan(0, count));
                    uncompressedMd5.AppendData(buffer, 0, count);
                    nodeHasher?.AppendData(buffer, 0, count);
                    remaining -= count;
                }

                if (segment.NodePath != null)
                {
                    expectedNodeSha256[segment.NodePath] = Convert.ToHexStringLower(nodeHasher!.GetHashAndReset());
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void VerifyRepackedLegacyBundleStreaming(
        string bundlePath,
        LegacyBundleEditLayout expectedLayout,
        uint expectedCompleteFileSize,
        uint expectedHeaderSize,
        uint expectedMinimumStreamedBytes,
        uint expectedCompressedSize,
        uint expectedUncompressedSize,
        uint expectedFileInfoHeaderSize,
        byte[] expectedV4Hash,
        uint expectedV4Crc,
        uint expectedUncompressedCrc32,
        byte[] expectedUncompressedMd5,
        List<PlannedLegacyNode> expectedNodes,
        Dictionary<string, string> expectedNodeSha256,
        CancellationToken cancellationToken)
    {
        using var checkFs = new FileStream(bundlePath, StorageVolumeProfiler.CreateReadFileStreamOptions(bundlePath, FileAccessPattern.Sequential));
        if (checkFs.Length != expectedCompleteFileSize)
        {
            throw new InvalidDataException($"Repacked legacy {expectedLayout.Signature} file size mismatch: expected {expectedCompleteFileSize}, found {checkFs.Length}.");
        }

        using var checkReader = FileReader.OpenPlain("repacked.bundle", checkFs);
        if (checkReader.FileType != FileType.BundleFile)
        {
            throw new InvalidDataException($"Repacked legacy {expectedLayout.Signature} container header failed read-back recognition.");
        }

        using var checkBundle = UnityFsBundleRepacker.OpenStreamingBundle(checkReader, expectedCompleteFileSize);
        if (!checkBundle.IsLegacyWebOrRawBundle || checkBundle.LegacyEditLayout is not { } actualLayout)
        {
            throw new InvalidDataException($"Repacked legacy {expectedLayout.Signature} container did not reopen as a legacy bundle.");
        }

        if (!string.Equals(actualLayout.Signature, expectedLayout.Signature, StringComparison.Ordinal)
            || actualLayout.Version != expectedLayout.Version
            || !string.Equals(actualLayout.UnityVersion, expectedLayout.UnityVersion, StringComparison.Ordinal)
            || !string.Equals(actualLayout.UnityRevision, expectedLayout.UnityRevision, StringComparison.Ordinal)
            || actualLayout.HasHashAndCrc != expectedLayout.HasHashAndCrc
            || (expectedLayout.HasHashAndCrc && (!actualLayout.Hash.AsSpan().SequenceEqual(expectedV4Hash) || actualLayout.Crc != expectedV4Crc))
            || actualLayout.MinimumStreamedBytes != expectedMinimumStreamedBytes
            || actualLayout.HeaderSize != expectedHeaderSize
            || !actualLayout.HeaderPaddingBytes.AsSpan().SequenceEqual(expectedLayout.HeaderPaddingBytes)
            || actualLayout.NumberOfLevelsToDownloadBeforeStreaming != expectedLayout.NumberOfLevelsToDownloadBeforeStreaming
            || actualLayout.Levels.Length != 1
            || actualLayout.Levels[0].CompressedSize != expectedCompressedSize
            || actualLayout.Levels[0].UncompressedSize != expectedUncompressedSize
            || actualLayout.HasCompleteFileSize != expectedLayout.HasCompleteFileSize
            || (expectedLayout.HasCompleteFileSize && actualLayout.CompleteFileSize != expectedCompleteFileSize)
            || actualLayout.HasFileInfoHeaderSize != expectedLayout.HasFileInfoHeaderSize
            || (expectedLayout.HasFileInfoHeaderSize && actualLayout.FileInfoHeaderSize != expectedFileInfoHeaderSize))
        {
            throw new InvalidDataException($"Repacked legacy {expectedLayout.Signature} v{expectedLayout.Version} header failed read-back verification.");
        }

        if (checkBundle.DirectoryNodes.Count != expectedNodes.Count)
        {
            throw new InvalidDataException($"Repacked legacy {expectedLayout.Signature} directory node count mismatch: expected {expectedNodes.Count}, found {checkBundle.DirectoryNodes.Count}.");
        }

        for (int i = 0; i < expectedNodes.Count; i++)
        {
            var expected = expectedNodes[i];
            var actual = checkBundle.DirectoryNodes[i];
            if (!string.Equals(expected.Path, actual.path, StringComparison.Ordinal)
                || expected.Offset != actual.offset
                || expected.Size != actual.size)
            {
                throw new InvalidDataException($"Repacked legacy {expectedLayout.Signature} directory entry '{expected.Path}' failed metadata verification.");
            }
        }

        VerifyLegacyPayloadStream(
            checkBundle.BlocksStream!,
            expectedUncompressedSize,
            expectedUncompressedCrc32,
            expectedUncompressedMd5,
            expectedNodes,
            expectedNodeSha256,
            cancellationToken);
    }

    private static void VerifyLegacyPayloadStream(
        Stream payloadStream,
        long expectedUncompressedSize,
        uint expectedUncompressedCrc32,
        byte[] expectedUncompressedMd5,
        List<PlannedLegacyNode> expectedNodes,
        Dictionary<string, string> expectedNodeSha256,
        CancellationToken cancellationToken)
    {
        if (payloadStream.Length != expectedUncompressedSize)
        {
            throw new InvalidDataException($"Repacked legacy payload length mismatch: expected {expectedUncompressedSize}, found {payloadStream.Length}.");
        }

        var orderedNodes = expectedNodes.OrderBy(static n => n.Offset).ToArray();
        int nextNodeIdx = 0;
        IncrementalHash? activeNodeHasher = null;
        string? activeNodePath = null;
        long activeNodeEnd = -1;

        var crc = new SevenZip.CRC();
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        int bufferSize = payloadStream is FileStream payloadFs
            ? Math.Max(DefaultBufferSize, StorageVolumeProfiler.GetProfileForPath(payloadFs.Name).SequentialBufferBytes)
            : DefaultBufferSize;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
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
                    throw new InvalidDataException("Repacked legacy bundle payload stream ended prematurely during read-back verification.");
                }

                crc.Update(buffer.AsSpan(0, read));
                md5.AppendData(buffer, 0, read);

                int bufCursor = 0;
                long chunkStartPos = pos;
                long chunkEndPos = pos + read;

                while (bufCursor < read)
                {
                    long globalPos = chunkStartPos + bufCursor;
                    if (activeNodeHasher == null)
                    {
                        while (nextNodeIdx < orderedNodes.Length && (long)orderedNodes[nextNodeIdx].Offset + orderedNodes[nextNodeIdx].Size <= globalPos)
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
                        activeNodeEnd = (long)nextNode.Offset + nextNode.Size;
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
                            throw new InvalidDataException($"Repacked legacy bundle entry '{activeNodePath}' failed SHA-256 read-back verification.");
                        }

                        activeNodePath = null;
                        activeNodeEnd = -1;
                    }
                }

                pos = chunkEndPos;
            }

            if (activeNodeHasher != null || nextNodeIdx != orderedNodes.Length)
            {
                throw new InvalidDataException("Not all legacy bundle directory entries completed read-back verification.");
            }

            if (crc.GetDigest() != expectedUncompressedCrc32)
            {
                throw new InvalidDataException("Repacked legacy bundle payload failed CRC32 read-back verification.");
            }

            if (!md5.GetHashAndReset().AsSpan().SequenceEqual(expectedUncompressedMd5))
            {
                throw new InvalidDataException("Repacked legacy bundle payload failed MD5 read-back verification.");
            }
        }
        finally
        {
            activeNodeHasher?.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static long ComputeLegacyHeaderFieldsLength(LegacyBundleEditLayout layout)
    {
        long length = 0;
        length = checked(length + Encoding.UTF8.GetByteCount(layout.Signature) + 1L);
        length = checked(length + 4L); // version
        length = checked(length + Encoding.UTF8.GetByteCount(layout.UnityVersion) + 1L);
        length = checked(length + Encoding.UTF8.GetByteCount(layout.UnityRevision) + 1L);
        if (layout.HasHashAndCrc)
        {
            length = checked(length + 16L + 4L); // hash[16] + crc
        }
        length = checked(length + 4L); // minimumStreamedBytes
        length = checked(length + 4L); // headerSize
        length = checked(length + 4L); // numberOfLevelsToDownloadBeforeStreaming
        length = checked(length + 4L); // levelCount
        length = checked(length + 8L); // 1 level (compressedSize + uncompressedSize)
        if (layout.HasCompleteFileSize)
        {
            length = checked(length + 4L);
        }
        if (layout.HasFileInfoHeaderSize)
        {
            length = checked(length + 4L);
        }
        return length;
    }

    private static void WriteLegacyHeader(
        Stream stream,
        LegacyBundleEditLayout layout,
        byte[] v4HashBytes,
        uint v4Crc32,
        uint minimumStreamedBytes,
        uint headerSize,
        uint compressedSize,
        uint uncompressedSize,
        uint completeFileSize,
        uint fileInfoHeaderSize)
    {
        WriteNullTerminatedUtf8(stream, layout.Signature);
        WriteUInt32BE(stream, layout.Version);
        WriteNullTerminatedUtf8(stream, layout.UnityVersion);
        WriteNullTerminatedUtf8(stream, layout.UnityRevision);

        if (layout.HasHashAndCrc)
        {
            if (v4HashBytes.Length != 16)
            {
                throw new InvalidDataException($"Legacy v4 bundle hash must be 16 bytes (got {v4HashBytes.Length}).");
            }
            stream.Write(v4HashBytes, 0, 16);
            WriteUInt32BE(stream, v4Crc32);
        }

        WriteUInt32BE(stream, minimumStreamedBytes);
        WriteUInt32BE(stream, headerSize);
        WriteUInt32BE(stream, layout.NumberOfLevelsToDownloadBeforeStreaming);
        WriteInt32BE(stream, 1);
        WriteUInt32BE(stream, compressedSize);
        WriteUInt32BE(stream, uncompressedSize);

        if (layout.HasCompleteFileSize)
        {
            WriteUInt32BE(stream, completeFileSize);
        }
        if (layout.HasFileInfoHeaderSize)
        {
            WriteUInt32BE(stream, fileInfoHeaderSize);
        }
        if (layout.HeaderPaddingBytes.Length > 0)
        {
            stream.Write(layout.HeaderPaddingBytes, 0, layout.HeaderPaddingBytes.Length);
        }
    }

    private static byte[] BuildDirectoryTableBytes(List<PlannedLegacyNode> nodes, int exactLength)
    {
        byte[] table = GC.AllocateUninitializedArray<byte>(exactLength);
        using var stream = new WritableMemoryStream(table);
        WriteInt32BE(stream, nodes.Count);
        foreach (var node in nodes)
        {
            WriteNullTerminatedUtf8(stream, node.Path);
            WriteUInt32BE(stream, node.Offset);
            WriteUInt32BE(stream, node.Size);
        }
        if (stream.Position != exactLength)
        {
            throw new InvalidDataException($"Inconsistent legacy directory table length: expected {exactLength}, wrote {stream.Position}.");
        }
        return table;
    }

    private static void WriteZeroBytes(Stream stream, uint byteCount, CancellationToken cancellationToken)
    {
        if (byteCount == 0)
        {
            return;
        }
        byte[] zeros = ArrayPool<byte>.Shared.Rent((int)Math.Min(byteCount, 64u * 1024u));
        try
        {
            int clearLen = (int)Math.Min(byteCount, (uint)zeros.Length);
            zeros.AsSpan(0, clearLen).Clear();
            long remaining = byteCount;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toWrite = (int)Math.Min(remaining, clearLen);
                stream.Write(zeros, 0, toWrite);
                remaining -= toWrite;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(zeros);
        }
    }

    private static long AlignUp(long value, int alignment)
    {
        long mask = alignment - 1;
        return checked((value + mask) & ~mask);
    }

    private static uint CheckedUInt32(long value, string fieldDescription)
    {
        if (value < 0 || value > uint.MaxValue)
        {
            throw new OverflowException($"{fieldDescription} ({value}) exceeds 32-bit unsigned legacy bundle limit ({uint.MaxValue}).");
        }
        return (uint)value;
    }

    private static void WriteNullTerminatedUtf8(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        stream.Write(bytes);
        stream.WriteByte(0);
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

    private sealed record PlannedLegacyNode(string Path, uint Offset, uint Size);

    private enum LegacySegmentKind
    {
        SourceRange,
        ZeroPad,
        Mutation
    }

    private readonly struct LegacyPayloadSegment
    {
        private LegacyPayloadSegment(LegacySegmentKind kind, long sourceOffset, long length, UnityFsStreamEntryMutation? mutation, string? nodePath)
        {
            Kind = kind;
            SourceOffset = sourceOffset;
            Length = length;
            Mutation = mutation;
            NodePath = nodePath;
        }

        public LegacySegmentKind Kind { get; }
        public long SourceOffset { get; }
        public long Length { get; }
        public UnityFsStreamEntryMutation? Mutation { get; }
        public string? NodePath { get; }

        public static LegacyPayloadSegment FromSource(long sourceOffset, long length, string? nodePath) =>
            new(LegacySegmentKind.SourceRange, sourceOffset, length, null, nodePath);

        public static LegacyPayloadSegment FromZeroPad(int padLength) =>
            new(LegacySegmentKind.ZeroPad, 0, padLength, null, null);

        public static LegacyPayloadSegment FromMutation(UnityFsStreamEntryMutation mutation, string nodePath) =>
            new(LegacySegmentKind.Mutation, 0, mutation.ByteLength, mutation, nodePath);
    }

    private sealed class HashingWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly SevenZip.CRC _crc = new();
        private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        public HashingWriteStream(Stream inner)
        {
            _inner = inner;
        }

        public uint GetCrc32() => _crc.GetDigest();
        public byte[] GetMd5() => _md5.GetHashAndReset();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
            {
                return;
            }
            _inner.Write(buffer, offset, count);
            _crc.Update(buffer.AsSpan(offset, count));
            _md5.AppendData(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return;
            }
            _inner.Write(buffer);
            _crc.Update(buffer);
            _md5.AppendData(buffer);
        }

        public override void WriteByte(byte value)
        {
            _inner.WriteByte(value);
            _crc.UpdateByte(value);
            Span<byte> single = [value];
            _md5.AppendData(single);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _md5.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
