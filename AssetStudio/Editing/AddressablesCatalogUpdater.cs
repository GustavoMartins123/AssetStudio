#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AssetStudio.Editing;

public sealed record AddressablesCatalogUpdateOptions
{
    public string? BundleNameMatch { get; init; }
    public uint? ExplicitCrc32 { get; init; }
    public long? ExplicitBundleSize { get; init; }
    public string? ExplicitBundleHash { get; init; }
    public bool UpdateBundleHash { get; init; }
    public bool UpdateSidecarHash { get; init; } = true;
    public bool CreateSidecarHashIfMissing { get; init; }
    public string? SourceHashPath { get; init; }
    public string? OutputHashPath { get; init; }
    public bool OverwriteOutput { get; init; }
    public bool CreateBackup { get; init; } = true;
}

public sealed record AddressablesCatalogUpdateResult(
    string OutputCatalogPath,
    string BackupCatalogPath,
    string CatalogFormat,
    int UpdatedEntryCount,
    uint NewCrc32,
    long NewBundleSize)
{
    public string? OutputHashPath { get; init; }
    public string? BackupHashPath { get; init; }
    public string? CatalogContentHash { get; init; }
    public string? UpdatedBundleHash { get; init; }
}

/// <summary>
/// Updates Addressables v1 (catalog.json + sidecar .hash) and v2 binary (catalog.bin + sidecar .hash)
/// bundle CRC32, size, bundle hash, and catalog hash strings atomically via staged temp files and
/// independent read-back verification, failing closed on malformed or unsupported layouts.
/// </summary>
public static class AddressablesCatalogUpdater
{
    private const int StreamingBufferSize = 128 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static AddressablesCatalogUpdateResult UpdateCatalogForBundle(
        string sourceCatalogPath,
        string modifiedBundlePath,
        string outputCatalogPath,
        string? bundleNameMatch = null,
        uint? explicitCrc32 = null,
        long? explicitBundleSize = null)
    {
        return UpdateCatalogForBundle(
            sourceCatalogPath,
            modifiedBundlePath,
            outputCatalogPath,
            new AddressablesCatalogUpdateOptions
            {
                BundleNameMatch = bundleNameMatch,
                ExplicitCrc32 = explicitCrc32,
                ExplicitBundleSize = explicitBundleSize,
                UpdateBundleHash = false,
                UpdateSidecarHash = true,
                CreateSidecarHashIfMissing = false,
                OverwriteOutput = false,
                CreateBackup = true
            });
    }

    public static AddressablesCatalogUpdateResult UpdateCatalogForBundle(
        string sourceCatalogPath,
        string modifiedBundlePath,
        string outputCatalogPath,
        AddressablesCatalogUpdateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(sourceCatalogPath)) throw new ArgumentException("Catalog path is required.", nameof(sourceCatalogPath));
        if (string.IsNullOrWhiteSpace(modifiedBundlePath)) throw new ArgumentException("Bundle path is required.", nameof(modifiedBundlePath));
        if (string.IsNullOrWhiteSpace(outputCatalogPath)) throw new ArgumentException("Output catalog path is required.", nameof(outputCatalogPath));

        sourceCatalogPath = Path.GetFullPath(sourceCatalogPath);
        modifiedBundlePath = Path.GetFullPath(modifiedBundlePath);
        outputCatalogPath = Path.GetFullPath(outputCatalogPath);

        if (!File.Exists(sourceCatalogPath))
        {
            throw new FileNotFoundException($"Addressables catalog not found: '{sourceCatalogPath}'.", sourceCatalogPath);
        }
        if (!File.Exists(modifiedBundlePath))
        {
            throw new FileNotFoundException($"Modified bundle not found: '{modifiedBundlePath}'.", modifiedBundlePath);
        }
        if (!options.OverwriteOutput && File.Exists(outputCatalogPath))
        {
            throw new IOException($"Output catalog already exists: '{outputCatalogPath}'.");
        }

        string backupPath = options.CreateBackup ? outputCatalogPath + ".bak" : string.Empty;
        if (options.CreateBackup && !options.OverwriteOutput && File.Exists(backupPath))
        {
            throw new IOException($"Backup catalog already exists: '{backupPath}'.");
        }

        string? sourceHashPath = ResolveSourceHashPath(sourceCatalogPath, options.SourceHashPath);
        bool sourceHashExists = sourceHashPath != null && File.Exists(sourceHashPath);
        bool shouldWriteHash = options.UpdateSidecarHash && (sourceHashExists || options.CreateSidecarHashIfMissing);
        string? outputHashPath = shouldWriteHash
            ? ResolveOutputHashPath(outputCatalogPath, options.OutputHashPath)
            : null;
        string? backupHashPath = shouldWriteHash && options.CreateBackup && sourceHashExists && outputHashPath != null
            ? outputHashPath + ".bak"
            : null;

        if (outputHashPath != null && !options.OverwriteOutput && File.Exists(outputHashPath))
        {
            throw new IOException($"Output catalog hash file already exists: '{outputHashPath}'.");
        }
        if (backupHashPath != null && !options.OverwriteOutput && File.Exists(backupHashPath))
        {
            throw new IOException($"Backup catalog hash file already exists: '{backupHashPath}'.");
        }

        long newBundleSize = options.ExplicitBundleSize ?? new FileInfo(modifiedBundlePath).Length;
        if (newBundleSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Bundle size cannot be negative.");
        }

        uint newCrc32 = options.ExplicitCrc32 ?? UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(modifiedBundlePath);
        string? newBundleHashHex = null;
        byte[]? newBundleHashBytes = null;
        if (!string.IsNullOrWhiteSpace(options.ExplicitBundleHash))
        {
            (newBundleHashHex, newBundleHashBytes) = ParseHex128Hash(options.ExplicitBundleHash!);
        }
        else if (options.UpdateBundleHash)
        {
            newBundleHashBytes = ComputeFileMd5Bytes(modifiedBundlePath);
            newBundleHashHex = Convert.ToHexStringLower(newBundleHashBytes);
        }

