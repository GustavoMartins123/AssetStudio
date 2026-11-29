#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.Editing;

public sealed record MaterialTexturePatch(
    string PropertyName,
    int? FileId = null,
    long? PathId = null,
    Vector2? Scale = null,
    Vector2? Offset = null);

public sealed record MaterialEditSpec
{
    public IReadOnlyDictionary<string, Color>? Colors { get; init; }
    public IReadOnlyDictionary<string, float>? Floats { get; init; }
    public IReadOnlyDictionary<string, int>? Ints { get; init; }
    public IReadOnlyList<MaterialTexturePatch>? Textures { get; init; }
    public IReadOnlyList<string>? RemoveProperties { get; init; }
    public (int FileId, long PathId)? ShaderPPtr { get; init; }
    public int? CustomRenderQueue { get; init; }
    public bool? EnableInstancingVariants { get; init; }
    public bool? DoubleSidedGI { get; init; }
    public IReadOnlyList<string>? AddValidKeywords { get; init; }
    public IReadOnlyList<string>? RemoveValidKeywords { get; init; }
}

public sealed record MaterialEditResult(
    string OutputFilePath,
    long PathId,
    int PatchedPropertyCount,
    UnityFsRepackResult? BundleRepackResult = null);

/// <summary>
/// Verified Unity <see cref="Material"/> property, texture-PPtr, keyword, shader, and render-state
/// editor for standalone SerializedFiles (formats 22/23) and UnityFS bundles (None/LZ4/LZ4HC),
/// supporting both TypeTree-driven (preserving Material Variants and trailing fields) and stripped
/// binary Unity 2019–7000 layouts with full read-back verification.
/// </summary>
public static class MaterialEditor
{
    public static MaterialEditResult WriteStandaloneEditedCopy(
        string sourcePath,
        long pathId,
        MaterialEditSpec spec,
        string outputPath)
    {
        ValidateSpec(spec);
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source path is required.", nameof(sourcePath));
        }
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }

        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }

        byte[] original = ReadBoundedFile(sourcePath);
        byte[] edited = PatchSerializedFileBytes(original, pathId, spec, out int patchedCount);
        TextAssetEditor.WriteNewFile(outputPath, edited);

        return new MaterialEditResult(outputPath, pathId, patchedCount);
    }

    public static MaterialEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        MaterialEditSpec spec,
        string outputBundlePath,
        UnityFsCompressionMode compression = UnityFsCompressionMode.Lz4HC)
    {
        ValidateSpec(spec);
        if (string.IsNullOrWhiteSpace(sourceBundlePath))
        {
            throw new ArgumentException("Source bundle path is required.", nameof(sourceBundlePath));
        }
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            throw new ArgumentException("Serialized entry name is required.", nameof(serializedEntryName));
        }
        if (string.IsNullOrWhiteSpace(outputBundlePath))
        {
            throw new ArgumentException("Output bundle path is required.", nameof(outputBundlePath));
        }

        outputBundlePath = Path.GetFullPath(outputBundlePath);
        int patchedCount = 0;

        var repack = UnityFsBundleRepacker.RepackBundle(
            sourceBundlePath,
            outputBundlePath,
            (bundle, payload) =>
            {
                var target = bundle.DirectoryNodes.SingleOrDefault(n => n.path == serializedEntryName)
                    ?? throw new InvalidDataException($"No UnityFS entry named '{serializedEntryName}'.");
                if ((target.flags & 4) == 0)
                {
                    throw new InvalidDataException("The selected entry is not marked as serialized.");
                }

                byte[] serializedBytes = payload.Slice(checked((int)target.offset), checked((int)target.size)).ToArray();
                byte[] editedSerialized = PatchSerializedFileBytes(serializedBytes, pathId, spec, out patchedCount);
                return new[] { new UnityFsEntryMutation(serializedEntryName, editedSerialized) };
            },
            compression);

        return new MaterialEditResult(outputBundlePath, pathId, patchedCount, repack);
    }

    internal static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        MaterialEditSpec spec)
    {
        return PatchSerializedFileBytes(originalSerializedBytes, pathId, spec, out _);
    }

    private static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        MaterialEditSpec spec,
        out int patchedCount)
    {
        ValidateSpec(spec);
        var state = new EditTrackingState();

        byte[] edited = SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            ClassIDType.Material,
            ctx =>
            {
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;
                return hasTypeTree
                    ? RewriteMaterialByTypeTree(ctx, typeTree!, spec, state)
                    : RewriteMaterialBinary(ctx, spec, state);
            },
            verifyEditedObject: (verifiedCtx, _) => VerifyEditedMaterial(verifiedCtx, spec, state));

        patchedCount = state.PatchedCount;
        return edited;
    }

    private readonly record struct ResolvedTexEnv(int FileId, long PathId, Vector2 Scale, Vector2 Offset);

    private sealed class EditTrackingState
    {
        public int PatchedCount;
        public Dictionary<string, ResolvedTexEnv> ExpectedTextures { get; } = new(StringComparer.Ordinal);
        public List<string>? ExpectedValidKeywords { get; set; }
    }

    private sealed class TexEnvEntry
    {
        public string Key { get; }
        public int FileId { get; set; }
        public long PathId { get; set; }
        public Vector2 Scale { get; set; }
        public Vector2 Offset { get; set; }
        public byte[]? RawValueBytes { get; set; }

        public TexEnvEntry(string key, int fileId, long pathId, Vector2 scale, Vector2 offset, byte[]? rawValueBytes)
        {
            Key = key;
            FileId = fileId;
            PathId = pathId;
            Scale = scale;
            Offset = offset;
            RawValueBytes = rawValueBytes;
        }
    }

    private static byte[] RewriteMaterialByTypeTree(
        SerializedObjectContext ctx,
        TypeTree typeTree,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);

        using var inMs = new MemoryStream(ctx.FileBytes, writable: false);
        using var inFr = FileReader.OpenPlain("material.assets", inMs);
        inFr.Endian = EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, ctx.SerializedFile, ctx.TargetInfo);
        reader.Reset();

        using var outMs = new MemoryStream(checked((int)ctx.TargetInfo.byteSize) + 256);
        long objStart = ctx.TargetInfo.byteStart;

        bool editKeywords = (spec.AddValidKeywords is { Count: > 0 }) || (spec.RemoveValidKeywords is { Count: > 0 });
        bool editSavedProperties =
            (spec.Colors is { Count: > 0 })
            || (spec.Floats is { Count: > 0 })
            || (spec.Ints is { Count: > 0 })
            || (spec.Textures is { Count: > 0 })
            || (spec.RemoveProperties is { Count: > 0 });

        bool sawShader = false;
        bool sawKeywords = false;
        bool sawEnableInstancing = false;
        bool sawDoubleSidedGi = false;
        bool sawCustomRenderQueue = false;
        bool sawSavedProperties = false;

        for (int i = 1; i < nodes.Count; i++)
        {
            var node = nodes[i];
            long fieldStart = reader.Position;

            switch (node.m_Name)
            {
                case "m_Shader" when spec.ShaderPPtr.HasValue:
                    sawShader = true;
                    RewritePPtrByTypeTree(nodes, nextSibling, reader, ctx.FileBytes, ref i, outMs, spec.ShaderPPtr.Value.FileId, spec.ShaderPPtr.Value.PathId);
                    state.PatchedCount++;
                    break;

                case "m_ValidKeywords" when editKeywords:
                    sawKeywords = true;
                    RewriteValidKeywordsArrayByTypeTree(nodes, nextSibling, reader, ref i, outMs, spec, state);
                    break;

                case "m_ShaderKeywords" when editKeywords && node.m_Type == "string":
                    sawKeywords = true;
                    RewriteShaderKeywordsStringByTypeTree(nodes, nextSibling, reader, ref i, outMs, spec, state);
                    break;

                case "m_EnableInstancingVariants" when spec.EnableInstancingVariants.HasValue:
                    sawEnableInstancing = true;
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(spec.EnableInstancingVariants.Value ? (byte)1 : (byte)0);
                    AlignOutputIfNeeded(outMs, node);
                    state.PatchedCount++;
                    break;

                case "m_DoubleSidedGI" when spec.DoubleSidedGI.HasValue:
                    sawDoubleSidedGi = true;
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(spec.DoubleSidedGI.Value ? (byte)1 : (byte)0);
                    AlignOutputIfNeeded(outMs, node);
                    state.PatchedCount++;
                    break;

                case "m_CustomRenderQueue" when spec.CustomRenderQueue.HasValue:
                    sawCustomRenderQueue = true;
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, spec.CustomRenderQueue.Value);
                    AlignOutputIfNeeded(outMs, node);
                    state.PatchedCount++;
                    break;

                case "m_SavedProperties" when editSavedProperties:
                    sawSavedProperties = true;
                    RewriteSavedPropertiesByTypeTree(nodes, nextSibling, reader, ctx.FileBytes, ref i, outMs, spec, state);
                    break;

                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    long fieldEnd = reader.Position;
                    outMs.Write(ctx.FileBytes, checked((int)fieldStart), checked((int)(fieldEnd - fieldStart)));
                    break;
            }
        }

        if (reader.Position != objStart + ctx.TargetInfo.byteSize)
        {
            throw new InvalidDataException($"Material TypeTree consumed {reader.Position - objStart} of {ctx.TargetInfo.byteSize} bytes.");
        }

        if (spec.ShaderPPtr.HasValue && !sawShader)
        {
            throw new InvalidDataException("Material TypeTree does not contain 'm_Shader'.");
        }
        if (editKeywords && !sawKeywords)
        {
            throw new InvalidDataException("Material TypeTree does not contain 'm_ValidKeywords' or 'm_ShaderKeywords'.");
        }
        if (spec.EnableInstancingVariants.HasValue && !sawEnableInstancing)
        {
            throw new NotSupportedException("Material TypeTree does not contain 'm_EnableInstancingVariants'.");
        }
        if (spec.DoubleSidedGI.HasValue && !sawDoubleSidedGi)
        {
            throw new NotSupportedException("Material TypeTree does not contain 'm_DoubleSidedGI'.");
        }
        if (spec.CustomRenderQueue.HasValue && !sawCustomRenderQueue)
        {
            throw new InvalidDataException("Material TypeTree does not contain 'm_CustomRenderQueue'.");
        }
        if (editSavedProperties && !sawSavedProperties)
        {
            throw new InvalidDataException("Material TypeTree does not contain 'm_SavedProperties'.");
        }

        return outMs.ToArray();
    }

    private static void RewritePPtrByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        byte[] sourceBytes,
        ref int nodeIndex,
        MemoryStream outMs,
        int fileId,
        long pathId)
    {
        if (!TypeTreeHelper.IsClassNode(nodes, nodeIndex))
        {
            throw new InvalidDataException($"Expected class TypeTree node for '{nodes[nodeIndex].m_Name}'.");
        }

        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];
        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "m_FileID":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    WriteInt32LE(outMs, fileId);
                    AlignOutputIfNeeded(outMs, child);
                    break;

                case "m_PathID":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    if (Is64BitIntType(child.m_Type))
                    {
                        WriteInt64LE(outMs, pathId);
                    }
                    else
                    {
                        WriteInt32LE(outMs, checked((int)pathId));
                    }
                    AlignOutputIfNeeded(outMs, child);
                    break;

                default:
                    {
                        long startPos = reader.Position;
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                        outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
                        break;
                    }
            }
        }

        if ((root.m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            AlignStream4(outMs);
        }

        nodeIndex = end - 1;
    }

    private static void RewriteValidKeywordsArrayByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        MemoryStream outMs,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];
        if (nodeIndex + 1 >= end || nodes[nodeIndex + 1].m_Type != "Array")
        {
            throw new InvalidDataException("Invalid 'm_ValidKeywords' Array TypeTree layout.");
        }

        var arrayNode = nodes[nodeIndex + 1];
        bool align = (root.m_MetaFlag & 0x4000) != 0 || (arrayNode.m_MetaFlag & 0x4000) != 0;
        int elemIndex = nodeIndex + 3;
        if (elemIndex >= end || nodes[elemIndex].m_Type != "string")
        {
            throw new InvalidDataException("Invalid 'm_ValidKeywords' element TypeTree layout.");
        }

        int count = reader.ReadInt32();
        reader.CheckArrayLength(count);
        var existing = new List<string>(count);
        for (int k = 0; k < count; k++)
        {
            int tmp = elemIndex;
            if (!TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref tmp, out string kw, depth: 2))
            {
                throw new InvalidDataException("Failed to read 'm_ValidKeywords' string element.");
            }
            existing.Add(kw);
        }
        if (align)
        {
            reader.AlignStream();
        }

        var updated = ApplyKeywordEdits(existing, spec, state);
        WriteInt32LE(outMs, updated.Count);
        foreach (var kw in updated)
        {
            WriteAlignedStringLE(outMs, kw);
        }
        if (align)
        {
            AlignStream4(outMs);
        }

        nodeIndex = end - 1;
    }

    private static void RewriteShaderKeywordsStringByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        MemoryStream outMs,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        var node = nodes[nodeIndex];
        if (!TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref nodeIndex, out string rawKeywords, depth: 1))
        {
            throw new InvalidDataException("Invalid Material 'm_ShaderKeywords' node.");
        }

        var existing = SplitShaderKeywords(rawKeywords);
        var updated = ApplyKeywordEdits(existing, spec, state);
        string joined = string.Join(" ", updated);
        WriteAlignedStringLE(outMs, joined);
        AlignOutputIfNeeded(outMs, node);
    }

    private static void RewriteSavedPropertiesByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        byte[] sourceBytes,
        ref int nodeIndex,
        MemoryStream outMs,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        if (!TypeTreeHelper.IsClassNode(nodes, nodeIndex))
        {
            throw new InvalidDataException("Invalid Material 'm_SavedProperties' TypeTree node.");
        }

        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];
        bool hasRemovals = spec.RemoveProperties is { Count: > 0 };
        bool editTextures = hasRemovals || (spec.Textures is { Count: > 0 });
        bool editInts = hasRemovals || (spec.Ints is { Count: > 0 });
        bool editFloats = hasRemovals || (spec.Floats is { Count: > 0 });
        bool editColors = hasRemovals || (spec.Colors is { Count: > 0 });

        bool sawTexEnvs = false;
        bool sawInts = false;
        bool sawFloats = false;
        bool sawColors = false;

        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            long childStart = reader.Position;

            switch (child.m_Name)
            {
                case "m_TexEnvs" when editTextures:
                    sawTexEnvs = true;
                    RewriteTexEnvsMapByTypeTree(nodes, nextSibling, reader, sourceBytes, ref c, outMs, spec, state);
                    break;

                case "m_Ints" when editInts:
                    sawInts = true;
                    RewriteIntMapByTypeTree(nodes, nextSibling, reader, ref c, outMs, spec, state);
                    break;

                case "m_Floats" when editFloats:
                    sawFloats = true;
                    RewriteFloatMapByTypeTree(nodes, nextSibling, reader, ref c, outMs, spec, state);
                    break;

                case "m_Colors" when editColors:
                    sawColors = true;
                    RewriteColorMapByTypeTree(nodes, nextSibling, reader, ref c, outMs, spec, state);
                    break;

                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    outMs.Write(sourceBytes, checked((int)childStart), checked((int)(reader.Position - childStart)));
                    break;
            }
        }

        if ((root.m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            AlignStream4(outMs);
        }

        nodeIndex = end - 1;

        if (spec.Textures is { Count: > 0 } && !sawTexEnvs)
        {
            throw new InvalidDataException("Material 'm_SavedProperties' TypeTree does not contain 'm_TexEnvs'.");
        }
        if (spec.Ints is { Count: > 0 } && !sawInts)
        {
            throw new NotSupportedException("Material 'm_SavedProperties.m_Ints' requires Unity 2021.1 or newer.");
        }
        if (spec.Floats is { Count: > 0 } && !sawFloats)
        {
            throw new InvalidDataException("Material 'm_SavedProperties' TypeTree does not contain 'm_Floats'.");
        }
        if (spec.Colors is { Count: > 0 } && !sawColors)
        {
            throw new InvalidDataException("Material 'm_SavedProperties' TypeTree does not contain 'm_Colors'.");
        }
    }

    private static void RewriteTexEnvsMapByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        byte[] sourceBytes,
        ref int mapIndex,
        MemoryStream outMs,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        BeginMapTypeTree(nodes, nextSibling, reader, mapIndex, out int size, out int firstIndex, out int secondIndex, out bool mapAlign, out bool pairAlign, out int mapEnd);
        if (firstIndex >= mapEnd || secondIndex >= mapEnd || !TypeTreeHelper.IsClassNode(nodes, secondIndex))
        {
            throw new InvalidDataException("Invalid 'm_TexEnvs' map TypeTree layout.");
        }

        var entries = new List<TexEnvEntry>(size);
        for (int j = 0; j < size; j++)
        {
            int kIdx = firstIndex;
            if (!TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref kIdx, out string key, depth: 3))
            {
                throw new InvalidDataException("Invalid 'm_TexEnvs' map key node.");
            }

            long valStart = reader.Position;
            int vIdx = secondIndex;
            ReadUnityTexEnvFromTypeTree(nodes, nextSibling, reader, ref vIdx, out int fileId, out long pathId, out Vector2 scale, out Vector2 offset);
            long valEnd = reader.Position;
            byte[] rawValue = sourceBytes.AsSpan(checked((int)valStart), checked((int)(valEnd - valStart))).ToArray();

            if (pairAlign)
            {
                reader.AlignStream();
            }

            entries.Add(new TexEnvEntry(key, fileId, pathId, scale, offset, rawValue));
        }

        if (mapAlign)
        {
            reader.AlignStream();
        }

        ApplyTextureEdits(entries, spec, state);

        WriteInt32LE(outMs, entries.Count);
        foreach (var entry in entries)
        {
            WriteAlignedStringLE(outMs, entry.Key);
            AlignOutputIfNeeded(outMs, nodes[firstIndex]);
            if (entry.RawValueBytes != null)
            {
                outMs.Write(entry.RawValueBytes);
            }
            else
            {
                WriteUnityTexEnvFromSchema(nodes, nextSibling, secondIndex, outMs, entry);
            }
            if (pairAlign)
            {
                AlignStream4(outMs);
            }
        }

        if (mapAlign)
        {
            AlignStream4(outMs);
        }

        mapIndex = mapEnd - 1;
    }

    private static void RewriteIntMapByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int mapIndex,
        MemoryStream outMs,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        BeginMapTypeTree(nodes, nextSibling, reader, mapIndex, out int size, out int firstIndex, out int secondIndex, out bool mapAlign, out bool pairAlign, out int mapEnd);
        if (firstIndex >= mapEnd || secondIndex >= mapEnd)
        {
            throw new InvalidDataException("Invalid 'm_Ints' map TypeTree layout.");
        }

        var entries = new List<KeyValuePair<string, int>>(size);
        for (int j = 0; j < size; j++)
        {
            int kIdx = firstIndex;
            if (!TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref kIdx, out string key, depth: 3))
            {
                throw new InvalidDataException("Invalid 'm_Ints' map key node.");
            }
            int vIdx = secondIndex;
            if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref vIdx, out int val, depth: 3))
            {
                throw new InvalidDataException("Invalid 'm_Ints' map value node.");
            }
            if (pairAlign)
            {
                reader.AlignStream();
            }
            entries.Add(new KeyValuePair<string, int>(key, val));
        }

        if (mapAlign)
        {
            reader.AlignStream();
        }

        ApplyScalarMapEdits(entries, spec.RemoveProperties, spec.Ints, state);

        WriteInt32LE(outMs, entries.Count);
        var valNode = nodes[secondIndex];
        foreach (var kv in entries)
        {
            WriteAlignedStringLE(outMs, kv.Key);
            AlignOutputIfNeeded(outMs, nodes[firstIndex]);
            WriteInt32LE(outMs, kv.Value);
            AlignOutputIfNeeded(outMs, valNode);
            if (pairAlign)
            {
                AlignStream4(outMs);
            }
        }

        if (mapAlign)
        {
            AlignStream4(outMs);
        }

        mapIndex = mapEnd - 1;
    }

    private static void RewriteFloatMapByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int mapIndex,
        MemoryStream outMs,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        BeginMapTypeTree(nodes, nextSibling, reader, mapIndex, out int size, out int firstIndex, out int secondIndex, out bool mapAlign, out bool pairAlign, out int mapEnd);
        if (firstIndex >= mapEnd || secondIndex >= mapEnd)
        {
            throw new InvalidDataException("Invalid 'm_Floats' map TypeTree layout.");
        }

        var entries = new List<KeyValuePair<string, float>>(size);
        for (int j = 0; j < size; j++)
        {
            int kIdx = firstIndex;
            if (!TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref kIdx, out string key, depth: 3))
            {
                throw new InvalidDataException("Invalid 'm_Floats' map key node.");
            }
            int vIdx = secondIndex;
            if (!TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref vIdx, out float val, depth: 3))
            {
                throw new InvalidDataException("Invalid 'm_Floats' map value node.");
            }
            if (pairAlign)
            {
                reader.AlignStream();
            }
            entries.Add(new KeyValuePair<string, float>(key, val));
        }

        if (mapAlign)
        {
            reader.AlignStream();
        }

        ApplyScalarMapEdits(entries, spec.RemoveProperties, spec.Floats, state);

        WriteInt32LE(outMs, entries.Count);
        var valNode = nodes[secondIndex];
        foreach (var kv in entries)
        {
            WriteAlignedStringLE(outMs, kv.Key);
            AlignOutputIfNeeded(outMs, nodes[firstIndex]);
            WriteFloatLE(outMs, kv.Value);
            AlignOutputIfNeeded(outMs, valNode);
            if (pairAlign)
            {
                AlignStream4(outMs);
            }
        }

        if (mapAlign)
        {
            AlignStream4(outMs);
        }

        mapIndex = mapEnd - 1;
    }

    private static void RewriteColorMapByTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int mapIndex,
        MemoryStream outMs,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        BeginMapTypeTree(nodes, nextSibling, reader, mapIndex, out int size, out int firstIndex, out int secondIndex, out bool mapAlign, out bool pairAlign, out int mapEnd);
        if (firstIndex >= mapEnd || secondIndex >= mapEnd || !TypeTreeHelper.IsClassNode(nodes, secondIndex))
        {
            throw new InvalidDataException("Invalid 'm_Colors' map TypeTree layout.");
        }

        var entries = new List<KeyValuePair<string, Color>>(size);
        for (int j = 0; j < size; j++)
        {
            int kIdx = firstIndex;
            if (!TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref kIdx, out string key, depth: 3))
            {
                throw new InvalidDataException("Invalid 'm_Colors' map key node.");
            }
            int vIdx = secondIndex;
            Color color = ReadColorFromTypeTree(nodes, nextSibling, reader, ref vIdx);
            if (pairAlign)
            {
                reader.AlignStream();
            }
            entries.Add(new KeyValuePair<string, Color>(key, color));
        }

        if (mapAlign)
        {
            reader.AlignStream();
        }

        ApplyScalarMapEdits(entries, spec.RemoveProperties, spec.Colors, state);

        WriteInt32LE(outMs, entries.Count);
        foreach (var kv in entries)
        {
            WriteAlignedStringLE(outMs, kv.Key);
            AlignOutputIfNeeded(outMs, nodes[firstIndex]);
            WriteColorFromSchema(nodes, nextSibling, secondIndex, outMs, kv.Value);
            if (pairAlign)
            {
                AlignStream4(outMs);
            }
        }

        if (mapAlign)
        {
            AlignStream4(outMs);
        }

        mapIndex = mapEnd - 1;
    }

    private static void BeginMapTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        int index,
        out int size,
        out int firstIndex,
        out int secondIndex,
        out bool mapAlign,
        out bool pairAlign,
        out int mapEnd)
    {
        if (nodes[index].m_Type != "map")
        {
            throw new InvalidDataException($"Expected 'map' TypeTree node for '{nodes[index].m_Name}', found '{nodes[index].m_Type}'.");
        }

        mapEnd = nextSibling[index];
        mapAlign = (nodes[index].m_MetaFlag & 0x4000) != 0
            || (index + 1 < mapEnd && (nodes[index + 1].m_MetaFlag & 0x4000) != 0);
        pairAlign = index + 3 < mapEnd && (nodes[index + 3].m_MetaFlag & 0x4000) != 0;
        firstIndex = index + 4;
        secondIndex = firstIndex < mapEnd ? nextSibling[firstIndex] : mapEnd;

        size = reader.ReadInt32();
        reader.CheckArrayLength(size);
    }

    private static void ReadUnityTexEnvFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int index,
        out int fileId,
        out long pathId,
        out Vector2 scale,
        out Vector2 offset)
    {
        bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
        int childStart = index + 1;
        int childEnd = nextSibling[index];
        index = childEnd - 1;

        fileId = 0;
        pathId = 0;
        scale = new Vector2(1f, 1f);
        offset = Vector2.Zero;

        for (int j = childStart; j < childEnd; j++)
        {
            switch (nodes[j].m_Name)
            {
                case "m_Texture":
                    ReadPPtrFromTypeTree(nodes, nextSibling, reader, ref j, out fileId, out pathId, depth: 4);
                    break;
                case "m_Scale":
                    scale = ReadVector2FromTypeTree(nodes, nextSibling, reader, ref j, depth: 4);
                    break;
                case "m_Offset":
                    offset = ReadVector2FromTypeTree(nodes, nextSibling, reader, ref j, depth: 4);
                    break;
                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 4);
                    break;
            }
        }

        if (align)
        {
            reader.AlignStream();
        }
    }

    private static void ReadPPtrFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int index,
        out int fileId,
        out long pathId,
        int depth)
    {
        if (!TypeTreeHelper.IsClassNode(nodes, index))
        {
            throw new InvalidDataException($"Invalid PPtr TypeTree node '{nodes[index].m_Name}'.");
        }

        bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
        int childStart = index + 1;
        int childEnd = nextSibling[index];
        index = childEnd - 1;

        fileId = 0;
        pathId = 0;
        for (int j = childStart; j < childEnd; j++)
        {
            switch (nodes[j].m_Name)
            {
                case "m_FileID":
                    if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out fileId, depth + 1))
                        throw new InvalidDataException("Invalid PPtr.m_FileID node.");
                    break;
                case "m_PathID":
                    if (!TypeTreeHelper.TryReadInt64(nodes, nextSibling, reader, ref j, out pathId, depth + 1))
                        throw new InvalidDataException("Invalid PPtr.m_PathID node.");
                    break;
                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                    break;
            }
        }

        if (align)
        {
            reader.AlignStream();
        }
    }

    private static Vector2 ReadVector2FromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int index,
        int depth)
    {
        if (!TypeTreeHelper.IsClassNode(nodes, index))
        {
            throw new InvalidDataException($"Invalid Vector2 TypeTree node '{nodes[index].m_Name}'.");
        }

        bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
        int childStart = index + 1;
        int childEnd = nextSibling[index];
        index = childEnd - 1;

        float x = 0f, y = 0f;
        for (int j = childStart; j < childEnd; j++)
        {
            switch (nodes[j].m_Name)
            {
                case "x":
                    if (!TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out x, depth + 1))
                        throw new InvalidDataException("Invalid Vector2.x node.");
                    break;
                case "y":
                    if (!TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out y, depth + 1))
                        throw new InvalidDataException("Invalid Vector2.y node.");
                    break;
                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                    break;
            }
        }

        if (align)
        {
            reader.AlignStream();
        }
        return new Vector2(x, y);
    }

    private static Color ReadColorFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int index)
    {
        bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
        int childStart = index + 1;
        int childEnd = nextSibling[index];
        index = childEnd - 1;

        float r = 0f, g = 0f, b = 0f, a = 0f;
        for (int j = childStart; j < childEnd; j++)
        {
            switch (nodes[j].m_Name)
            {
                case "r":
                    if (!TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out r, depth: 4))
                        throw new InvalidDataException("Invalid Color.r node.");
                    break;
                case "g":
                    if (!TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out g, depth: 4))
                        throw new InvalidDataException("Invalid Color.g node.");
                    break;
                case "b":
                    if (!TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out b, depth: 4))
                        throw new InvalidDataException("Invalid Color.b node.");
                    break;
                case "a":
                    if (!TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out a, depth: 4))
                        throw new InvalidDataException("Invalid Color.a node.");
                    break;
                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 4);
                    break;
            }
        }

        if (align)
        {
            reader.AlignStream();
        }
        return new Color(r, g, b, a);
    }

    private static void WriteUnityTexEnvFromSchema(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int texEnvIndex,
        MemoryStream outMs,
        TexEnvEntry entry)
    {
        var root = nodes[texEnvIndex];
        int end = nextSibling[texEnvIndex];
        for (int c = texEnvIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "m_Texture":
                    WritePPtrFromSchema(nodes, nextSibling, c, outMs, entry.FileId, entry.PathId);
                    c = nextSibling[c] - 1;
                    break;
                case "m_Scale":
                    WriteVector2FromSchema(nodes, nextSibling, c, outMs, entry.Scale);
                    c = nextSibling[c] - 1;
                    break;
                case "m_Offset":
                    WriteVector2FromSchema(nodes, nextSibling, c, outMs, entry.Offset);
                    c = nextSibling[c] - 1;
                    break;
                default:
                    throw new NotSupportedException($"Cannot synthesize unknown UnityTexEnv field '{child.m_Name}' ({child.m_Type}).");
            }
        }
        AlignOutputIfNeeded(outMs, root);
    }

    private static void WritePPtrFromSchema(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int pptrIndex,
        MemoryStream outMs,
        int fileId,
        long pathId)
    {
        var root = nodes[pptrIndex];
        int end = nextSibling[pptrIndex];
        for (int c = pptrIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "m_FileID":
                    WriteInt32LE(outMs, fileId);
                    AlignOutputIfNeeded(outMs, child);
                    c = nextSibling[c] - 1;
                    break;
                case "m_PathID":
                    if (Is64BitIntType(child.m_Type))
                    {
                        WriteInt64LE(outMs, pathId);
                    }
                    else
                    {
                        WriteInt32LE(outMs, checked((int)pathId));
                    }
                    AlignOutputIfNeeded(outMs, child);
                    c = nextSibling[c] - 1;
                    break;
                default:
                    throw new NotSupportedException($"Cannot synthesize unknown PPtr field '{child.m_Name}' ({child.m_Type}).");
            }
        }
        AlignOutputIfNeeded(outMs, root);
    }

    private static void WriteVector2FromSchema(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int vecIndex,
        MemoryStream outMs,
        Vector2 value)
    {
        var root = nodes[vecIndex];
        int end = nextSibling[vecIndex];
        for (int c = vecIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "x":
                    WriteFloatLE(outMs, value.X);
                    AlignOutputIfNeeded(outMs, child);
                    c = nextSibling[c] - 1;
                    break;
                case "y":
                    WriteFloatLE(outMs, value.Y);
                    AlignOutputIfNeeded(outMs, child);
                    c = nextSibling[c] - 1;
                    break;
                default:
                    throw new NotSupportedException($"Cannot synthesize unknown Vector2 field '{child.m_Name}' ({child.m_Type}).");
            }
        }
        AlignOutputIfNeeded(outMs, root);
    }

    private static void WriteColorFromSchema(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int colorIndex,
        MemoryStream outMs,
        Color value)
    {
        var root = nodes[colorIndex];
        int end = nextSibling[colorIndex];
        for (int c = colorIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "r":
                    WriteFloatLE(outMs, value.R);
                    AlignOutputIfNeeded(outMs, child);
                    c = nextSibling[c] - 1;
                    break;
                case "g":
                    WriteFloatLE(outMs, value.G);
                    AlignOutputIfNeeded(outMs, child);
                    c = nextSibling[c] - 1;
                    break;
                case "b":
                    WriteFloatLE(outMs, value.B);
                    AlignOutputIfNeeded(outMs, child);
                    c = nextSibling[c] - 1;
                    break;
                case "a":
                    WriteFloatLE(outMs, value.A);
                    AlignOutputIfNeeded(outMs, child);
                    c = nextSibling[c] - 1;
                    break;
                default:
                    throw new NotSupportedException($"Cannot synthesize unknown Color field '{child.m_Name}' ({child.m_Type}).");
            }
        }
        AlignOutputIfNeeded(outMs, root);
    }

    private static byte[] RewriteMaterialBinary(
        SerializedObjectContext ctx,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        var file = ctx.SerializedFile;
        var version = file.version;
        bool pathIdIs64 = file.header.m_Version >= SerializedFileFormatVersion.Unknown_14;
        byte[] objBytes = ctx.FileBytes.AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize)).ToArray();

        using var inMs = new MemoryStream(objBytes, writable: false);
        using var br = new BinaryReader(inMs, Encoding.UTF8, leaveOpen: true);
        using var outMs = new MemoryStream(objBytes.Length + 256);

        // 1) m_Name (aligned string)
        string name = ReadAlignedStringChecked(br, inMs, objBytes.Length);
        WriteAlignedStringLE(outMs, name);

        // 2) m_Shader (PPtr<Shader>)
        int origShaderFileId = br.ReadInt32();
        long origShaderPathId = pathIdIs64 ? br.ReadInt64() : br.ReadInt32();
        if (spec.ShaderPPtr.HasValue)
        {
            WriteInt32LE(outMs, spec.ShaderPPtr.Value.FileId);
            if (pathIdIs64) WriteInt64LE(outMs, spec.ShaderPPtr.Value.PathId);
            else WriteInt32LE(outMs, checked((int)spec.ShaderPPtr.Value.PathId));
            state.PatchedCount++;
        }
        else
        {
            WriteInt32LE(outMs, origShaderFileId);
            if (pathIdIs64) WriteInt64LE(outMs, origShaderPathId);
            else WriteInt32LE(outMs, checked((int)origShaderPathId));
        }

        // 3) Keywords
        bool editKeywords = (spec.AddValidKeywords is { Count: > 0 }) || (spec.RemoveValidKeywords is { Count: > 0 });
        if (version[0] > 2021 || (version[0] == 2021 && version[1] >= 3))
        {
            var validKeywords = ReadStringArrayChecked(br, inMs, objBytes.Length);
            var updatedValid = editKeywords ? ApplyKeywordEdits(validKeywords, spec, state) : validKeywords;
            WriteInt32LE(outMs, updatedValid.Count);
            foreach (var kw in updatedValid)
            {
                WriteAlignedStringLE(outMs, kw);
            }

            // Preserve m_InvalidKeywords verbatim
            var invalidKeywords = ReadStringArrayChecked(br, inMs, objBytes.Length);
            WriteInt32LE(outMs, invalidKeywords.Count);
            foreach (var kw in invalidKeywords)
            {
                WriteAlignedStringLE(outMs, kw);
            }
        }
        else if (version[0] >= 5)
        {
            string rawKeywords = ReadAlignedStringChecked(br, inMs, objBytes.Length);
            if (editKeywords)
            {
                var updated = ApplyKeywordEdits(SplitShaderKeywords(rawKeywords), spec, state);
                WriteAlignedStringLE(outMs, string.Join(" ", updated));
            }
            else
            {
                WriteAlignedStringLE(outMs, rawKeywords);
            }
        }
        else if (editKeywords)
        {
            throw new NotSupportedException($"Keyword editing is not supported for stripped Unity {file.unityVersion} Material layout.");
        }

        // 4) m_LightmapFlags (5.0+)
        if (version[0] >= 5)
        {
            WriteUInt32LE(outMs, br.ReadUInt32());
        }

        // 5) m_EnableInstancingVariants (5.6+) + m_DoubleSidedGI (2017+) + align4
        if (version[0] > 5 || (version[0] == 5 && version[1] >= 6))
        {
            byte origInstancing = br.ReadByte();
            if (spec.EnableInstancingVariants.HasValue)
            {
                outMs.WriteByte(spec.EnableInstancingVariants.Value ? (byte)1 : (byte)0);
                state.PatchedCount++;
            }
            else
            {
                outMs.WriteByte(origInstancing);
            }

            if (version[0] >= 2017)
            {
                byte origDoubleSided = br.ReadByte();
                if (spec.DoubleSidedGI.HasValue)
                {
                    outMs.WriteByte(spec.DoubleSidedGI.Value ? (byte)1 : (byte)0);
                    state.PatchedCount++;
                }
                else
                {
                    outMs.WriteByte(origDoubleSided);
                }
            }
            else if (spec.DoubleSidedGI.HasValue)
            {
                throw new NotSupportedException("Material 'm_DoubleSidedGI' requires Unity 2017.1 or newer.");
            }

            AlignReader4(inMs);
            AlignStream4(outMs);
        }
        else if (spec.EnableInstancingVariants.HasValue || spec.DoubleSidedGI.HasValue)
        {
            throw new NotSupportedException("Material instancing/GI flags require Unity 5.6 or newer.");
        }

        // 6) m_CustomRenderQueue (4.3+)
        if (version[0] > 4 || (version[0] == 4 && version[1] >= 3))
        {
            int origQueue = br.ReadInt32();
            if (spec.CustomRenderQueue.HasValue)
            {
                WriteInt32LE(outMs, spec.CustomRenderQueue.Value);
                state.PatchedCount++;
            }
            else
            {
                WriteInt32LE(outMs, origQueue);
            }
        }
        else if (spec.CustomRenderQueue.HasValue)
        {
            throw new NotSupportedException("Material 'm_CustomRenderQueue' requires Unity 4.3 or newer.");
        }

        // 7) stringTagMap (5.1+) — preserve verbatim
        if (version[0] > 5 || (version[0] == 5 && version[1] >= 1))
        {
            int tagCount = ReadCountChecked(br, inMs, objBytes.Length, minBytesPerElement: 8);
            WriteInt32LE(outMs, tagCount);
            for (int i = 0; i < tagCount; i++)
            {
                WriteAlignedStringLE(outMs, ReadAlignedStringChecked(br, inMs, objBytes.Length));
                WriteAlignedStringLE(outMs, ReadAlignedStringChecked(br, inMs, objBytes.Length));
            }
        }

        // 8) disabledShaderPasses (5.6+) — preserve verbatim
        if (version[0] > 5 || (version[0] == 5 && version[1] >= 6))
        {
            var disabledPasses = ReadStringArrayChecked(br, inMs, objBytes.Length);
            WriteInt32LE(outMs, disabledPasses.Count);
            foreach (var pass in disabledPasses)
            {
                WriteAlignedStringLE(outMs, pass);
            }
        }

        // 9) m_SavedProperties (UnityPropertySheet)
        // 9a) m_TexEnvs
        int texEnvCount = ReadCountChecked(br, inMs, objBytes.Length, minBytesPerElement: 20);
        var texEnvs = new List<TexEnvEntry>(texEnvCount);
        for (int i = 0; i < texEnvCount; i++)
        {
            string key = ReadAlignedStringChecked(br, inMs, objBytes.Length);
            int fileId = br.ReadInt32();
            long texPathId = pathIdIs64 ? br.ReadInt64() : br.ReadInt32();
            var scale = new Vector2(br.ReadSingle(), br.ReadSingle());
            var offset = new Vector2(br.ReadSingle(), br.ReadSingle());
            texEnvs.Add(new TexEnvEntry(key, fileId, texPathId, scale, offset, rawValueBytes: null));
        }

        ApplyTextureEdits(texEnvs, spec, state);
        WriteInt32LE(outMs, texEnvs.Count);
        foreach (var entry in texEnvs)
        {
            WriteAlignedStringLE(outMs, entry.Key);
            WriteInt32LE(outMs, entry.FileId);
            if (pathIdIs64) WriteInt64LE(outMs, entry.PathId);
            else WriteInt32LE(outMs, checked((int)entry.PathId));
            WriteFloatLE(outMs, entry.Scale.X);
            WriteFloatLE(outMs, entry.Scale.Y);
            WriteFloatLE(outMs, entry.Offset.X);
            WriteFloatLE(outMs, entry.Offset.Y);
        }

        // 9b) m_Ints (2021.1+)
        if (version[0] >= 2021)
        {
            int intsCount = ReadCountChecked(br, inMs, objBytes.Length, minBytesPerElement: 8);
            var ints = new List<KeyValuePair<string, int>>(intsCount);
            for (int i = 0; i < intsCount; i++)
            {
                string key = ReadAlignedStringChecked(br, inMs, objBytes.Length);
                int val = br.ReadInt32();
                ints.Add(new KeyValuePair<string, int>(key, val));
            }

            ApplyScalarMapEdits(ints, spec.RemoveProperties, spec.Ints, state);
            WriteInt32LE(outMs, ints.Count);
            foreach (var kv in ints)
            {
                WriteAlignedStringLE(outMs, kv.Key);
                WriteInt32LE(outMs, kv.Value);
            }
        }
        else if (spec.Ints is { Count: > 0 })
        {
            throw new NotSupportedException("Material 'm_SavedProperties.m_Ints' requires Unity 2021.1 or newer.");
        }

        // 9c) m_Floats
        int floatsCount = ReadCountChecked(br, inMs, objBytes.Length, minBytesPerElement: 8);
        var floats = new List<KeyValuePair<string, float>>(floatsCount);
        for (int i = 0; i < floatsCount; i++)
        {
            string key = ReadAlignedStringChecked(br, inMs, objBytes.Length);
            float val = br.ReadSingle();
            floats.Add(new KeyValuePair<string, float>(key, val));
        }

        ApplyScalarMapEdits(floats, spec.RemoveProperties, spec.Floats, state);
        WriteInt32LE(outMs, floats.Count);
        foreach (var kv in floats)
        {
            WriteAlignedStringLE(outMs, kv.Key);
            WriteFloatLE(outMs, kv.Value);
        }

        // 9d) m_Colors
        int colorsCount = ReadCountChecked(br, inMs, objBytes.Length, minBytesPerElement: 20);
        var colors = new List<KeyValuePair<string, Color>>(colorsCount);
        for (int i = 0; i < colorsCount; i++)
        {
            string key = ReadAlignedStringChecked(br, inMs, objBytes.Length);
            var col = new Color(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            colors.Add(new KeyValuePair<string, Color>(key, col));
        }

        ApplyScalarMapEdits(colors, spec.RemoveProperties, spec.Colors, state);
        WriteInt32LE(outMs, colors.Count);
        foreach (var kv in colors)
        {
            WriteAlignedStringLE(outMs, kv.Key);
            WriteFloatLE(outMs, kv.Value.R);
            WriteFloatLE(outMs, kv.Value.G);
            WriteFloatLE(outMs, kv.Value.B);
            WriteFloatLE(outMs, kv.Value.A);
        }

        // 10) m_BuildTextureStacks (2020.1+) — preserve verbatim
        if (version[0] >= 2020)
        {
            int stackCount = ReadCountChecked(br, inMs, objBytes.Length, minBytesPerElement: 8);
            WriteInt32LE(outMs, stackCount);
            for (int i = 0; i < stackCount; i++)
            {
                WriteAlignedStringLE(outMs, ReadAlignedStringChecked(br, inMs, objBytes.Length));
                WriteAlignedStringLE(outMs, ReadAlignedStringChecked(br, inMs, objBytes.Length));
            }
        }

        if (inMs.Position != objBytes.Length)
        {
            throw new InvalidDataException($"Unsupported Material binary tail ({objBytes.Length - inMs.Position} unconsumed bytes).");
        }

        return outMs.ToArray();
    }

    private static void ApplyTextureEdits(
        List<TexEnvEntry> entries,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        bool keepSorted = IsOrdinalSorted(entries, static e => e.Key);

        if (spec.RemoveProperties is { Count: > 0 })
        {
            var removeSet = new HashSet<string>(spec.RemoveProperties, StringComparer.Ordinal);
            int before = entries.Count;
            entries.RemoveAll(e => removeSet.Contains(e.Key));
            state.PatchedCount += before - entries.Count;
        }

        if (spec.Textures is { Count: > 0 })
        {
            foreach (var patch in spec.Textures)
            {
                int idx = entries.FindIndex(e => string.Equals(e.Key, patch.PropertyName, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    var existing = entries[idx];
                    existing.FileId = patch.FileId ?? existing.FileId;
                    existing.PathId = patch.PathId ?? existing.PathId;
                    existing.Scale = patch.Scale ?? existing.Scale;
                    existing.Offset = patch.Offset ?? existing.Offset;
                    existing.RawValueBytes = null;
                    state.ExpectedTextures[patch.PropertyName] = new ResolvedTexEnv(existing.FileId, existing.PathId, existing.Scale, existing.Offset);
                }
                else
                {
                    var added = new TexEnvEntry(
                        patch.PropertyName,
                        patch.FileId ?? 0,
                        patch.PathId ?? 0L,
                        patch.Scale ?? new Vector2(1f, 1f),
                        patch.Offset ?? Vector2.Zero,
                        rawValueBytes: null);
                    InsertItem(entries, added, static e => e.Key, keepSorted);
                    state.ExpectedTextures[patch.PropertyName] = new ResolvedTexEnv(added.FileId, added.PathId, added.Scale, added.Offset);
                }
                state.PatchedCount++;
            }
        }
    }

    private static void ApplyScalarMapEdits<T>(
        List<KeyValuePair<string, T>> entries,
        IReadOnlyList<string>? removeProperties,
        IReadOnlyDictionary<string, T>? updates,
        EditTrackingState state)
    {
        bool keepSorted = IsOrdinalSorted(entries, static e => e.Key);

        if (removeProperties is { Count: > 0 })
        {
            var removeSet = new HashSet<string>(removeProperties, StringComparer.Ordinal);
            int before = entries.Count;
            entries.RemoveAll(e => removeSet.Contains(e.Key));
            state.PatchedCount += before - entries.Count;
        }

        if (updates is { Count: > 0 })
        {
            foreach (var kv in updates)
            {
                int idx = entries.FindIndex(e => string.Equals(e.Key, kv.Key, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    entries[idx] = new KeyValuePair<string, T>(kv.Key, kv.Value);
                }
                else
                {
                    InsertItem(entries, new KeyValuePair<string, T>(kv.Key, kv.Value), static e => e.Key, keepSorted);
                }
                state.PatchedCount++;
            }
        }
    }

    private static List<string> ApplyKeywordEdits(
        IReadOnlyList<string> existing,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        var result = new List<string>(existing);

        if (spec.RemoveValidKeywords is { Count: > 0 })
        {
            var removeSet = new HashSet<string>(spec.RemoveValidKeywords, StringComparer.Ordinal);
            int before = result.Count;
            result.RemoveAll(k => removeSet.Contains(k));
            state.PatchedCount += before - result.Count;
        }

        if (spec.AddValidKeywords is { Count: > 0 })
        {
            var present = new HashSet<string>(result, StringComparer.Ordinal);
            foreach (var kw in spec.AddValidKeywords)
            {
                if (present.Add(kw))
                {
                    result.Add(kw);
                    state.PatchedCount++;
                }
            }
        }

        state.ExpectedValidKeywords = result;
        return result;
    }

    private static void VerifyEditedMaterial(
        SerializedObjectContext verifiedCtx,
        MaterialEditSpec spec,
        EditTrackingState state)
    {
        var typeTree = verifiedCtx.TargetInfo.serializedType?.m_Type;
        bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

        using var ms = new MemoryStream(verifiedCtx.FileBytes, writable: false);
        using var fr = FileReader.OpenPlain("verify.assets", ms);
        fr.Endian = EndianType.LittleEndian;

        // 1) Parse via Material class constructor
        var matReader = new ObjectReader(fr, verifiedCtx.SerializedFile, verifiedCtx.TargetInfo);
        var material = new Material(matReader);
        if (!hasTypeTree)
        {
            long consumedBinary = matReader.Position - verifiedCtx.TargetInfo.byteStart;
            if (consumedBinary != verifiedCtx.TargetInfo.byteSize)
            {
                throw new InvalidDataException($"Edited Material binary verification consumed {consumedBinary} of {verifiedCtx.TargetInfo.byteSize} bytes.");
            }
        }

        // 2) When TypeTree is present, also parse via TypeTreeHelper.ReadType and assert exact byte consumption
        OrderedDictionary? parsedTree = null;
        if (hasTypeTree)
        {
            var ttReader = new ObjectReader(fr, verifiedCtx.SerializedFile, verifiedCtx.TargetInfo);
            parsedTree = TypeTreeHelper.ReadType(typeTree!, ttReader);
            long consumedTree = ttReader.Position - verifiedCtx.TargetInfo.byteStart;
            if (consumedTree != verifiedCtx.TargetInfo.byteSize)
            {
                throw new InvalidDataException($"Edited Material TypeTree verification consumed {consumedTree} of {verifiedCtx.TargetInfo.byteSize} bytes.");
            }
        }

        // 3) Verify m_Shader
        if (spec.ShaderPPtr.HasValue)
        {
            var (expectedFileId, expectedPathId) = spec.ShaderPPtr.Value;
            if (material.m_Shader.m_FileID != expectedFileId || material.m_Shader.m_PathID != expectedPathId)
            {
                throw new InvalidDataException(
                    $"Edited Material m_Shader mismatch: read ({material.m_Shader.m_FileID}, {material.m_Shader.m_PathID}), expected ({expectedFileId}, {expectedPathId}).");
            }

            if (parsedTree != null)
            {
                var shaderDict = parsedTree["m_Shader"] as OrderedDictionary
                    ?? throw new InvalidDataException("Edited Material TypeTree missing 'm_Shader'.");
                int ttFileId = Convert.ToInt32(shaderDict["m_FileID"], CultureInfo.InvariantCulture);
                long ttPathId = Convert.ToInt64(shaderDict["m_PathID"], CultureInfo.InvariantCulture);
                if (ttFileId != expectedFileId || ttPathId != expectedPathId)
                {
                    throw new InvalidDataException($"Edited Material TypeTree m_Shader mismatch: read ({ttFileId}, {ttPathId}), expected ({expectedFileId}, {expectedPathId}).");
                }
            }
        }

        // 4) Verify m_CustomRenderQueue
        if (spec.CustomRenderQueue.HasValue)
        {
            int actualQueue = parsedTree != null
                ? Convert.ToInt32(parsedTree["m_CustomRenderQueue"], CultureInfo.InvariantCulture)
                : material.m_CustomRenderQueue;
            if (actualQueue != spec.CustomRenderQueue.Value)
            {
                throw new InvalidDataException($"Edited Material m_CustomRenderQueue mismatch: read {actualQueue}, expected {spec.CustomRenderQueue.Value}.");
            }
        }

        // 5) Verify m_EnableInstancingVariants
        if (spec.EnableInstancingVariants.HasValue)
        {
            bool actualInstancing = parsedTree != null
                ? Convert.ToBoolean(parsedTree["m_EnableInstancingVariants"], CultureInfo.InvariantCulture)
                : material.m_EnableInstancingVariants;
            if (actualInstancing != spec.EnableInstancingVariants.Value)
            {
                throw new InvalidDataException($"Edited Material m_EnableInstancingVariants mismatch: read {actualInstancing}, expected {spec.EnableInstancingVariants.Value}.");
            }
        }

        // 6) Verify m_DoubleSidedGI
        if (spec.DoubleSidedGI.HasValue)
        {
            bool actualDoubleSided = parsedTree != null
                ? Convert.ToBoolean(parsedTree["m_DoubleSidedGI"], CultureInfo.InvariantCulture)
                : material.m_DoubleSidedGI;
            if (actualDoubleSided != spec.DoubleSidedGI.Value)
            {
                throw new InvalidDataException($"Edited Material m_DoubleSidedGI mismatch: read {actualDoubleSided}, expected {spec.DoubleSidedGI.Value}.");
            }
        }

        // 7) Verify valid keywords
        if (state.ExpectedValidKeywords != null)
        {
            IReadOnlyList<string> actualKeywords;
            if (parsedTree != null)
            {
                if (parsedTree.Contains("m_ValidKeywords"))
                {
                    var list = parsedTree["m_ValidKeywords"] as IList
                        ?? throw new InvalidDataException("Edited Material TypeTree 'm_ValidKeywords' is not a list.");
                    var kwList = new List<string>(list.Count);
                    foreach (var item in list)
                    {
                        kwList.Add(Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty);
                    }
                    actualKeywords = kwList;
                }
                else if (parsedTree.Contains("m_ShaderKeywords"))
                {
                    string raw = Convert.ToString(parsedTree["m_ShaderKeywords"], CultureInfo.InvariantCulture) ?? string.Empty;
                    actualKeywords = SplitShaderKeywords(raw);
                }
                else
                {
                    throw new InvalidDataException("Edited Material TypeTree contains neither 'm_ValidKeywords' nor 'm_ShaderKeywords'.");
                }
            }
            else
            {
                actualKeywords = material.m_ValidKeywords;
            }

            if (!actualKeywords.SequenceEqual(state.ExpectedValidKeywords, StringComparer.Ordinal))
            {
                throw new InvalidDataException(
                    $"Edited Material valid keywords mismatch: read [{string.Join(", ", actualKeywords)}], expected [{string.Join(", ", state.ExpectedValidKeywords)}].");
            }
        }

        // 8) Verify m_SavedProperties via Material class AND TypeTree
        var props = material.m_SavedProperties ?? throw new InvalidDataException("Edited Material has null m_SavedProperties.");
        OrderedDictionary? ttProps = parsedTree != null ? parsedTree["m_SavedProperties"] as OrderedDictionary : null;

        if (spec.Colors is { Count: > 0 })
        {
            var colorMap = ToSingleMap(props.m_Colors, "m_Colors");
            foreach (var (key, expectedColor) in spec.Colors)
            {
                if (!colorMap.TryGetValue(key, out var actualColor) || !ColorsBitEqual(actualColor, expectedColor))
                {
                    throw new InvalidDataException($"Edited Material color '{key}' failed read-back verification.");
                }
            }

            if (ttProps != null)
            {
                var ttColorList = ttProps["m_Colors"] as List<KeyValuePair<object, object>>
                    ?? throw new InvalidDataException("Edited Material TypeTree missing 'm_SavedProperties.m_Colors'.");
                var ttColors = ttColorList.ToDictionary(kv => (string)kv.Key, kv => (OrderedDictionary)kv.Value, StringComparer.Ordinal);
                foreach (var (key, expectedColor) in spec.Colors)
                {
                    if (!ttColors.TryGetValue(key, out var cDict))
                    {
                        throw new InvalidDataException($"Edited Material TypeTree missing color '{key}'.");
                    }
                    var actualColor = new Color(
                        Convert.ToSingle(cDict["r"], CultureInfo.InvariantCulture),
                        Convert.ToSingle(cDict["g"], CultureInfo.InvariantCulture),
                        Convert.ToSingle(cDict["b"], CultureInfo.InvariantCulture),
                        Convert.ToSingle(cDict["a"], CultureInfo.InvariantCulture));
                    if (!ColorsBitEqual(actualColor, expectedColor))
                    {
                        throw new InvalidDataException($"Edited Material TypeTree color '{key}' failed read-back verification.");
                    }
                }
            }
        }

        if (spec.Floats is { Count: > 0 })
        {
            var floatMap = ToSingleMap(props.m_Floats, "m_Floats");
            foreach (var (key, expectedFloat) in spec.Floats)
            {
                if (!floatMap.TryGetValue(key, out float actualFloat) || !FloatBitEqual(actualFloat, expectedFloat))
                {
                    throw new InvalidDataException($"Edited Material float '{key}' failed read-back verification.");
                }
            }

            if (ttProps != null)
            {
                var ttFloatList = ttProps["m_Floats"] as List<KeyValuePair<object, object>>
                    ?? throw new InvalidDataException("Edited Material TypeTree missing 'm_SavedProperties.m_Floats'.");
                var ttFloats = ttFloatList.ToDictionary(kv => (string)kv.Key, kv => Convert.ToSingle(kv.Value, CultureInfo.InvariantCulture), StringComparer.Ordinal);
                foreach (var (key, expectedFloat) in spec.Floats)
                {
                    if (!ttFloats.TryGetValue(key, out float actualFloat) || !FloatBitEqual(actualFloat, expectedFloat))
                    {
                        throw new InvalidDataException($"Edited Material TypeTree float '{key}' failed read-back verification.");
                    }
                }
            }
        }

        if (spec.Ints is { Count: > 0 })
        {
            var intMap = ToSingleMap(props.m_Ints, "m_Ints");
            foreach (var (key, expectedInt) in spec.Ints)
            {
                if (!intMap.TryGetValue(key, out int actualInt) || actualInt != expectedInt)
                {
                    throw new InvalidDataException($"Edited Material int '{key}' failed read-back verification.");
                }
            }

            if (ttProps != null)
            {
                var ttIntList = ttProps["m_Ints"] as List<KeyValuePair<object, object>>
                    ?? throw new InvalidDataException("Edited Material TypeTree missing 'm_SavedProperties.m_Ints'.");
                var ttInts = ttIntList.ToDictionary(kv => (string)kv.Key, kv => Convert.ToInt32(kv.Value, CultureInfo.InvariantCulture), StringComparer.Ordinal);
                foreach (var (key, expectedInt) in spec.Ints)
                {
                    if (!ttInts.TryGetValue(key, out int actualInt) || actualInt != expectedInt)
                    {
                        throw new InvalidDataException($"Edited Material TypeTree int '{key}' failed read-back verification.");
                    }
                }
            }
        }

        if (state.ExpectedTextures.Count > 0)
        {
            var texMap = ToSingleMap(props.m_TexEnvs, "m_TexEnvs");
            foreach (var (key, expectedTex) in state.ExpectedTextures)
            {
                if (!texMap.TryGetValue(key, out var actualTex)
                    || actualTex.m_Texture.m_FileID != expectedTex.FileId
                    || actualTex.m_Texture.m_PathID != expectedTex.PathId
                    || !Vector2BitEqual(actualTex.m_Scale, expectedTex.Scale)
                    || !Vector2BitEqual(actualTex.m_Offset, expectedTex.Offset))
                {
                    throw new InvalidDataException($"Edited Material texture slot '{key}' failed read-back verification.");
                }
            }

            if (ttProps != null)
            {
                var ttTexList = ttProps["m_TexEnvs"] as List<KeyValuePair<object, object>>
                    ?? throw new InvalidDataException("Edited Material TypeTree missing 'm_SavedProperties.m_TexEnvs'.");
                var ttTexEnvs = ttTexList.ToDictionary(kv => (string)kv.Key, kv => (OrderedDictionary)kv.Value, StringComparer.Ordinal);
                foreach (var (key, expectedTex) in state.ExpectedTextures)
                {
                    if (!ttTexEnvs.TryGetValue(key, out var envDict))
                    {
                        throw new InvalidDataException($"Edited Material TypeTree missing texture slot '{key}'.");
                    }
                    var texDict = (OrderedDictionary)envDict["m_Texture"]!;
                    var scaleDict = (OrderedDictionary)envDict["m_Scale"]!;
                    var offsetDict = (OrderedDictionary)envDict["m_Offset"]!;
                    int actualFileId = Convert.ToInt32(texDict["m_FileID"], CultureInfo.InvariantCulture);
                    long actualPathId = Convert.ToInt64(texDict["m_PathID"], CultureInfo.InvariantCulture);
                    var actualScale = new Vector2(
                        Convert.ToSingle(scaleDict["x"], CultureInfo.InvariantCulture),
                        Convert.ToSingle(scaleDict["y"], CultureInfo.InvariantCulture));
                    var actualOffset = new Vector2(
                        Convert.ToSingle(offsetDict["x"], CultureInfo.InvariantCulture),
                        Convert.ToSingle(offsetDict["y"], CultureInfo.InvariantCulture));
                    if (actualFileId != expectedTex.FileId
                        || actualPathId != expectedTex.PathId
                        || !Vector2BitEqual(actualScale, expectedTex.Scale)
                        || !Vector2BitEqual(actualOffset, expectedTex.Offset))
                    {
                        throw new InvalidDataException($"Edited Material TypeTree texture slot '{key}' failed read-back verification.");
                    }
                }
            }
        }

        if (spec.RemoveProperties is { Count: > 0 })
        {
            foreach (var removedKey in spec.RemoveProperties)
            {
                if (!state.ExpectedTextures.ContainsKey(removedKey)
                    && props.m_TexEnvs.Any(e => string.Equals(e.Key, removedKey, StringComparison.Ordinal)))
                {
                    throw new InvalidDataException($"Removed texture property '{removedKey}' is still present after edit.");
                }
                if ((spec.Ints == null || !spec.Ints.ContainsKey(removedKey))
                    && props.m_Ints.Any(e => string.Equals(e.Key, removedKey, StringComparison.Ordinal)))
                {
                    throw new InvalidDataException($"Removed int property '{removedKey}' is still present after edit.");
                }
                if ((spec.Floats == null || !spec.Floats.ContainsKey(removedKey))
                    && props.m_Floats.Any(e => string.Equals(e.Key, removedKey, StringComparison.Ordinal)))
                {
                    throw new InvalidDataException($"Removed float property '{removedKey}' is still present after edit.");
                }
                if ((spec.Colors == null || !spec.Colors.ContainsKey(removedKey))
                    && props.m_Colors.Any(e => string.Equals(e.Key, removedKey, StringComparison.Ordinal)))
                {
                    throw new InvalidDataException($"Removed color property '{removedKey}' is still present after edit.");
                }
            }
        }
    }

    private static Dictionary<string, T> ToSingleMap<T>(KeyValuePair<string, T>[] pairs, string mapName)
    {
        var dict = new Dictionary<string, T>(pairs.Length, StringComparer.Ordinal);
        foreach (var kv in pairs)
        {
            if (!dict.TryAdd(kv.Key, kv.Value))
            {
                throw new InvalidDataException($"Edited Material '{mapName}' contains duplicate key '{kv.Key}'.");
            }
        }
        return dict;
    }

    private static void ValidateSpec(MaterialEditSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        bool hasAny =
            (spec.Colors is { Count: > 0 })
            || (spec.Floats is { Count: > 0 })
            || (spec.Ints is { Count: > 0 })
            || (spec.Textures is { Count: > 0 })
            || (spec.RemoveProperties is { Count: > 0 })
            || spec.ShaderPPtr.HasValue
            || spec.CustomRenderQueue.HasValue
            || spec.EnableInstancingVariants.HasValue
            || spec.DoubleSidedGI.HasValue
            || (spec.AddValidKeywords is { Count: > 0 })
            || (spec.RemoveValidKeywords is { Count: > 0 });

        if (!hasAny)
        {
            throw new ArgumentException("MaterialEditSpec must specify at least one property, texture, keyword, shader, or state edit.", nameof(spec));
        }

        if (spec.Colors != null)
        {
            foreach (var key in spec.Colors.Keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw new ArgumentException("Color property names cannot be null or whitespace.", nameof(spec));
            }
        }

        if (spec.Floats != null)
        {
            foreach (var key in spec.Floats.Keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw new ArgumentException("Float property names cannot be null or whitespace.", nameof(spec));
            }
        }

        if (spec.Ints != null)
        {
            foreach (var key in spec.Ints.Keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw new ArgumentException("Int property names cannot be null or whitespace.", nameof(spec));
            }
        }

        if (spec.Textures != null)
        {
            foreach (var tex in spec.Textures)
            {
                if (tex == null || string.IsNullOrWhiteSpace(tex.PropertyName))
                    throw new ArgumentException("Texture patches must specify a non-empty property name.", nameof(spec));
            }
        }

        if (spec.RemoveProperties != null)
        {
            foreach (var key in spec.RemoveProperties)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw new ArgumentException("Removed property names cannot be null or whitespace.", nameof(spec));
            }
        }

        ValidateKeywords(spec.AddValidKeywords, nameof(spec.AddValidKeywords));
        ValidateKeywords(spec.RemoveValidKeywords, nameof(spec.RemoveValidKeywords));
    }

    private static void ValidateKeywords(IReadOnlyList<string>? keywords, string paramName)
    {
        if (keywords == null)
        {
            return;
        }

        foreach (var kw in keywords)
        {
            if (string.IsNullOrWhiteSpace(kw) || kw.Any(char.IsWhiteSpace))
            {
                throw new ArgumentException($"Shader keywords in '{paramName}' cannot be null, empty, or contain whitespace.", paramName);
            }
        }
    }

    private static string[] SplitShaderKeywords(string raw) =>
        raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static bool Is64BitIntType(string typeName) =>
        typeName is "SInt64" or "long long" or "UInt64" or "unsigned long long" or "FileSize";

    private static bool IsOrdinalSorted<T>(List<T> items, Func<T, string> keySelector)
    {
        for (int i = 1; i < items.Count; i++)
        {
            if (StringComparer.Ordinal.Compare(keySelector(items[i - 1]), keySelector(items[i])) > 0)
            {
                return false;
            }
        }
        return true;
    }

    private static void InsertItem<T>(List<T> items, T item, Func<T, string> keySelector, bool keepSorted)
    {
        if (!keepSorted)
        {
            items.Add(item);
            return;
        }

        string key = keySelector(item);
        int insertAt = 0;
        while (insertAt < items.Count && StringComparer.Ordinal.Compare(keySelector(items[insertAt]), key) <= 0)
        {
            insertAt++;
        }
        items.Insert(insertAt, item);
    }

    private static bool FloatBitEqual(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    private static bool Vector2BitEqual(Vector2 a, Vector2 b) =>
        FloatBitEqual(a.X, b.X) && FloatBitEqual(a.Y, b.Y);

    private static bool ColorsBitEqual(Color a, Color b) =>
        FloatBitEqual(a.R, b.R) && FloatBitEqual(a.G, b.G) && FloatBitEqual(a.B, b.B) && FloatBitEqual(a.A, b.A);

    private static int ReadCountChecked(BinaryReader br, MemoryStream inMs, int totalLength, int minBytesPerElement)
    {
        if (totalLength - inMs.Position < 4)
        {
            throw new InvalidDataException("Unexpected end of Material payload reading array count.");
        }
        int count = br.ReadInt32();
        long remaining = totalLength - inMs.Position;
        if (count < 0 || (long)count * minBytesPerElement > remaining)
        {
            throw new InvalidDataException($"Invalid Material array count {count} ({remaining} bytes remaining).");
        }
        return count;
    }

    private static string ReadAlignedStringChecked(BinaryReader br, MemoryStream inMs, int totalLength)
    {
        if (totalLength - inMs.Position < 4)
        {
            throw new InvalidDataException("Unexpected end of Material payload reading string length.");
        }
        int len = br.ReadInt32();
        if (len < 0 || len > totalLength - inMs.Position)
        {
            throw new InvalidDataException($"Invalid Material string length {len}.");
        }
        if (len == 0)
        {
            return string.Empty;
        }
        byte[] bytes = br.ReadBytes(len);
        AlignReader4(inMs);
        if (inMs.Position > totalLength)
        {
            throw new InvalidDataException("Material aligned string padding exceeded object bounds.");
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static List<string> ReadStringArrayChecked(BinaryReader br, MemoryStream inMs, int totalLength)
    {
        int count = ReadCountChecked(br, inMs, totalLength, minBytesPerElement: 4);
        var result = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            result.Add(ReadAlignedStringChecked(br, inMs, totalLength));
        }
        return result;
    }

    private static byte[] ReadBoundedFile(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB editing limit.");
        }
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }

    private static void AlignReader4(MemoryStream ms)
    {
        long mod = ms.Position & 3;
        if (mod != 0)
        {
            ms.Position += 4 - mod;
        }
    }

    private static void AlignStream4(MemoryStream ms)
    {
        while ((ms.Position & 3) != 0)
        {
            ms.WriteByte(0);
        }
    }

    private static void AlignOutputIfNeeded(MemoryStream outMs, TypeTreeNode node)
    {
        if ((node.m_MetaFlag & 0x4000) != 0)
        {
            AlignStream4(outMs);
        }
    }

    private static void WriteInt32LE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt32LE(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt64LE(Stream s, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteFloatLE(Stream s, float value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteAlignedStringLE(MemoryStream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        WriteInt32LE(s, bytes.Length);
        if (bytes.Length > 0)
        {
            s.Write(bytes);
        }
        AlignStream4(s);
    }
}
