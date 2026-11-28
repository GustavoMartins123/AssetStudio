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

public sealed record MonoBehaviourFieldPatch(string FieldPath, string ValueText);

public sealed record MonoBehaviourEditResult(
    string OutputFilePath,
    long PathId,
    int PatchedFieldCount,
    UnityFsRepackResult? BundleRepackResult = null);

/// <summary>
/// TypeTree-driven verified MonoBehaviour field editor supporting scalar, string, nested struct,
/// and indexed array/vector fields across standalone SerializedFiles (formats 22/23) and UnityFS bundles.
/// </summary>
public static class MonoBehaviourFieldEditor
{
    public static MonoBehaviourEditResult WriteStandaloneEditedCopy(
        string sourcePath,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        string outputPath,
        TypeTree? externalTypeTree = null)
    {
        ValidatePatches(patches);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }

        byte[] original = ReadBoundedFile(sourcePath);
        byte[] edited = PatchSerializedFileBytes(original, pathId, patches, externalTypeTree);
        TextAssetEditor.WriteNewFile(outputPath, edited);

        return new MonoBehaviourEditResult(outputPath, pathId, patches.Count);
    }

    public static MonoBehaviourEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        string outputBundlePath,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None,
        TypeTree? externalTypeTree = null)
    {
        ValidatePatches(patches);
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            throw new ArgumentException("Serialized entry name is required.", nameof(serializedEntryName));
        }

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
                byte[] editedSerialized = PatchSerializedFileBytes(serializedBytes, pathId, patches, externalTypeTree);
                return new[] { new UnityFsEntryMutation(serializedEntryName, editedSerialized) };
            },
            compression);

        return new MonoBehaviourEditResult(outputBundlePath, pathId, patches.Count, repack);
    }

    internal static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        TypeTree? externalTypeTree = null)
    {
        ValidatePatches(patches);
        var patchMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in patches)
        {
            patchMap[NormalizePath(p.FieldPath)] = p.ValueText;
        }

        return SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            ClassIDType.MonoBehaviour,
            ctx =>
            {
                var typeTree = ResolveTypeTree(ctx, externalTypeTree);
                return RewriteObjectByTypeTree(ctx, typeTree, patchMap);
            },
            verifyEditedObject: (verifiedCtx, _) =>
            {
                var typeTree = ResolveTypeTree(verifiedCtx, externalTypeTree);
                using var ms = new MemoryStream(verifiedCtx.FileBytes, writable: false);
                using var fr = FileReader.OpenPlain("verify.assets", ms);
                fr.Endian = EndianType.LittleEndian;
                var objReader = new ObjectReader(fr, verifiedCtx.SerializedFile, verifiedCtx.TargetInfo);
                var parsed = TypeTreeHelper.ReadType(typeTree, objReader);
                foreach (var kv in patchMap)
                {
                    VerifyPatchedValue(parsed, kv.Key, kv.Value);
                }
            });
    }

    private static TypeTree ResolveTypeTree(SerializedObjectContext ctx, TypeTree? externalTypeTree)
    {
        var typeTree = externalTypeTree ?? ctx.TargetInfo.serializedType?.m_Type;
        if (typeTree == null || typeTree.m_Nodes.Count == 0)
        {
            throw new NotSupportedException("MonoBehaviour editing requires a TypeTree (embedded in the file or supplied externally).");
        }
        return typeTree;
    }

    private static byte[] RewriteObjectByTypeTree(
        SerializedObjectContext ctx,
        TypeTree typeTree,
        Dictionary<string, string> patchMap)
    {
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        var appliedPaths = new HashSet<string>(StringComparer.Ordinal);

        using var inMs = new MemoryStream(ctx.FileBytes, writable: false);
        using var inFr = FileReader.OpenPlain("mb.assets", inMs);
        inFr.Endian = EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, ctx.SerializedFile, ctx.TargetInfo);
        reader.Reset();

        using var outMs = new MemoryStream(checked((int)ctx.TargetInfo.byteSize) + 128);
        long objStart = ctx.TargetInfo.byteStart;

        for (int i = 1; i < nodes.Count; i++)
        {
            RewriteNode(nodes, nextSibling, reader, ctx.FileBytes, outMs, ref i, parentPath: string.Empty, patchMap, appliedPaths, depth: 0);
        }

        if (reader.Position != objStart + ctx.TargetInfo.byteSize)
        {
            throw new InvalidDataException($"MonoBehaviour TypeTree consumed {reader.Position - objStart} of {ctx.TargetInfo.byteSize} bytes.");
        }

        var missing = patchMap.Keys.Where(k => !appliedPaths.Contains(k)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidDataException($"MonoBehaviour field path(s) not found: {string.Join(", ", missing)}.");
        }

        return outMs.ToArray();
    }

    private static void RewriteNode(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        byte[] sourceBytes,
        MemoryStream outMs,
        ref int i,
        string parentPath,
        Dictionary<string, string> patchMap,
        HashSet<string> appliedPaths,
        int depth)
    {
        TypeTreeHelper.ValidateDepth(depth);
        var node = nodes[i];
        string currentPath = string.IsNullOrEmpty(parentPath)
            ? node.m_Name
            : $"{parentPath}.{node.m_Name}";
        bool align = (node.m_MetaFlag & 0x4000) != 0;

        switch (node.m_Type)
        {
            case "SInt8":
            case "UInt8":
            case "char":
            case "short":
            case "SInt16":
            case "UInt16":
            case "unsigned short":
            case "int":
            case "SInt32":
            case "UInt32":
            case "unsigned int":
            case "Type*":
            case "long long":
            case "SInt64":
            case "UInt64":
            case "unsigned long long":
            case "FileSize":
            case "float":
            case "double":
            case "bool":
            case "string":
                {
                    long fieldStart = reader.Position;
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    long fieldEnd = reader.Position;

                    if (patchMap.TryGetValue(currentPath, out var newValueText))
                    {
                        WriteScalarValue(outMs, node, newValueText, currentPath);
                        if (node.m_Type != "string" && align)
                        {
                            AlignStream4(outMs);
                        }
                        appliedPaths.Add(currentPath);
                    }
                    else
                    {
                        outMs.Write(sourceBytes, checked((int)fieldStart), checked((int)(fieldEnd - fieldStart)));
                    }
                    return;
                }

            case "TypelessData":
            case "map":
            case "ReferencedObject":
                {
                    if (patchMap.Keys.Any(k => k == currentPath || k.StartsWith(currentPath + ".", StringComparison.Ordinal) || k.StartsWith(currentPath + "[", StringComparison.Ordinal)))
                    {
                        throw new NotSupportedException($"Direct editing of '{node.m_Type}' field '{currentPath}' is not supported.");
                    }
                    long startPos = reader.Position;
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
                    return;
                }
        }

        // Vector / Array container?
        int nodeEnd = nextSibling[i];
        if (i + 1 < nodeEnd && nodes[i + 1].m_Type == "Array")
        {
            var arrayNode = nodes[i + 1];
            bool arrayAlign = (arrayNode.m_MetaFlag & 0x4000) != 0;
            int arrayEnd = nextSibling[i + 1];

            // Fast path: if no patch targets this array or any element inside it, copy raw bytes verbatim.
            string arrPrefix = currentPath + "[";
            if (!patchMap.Keys.Any(k => k.StartsWith(arrPrefix, StringComparison.Ordinal)))
            {
                long startPos = reader.Position;
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
                return;
            }

            int size = reader.ReadInt32();
            reader.CheckArrayLength(size);
            WriteInt32LE(outMs, size);

            int elemNodeIdx = i + 3; // Array -> size -> data
            if (elemNodeIdx >= arrayEnd)
            {
                throw new InvalidDataException($"Invalid Array TypeTree layout for '{currentPath}'.");
            }

            for (int elem = 0; elem < size; elem++)
            {
                int tmp = elemNodeIdx;
                string elemPath = $"{currentPath}[{elem}]";
                RewriteArrayElement(nodes, nextSibling, reader, sourceBytes, outMs, ref tmp, elemPath, patchMap, appliedPaths, depth + 1);
            }

            if (align || arrayAlign)
            {
                reader.AlignStream();
                AlignStream4(outMs);
            }

            i = nodeEnd - 1;
            return;
        }

        // Struct / nested class: check if any patch targets a descendant
        string structPrefix = currentPath + ".";
        if (!patchMap.Keys.Any(k => k.StartsWith(structPrefix, StringComparison.Ordinal)))
        {
            long startPos = reader.Position;
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
            outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
            return;
        }

        for (int child = i + 1; child < nodeEnd; child++)
        {
            RewriteNode(nodes, nextSibling, reader, sourceBytes, outMs, ref child, currentPath, patchMap, appliedPaths, depth + 1);
        }

        if (align)
        {
            reader.AlignStream();
            AlignStream4(outMs);
        }

        i = nodeEnd - 1;
    }

    private static void RewriteArrayElement(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        byte[] sourceBytes,
        MemoryStream outMs,
        ref int elemIndex,
        string elemPath,
        Dictionary<string, string> patchMap,
        HashSet<string> appliedPaths,
        int depth)
    {
        var node = nodes[elemIndex];
        bool align = (node.m_MetaFlag & 0x4000) != 0;

        if (IsScalarOrStringType(node.m_Type))
        {
            long startPos = reader.Position;
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref elemIndex);
            long endPos = reader.Position;

            if (patchMap.TryGetValue(elemPath, out var newValueText))
            {
                WriteScalarValue(outMs, node, newValueText, elemPath);
                if (node.m_Type != "string" && align)
                {
                    AlignStream4(outMs);
                }
                appliedPaths.Add(elemPath);
            }
            else
            {
                outMs.Write(sourceBytes, checked((int)startPos), checked((int)(endPos - startPos)));
            }
            return;
        }

        int nodeEnd = nextSibling[elemIndex];
        string prefix = elemPath + ".";
        if (!patchMap.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)))
        {
            long startPos = reader.Position;
            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref elemIndex);
            outMs.Write(sourceBytes, checked((int)startPos), checked((int)(reader.Position - startPos)));
            return;
        }

        for (int child = elemIndex + 1; child < nodeEnd; child++)
        {
            RewriteNode(nodes, nextSibling, reader, sourceBytes, outMs, ref child, elemPath, patchMap, appliedPaths, depth + 1);
        }

        if (align)
        {
            reader.AlignStream();
            AlignStream4(outMs);
        }

        elemIndex = nodeEnd - 1;
    }

    private static bool IsScalarOrStringType(string typeName) => typeName is
        "SInt8" or "UInt8" or "char" or
        "short" or "SInt16" or "UInt16" or "unsigned short" or
        "int" or "SInt32" or "UInt32" or "unsigned int" or "Type*" or
        "long long" or "SInt64" or "UInt64" or "unsigned long long" or "FileSize" or
        "float" or "double" or "bool" or "string";

    private static void WriteScalarValue(MemoryStream outMs, TypeTreeNode node, string text, string fieldPath)
    {
        var inv = CultureInfo.InvariantCulture;
        try
        {
            switch (node.m_Type)
            {
                case "SInt8":
                    outMs.WriteByte(unchecked((byte)sbyte.Parse(text, inv)));
                    break;
                case "UInt8":
                    outMs.WriteByte(ParseUInt8OrBool(text, inv));
                    break;
                case "char":
                    if (text.Length != 1) throw new FormatException("char field requires exactly one character.");
                    if (node.m_ByteSize == 2)
                    {
                        Span<byte> b2 = stackalloc byte[2];
                        BinaryPrimitives.WriteUInt16LittleEndian(b2, text[0]);
                        outMs.Write(b2);
                    }
                    else
                    {
                        outMs.WriteByte((byte)text[0]);
                    }
                    break;
                case "short":
                case "SInt16":
                    {
                        Span<byte> b = stackalloc byte[2];
                        BinaryPrimitives.WriteInt16LittleEndian(b, short.Parse(text, inv));
                        outMs.Write(b);
                        break;
                    }
                case "UInt16":
                case "unsigned short":
                    {
                        Span<byte> b = stackalloc byte[2];
                        BinaryPrimitives.WriteUInt16LittleEndian(b, ushort.Parse(text, inv));
                        outMs.Write(b);
                        break;
                    }
                case "int":
                case "SInt32":
                    WriteInt32LE(outMs, int.Parse(text, inv));
                    break;
                case "UInt32":
                case "unsigned int":
                case "Type*":
                    {
                        Span<byte> b = stackalloc byte[4];
                        BinaryPrimitives.WriteUInt32LittleEndian(b, uint.Parse(text, inv));
                        outMs.Write(b);
                        break;
                    }
                case "long long":
                case "SInt64":
                    {
                        Span<byte> b = stackalloc byte[8];
                        BinaryPrimitives.WriteInt64LittleEndian(b, long.Parse(text, inv));
                        outMs.Write(b);
                        break;
                    }
                case "UInt64":
                case "unsigned long long":
                case "FileSize":
                    {
                        Span<byte> b = stackalloc byte[8];
                        BinaryPrimitives.WriteUInt64LittleEndian(b, ulong.Parse(text, inv));
                        outMs.Write(b);
                        break;
                    }
                case "float":
                    {
                        Span<byte> b = stackalloc byte[4];
                        BinaryPrimitives.WriteSingleLittleEndian(b, float.Parse(text, inv));
                        outMs.Write(b);
                        break;
                    }
                case "double":
                    {
                        Span<byte> b = stackalloc byte[8];
                        BinaryPrimitives.WriteDoubleLittleEndian(b, double.Parse(text, inv));
                        outMs.Write(b);
                        break;
                    }
                case "bool":
                    {
                        bool parsedBool = text.Trim().ToLowerInvariant() switch
                        {
                            "true" or "1" => true,
                            "false" or "0" => false,
                            _ => throw new FormatException($"Invalid bool value '{text}'.")
                        };
                        outMs.WriteByte(parsedBool ? (byte)1 : (byte)0);
                        break;
                    }
                case "string":
                    {
                        byte[] utf8 = Encoding.UTF8.GetBytes(text);
                        WriteInt32LE(outMs, utf8.Length);
                        if (utf8.Length > 0)
                        {
                            outMs.Write(utf8);
                        }
                        AlignStream4(outMs);
                        break;
                    }
                default:
                    throw new NotSupportedException($"Unsupported TypeTree field type '{node.m_Type}' at '{fieldPath}'.");
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new InvalidDataException($"Cannot parse value '{text}' for field '{fieldPath}' ({node.m_Type}): {ex.Message}", ex);
        }
    }

    private static void VerifyPatchedValue(OrderedDictionary root, string fieldPath, string expectedText)
    {
        object? current = root;
        foreach (var segment in SplitPathSegments(fieldPath))
        {
            if (segment.Index.HasValue)
            {
                if (current is not OrderedDictionary dict || !dict.Contains(segment.Name))
                {
                    throw new InvalidDataException($"Verification could not find array '{segment.Name}' in '{fieldPath}'.");
                }
                var arr = dict[segment.Name] as IList
                    ?? throw new InvalidDataException($"Verification expected list at '{segment.Name}' in '{fieldPath}'.");
                if (segment.Index.Value < 0 || segment.Index.Value >= arr.Count)
                {
                    throw new InvalidDataException($"Verification index {segment.Index.Value} out of range for '{segment.Name}'.");
                }
                current = arr[segment.Index.Value];
            }
            else
            {
                if (current is not OrderedDictionary dict || !dict.Contains(segment.Name))
                {
                    throw new InvalidDataException($"Verification could not find field '{segment.Name}' in '{fieldPath}'.");
                }
                current = dict[segment.Name];
            }
        }

        var inv = CultureInfo.InvariantCulture;
        bool matches = current switch
        {
            string s => string.Equals(s, expectedText, StringComparison.Ordinal),
            bool b => b == (expectedText.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || expectedText.Trim() == "1"),
            sbyte v => v == sbyte.Parse(expectedText, inv),
            byte v => v == ParseUInt8OrBool(expectedText, inv),
            char c => expectedText.Length == 1 && c == expectedText[0],
            short v => v == short.Parse(expectedText, inv),
            ushort v => v == ushort.Parse(expectedText, inv),
            int v => v == int.Parse(expectedText, inv),
            uint v => v == uint.Parse(expectedText, inv),
            long v => v == long.Parse(expectedText, inv),
            ulong v => v == ulong.Parse(expectedText, inv),
            float v => BitConverter.SingleToInt32Bits(v) == BitConverter.SingleToInt32Bits(float.Parse(expectedText, inv)),
            double v => BitConverter.DoubleToInt64Bits(v) == BitConverter.DoubleToInt64Bits(double.Parse(expectedText, inv)),
            _ => false
        };

        if (!matches)
        {
            throw new InvalidDataException($"Verification mismatch at '{fieldPath}': read back '{current}', expected '{expectedText}'.");
        }
    }

    private static IEnumerable<(string Name, int? Index)> SplitPathSegments(string path)
    {
        foreach (var raw in path.Split('.'))
        {
            int bracket = raw.IndexOf('[');
            if (bracket >= 0 && raw.EndsWith(']'))
            {
                string name = raw[..bracket];
                int idx = int.Parse(raw[(bracket + 1)..^1], CultureInfo.InvariantCulture);
                yield return (name, idx);
            }
            else
            {
                yield return (raw, null);
            }
        }
    }

    private static void ValidatePatches(IReadOnlyList<MonoBehaviourFieldPatch> patches)
    {
        if (patches == null || patches.Count == 0)
        {
            throw new ArgumentException("At least one field patch is required.", nameof(patches));
        }

        foreach (var patch in patches)
        {
            if (patch == null || string.IsNullOrWhiteSpace(patch.FieldPath))
            {
                throw new ArgumentException("Every MonoBehaviour field patch must specify a non-empty field path.", nameof(patches));
            }
        }
    }

    private static string NormalizePath(string path) => path.Trim();

    private static byte ParseUInt8OrBool(string text, IFormatProvider formatProvider)
    {
        string trimmed = text.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)) return 1;
        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)) return 0;
        return byte.Parse(trimmed, formatProvider);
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

    private static void AlignStream4(MemoryStream ms)
    {
        while ((ms.Position & 3) != 0)
        {
            ms.WriteByte(0);
        }
    }

    private static void WriteInt32LE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }
}
