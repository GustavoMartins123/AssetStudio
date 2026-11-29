#nullable enable
using System;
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
    uint? FlagsIfAdded = null);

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
}

/// <summary>
/// Repacks standalone UnityFS v6–v8 bundles with verified read-back supporting None, LZ4, and LZ4HC
/// chunk-based storage compression (128 KiB chunks) and multi-entry mutations (e.g. CAB + .resS).
/// </summary>
public static class UnityFsBundleRepacker
{
    public const int DefaultChunkSize = 128 * 1024;
    public const int SizeLimit = SerializedFileObjectPatcher.DefaultSizeLimit;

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
        if (chunkSize < 4096 || chunkSize > 16 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be between 4 KiB and 16 MiB.");
        }

        long sourceLength;
        using (var source = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            sourceLength = source.Length;
            if (sourceLength > SizeLimit)
            {
                throw new NotSupportedException("Bundle exceeds 128 MiB editing limit.");
            }

            using var plainReader = FileReader.OpenPlain(sourcePath, source);
            if (plainReader.FileType == FileType.BundleFile)
            {
                using var bundle = new BundleFile(plainReader, SizeLimit);
                var originalPayload = GetBundlePayload(bundle);
                var nodes = bundle.DirectoryNodes;
                ValidateDirectoryNodes(nodes, originalPayload.Length);

                var mutations = buildMutations(bundle, originalPayload);
                if (mutations == null || mutations.Count == 0)
                {
                    throw new InvalidDataException("At least one UnityFS directory entry mutation is required.");
                }

                var repackedBytes = BuildAndVerifyRepackedBundleBytes(
                    bundle,
                    originalPayload,
                    mutations,
                    compression,
                    chunkSize,
                    out long uncompressedSize,
                    out int blockCount,
                    out uint uncompressedCrc32);

                uint fileCrc32 = ComputeCrc32(repackedBytes);
                TextAssetEditor.WriteNewFile(outputPath, repackedBytes);

                return new UnityFsRepackResult(
                    OutputPath: outputPath,
                    CompressionMode: compression,
                    CompressedFileSize: repackedBytes.LongLength,
                    UncompressedPayloadSize: uncompressedSize,
                    StorageBlockCount: blockCount,
                    UncompressedPayloadCrc32: uncompressedCrc32,
                    FileCrc32: fileCrc32);
            }
        }

        // Source is not a plaintext UnityFS bundle: attempt verified decrypt -> repack -> re-encrypt roundtrip.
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

        int prefixLength = (int)Math.Min(sourceLength, Math.Max(256L, matchedProfile.SkipBytes + 64L));
        byte[] originalEncryptedPrefix = new byte[prefixLength];
        byte[] decryptedSourceBytes;

        using (var encryptedStream = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            encryptedStream.ReadExactly(originalEncryptedPrefix);
            encryptedStream.Position = 0;

            Stream? transformed = DecryptionHelper.CheckAndDecryptStream(encryptedStream, sourcePath, out _, out _);
            if (transformed == null || ReferenceEquals(transformed, encryptedStream))
            {
                throw new NotSupportedException(
                    $"Failed to decrypt bundle '{Path.GetFileName(sourcePath)}' using profile '{matchedProfile.Id}'.");
            }

            using (transformed)
            {
                if (transformed.Length > SizeLimit)
                {
                    throw new NotSupportedException("Decrypted bundle exceeds 128 MiB editing limit.");
                }

                using var decryptedMs = new MemoryStream(checked((int)transformed.Length));
                transformed.Position = 0;
                transformed.CopyTo(decryptedMs);
                decryptedSourceBytes = decryptedMs.ToArray();
            }
        }

        byte[] repackedPlainBytes;
        long encryptedUncompressedSize;
        int encryptedBlockCount;
        uint encryptedUncompressedCrc32;
        byte[] expectedUncompressedPayload;
        List<(string Path, uint Flags, long Offset, long Size, byte[] ExpectedBytes)> expectedNodes;

