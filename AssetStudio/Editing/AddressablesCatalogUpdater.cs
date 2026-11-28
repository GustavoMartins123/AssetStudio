#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AssetStudio.Editing;

public sealed record AddressablesCatalogUpdateResult(
    string OutputCatalogPath,
    string BackupCatalogPath,
    string CatalogFormat,
    int UpdatedEntryCount,
    uint NewCrc32,
    long NewBundleSize);

/// <summary>
/// Updates Addressables catalog.json and catalog.bin (v2 binary) bundle CRC32 and bundle size entries
/// for a repacked AssetBundle, writing a verified copy plus exact .bak backup.
/// </summary>
public static class AddressablesCatalogUpdater
{
    public static AddressablesCatalogUpdateResult UpdateCatalogForBundle(
        string sourceCatalogPath,
        string modifiedBundlePath,
        string outputCatalogPath,
        string? bundleNameMatch = null,
        uint? explicitCrc32 = null,
        long? explicitBundleSize = null)
    {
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
        if (File.Exists(outputCatalogPath))
        {
            throw new IOException($"Output catalog already exists: '{outputCatalogPath}'.");
        }

        string backupPath = outputCatalogPath + ".bak";
        if (File.Exists(backupPath))
        {
            throw new IOException($"Backup catalog already exists: '{backupPath}'.");
        }

        long newBundleSize = explicitBundleSize ?? new FileInfo(modifiedBundlePath).Length;
        uint newCrc32 = explicitCrc32 ?? UnityFsBundleRepacker.ComputeBundleUncompressedCrc32(modifiedBundlePath);
        string targetFileName = Path.GetFileName(modifiedBundlePath);
        string? matchToken = string.IsNullOrWhiteSpace(bundleNameMatch) ? null : bundleNameMatch.Trim();

        byte[] sourceBytes = File.ReadAllBytes(sourceCatalogPath);
        bool isBinary = sourceBytes.Length >= 4
            && BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(0, 4)) == AddressablesCatalogDependencyResolver.BinaryCatalogMagic;

        byte[] updatedBytes;
        int updatedCount;
        string format;

        if (isBinary)
        {
            format = "bin";
            updatedBytes = UpdateBinaryCatalogBytes(sourceBytes, targetFileName, matchToken, newCrc32, newBundleSize, out updatedCount);
        }
        else
        {
            format = "json";
            updatedBytes = UpdateJsonCatalogBytes(sourceBytes, targetFileName, matchToken, newCrc32, newBundleSize, out updatedCount);
        }

        if (updatedCount == 0)
        {
            throw new InvalidDataException($"No Addressables catalog entry matched bundle '{matchToken ?? targetFileName}'.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputCatalogPath)!);
        TextAssetEditor.WriteNewFile(backupPath, sourceBytes);
        try
        {
            TextAssetEditor.WriteNewFile(outputCatalogPath, updatedBytes);
            VerifyUpdatedCatalog(outputCatalogPath, isBinary, targetFileName, matchToken, newCrc32);
        }
        catch
        {
            try { if (File.Exists(outputCatalogPath)) File.Delete(outputCatalogPath); } catch { }
            try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }
            throw;
        }

        return new AddressablesCatalogUpdateResult(
            OutputCatalogPath: outputCatalogPath,
            BackupCatalogPath: backupPath,
            CatalogFormat: format,
            UpdatedEntryCount: updatedCount,
            NewCrc32: newCrc32,
            NewBundleSize: newBundleSize);
    }