        string targetFileName = Path.GetFileName(modifiedBundlePath);
        string? matchToken = string.IsNullOrWhiteSpace(options.BundleNameMatch) ? null : options.BundleNameMatch.Trim();

        byte[] sourceBytes = File.ReadAllBytes(sourceCatalogPath);
        if (sourceBytes.Length == 0)
        {
            throw new InvalidDataException($"Addressables catalog '{sourceCatalogPath}' is empty.");
        }

        bool isBinary = sourceBytes.Length >= 4
            && BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(0, 4)) == AddressablesCatalogDependencyResolver.BinaryCatalogMagic;

        byte[] updatedBytes;
        int updatedCount;
        string format;

        if (isBinary)
        {
            format = "bin";
            updatedBytes = UpdateBinaryCatalogBytes(
                sourceBytes,
                targetFileName,
                matchToken,
                newCrc32,
                newBundleSize,
                newBundleHashBytes,
                out updatedCount);
        }
        else
        {
            format = "json";
            updatedBytes = UpdateJsonCatalogBytes(
                sourceBytes,
                targetFileName,
                matchToken,
                newCrc32,
                newBundleSize,
                newBundleHashHex,
                out updatedCount);
        }

        if (updatedCount == 0)
        {
            throw new InvalidDataException($"No Addressables catalog entry matched bundle '{matchToken ?? targetFileName}'.");
        }

        string catalogContentHash = ComputeCatalogHash(updatedBytes);
        byte[]? updatedHashBytes = shouldWriteHash ? Utf8NoBom.GetBytes(catalogContentHash) : null;
        byte[]? sourceHashBytes = sourceHashExists ? File.ReadAllBytes(sourceHashPath!) : null;

        string outputDir = Path.GetDirectoryName(outputCatalogPath)
            ?? throw new ArgumentException($"Invalid output catalog path: '{outputCatalogPath}'.", nameof(outputCatalogPath));
        Directory.CreateDirectory(outputDir);
        if (outputHashPath != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputHashPath)!);
        }

        string runId = Guid.NewGuid().ToString("N");
        string tempCatalogPath = $"{outputCatalogPath}.{runId}.tmp";
        string? tempHashPath = outputHashPath != null ? $"{outputHashPath}.{runId}.tmp" : null;
        string? prevCatalogRollbackPath = null;
        string? prevHashRollbackPath = null;
        bool movedCatalog = false;
        bool movedHash = false;
        bool wroteBackupCatalog = false;
        bool wroteBackupHash = false;

        try
        {
            // 1. Write staged temp files and flush to disk before touching any target or backup.
            WriteFlushedTempFile(tempCatalogPath, updatedBytes);
            if (tempHashPath != null && updatedHashBytes != null)
            {
                WriteFlushedTempFile(tempHashPath, updatedHashBytes);
            }

            // 2. Mandatory independent verification on staged temp files BEFORE touching live targets.
            VerifyUpdatedCatalogFile(
                tempCatalogPath,
                tempHashPath,
                isBinary,
                targetFileName,
                matchToken,
                newCrc32,
                newBundleSize,
                newBundleHashHex,
                catalogContentHash);

            // 3. Persist backups before modifying target files.
            if (options.CreateBackup)
            {
                WriteFileAtomic(backupPath, sourceBytes, overwrite: options.OverwriteOutput);
                wroteBackupCatalog = true;
                if (backupHashPath != null && sourceHashBytes != null)
                {
                    WriteFileAtomic(backupHashPath, sourceHashBytes, overwrite: options.OverwriteOutput);
                    wroteBackupHash = true;
                }
            }

            // 4. Snapshot existing targets for rollback if overwriting in-place.
            if (options.OverwriteOutput && File.Exists(outputCatalogPath))
            {
                prevCatalogRollbackPath = $"{outputCatalogPath}.{runId}.prev";
                WriteFlushedTempFile(prevCatalogRollbackPath, File.ReadAllBytes(outputCatalogPath));
            }
            if (options.OverwriteOutput && outputHashPath != null && File.Exists(outputHashPath))
            {
                prevHashRollbackPath = $"{outputHashPath}.{runId}.prev";
                WriteFlushedTempFile(prevHashRollbackPath, File.ReadAllBytes(outputHashPath));
            }

            // 5. Atomically move staged catalog + sidecar .hash into place.
            File.Move(tempCatalogPath, outputCatalogPath, overwrite: options.OverwriteOutput);
            movedCatalog = true;

            if (tempHashPath != null && outputHashPath != null)
            {
                File.Move(tempHashPath, outputHashPath, overwrite: options.OverwriteOutput);
                movedHash = true;
            }

            // 6. Final post-move verification on live output paths.
            VerifyUpdatedCatalogFile(
                outputCatalogPath,
                outputHashPath,
                isBinary,
                targetFileName,
                matchToken,
                newCrc32,
                newBundleSize,
                newBundleHashHex,
                catalogContentHash);

            return new AddressablesCatalogUpdateResult(
                OutputCatalogPath: outputCatalogPath,
                BackupCatalogPath: backupPath,
                CatalogFormat: format,
                UpdatedEntryCount: updatedCount,
                NewCrc32: newCrc32,
                NewBundleSize: newBundleSize)
            {
                OutputHashPath = outputHashPath,
                BackupHashPath = backupHashPath,
                CatalogContentHash = catalogContentHash,
                UpdatedBundleHash = newBundleHashHex
            };
        }
        catch
        {
            if (movedHash && outputHashPath != null)
            {
                RestoreOrDeleteOnFailure(outputHashPath, prevHashRollbackPath);
            }
            if (movedCatalog)
            {
                RestoreOrDeleteOnFailure(outputCatalogPath, prevCatalogRollbackPath);
            }
            if (!options.OverwriteOutput)
            {
                if (wroteBackupCatalog && !string.IsNullOrEmpty(backupPath)) TryDeleteQuietly(backupPath);
                if (wroteBackupHash && !string.IsNullOrEmpty(backupHashPath)) TryDeleteQuietly(backupHashPath!);
            }
            throw;
        }
        finally
        {
            TryDeleteQuietly(tempCatalogPath);
            if (tempHashPath != null) TryDeleteQuietly(tempHashPath);
            if (prevCatalogRollbackPath != null) TryDeleteQuietly(prevCatalogRollbackPath);
            if (prevHashRollbackPath != null) TryDeleteQuietly(prevHashRollbackPath);
        }
    }

    public static string ComputeCatalogHash(string catalogFilePath)
    {
        if (string.IsNullOrWhiteSpace(catalogFilePath))
        {
            throw new ArgumentException("Catalog file path is required.", nameof(catalogFilePath));
        }

        return Convert.ToHexStringLower(ComputeFileMd5Bytes(Path.GetFullPath(catalogFilePath)));
    }

    public static string ComputeCatalogHash(ReadOnlySpan<byte> catalogBytes)
    {
        return Convert.ToHexStringLower(MD5.HashData(catalogBytes));
    }

    public static bool TryVerifyCatalogAndHash(
        string catalogPath,
        out string? error,
        string? expectedBundleMatch = null,
        uint? expectedCrc32 = null,
        long? expectedBundleSize = null,
        string? expectedBundleHash = null,
        bool requireSidecarHashIfPresent = true)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(catalogPath))
        {
            error = "Catalog path is required.";
            return false;
        }

        string fullPath = Path.GetFullPath(catalogPath);
        if (!File.Exists(fullPath))
        {
            error = $"Catalog file not found: '{fullPath}'.";
            return false;
        }

        try
        {
            byte[] raw = File.ReadAllBytes(fullPath);
            if (raw.Length == 0)
            {
                error = $"Catalog file '{fullPath}' is empty.";
                return false;
            }

            bool isBinary = raw.Length >= 4
                && BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(0, 4)) == AddressablesCatalogDependencyResolver.BinaryCatalogMagic;

            bool parsedOk = isBinary
                ? AddressablesCatalogDependencyResolver.TryParseBinaryCatalog(fullPath, out var catalog)
                : AddressablesCatalogDependencyResolver.TryParseJsonCatalog(fullPath, out catalog);

            if (!parsedOk || catalog == null)
            {
                error = $"Addressables catalog '{Path.GetFileName(fullPath)}' failed read-back parsing verification.";
                return false;
            }

            string sidecarHashPath = Path.ChangeExtension(fullPath, ".hash");
            if (requireSidecarHashIfPresent && !string.Equals(sidecarHashPath, fullPath, SafePathValidator.PathComparison) && File.Exists(sidecarHashPath))
            {
                string expectedHash = ComputeCatalogHash(raw);
                string actualHash = File.ReadAllText(sidecarHashPath, Encoding.UTF8).Trim();
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Sidecar catalog hash mismatch in '{Path.GetFileName(sidecarHashPath)}': expected '{expectedHash}', found '{actualHash}'.";
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedBundleMatch) || expectedCrc32.HasValue || expectedBundleSize.HasValue || !string.IsNullOrWhiteSpace(expectedBundleHash))
            {
                string matchName = expectedBundleMatch?.Trim() ?? string.Empty;
                var matchingBundles = string.IsNullOrEmpty(matchName)
                    ? catalog.Bundles
                    : catalog.Bundles.Where(b =>
                        MatchesBundleIdentifier(b.InternalId, matchName, matchName)
                        || MatchesBundleIdentifier(b.BundleName, matchName, matchName)
                        || MatchesBundleIdentifier(b.BundleFileName, matchName, matchName)).ToList();

                if (matchingBundles.Count == 0)
                {
                    error = $"No catalog bundle matched '{matchName}'.";
                    return false;
                }

                if (expectedCrc32.HasValue)
                {
                    string expectedCrcStr = expectedCrc32.Value.ToString(CultureInfo.InvariantCulture);
                    if (!matchingBundles.Any(b => string.Equals(b.Crc, expectedCrcStr, StringComparison.Ordinal)))
                    {
                        error = $"Catalog bundle '{matchName}' CRC mismatch (expected {expectedCrcStr}).";
                        return false;
                    }
                }

                if (!string.IsNullOrWhiteSpace(expectedBundleHash))
                {
                    string normHash = expectedBundleHash.Trim();
                    if (!matchingBundles.Any(b => string.Equals(b.Hash, normHash, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = $"Catalog bundle '{matchName}' hash mismatch (expected {normHash}).";
                        return false;
                    }
                }

                if (expectedBundleSize.HasValue)
                {
                    if (!VerifyBundleSizeInRawCatalog(raw, isBinary, matchName, matchName, expectedBundleSize.Value))
                    {
                        error = $"Catalog bundle '{matchName}' size mismatch (expected {expectedBundleSize.Value}).";
                        return false;
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static byte[] UpdateJsonCatalogBytes(
        byte[] sourceBytes,
        string targetFileName,
        string? bundleNameMatch,
        uint newCrc32,
        long newBundleSize,
        out int updatedCount)
    {
        return UpdateJsonCatalogBytes(sourceBytes, targetFileName, bundleNameMatch, newCrc32, newBundleSize, newBundleHash: null, out updatedCount);
    }

    internal static byte[] UpdateJsonCatalogBytes(
        byte[] sourceBytes,
        string targetFileName,
        string? bundleNameMatch,
        uint newCrc32,
        long newBundleSize,
        string? newBundleHash,
        out int updatedCount)
    {
        if (newBundleSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newBundleSize), "Bundle size cannot be negative.");
        }

        ReadOnlySpan<byte> jsonSpan = sourceBytes;
        if (jsonSpan.Length >= 3 && jsonSpan[0] == 0xEF && jsonSpan[1] == 0xBB && jsonSpan[2] == 0xBF)
        {
            jsonSpan = jsonSpan.Slice(3);
        }

        JsonObject rootNode;
        List<string> internalIds;
        List<string> prefixes;
        byte[] entryBytes;
        byte[] extraBytes;
        try
        {
            rootNode = JsonNode.Parse(jsonSpan, documentOptions: new JsonDocumentOptions { MaxDepth = 64 })?.AsObject()
                ?? throw new InvalidDataException("Catalog JSON root must be a JSON object.");
            internalIds = ReadStringArray(rootNode["m_InternalIds"]);
            prefixes = ReadStringArray(rootNode["m_InternalIdPrefixes"]);
            entryBytes = Convert.FromBase64String(rootNode["m_EntryDataString"]?.GetValue<string>()
                ?? throw new InvalidDataException("Catalog JSON is missing m_EntryDataString."));
            extraBytes = Convert.FromBase64String(rootNode["m_ExtraDataString"]?.GetValue<string>()
                ?? throw new InvalidDataException("Catalog JSON is missing m_ExtraDataString."));
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"Malformed base64 data in Addressables JSON catalog: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException($"Malformed Addressables JSON catalog: {ex.Message}", ex);
        }

        var expandedIds = new string[internalIds.Count];
        for (int i = 0; i < internalIds.Count; i++)
        {
            expandedIds[i] = ExpandInternalId(internalIds[i], prefixes);
        }

        if (entryBytes.Length < 4)
        {
            throw new InvalidDataException("Invalid m_EntryDataString length.");
        }

        int entryCount = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.AsSpan(0, 4));
        if (entryCount < 0 || 4L + (long)entryCount * 28 > entryBytes.Length)
        {
            throw new InvalidDataException($"Invalid m_EntryDataString entry count {entryCount}.");
        }

        byte[] updatedEntryBytes = (byte[])entryBytes.Clone();
        using var newExtraMs = new MemoryStream(extraBytes.Length + 256);

        var remappedUnchanged = new Dictionary<int, int>();
        var remappedChanged = new Dictionary<int, int>();
        updatedCount = 0;

        for (int i = 0; i < entryCount; i++)
        {
            int recOffset = 4 + i * 28;
            int internalIdIdx = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.AsSpan(recOffset, 4));
            int dataIdx = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.AsSpan(recOffset + 16, 4));
            if (dataIdx < 0)
            {
                continue;
            }

            if (!TryParseExtraRecordBounds(extraBytes, dataIdx, out int recordLen, out byte objType, out int jsonBytesOffset, out int jsonBytesLen))
            {
                throw new InvalidDataException($"Invalid m_ExtraDataString record at offset {dataIdx}.");
            }

            string expandedId = (internalIdIdx >= 0 && internalIdIdx < expandedIds.Length) ? expandedIds[internalIdIdx] : string.Empty;
            bool isTarget = MatchesBundleIdentifier(expandedId, targetFileName, bundleNameMatch);

            string? decodedJson = DecodeExtraJson(extraBytes, objType, jsonBytesOffset, jsonBytesLen);
            if (!isTarget && !string.IsNullOrEmpty(decodedJson) && !string.IsNullOrEmpty(bundleNameMatch))
            {
                isTarget = JsonContainsBundleName(decodedJson, bundleNameMatch);
            }

            if (isTarget && !string.IsNullOrEmpty(decodedJson))
            {
                if (!remappedChanged.TryGetValue(dataIdx, out int newDataIdx))
                {
                    string rewrittenJson = RewriteBundleOptionsJson(decodedJson, newCrc32, newBundleSize, newBundleHash);
                    newDataIdx = checked((int)newExtraMs.Position);
                    WriteRewrittenExtraRecord(newExtraMs, extraBytes, dataIdx, objType, jsonBytesOffset, rewrittenJson);
                    remappedChanged[dataIdx] = newDataIdx;
                }
                BinaryPrimitives.WriteInt32LittleEndian(updatedEntryBytes.AsSpan(recOffset + 16, 4), newDataIdx);
                updatedCount++;
            }
            else
            {
                if (!remappedUnchanged.TryGetValue(dataIdx, out int newDataIdx))
                {
                    newDataIdx = checked((int)newExtraMs.Position);
                    newExtraMs.Write(extraBytes, dataIdx, recordLen);
                    remappedUnchanged[dataIdx] = newDataIdx;
                }
                BinaryPrimitives.WriteInt32LittleEndian(updatedEntryBytes.AsSpan(recOffset + 16, 4), newDataIdx);
            }
        }

        rootNode["m_EntryDataString"] = Convert.ToBase64String(updatedEntryBytes);
        rootNode["m_ExtraDataString"] = Convert.ToBase64String(newExtraMs.ToArray());

        string outputJson;
        try
        {
            outputJson = rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException($"Malformed Addressables JSON catalog: {ex.Message}", ex);
        }
        return Utf8NoBom.GetBytes(outputJson);
    }

    internal static byte[] UpdateBinaryCatalogBytes(
        byte[] sourceBytes,
        string targetFileName,
        string? bundleNameMatch,
        uint newCrc32,
        long newBundleSize,
        out int updatedCount)
    {
        return UpdateBinaryCatalogBytes(sourceBytes, targetFileName, bundleNameMatch, newCrc32, newBundleSize, newBundleHashBytes: null, out updatedCount);
    }

    internal static byte[] UpdateBinaryCatalogBytes(
        byte[] sourceBytes,
        string targetFileName,
        string? bundleNameMatch,
        uint newCrc32,
        long newBundleSize,
        byte[]? newBundleHashBytes,
        out int updatedCount)
    {
        if (sourceBytes.Length < 32
            || BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(0, 4)) != AddressablesCatalogDependencyResolver.BinaryCatalogMagic)
        {
            throw new InvalidDataException("Invalid binary Addressables catalog header.");
        }

        int version = BinaryPrimitives.ReadInt32LittleEndian(sourceBytes.AsSpan(4, 4));
        if (version < 1 || version > 10)
        {
            throw new NotSupportedException($"Unsupported binary Addressables catalog version {version}.");
        }

        if (newBundleSize < 0 || newBundleSize > uint.MaxValue)
        {
            throw new NotSupportedException($"Binary catalog.bin bundleSize must fit in UInt32 (got {newBundleSize}).");
        }

        if (newBundleHashBytes != null && newBundleHashBytes.Length != 16)
        {
            throw new ArgumentException("Binary catalog bundle hash must be exactly 16 bytes.", nameof(newBundleHashBytes));
        }

        uint keysOffset = BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(8, 4));
        if (keysOffset == uint.MaxValue || keysOffset < 36 || keysOffset > sourceBytes.Length)
        {
            throw new InvalidDataException("Invalid binary catalog keys offset.");
        }

        int keysByteSize = BinaryPrimitives.ReadInt32LittleEndian(sourceBytes.AsSpan((int)keysOffset - 4, 4));
        if (keysByteSize < 0 || (long)keysOffset + keysByteSize > sourceBytes.Length || (keysByteSize % 8) != 0)
        {
            throw new InvalidDataException("Invalid binary catalog keys table size.");
        }

        var data = sourceBytes.AsSpan();
        int keyCount = keysByteSize / 8;
        long maxTotalLinks = Math.Max(262_144L, (long)data.Length * 16L);
        long totalKeyLinks = 0;
        long totalDepLinks = 0;

        var seenLocs = new HashSet<uint>();
        var locSetCounts = new Dictionary<uint, int>();
        var depSetCounts = new Dictionary<uint, int>();
        var queue = new Queue<uint>();
        for (int k = 0; k < keyCount; k++)
        {
            uint locSetOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)keysOffset + k * 8 + 4, 4));
            if (locSetCounts.TryGetValue(locSetOff, out int cachedLocCount))
            {
                totalKeyLinks += cachedLocCount;
                if (totalKeyLinks > maxTotalLinks)
                {
                    throw new InvalidDataException("Binary catalog location table exceeds safety link budget.");
                }
                continue;
            }
            var locOffsets = ReadBinaryUInt32Array(data, locSetOff);
            locSetCounts[locSetOff] = locOffsets.Length;
            totalKeyLinks += locOffsets.Length;
            if (totalKeyLinks > maxTotalLinks)
            {
                throw new InvalidDataException("Binary catalog location table exceeds safety link budget.");
            }
            foreach (var locOff in locOffsets)
            {
                if (locOff != uint.MaxValue && locOff >= 32 && (long)locOff + 28 <= data.Length && seenLocs.Add(locOff))
                {
                    queue.Enqueue(locOff);
                }
            }
        }

        while (queue.Count > 0)
        {
            uint locOff = queue.Dequeue();
            uint depSetOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 12, 4));
            if (depSetCounts.TryGetValue(depSetOff, out int cachedDepCount))
            {
                totalDepLinks += cachedDepCount;
                if (totalDepLinks > maxTotalLinks)
                {
                    throw new InvalidDataException("Binary catalog dependency table exceeds safety link budget.");
                }
                continue;
            }
            var depOffsets = ReadBinaryUInt32Array(data, depSetOff);
            depSetCounts[depSetOff] = depOffsets.Length;
            totalDepLinks += depOffsets.Length;
            if (totalDepLinks > maxTotalLinks)
            {
                throw new InvalidDataException("Binary catalog dependency table exceeds safety link budget.");
            }
            foreach (var depOff in depOffsets)
            {
                if (depOff != uint.MaxValue && depOff >= 32 && (long)depOff + 28 <= data.Length && seenLocs.Add(depOff))
                {
                    queue.Enqueue(depOff);
                }
            }
        }

        // Count hashId references across all distinct serialized bundle option objects so shared hash slots are never clobbered.
        var hashRefCounts = new Dictionary<uint, int>();
        var seenObjects = new HashSet<uint>();
        foreach (var locOff in seenLocs)
        {
            uint extraDataOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 20, 4));
            if (extraDataOff == uint.MaxValue || extraDataOff < 32 || (long)extraDataOff + 8 > data.Length) continue;
            uint objectId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)extraDataOff + 4, 4));
            if (objectId == uint.MaxValue || objectId < 32 || (long)objectId + 20 > data.Length) continue;
            if (!seenObjects.Add(objectId)) continue;

            uint hashId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)objectId, 4));
            if (hashId != uint.MaxValue && hashId >= 32 && (long)hashId + 16 <= data.Length)
            {
                hashRefCounts[hashId] = hashRefCounts.GetValueOrDefault(hashId) + 1;
            }
        }

        byte[] outputBuf = (byte[])sourceBytes.Clone();

        var patchedObjectOffsets = new HashSet<uint>();
        var appendedHashPatches = new List<(uint ObjectId, byte[] HashBytes)>();
        updatedCount = 0;

        foreach (var locOff in seenLocs)
        {
            uint primaryKeyOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff, 4));
            uint internalIdOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 4, 4));
            uint extraDataOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 20, 4));

            if (extraDataOff == uint.MaxValue || extraDataOff < 32 || (long)extraDataOff + 8 > data.Length)
            {
                continue;
            }

            uint objectId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)extraDataOff + 4, 4));
            if (objectId == uint.MaxValue || objectId < 32 || (long)objectId + 20 > data.Length)
            {
                continue;
            }

            string internalId = ReadBinaryCatalogString(data, internalIdOff, '/') ?? string.Empty;
            string primaryKey = ReadBinaryCatalogString(data, primaryKeyOff, '/') ?? string.Empty;
            uint bundleNameOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)objectId + 4, 4));
            string bundleName = ReadBinaryCatalogString(data, bundleNameOff, '_') ?? string.Empty;

            bool matches = MatchesBundleIdentifier(internalId, targetFileName, bundleNameMatch)
                || MatchesBundleIdentifier(primaryKey, targetFileName, bundleNameMatch)
                || MatchesBundleIdentifier(bundleName, targetFileName, bundleNameMatch);

            if (!matches)
            {
                continue;
            }

            if (patchedObjectOffsets.Add(objectId))
            {
                // AssetBundleRequestOptionsSerializationAdapter.SerializedData:
                // { uint32 hashId; uint32 bundleNameId; uint32 crc; uint32 bundleSize; uint32 commonId; }
                BinaryPrimitives.WriteUInt32LittleEndian(outputBuf.AsSpan((int)objectId + 8, 4), newCrc32);
                BinaryPrimitives.WriteUInt32LittleEndian(outputBuf.AsSpan((int)objectId + 12, 4), checked((uint)newBundleSize));

                if (newBundleHashBytes != null)
                {
                    uint existingHashId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)objectId, 4));
                    bool canPatchHashInPlace = existingHashId != uint.MaxValue
                        && existingHashId >= 32
                        && (long)existingHashId + 16 <= sourceBytes.Length
                        && hashRefCounts.GetValueOrDefault(existingHashId) == 1;
                    if (canPatchHashInPlace)
                    {
                        newBundleHashBytes.CopyTo(outputBuf.AsSpan((int)existingHashId, 16));
                    }
                    else
                    {
                        appendedHashPatches.Add((objectId, newBundleHashBytes));
                    }
                }

                updatedCount++;
            }
        }

        if (appendedHashPatches.Count == 0)
        {
            return outputBuf;
        }

        using var outputMs = new MemoryStream(outputBuf.Length + appendedHashPatches.Count * 16);
        outputMs.Write(outputBuf, 0, outputBuf.Length);
        Span<byte> offBuf = stackalloc byte[4];
        foreach (var (objectId, hashBytes) in appendedHashPatches)
        {
            long newHashOffset = outputMs.Length;
            if (newHashOffset > uint.MaxValue - 16)
            {
                throw new NotSupportedException("Binary catalog exceeds 4 GiB offset limit.");
            }
            outputMs.Position = newHashOffset;
            outputMs.Write(hashBytes, 0, 16);

            outputMs.Position = objectId;
            BinaryPrimitives.WriteUInt32LittleEndian(offBuf, checked((uint)newHashOffset));
            outputMs.Write(offBuf);
        }

        return outputMs.ToArray();
    }

    private static void VerifyUpdatedCatalogFile(
        string catalogPath,
        string? hashPath,
        bool isBinary,
        string targetFileName,
        string? bundleNameMatch,
        uint expectedCrc32,
        long expectedBundleSize,
        string? expectedBundleHash,
        string expectedCatalogContentHash)
    {
        bool parsedOk = isBinary
            ? AddressablesCatalogDependencyResolver.TryParseBinaryCatalog(catalogPath, out var catalog)
            : AddressablesCatalogDependencyResolver.TryParseJsonCatalog(catalogPath, out catalog);

        if (!parsedOk || catalog == null)
        {
            throw new InvalidDataException("Updated Addressables catalog failed read-back parsing verification.");
        }

        string expectedCrcStr = expectedCrc32.ToString(CultureInfo.InvariantCulture);
        var matchedNodes = catalog.Bundles.Where(b =>
            MatchesBundleIdentifier(b.InternalId, targetFileName, bundleNameMatch)
            || MatchesBundleIdentifier(b.BundleName, targetFileName, bundleNameMatch)
            || MatchesBundleIdentifier(b.BundleFileName, targetFileName, bundleNameMatch)).ToList();

        if (!matchedNodes.Any(b => string.Equals(b.Crc, expectedCrcStr, StringComparison.Ordinal)))
        {
            throw new InvalidDataException($"Updated catalog verification failed: expected CRC {expectedCrcStr} for '{bundleNameMatch ?? targetFileName}'.");
        }

        if (!string.IsNullOrEmpty(expectedBundleHash)
            && !matchedNodes.Any(b => string.Equals(b.Hash, expectedBundleHash, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"Updated catalog verification failed: expected bundle hash '{expectedBundleHash}' for '{bundleNameMatch ?? targetFileName}'.");
        }

        byte[] raw = File.ReadAllBytes(catalogPath);
        if (!VerifyBundleSizeInRawCatalog(raw, isBinary, targetFileName, bundleNameMatch, expectedBundleSize))
        {
            throw new InvalidDataException($"Updated catalog verification failed: expected bundle size {expectedBundleSize} for '{bundleNameMatch ?? targetFileName}'.");
        }

        string actualCatalogHash = ComputeCatalogHash(raw);
        if (!string.Equals(actualCatalogHash, expectedCatalogContentHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Updated catalog content hash verification failed.");
        }

        if (hashPath != null)
        {
            if (!File.Exists(hashPath))
            {
                throw new InvalidDataException($"Updated sidecar catalog hash file is missing: '{hashPath}'.");
            }
            string diskHash = File.ReadAllText(hashPath, Encoding.UTF8).Trim();
            if (!string.Equals(diskHash, expectedCatalogContentHash, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Updated sidecar catalog hash mismatch: expected '{expectedCatalogContentHash}', found '{diskHash}'.");
            }
        }
    }

    private static bool VerifyBundleSizeInRawCatalog(
        byte[] raw,
        bool isBinary,
        string targetFileName,
        string? bundleNameMatch,
        long expectedBundleSize)
    {
        if (isBinary)
        {
            var data = raw.AsSpan();
            if (data.Length < 32) return false;
            uint keysOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
            if (keysOffset == uint.MaxValue || keysOffset < 36 || keysOffset > data.Length) return false;
            int keysByteSize = BinaryPrimitives.ReadInt32LittleEndian(data.Slice((int)keysOffset - 4, 4));
            if (keysByteSize < 0 || (long)keysOffset + keysByteSize > data.Length || (keysByteSize % 8) != 0) return false;

            var seenLocs = new HashSet<uint>();
            var seenLocSets = new HashSet<uint>();
            var seenDepSets = new HashSet<uint>();
            var queue = new Queue<uint>();
            int keyCount = keysByteSize / 8;
            for (int k = 0; k < keyCount; k++)
            {
                uint locSetOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)keysOffset + k * 8 + 4, 4));
                if (!seenLocSets.Add(locSetOff)) continue;
                foreach (var locOff in ReadBinaryUInt32Array(data, locSetOff))
                {
                    if (locOff != uint.MaxValue && locOff >= 32 && (long)locOff + 28 <= data.Length && seenLocs.Add(locOff))
                        queue.Enqueue(locOff);
                }
            }
            while (queue.Count > 0)
            {
                uint locOff = queue.Dequeue();
                uint depSetOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 12, 4));
                if (!seenDepSets.Add(depSetOff)) continue;
                foreach (var depOff in ReadBinaryUInt32Array(data, depSetOff))
                {
                    if (depOff != uint.MaxValue && depOff >= 32 && (long)depOff + 28 <= data.Length && seenLocs.Add(depOff))
                        queue.Enqueue(depOff);
                }
            }

            foreach (var locOff in seenLocs)
            {
                uint primaryKeyOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff, 4));
                uint internalIdOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 4, 4));
                uint extraDataOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 20, 4));
                if (extraDataOff == uint.MaxValue || extraDataOff < 32 || (long)extraDataOff + 8 > data.Length) continue;
                uint objectId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)extraDataOff + 4, 4));
                if (objectId == uint.MaxValue || objectId < 32 || (long)objectId + 20 > data.Length) continue;

                string internalId = ReadBinaryCatalogString(data, internalIdOff, '/') ?? string.Empty;
                string primaryKey = ReadBinaryCatalogString(data, primaryKeyOff, '/') ?? string.Empty;
                uint bundleNameOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)objectId + 4, 4));
                string bundleName = ReadBinaryCatalogString(data, bundleNameOff, '_') ?? string.Empty;

                if (MatchesBundleIdentifier(internalId, targetFileName, bundleNameMatch)
                    || MatchesBundleIdentifier(primaryKey, targetFileName, bundleNameMatch)
                    || MatchesBundleIdentifier(bundleName, targetFileName, bundleNameMatch))
                {
                    uint sizeVal = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)objectId + 12, 4));
                    if (sizeVal == expectedBundleSize)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        ReadOnlySpan<byte> jsonSpan = raw;
        if (jsonSpan.Length >= 3 && jsonSpan[0] == 0xEF && jsonSpan[1] == 0xBB && jsonSpan[2] == 0xBF)
        {
            jsonSpan = jsonSpan.Slice(3);
        }

        using var doc = JsonDocument.Parse(jsonSpan.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
        var root = doc.RootElement;
        if (!root.TryGetProperty("m_EntryDataString", out var entryProp)
            || !root.TryGetProperty("m_ExtraDataString", out var extraProp))
        {
            return false;
        }

        byte[] entryBytes = Convert.FromBase64String(entryProp.GetString() ?? string.Empty);
        byte[] extraBytes = Convert.FromBase64String(extraProp.GetString() ?? string.Empty);
        if (entryBytes.Length < 4) return false;
        int entryCount = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.AsSpan(0, 4));
        if (entryCount < 0) return false;

        var internalIds = new List<string>();
        if (root.TryGetProperty("m_InternalIds", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in idsEl.EnumerateArray()) internalIds.Add(item.GetString() ?? string.Empty);
        }
        var prefixes = new List<string>();
        if (root.TryGetProperty("m_InternalIdPrefixes", out var prefEl) && prefEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prefEl.EnumerateArray()) prefixes.Add(item.GetString() ?? string.Empty);
        }

        for (int i = 0; i < entryCount && 4L + (long)i * 28L + 28L <= entryBytes.Length; i++)
        {
            int recOffset = 4 + i * 28;
            int internalIdIdx = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.AsSpan(recOffset, 4));
            int dataIdx = BinaryPrimitives.ReadInt32LittleEndian(entryBytes.AsSpan(recOffset + 16, 4));
            if (dataIdx < 0) continue;
            if (!TryParseExtraRecordBounds(extraBytes, dataIdx, out _, out byte objType, out int jsonOff, out int jsonLen)) continue;

            string expandedId = (internalIdIdx >= 0 && internalIdIdx < internalIds.Count)
                ? ExpandInternalId(internalIds[internalIdIdx], prefixes)
                : string.Empty;
            string? decodedJson = DecodeExtraJson(extraBytes, objType, jsonOff, jsonLen);
            if (string.IsNullOrEmpty(decodedJson)) continue;

            bool isTarget = MatchesBundleIdentifier(expandedId, targetFileName, bundleNameMatch)
                || (!string.IsNullOrEmpty(bundleNameMatch) && JsonContainsBundleName(decodedJson, bundleNameMatch));
            if (!isTarget) continue;

            using var optDoc = JsonDocument.Parse(decodedJson, new JsonDocumentOptions { MaxDepth = 64 });
            if (optDoc.RootElement.TryGetProperty("m_BundleSize", out var sizeEl)
                && sizeEl.TryGetInt64(out long actualSize)
                && actualSize == expectedBundleSize)
            {
                return true;
            }
        }
        return false;
    }

    private static (string Hex, byte[] Bytes) ParseHex128Hash(string rawHash)
    {
        string trimmed = rawHash.Trim();
        if (trimmed.Length != 32)
        {
            throw new InvalidDataException($"Addressables bundle hash must be a 32-character hex string (got length {trimmed.Length}).");
        }
        try
        {
            byte[] bytes = Convert.FromHexString(trimmed);
            return (trimmed.ToLowerInvariant(), bytes);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"Invalid hex bundle hash '{rawHash}': {ex.Message}", ex);
        }
    }

    private static byte[] ComputeFileMd5Bytes(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        try
        {
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                md5.AppendData(buffer, 0, read);
            }
            return md5.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string? ResolveSourceHashPath(string sourceCatalogPath, string? explicitSourceHashPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitSourceHashPath))
        {
            return Path.GetFullPath(explicitSourceHashPath);
        }

        string candidate = Path.ChangeExtension(sourceCatalogPath, ".hash");
        return string.Equals(candidate, sourceCatalogPath, SafePathValidator.PathComparison) ? null : candidate;
    }

    private static string ResolveOutputHashPath(string outputCatalogPath, string? explicitOutputHashPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitOutputHashPath))
        {
            return Path.GetFullPath(explicitOutputHashPath);
        }

        return Path.ChangeExtension(outputCatalogPath, ".hash");
    }

    private static void WriteFlushedTempFile(string path, byte[] bytes)
    {
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384, FileOptions.SequentialScan);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    private static void WriteFileAtomic(string destinationPath, byte[] bytes, bool overwrite)
    {
        string temp = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            WriteFlushedTempFile(temp, bytes);
            File.Move(temp, destinationPath, overwrite: overwrite);
        }
        finally
        {
            TryDeleteQuietly(temp);
        }
    }

    private static void RestoreOrDeleteOnFailure(string targetPath, string? previousSnapshotPath)
    {
        try
        {
            if (previousSnapshotPath != null && File.Exists(previousSnapshotPath))
            {
                File.Move(previousSnapshotPath, targetPath, overwrite: true);
            }
            else if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }
        }
        catch
        {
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

    private static bool MatchesBundleIdentifier(string candidate, string targetFileName, string? bundleNameMatch)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(bundleNameMatch))
        {
            if (string.Equals(candidate, bundleNameMatch, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(candidate.Replace('\\', '/')), bundleNameMatch, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string fileOnly = Path.GetFileName(candidate.Replace('\\', '/'));
        return string.Equals(fileOnly, targetFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate, targetFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool JsonContainsBundleName(string json, string bundleNameMatch)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("m_BundleName", out var prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                return string.Equals(prop.GetString(), bundleNameMatch, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return false;
    }

    private static string RewriteBundleOptionsJson(string json, uint newCrc32, long newBundleSize, string? newBundleHash)
    {
        JsonObject obj;
        try
        {
            obj = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 64 })?.AsObject()
                ?? throw new InvalidDataException("Expected JSON object in Addressables extra bundle options.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException($"Malformed Addressables bundle options JSON: {ex.Message}", ex);
        }

        obj["m_Crc"] = newCrc32;
        obj["m_BundleSize"] = newBundleSize;
        if (!string.IsNullOrEmpty(newBundleHash))
        {
            obj["m_Hash"] = newBundleHash;
        }
        return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private static bool TryParseExtraRecordBounds(
        byte[] data,
        int offset,
        out int recordLength,
        out byte objType,
        out int jsonBytesOffset,
        out int jsonBytesLen)
    {
        recordLength = 0;
        objType = 0;
        jsonBytesOffset = 0;
        jsonBytesLen = 0;
        if (offset < 0 || offset >= data.Length) return false;

        int pos = offset;
        objType = data[pos++];
        if (objType is 0 or 1)
        {
            if ((long)pos + 4 > data.Length) return false;
            jsonBytesLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (jsonBytesLen < 0 || (objType == 1 && (jsonBytesLen & 1) != 0) || (long)pos + jsonBytesLen > data.Length) return false;
            jsonBytesOffset = pos;
            recordLength = (pos + jsonBytesLen) - offset;
            return true;
        }

        if (objType == 7) // JsonObject: byte asmLen + asm + byte clsLen + cls + int32 utf16ByteLen + utf16Json
        {
            if (pos >= data.Length) return false;
            byte asmLen = data[pos++];
            if ((long)pos + asmLen >= data.Length) return false;
            pos += asmLen;
            byte clsLen = data[pos++];
            if ((long)pos + clsLen + 4 > data.Length) return false;
            pos += clsLen;
            jsonBytesLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (jsonBytesLen < 0 || (jsonBytesLen & 1) != 0 || (long)pos + jsonBytesLen > data.Length) return false;
            jsonBytesOffset = pos;
            recordLength = (pos + jsonBytesLen) - offset;
            return true;
        }

        return false;
    }

    private static string? DecodeExtraJson(byte[] data, byte objType, int jsonOffset, int jsonLen) => objType switch
    {
        0 => Encoding.ASCII.GetString(data, jsonOffset, jsonLen),
        1 or 7 => Encoding.Unicode.GetString(data, jsonOffset, jsonLen),
        _ => null
    };

    private static void WriteRewrittenExtraRecord(
        MemoryStream ms,
        byte[] originalExtra,
        int origStart,
        byte objType,
        int origJsonOffset,
        string newJson)
    {
        if (objType == 7)
        {
            int headerLen = (origJsonOffset - 4) - origStart;
            ms.Write(originalExtra, origStart, headerLen);
            byte[] utf16 = Encoding.Unicode.GetBytes(newJson);
            Span<byte> lenBuf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf16.Length);
            ms.Write(lenBuf);
            ms.Write(utf16);
        }
        else if (objType == 0)
        {
            ms.WriteByte(0);
            byte[] ascii = Encoding.ASCII.GetBytes(newJson);
            Span<byte> lenBuf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, ascii.Length);
            ms.Write(lenBuf);
            ms.Write(ascii);
        }
        else if (objType == 1)
        {
            ms.WriteByte(1);
            byte[] utf16 = Encoding.Unicode.GetBytes(newJson);
            Span<byte> lenBuf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf16.Length);
            ms.Write(lenBuf);
            ms.Write(utf16);
        }
    }

    private static List<string> ReadStringArray(JsonNode? node)
    {
        var list = new List<string>();
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                list.Add(item?.GetValue<string>() ?? string.Empty);
            }
        }
        return list;
    }

    private static string ExpandInternalId(string raw, List<string> prefixes)
    {
        int hashIdx = raw.IndexOf('#');
        if (hashIdx > 0 && int.TryParse(raw[..hashIdx], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
            && idx >= 0 && idx < prefixes.Count)
        {
            return prefixes[idx] + raw[(hashIdx + 1)..];
        }
        return raw;
    }

    private static uint[] ReadBinaryUInt32Array(ReadOnlySpan<byte> data, uint offset)
    {
        if (offset == uint.MaxValue || offset < 4 || offset > data.Length)
        {
            return Array.Empty<uint>();
        }
        int byteLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice((int)offset - 4, 4));
        if (byteLen <= 0 || (byteLen & 3) != 0 || (long)offset + byteLen > data.Length)
        {
            return Array.Empty<uint>();
        }
        int count = byteLen / 4;
        var res = new uint[count];
        for (int i = 0; i < count; i++)
        {
            res[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)offset + i * 4, 4));
        }
        return res;
    }

    private static string? ReadBinaryCatalogString(ReadOnlySpan<byte> data, uint id, char sep) =>
        AddressablesCatalogDependencyResolver.ReadBinaryCatalogString(data, id, sep);
}