        using (var decMs = new MemoryStream(decryptedSourceBytes, writable: false))
        using (var decReader = FileReader.OpenPlain(sourcePath, decMs))
        {
            if (decReader.FileType != FileType.BundleFile)
            {
                throw new NotSupportedException("Decrypted source file is not a valid UnityFS bundle.");
            }

            using var bundle = new BundleFile(decReader, SizeLimit);
            var originalPayload = GetBundlePayload(bundle);
            var nodes = bundle.DirectoryNodes;
            ValidateDirectoryNodes(nodes, originalPayload.Length);

            var mutations = buildMutations(bundle, originalPayload);
            if (mutations == null || mutations.Count == 0)
            {
                throw new InvalidDataException("At least one UnityFS directory entry mutation is required.");
            }

            repackedPlainBytes = BuildAndVerifyRepackedBundleBytesCore(
                bundle,
                originalPayload,
                mutations,
                compression,
                chunkSize,
                out encryptedUncompressedSize,
                out encryptedBlockCount,
                out encryptedUncompressedCrc32,
                out expectedUncompressedPayload,
                out expectedNodes);
        }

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

        WriteFileAtomicOverwrite(outputPath, reEncryptedBytes);

        // Mandatory roundtrip read-back verification through DecryptionHelper -> FileReader -> BundleFile
        try
        {
            VerifyEncryptedBundleRoundtrip(outputPath, expectedUncompressedPayload, expectedNodes);
        }
        catch
        {
            try
            {
                if (File.Exists(outputPath))
                {
                    File.Delete(outputPath);
                }
            }
            catch
            {
            }
            throw;
        }