    internal static byte[] UpdateJsonCatalogBytes(
        byte[] sourceBytes,
        string targetFileName,
        string? bundleNameMatch,
        uint newCrc32,
        long newBundleSize,
        out int updatedCount)
    {
        ReadOnlySpan<byte> jsonSpan = sourceBytes;
        if (jsonSpan.Length >= 3 && jsonSpan[0] == 0xEF && jsonSpan[1] == 0xBB && jsonSpan[2] == 0xBF)
        {
            jsonSpan = jsonSpan.Slice(3);
        }

        var rootNode = JsonNode.Parse(jsonSpan)?.AsObject()
            ?? throw new InvalidDataException("Catalog JSON root must be a JSON object.");

        var internalIds = ReadStringArray(rootNode["m_InternalIds"]);
        var prefixes = ReadStringArray(rootNode["m_InternalIdPrefixes"]);
        var expandedIds = new string[internalIds.Count];
        for (int i = 0; i < internalIds.Count; i++)
        {
            expandedIds[i] = ExpandInternalId(internalIds[i], prefixes);
        }

        byte[] entryBytes = Convert.FromBase64String(rootNode["m_EntryDataString"]?.GetValue<string>()
            ?? throw new InvalidDataException("Catalog JSON is missing m_EntryDataString."));
        byte[] extraBytes = Convert.FromBase64String(rootNode["m_ExtraDataString"]?.GetValue<string>()
            ?? throw new InvalidDataException("Catalog JSON is missing m_ExtraDataString."));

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

        // Map old dataIndex -> new dataIndex when entries share extra data records,
        // while rewriting matching bundle entries with updated m_Crc and m_BundleSize.
        var remappedUnchanged = new Dictionary<int, int>();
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
                string rewrittenJson = RewriteBundleOptionsJson(decodedJson, newCrc32, newBundleSize);
                int newDataIdx = checked((int)newExtraMs.Position);
                WriteRewrittenExtraRecord(newExtraMs, extraBytes, dataIdx, objType, jsonBytesOffset, rewrittenJson);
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

        string outputJson = rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(outputJson);
    }

    internal static byte[] UpdateBinaryCatalogBytes(
        byte[] sourceBytes,
        string targetFileName,
        string? bundleNameMatch,
        uint newCrc32,
        long newBundleSize,
        out int updatedCount)
    {
        if (sourceBytes.Length < 32
            || BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(0, 4)) != AddressablesCatalogDependencyResolver.BinaryCatalogMagic)
        {
            throw new InvalidDataException("Invalid binary Addressables catalog header.");
        }

        if (newBundleSize < 0 || newBundleSize > uint.MaxValue)
        {
            throw new NotSupportedException($"Binary catalog.bin bundleSize must fit in UInt32 (got {newBundleSize}).");
        }