        return new UnityFsRepackResult(
            OutputPath: outputPath,
            CompressionMode: compression,
            CompressedFileSize: reEncryptedBytes.LongLength,
            UncompressedPayloadSize: encryptedUncompressedSize,
            StorageBlockCount: encryptedBlockCount,
            UncompressedPayloadCrc32: encryptedUncompressedCrc32,
            FileCrc32: ComputeCrc32(reEncryptedBytes))
        {
            ReEncryptedProfileId = matchedProfile.Id
        };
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
        return BuildAndVerifyRepackedBundleBytesCore(
            bundle,
            originalPayload,
            mutations,
            compression,
            chunkSize,
            out uncompressedPayloadSize,
            out storageBlockCount,
            out uncompressedCrc32,
            out _,
            out _);
    }

    private static byte[] BuildAndVerifyRepackedBundleBytesCore(
        BundleFile bundle,
        ReadOnlySpan<byte> originalPayload,
        IReadOnlyList<UnityFsEntryMutation> mutations,
        UnityFsCompressionMode compression,
        int chunkSize,
        out long uncompressedPayloadSize,
        out int storageBlockCount,
        out uint uncompressedCrc32,
        out byte[] verifiedUncompressedPayload,
        out List<(string Path, uint Flags, long Offset, long Size, byte[] ExpectedBytes)> verifiedNodes)
    {
        var nodes = bundle.DirectoryNodes;
        bool hashed = bundle.UncompressedDataHash.AsSpan().ContainsAnyExcept((byte)0);
        if (hashed && !MD5.HashData(originalPayload).AsSpan().SequenceEqual(bundle.UncompressedDataHash))
        {
            throw new NotSupportedException("Unrecognized UnityFS block hash.");
        }

        var mutationMap = new Dictionary<string, UnityFsEntryMutation>(StringComparer.Ordinal);
        foreach (var m in mutations)
        {
            if (string.IsNullOrEmpty(m.EntryPath) || m.EntryPath.Contains('\uFFFD') || m.EntryPath.Length >= 32767)
            {
                throw new InvalidDataException($"Invalid UnityFS entry name '{m.EntryPath}'.");
            }
            if (!mutationMap.TryAdd(m.EntryPath, m))
            {
                throw new InvalidDataException($"Duplicate mutation for UnityFS entry '{m.EntryPath}'.");
            }
            if (m.NewBytes == null || m.NewBytes.Length == 0)
            {
                throw new InvalidDataException($"UnityFS entry '{m.EntryPath}' replacement payload cannot be empty.");
            }
        }

        // Preserve original entry order and inter-entry alignment while applying replacements,
        // and append any newly added resource entries (e.g. a newly created .resS) at 16-byte alignment.
        var orderedExisting = nodes.OrderBy(static n => n.offset).ToList();
        var updatedNodes = new List<(string Path, uint Flags, long Offset, long Size, byte[] ExpectedBytes)>(nodes.Count + mutations.Count);

        using var payloadMs = new MemoryStream();
        long prevOrigEnd = 0;
        foreach (var node in orderedExisting)
        {
            if (node.offset > prevOrigEnd)
            {
                // Preserve any original gap before this entry
                int gap = checked((int)(node.offset - prevOrigEnd));
                payloadMs.Write(originalPayload.Slice(checked((int)prevOrigEnd), gap));
            }
            else if (payloadMs.Position % 16 != 0 && node.offset % 16 == 0)
            {
                while (payloadMs.Position % 16 != 0)
                {
                    payloadMs.WriteByte(0);
                }
            }

            long newOffset = payloadMs.Position;
            byte[] entryBytes;
            if (mutationMap.Remove(node.path, out var mut))
            {
                entryBytes = mut.NewBytes;
            }
            else
            {
                entryBytes = originalPayload.Slice(checked((int)node.offset), checked((int)node.size)).ToArray();
            }

            payloadMs.Write(entryBytes);
            updatedNodes.Add((node.path, node.flags, newOffset, entryBytes.Length, entryBytes));
            prevOrigEnd = node.offset + node.size;
        }

        if (prevOrigEnd < originalPayload.Length)
        {
            payloadMs.Write(originalPayload.Slice(checked((int)prevOrigEnd)));
        }

        // Append newly added entries (e.g., sidecar .resS when transitioning an inline texture to streamed)
        foreach (var added in mutationMap.Values)
        {
            while (payloadMs.Position % 16 != 0)
            {
                payloadMs.WriteByte(0);
            }

            long newOffset = payloadMs.Position;
            payloadMs.Write(added.NewBytes);
            updatedNodes.Add((added.EntryPath, added.FlagsIfAdded ?? 0u, newOffset, added.NewBytes.Length, added.NewBytes));
        }

        if (payloadMs.Length > SizeLimit)
        {
            throw new NotSupportedException("Repacked bundle payload exceeds 128 MiB.");
        }

        byte[] uncompressedPayload = payloadMs.ToArray();
        uncompressedPayloadSize = uncompressedPayload.LongLength;
        uncompressedCrc32 = ComputeCrc32(uncompressedPayload);

        // Preserve original directory listing order for existing nodes, appending new ones at the end.
        var byPath = updatedNodes.ToDictionary(static u => u.Path, StringComparer.Ordinal);
        var finalNodeList = new List<(string Path, uint Flags, long Offset, long Size, byte[] ExpectedBytes)>(updatedNodes.Count);
        foreach (var orig in nodes)
        {
            finalNodeList.Add(byPath[orig.path]);
        }
        foreach (var added in updatedNodes)
        {
            if (nodes.All(n => !string.Equals(n.path, added.Path, StringComparison.Ordinal)))
            {
                finalNodeList.Add(added);
            }
        }

        // Compress payload into UnityFS storage blocks
        var blocks = new List<(uint UncompressedSize, uint CompressedSize, ushort Flags)>();
        using var compressedDataMs = new MemoryStream();

        if (compression == UnityFsCompressionMode.None)
        {
            blocks.Add((checked((uint)uncompressedPayload.Length), checked((uint)uncompressedPayload.Length), 0));
            compressedDataMs.Write(uncompressedPayload);
        }
        else
        {
            var lz4Level = compression == UnityFsCompressionMode.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
            ushort blockCompressionFlag = (ushort)compression;
            byte[] encodeScratch = new byte[LZ4Codec.MaximumOutputSize(chunkSize)];

            int offset = 0;
            while (offset < uncompressedPayload.Length)
            {
                int count = Math.Min(chunkSize, uncompressedPayload.Length - offset);
                int encodedLen = LZ4Codec.Encode(
                    uncompressedPayload.AsSpan(offset, count),
                    encodeScratch.AsSpan(),
                    lz4Level);

                if (encodedLen > 0 && encodedLen < count)
                {
                    blocks.Add((checked((uint)count), checked((uint)encodedLen), blockCompressionFlag));
                    compressedDataMs.Write(encodeScratch, 0, encodedLen);
                }
                else
                {
                    // Incompressible chunk: store raw just like Unity ChunkBasedCompression
                    blocks.Add((checked((uint)count), checked((uint)count), 0));
                    compressedDataMs.Write(uncompressedPayload, offset, count);
                }

                offset += count;
            }
        }

        storageBlockCount = blocks.Count;

        // Build uncompressed blocks-info & directory table
        using var tableMs = new MemoryStream();
        tableMs.Write(hashed ? MD5.HashData(uncompressedPayload) : new byte[16]);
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

        byte[] uncompressedTable = tableMs.ToArray();
        byte[] finalTable = uncompressedTable;
        ArchiveFlags tableCompressionFlag = ArchiveFlags.BlocksAndDirectoryInfoCombined;

        if (compression != UnityFsCompressionMode.None)
        {
            var lz4Level = compression == UnityFsCompressionMode.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST;
            byte[] compressedTableBuf = new byte[LZ4Codec.MaximumOutputSize(uncompressedTable.Length)];
            int compTableLen = LZ4Codec.Encode(uncompressedTable, compressedTableBuf, lz4Level);
            if (compTableLen > 0 && compTableLen < uncompressedTable.Length)
            {
                finalTable = compressedTableBuf.AsSpan(0, compTableLen).ToArray();
                tableCompressionFlag |= (ArchiveFlags)compression;
            }
        }

        // Write UnityFS container header + blocks info + storage blocks
        using var resultMs = new MemoryStream();
        resultMs.Write("UnityFS\0"u8);
        WriteUInt32BE(resultMs, bundle.m_Header.version);
        WriteNullTerminatedUtf8(resultMs, bundle.m_Header.unityVersion);
        WriteNullTerminatedUtf8(resultMs, bundle.m_Header.unityRevision);
        long sizeFieldPos = resultMs.Position;
        WriteInt64BE(resultMs, 0); // patched below
        WriteUInt32BE(resultMs, checked((uint)finalTable.Length));
        WriteUInt32BE(resultMs, checked((uint)uncompressedTable.Length));
        WriteUInt32BE(resultMs, (uint)tableCompressionFlag);

        if (bundle.m_Header.version >= 7)
        {
            while (resultMs.Position % 16 != 0)
            {
                resultMs.WriteByte(0);
            }
        }

        if (resultMs.Position + finalTable.Length + compressedDataMs.Length > SizeLimit)
        {
            throw new NotSupportedException("Repacked UnityFS container exceeds 128 MiB.");
        }

        resultMs.Write(finalTable);
        compressedDataMs.WriteTo(resultMs);

        resultMs.Position = sizeFieldPos;
        WriteInt64BE(resultMs, resultMs.Length);
        byte[] repackedBytes = resultMs.ToArray();

        // Mandatory round-trip read-back verification via BundleFile
        using var checkReader = FileReader.OpenPlain("repacked.bundle", new MemoryStream(repackedBytes, writable: false));
        using var checkBundle = new BundleFile(checkReader, SizeLimit);
        var checkPayload = GetBundlePayload(checkBundle);
        if (checkBundle.DirectoryNodes.Count != finalNodeList.Count || !checkPayload.SequenceEqual(uncompressedPayload))
        {
            throw new InvalidDataException("Repacked UnityFS payload failed read-back verification.");
        }

        for (int i = 0; i < finalNodeList.Count; i++)
        {
            var expected = finalNodeList[i];
            var actual = checkBundle.DirectoryNodes[i];
            if (!string.Equals(expected.Path, actual.path, StringComparison.Ordinal)
                || expected.Flags != actual.flags
                || expected.Size != actual.size
                || !checkPayload.Slice(checked((int)actual.offset), checked((int)actual.size)).SequenceEqual(expected.ExpectedBytes))
            {
                throw new InvalidDataException($"Repacked UnityFS entry '{expected.Path}' failed read-back verification.");
            }
        }

        verifiedUncompressedPayload = uncompressedPayload;
        verifiedNodes = finalNodeList;
        return repackedBytes;
    }

    private static void WriteFileAtomicOverwrite(string outputPath, byte[] bytes)
    {
        string parent = Path.GetDirectoryName(outputPath)
            ?? throw new ArgumentException($"Invalid output path: '{outputPath}'.", nameof(outputPath));
        Directory.CreateDirectory(parent);

        string tempPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, outputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static void VerifyEncryptedBundleRoundtrip(
        string encryptedOutputPath,
        byte[] expectedUncompressedPayload,
        List<(string Path, uint Flags, long Offset, long Size, byte[] ExpectedBytes)> expectedNodes)
    {
        using var fs = File.Open(encryptedOutputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Stream? decrypted = DecryptionHelper.CheckAndDecryptStream(fs, encryptedOutputPath, out string? providerId, out _);
        if (decrypted == null || ReferenceEquals(decrypted, fs) || string.IsNullOrEmpty(providerId))
        {
            throw new InvalidDataException(
                $"Re-encrypted bundle '{Path.GetFileName(encryptedOutputPath)}' failed round-trip decryption verification.");
        }

        using var reader = FileReader.OpenPlain(encryptedOutputPath, decrypted);
        if (reader.FileType != FileType.BundleFile)
        {
            throw new InvalidDataException("Re-encrypted bundle did not decrypt back into a UnityFS bundle.");
        }

        using var checkBundle = new BundleFile(reader, SizeLimit);
        if (!string.Equals(checkBundle.m_Header.signature, "UnityFS", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Re-encrypted bundle signature mismatch: expected 'UnityFS', found '{checkBundle.m_Header.signature}'.");
        }

        var checkPayload = GetBundlePayload(checkBundle);
        if (checkBundle.DirectoryNodes.Count != expectedNodes.Count || !checkPayload.SequenceEqual(expectedUncompressedPayload))
        {
            throw new InvalidDataException("Re-encrypted UnityFS payload failed round-trip read-back verification.");
        }

        for (int i = 0; i < expectedNodes.Count; i++)
        {
            var expected = expectedNodes[i];
            var actual = checkBundle.DirectoryNodes[i];
            if (!string.Equals(expected.Path, actual.path, StringComparison.Ordinal)
                || expected.Flags != actual.flags
                || expected.Size != actual.size
                || !checkPayload.Slice(checked((int)actual.offset), checked((int)actual.size)).SequenceEqual(expected.ExpectedBytes))
            {
                throw new InvalidDataException($"Re-encrypted UnityFS entry '{expected.Path}' failed round-trip read-back verification.");
            }
        }
    }

    internal static ReadOnlySpan<byte> GetBundlePayload(BundleFile bundle)
    {
        if (bundle.BlocksStream is MemoryStream ms)
        {
            return ms.GetBuffer().AsSpan(0, checked((int)ms.Length));
        }

        using var copy = new MemoryStream();
        bundle.BlocksStream!.Position = 0;
        bundle.BlocksStream.CopyTo(copy);
        return copy.ToArray();
    }

    internal static void ValidateDirectoryNodes(IReadOnlyList<BundleFile.Node> nodes, long payloadLength)
    {
        if (nodes.Select(static n => n.path).Distinct(StringComparer.Ordinal).Count() != nodes.Count)
        {
            throw new InvalidDataException("Duplicate UnityFS directory entry.");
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
        byte[] chunk = new byte[Math.Min(65536, Math.Max(1, data.Length))];
        int offset = 0;
        while (offset < data.Length)
        {
            int count = Math.Min(chunk.Length, data.Length - offset);
            data.Slice(offset, count).CopyTo(chunk);
            crc.Update(chunk, 0, (uint)count);
            offset += count;
        }
        return crc.GetDigest();
    }

    public static uint ComputeBundleUncompressedCrc32(string bundlePath)
    {
        bundlePath = Path.GetFullPath(bundlePath);
        using (var fs = File.Open(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var plainReader = FileReader.OpenPlain(bundlePath, fs))
        {
            if (plainReader.FileType == FileType.BundleFile)
            {
                using var bundle = new BundleFile(plainReader, SizeLimit);
                return ComputeCrc32(GetBundlePayload(bundle));
            }
        }

        using var decryptedReader = new FileReader(bundlePath);
        if (decryptedReader.FileType != FileType.BundleFile)
        {
            throw new NotSupportedException("Expected an unencrypted UnityFS bundle file or an encrypted bundle with a matching decryption profile.");
        }

        using var decryptedBundle = new BundleFile(decryptedReader, SizeLimit);
        return ComputeCrc32(GetBundlePayload(decryptedBundle));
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
}