        uint keysOffset = BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(8, 4));
        if (keysOffset == uint.MaxValue || keysOffset < 4 || keysOffset > sourceBytes.Length)
        {
            throw new InvalidDataException("Invalid binary catalog keys offset.");
        }

        int keysByteSize = BinaryPrimitives.ReadInt32LittleEndian(sourceBytes.AsSpan((int)keysOffset - 4, 4));
        if (keysByteSize < 0 || (long)keysOffset + keysByteSize > sourceBytes.Length || (keysByteSize % 8) != 0)
        {
            throw new InvalidDataException("Invalid binary catalog keys table size.");
        }

        byte[] output = (byte[])sourceBytes.Clone();
        var data = sourceBytes.AsSpan();
        int keyCount = keysByteSize / 8;

        var seenLocs = new HashSet<uint>();
        var queue = new Queue<uint>();
        for (int k = 0; k < keyCount; k++)
        {
            uint locSetOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)keysOffset + k * 8 + 4, 4));
            foreach (var locOff in ReadBinaryUInt32Array(data, locSetOff))
            {
                if (locOff != uint.MaxValue && (long)locOff + 28 <= data.Length && seenLocs.Add(locOff))
                {
                    queue.Enqueue(locOff);
                }
            }
        }

        while (queue.Count > 0)
        {
            uint locOff = queue.Dequeue();
            uint depSetOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 12, 4));
            foreach (var depOff in ReadBinaryUInt32Array(data, depSetOff))
            {
                if (depOff != uint.MaxValue && (long)depOff + 28 <= data.Length && seenLocs.Add(depOff))
                {
                    queue.Enqueue(depOff);
                }
            }
        }

        var patchedObjectOffsets = new HashSet<uint>();
        updatedCount = 0;

        foreach (var locOff in seenLocs)
        {
            uint primaryKeyOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff, 4));
            uint internalIdOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 4, 4));
            uint extraDataOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)locOff + 20, 4));

            if (extraDataOff == uint.MaxValue || (long)extraDataOff + 8 > data.Length)
            {
                continue;
            }

            uint objectId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)extraDataOff + 4, 4));
            if (objectId == uint.MaxValue || (long)objectId + 20 > data.Length)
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
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan((int)objectId + 8, 4), newCrc32);
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan((int)objectId + 12, 4), checked((uint)newBundleSize));
                updatedCount++;
            }
        }

        return output;
    }

    private static void VerifyUpdatedCatalog(
        string outputCatalogPath,
        bool isBinary,
        string targetFileName,
        string? bundleNameMatch,
        uint expectedCrc32)
    {
        bool parsedOk = isBinary
            ? AddressablesCatalogDependencyResolver.TryParseBinaryCatalog(outputCatalogPath, out var catalog)
            : AddressablesCatalogDependencyResolver.TryParseJsonCatalog(outputCatalogPath, out catalog);

        if (!parsedOk || catalog == null)
        {
            throw new InvalidDataException("Updated Addressables catalog failed read-back parsing verification.");
        }

        string expectedCrcStr = expectedCrc32.ToString(CultureInfo.InvariantCulture);
        bool foundMatch = catalog.Bundles.Any(b =>
            (MatchesBundleIdentifier(b.InternalId, targetFileName, bundleNameMatch)
                || MatchesBundleIdentifier(b.BundleName, targetFileName, bundleNameMatch)
                || MatchesBundleIdentifier(b.BundleFileName, targetFileName, bundleNameMatch))
            && string.Equals(b.Crc, expectedCrcStr, StringComparison.Ordinal));

        if (!foundMatch)
        {
            throw new InvalidDataException($"Updated catalog verification failed: expected CRC {expectedCrcStr} for '{bundleNameMatch ?? targetFileName}'.");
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
            using var doc = JsonDocument.Parse(json);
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

    private static string RewriteBundleOptionsJson(string json, uint newCrc32, long newBundleSize)
    {
        var obj = JsonNode.Parse(json)?.AsObject()
            ?? throw new InvalidDataException("Expected JSON object in Addressables extra bundle options.");
        obj["m_Crc"] = newCrc32;
        obj["m_BundleSize"] = newBundleSize;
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
            if (pos + 4 > data.Length) return false;
            jsonBytesLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (jsonBytesLen < 0 || pos + jsonBytesLen > data.Length) return false;
            jsonBytesOffset = pos;
            recordLength = (pos + jsonBytesLen) - offset;
            return true;
        }

        if (objType == 7) // JsonObject: byte asmLen + asm + byte clsLen + cls + int32 utf16ByteLen + utf16Json
        {
            if (pos >= data.Length) return false;
            byte asmLen = data[pos++];
            if (pos + asmLen >= data.Length) return false;
            pos += asmLen;
            byte clsLen = data[pos++];
            if (pos + clsLen + 4 > data.Length) return false;
            pos += clsLen;
            jsonBytesLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (jsonBytesLen < 0 || pos + jsonBytesLen > data.Length) return false;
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
            // Copy [objType, asmLen, asm, clsLen, cls] header verbatim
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

    private static string? ReadBinaryCatalogString(ReadOnlySpan<byte> data, uint id, char sep)
    {
        const uint kUnicodeFlag = 0x80000000u;
        const uint kDynamicStringFlag = 0x40000000u;
        const uint kOffsetMask = 0x3FFFFFFFu;

        if (id == uint.MaxValue) return null;
        if ((id & kDynamicStringFlag) != 0)
        {
            var parts = new List<string>();
            uint cur = id;
            int guard = 0;
            while (cur != uint.MaxValue && guard++ < 64)
            {
                uint off = cur & kOffsetMask;
                if ((long)off + 8 > data.Length) break;
                uint partId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)off, 4));
                uint nextId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)off + 4, 4));
                string? part = ReadBinaryCatalogString(data, partId, sep);
                if (part != null) parts.Add(part);
                cur = nextId;
            }
            parts.Reverse();
            return sep == '\0' ? string.Concat(parts) : string.Join(sep, parts);
        }

        bool isUnicode = (id & kUnicodeFlag) != 0;
        uint strOff = id & kOffsetMask;
        if (strOff < 4 || strOff > data.Length) return null;
        int len = BinaryPrimitives.ReadInt32LittleEndian(data.Slice((int)strOff - 4, 4));
        if (len < 0 || (long)strOff + len > data.Length) return null;
        return isUnicode
            ? Encoding.Unicode.GetString(data.Slice((int)strOff, len))
            : Encoding.ASCII.GetString(data.Slice((int)strOff, len));
    }
}
