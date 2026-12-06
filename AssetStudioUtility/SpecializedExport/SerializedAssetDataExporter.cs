using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.SpecializedExport
{
    public enum SerializedValueKind : byte
    {
        Null = 0,
        Bool = 1,
        Int8 = 2,
        UInt8 = 3,
        Int16 = 4,
        UInt16 = 5,
        Int32 = 6,
        UInt32 = 7,
        Int64 = 8,
        UInt64 = 9,
        Float32 = 10,
        Float64 = 11,
        String = 12,
        ByteArray = 13,
        Array = 14,
        Object = 15,
        PPtr = 16
    }

    public sealed record TypeTreeSchemaNode(
        int Level,
        string Type,
        string Name,
        int ByteSize,
        int MetaFlag);

    public sealed record SerializedField(string Name, SerializedValue Value);

    public sealed class SerializedValue
    {
        public SerializedValueKind Kind { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public bool BoolValue { get; init; }
        public long IntValue { get; init; }
        public ulong UIntValue { get; init; }
        public float Float32Value { get; init; }
        public double Float64Value { get; init; }
        public string? StringValue { get; init; }
        public byte[]? BytesValue { get; init; }
        public IReadOnlyList<SerializedValue>? ArrayItems { get; init; }
        public IReadOnlyList<SerializedField>? ObjectFields { get; init; }
        public int PPtrFileId { get; init; }
        public long PPtrPathId { get; init; }

        public static SerializedValue Null() => new() { Kind = SerializedValueKind.Null, TypeName = "null" };
        public static SerializedValue FromBool(bool v) => new() { Kind = SerializedValueKind.Bool, TypeName = "bool", BoolValue = v };
        public static SerializedValue FromInt8(sbyte v) => new() { Kind = SerializedValueKind.Int8, TypeName = "SInt8", IntValue = v };
        public static SerializedValue FromUInt8(byte v) => new() { Kind = SerializedValueKind.UInt8, TypeName = "UInt8", UIntValue = v };
        public static SerializedValue FromInt16(short v) => new() { Kind = SerializedValueKind.Int16, TypeName = "SInt16", IntValue = v };
        public static SerializedValue FromUInt16(ushort v) => new() { Kind = SerializedValueKind.UInt16, TypeName = "UInt16", UIntValue = v };
        public static SerializedValue FromInt32(int v) => new() { Kind = SerializedValueKind.Int32, TypeName = "SInt32", IntValue = v };
        public static SerializedValue FromUInt32(uint v) => new() { Kind = SerializedValueKind.UInt32, TypeName = "UInt32", UIntValue = v };
        public static SerializedValue FromInt64(long v) => new() { Kind = SerializedValueKind.Int64, TypeName = "SInt64", IntValue = v };
        public static SerializedValue FromUInt64(ulong v) => new() { Kind = SerializedValueKind.UInt64, TypeName = "UInt64", UIntValue = v };
        public static SerializedValue FromFloat32(float v) => new() { Kind = SerializedValueKind.Float32, TypeName = "float", Float32Value = v };
        public static SerializedValue FromFloat64(double v) => new() { Kind = SerializedValueKind.Float64, TypeName = "double", Float64Value = v };
        public static SerializedValue FromString(string v) => new() { Kind = SerializedValueKind.String, TypeName = "string", StringValue = v };
        public static SerializedValue FromBytes(byte[] v) => new() { Kind = SerializedValueKind.ByteArray, TypeName = "byte[]", BytesValue = v };
        public static SerializedValue FromArray(IReadOnlyList<SerializedValue> items) => new() { Kind = SerializedValueKind.Array, TypeName = "Array", ArrayItems = items };
        public static SerializedValue FromObject(string typeName, IReadOnlyList<SerializedField> fields) => new() { Kind = SerializedValueKind.Object, TypeName = typeName, ObjectFields = fields };
        public static SerializedValue FromPPtr(int fileId, long pathId, string typeName = "PPtr<Object>") => new() { Kind = SerializedValueKind.PPtr, TypeName = typeName, PPtrFileId = fileId, PPtrPathId = pathId };
    }

    public sealed class SerializedAssetDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public int ClassId { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public string AssetName { get; set; } = string.Empty;
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public string UnityVersion { get; set; } = string.Empty;
        public string Platform { get; set; } = string.Empty;
        public bool HasTypeTree { get; set; }
        public IReadOnlyList<TypeTreeSchemaNode> TypeTreeSchema { get; set; } = Array.Empty<TypeTreeSchemaNode>();
        public SerializedValue Root { get; set; } = SerializedValue.Null();
    }

    /// <summary>
    /// Exports Unity object TypeTree / serialized structures to deterministic JSON
    /// and a documented deterministic binary representation (ASBD v1) with round-trip reader and verifier.
    ///
    /// Binary Format (ASBD v1, little-endian):
    ///   [4 bytes]  Magic = "ASBD" (0x41, 0x53, 0x42, 0x44)
    ///   [uint16]   Version = 1
    ///   [uint16]   Flags (bit 0 = hasTypeTreeSchema)
    ///   [int32]    StringTableCount
    ///              Repeated StringTableCount times (sorted ordinal):
    ///                [int32] utf8ByteLength, [byte[utf8ByteLength]] utf8Bytes
    ///   [int32]    TypeTableCount
    ///              Repeated TypeTableCount times (sorted by typeName ordinal, then valueKind):
    ///                [int32] typeNameStringIdx, [byte] valueKind
    ///   Header:
    ///     [int32]  ClassId
    ///     [int64]  PathId
    ///     [int32]  TypeNameStringIdx
    ///     [int32]  AssetNameStringIdx
    ///     [int32]  SourceFileStringIdx
    ///     [int32]  UnityVersionStringIdx
    ///     [int32]  PlatformStringIdx
    ///   TypeTreeSchema (present when Flags bit 0 is set):
    ///     [int32]  NodeCount
    ///              Repeated NodeCount times:
    ///                [int32] level, [int32] typeStrIdx, [int32] nameStrIdx, [int32] byteSize, [int32] metaFlag
    ///   RootValue:
    ///     Encoded recursively as [byte kind] + kind-specific payload.
    /// </summary>
    public static class SerializedAssetDataExporter
    {
        public static readonly byte[] BinaryMagic = { (byte)'A', (byte)'S', (byte)'B', (byte)'D' };
        public const ushort BinaryFormatVersion = 1;
        private const ushort FlagHasTypeTree = 1;

        public static SerializedAssetDocument Extract(Object unityObject, TypeTree? overrideTypeTree = null)
        {
            ArgumentNullException.ThrowIfNull(unityObject);

            var typeTree = overrideTypeTree ?? unityObject.serializedType?.m_Type;
            OrderedDictionary? dict = typeTree != null ? unityObject.ToType(typeTree) : unityObject.ToType();
            string assetName = unityObject is NamedObject named ? (named.m_Name ?? string.Empty) : string.Empty;
            string typeName = typeTree?.m_Nodes != null && typeTree.m_Nodes.Count > 0
                ? (typeTree.m_Nodes[0].m_Type ?? unityObject.type.ToString())
                : unityObject.type.ToString();

            var schemaNodes = ExtractTypeTreeSchema(typeTree);
            var rootValue = dict != null
                ? ConvertOrderedDictionary(dict, typeName)
                : SerializedValue.Null();

            return new SerializedAssetDocument
            {
                SchemaVersion = 1,
                ClassId = (int)unityObject.type,
                TypeName = typeName,
                AssetName = assetName,
                PathId = unityObject.m_PathID,
                SourceFile = unityObject.assetsFile?.fileName ?? string.Empty,
                UnityVersion = unityObject.assetsFile?.unityVersion ?? string.Empty,
                Platform = unityObject.platform.ToString(),
                HasTypeTree = schemaNodes.Count > 0,
                TypeTreeSchema = schemaNodes,
                Root = rootValue
            };
        }

        public static SerializedAssetDocument ExtractFromDictionary(
            OrderedDictionary fields,
            int classId,
            string typeName,
            string assetName,
            long pathId,
            string sourceFile = "",
            string unityVersion = "",
            string platform = "",
            TypeTree? typeTree = null)
        {
            ArgumentNullException.ThrowIfNull(fields);

            var schemaNodes = ExtractTypeTreeSchema(typeTree);
            return new SerializedAssetDocument
            {
                SchemaVersion = 1,
                ClassId = classId,
                TypeName = typeName ?? string.Empty,
                AssetName = assetName ?? string.Empty,
                PathId = pathId,
                SourceFile = sourceFile ?? string.Empty,
                UnityVersion = unityVersion ?? string.Empty,
                Platform = platform ?? string.Empty,
                HasTypeTree = schemaNodes.Count > 0,
                TypeTreeSchema = schemaNodes,
                Root = ConvertOrderedDictionary(fields, typeName ?? "Object")
            };
        }

        public static string SerializeToJson(SerializedAssetDocument document, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(document);

            using var ms = new MemoryStream();
            var writerOptions = new JsonWriterOptions
            {
                Indented = indented
            };

            using (var writer = new Utf8JsonWriter(ms, writerOptions))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", document.SchemaVersion);
                writer.WriteNumber("classId", document.ClassId);
                writer.WriteString("typeName", document.TypeName);
                writer.WriteString("assetName", document.AssetName);
                writer.WriteNumber("pathId", document.PathId);
                writer.WriteString("sourceFile", document.SourceFile);
                writer.WriteString("unityVersion", document.UnityVersion);
                writer.WriteString("platform", document.Platform);
                writer.WriteBoolean("hasTypeTree", document.HasTypeTree);

                if (document.TypeTreeSchema.Count > 0)
                {
                    writer.WriteStartArray("typeTreeSchema");
                    for (int i = 0; i < document.TypeTreeSchema.Count; i++)
                    {
                        var node = document.TypeTreeSchema[i];
                        writer.WriteStartObject();
                        writer.WriteNumber("level", node.Level);
                        writer.WriteString("type", node.Type);
                        writer.WriteString("name", node.Name);
                        writer.WriteNumber("byteSize", node.ByteSize);
                        writer.WriteNumber("metaFlag", node.MetaFlag);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }

                writer.WritePropertyName("fields");
                WriteJsonValue(writer, document.Root);
                writer.WriteEndObject();
            }

            string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            return SpecializedExportJson.NormalizeNewLines(json);
        }

        public static string WriteJsonFile(SerializedAssetDocument document, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(document);
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, SerializeToJson(document, indented), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return fullPath;
        }

        public static byte[] SerializeToBinary(SerializedAssetDocument document)
        {
            ArgumentNullException.ThrowIfNull(document);
            using var ms = new MemoryStream(1024);
            WriteBinary(document, ms);
            return ms.ToArray();
        }

        public static string WriteBinaryFile(SerializedAssetDocument document, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(document);
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
            WriteBinary(document, fs);
            return fullPath;
        }

        public static void WriteBinary(SerializedAssetDocument document, Stream stream)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(stream);

            var stringSet = new HashSet<string>(StringComparer.Ordinal);
            var typeSet = new HashSet<(string TypeName, SerializedValueKind Kind)>();

            CollectStringsAndTypes(document, stringSet, typeSet);

            var sortedStrings = new List<string>(stringSet);
            sortedStrings.Sort(StringComparer.Ordinal);
            var stringIndex = new Dictionary<string, int>(sortedStrings.Count, StringComparer.Ordinal);
            for (int i = 0; i < sortedStrings.Count; i++)
            {
                stringIndex[sortedStrings[i]] = i;
            }

            var sortedTypes = new List<(string TypeName, SerializedValueKind Kind)>(typeSet);
            sortedTypes.Sort(static (a, b) =>
            {
                int cmp = string.CompareOrdinal(a.TypeName, b.TypeName);
                return cmp != 0 ? cmp : ((byte)a.Kind).CompareTo((byte)b.Kind);
            });
            var typeIndex = new Dictionary<(string TypeName, SerializedValueKind Kind), int>(sortedTypes.Count);
            for (int i = 0; i < sortedTypes.Count; i++)
            {
                typeIndex[sortedTypes[i]] = i;
            }

            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

            // Magic, version, flags
            writer.Write(BinaryMagic);
            writer.Write(BinaryFormatVersion);
            ushort flags = document.TypeTreeSchema.Count > 0 ? FlagHasTypeTree : (ushort)0;
            writer.Write(flags);

            // Canonical string table
            writer.Write(sortedStrings.Count);
            for (int i = 0; i < sortedStrings.Count; i++)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(sortedStrings[i]);
                writer.Write(utf8.Length);
                writer.Write(utf8);
            }

            // Canonical type table
            writer.Write(sortedTypes.Count);
            for (int i = 0; i < sortedTypes.Count; i++)
            {
                writer.Write(stringIndex[sortedTypes[i].TypeName]);
                writer.Write((byte)sortedTypes[i].Kind);
            }

            // Header
            writer.Write(document.ClassId);
            writer.Write(document.PathId);
            writer.Write(stringIndex[document.TypeName ?? string.Empty]);
            writer.Write(stringIndex[document.AssetName ?? string.Empty]);
            writer.Write(stringIndex[document.SourceFile ?? string.Empty]);
            writer.Write(stringIndex[document.UnityVersion ?? string.Empty]);
            writer.Write(stringIndex[document.Platform ?? string.Empty]);

            // Optional TypeTree schema table
            if ((flags & FlagHasTypeTree) != 0)
            {
                writer.Write(document.TypeTreeSchema.Count);
                for (int i = 0; i < document.TypeTreeSchema.Count; i++)
                {
                    var node = document.TypeTreeSchema[i];
                    writer.Write(node.Level);
                    writer.Write(stringIndex[node.Type ?? string.Empty]);
                    writer.Write(stringIndex[node.Name ?? string.Empty]);
                    writer.Write(node.ByteSize);
                    writer.Write(node.MetaFlag);
                }
            }

            // Typed value tree
            WriteBinaryValue(writer, document.Root, stringIndex, typeIndex);
        }

        public static SerializedAssetDocument ReadBinary(ReadOnlySpan<byte> data)
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            return ReadBinary(ms);
        }

        public static SerializedAssetDocument ReadBinary(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

            byte[] magic = reader.ReadBytes(4);
            if (magic.Length != 4
                || magic[0] != BinaryMagic[0]
                || magic[1] != BinaryMagic[1]
                || magic[2] != BinaryMagic[2]
                || magic[3] != BinaryMagic[3])
            {
                throw new InvalidDataException("Invalid ASBD binary magic header.");
            }

            ushort version = reader.ReadUInt16();
            if (version != BinaryFormatVersion)
            {
                throw new InvalidDataException($"Unsupported ASBD binary version: {version}.");
            }

            ushort flags = reader.ReadUInt16();

            int stringCount = reader.ReadInt32();
            if (stringCount < 0)
            {
                throw new InvalidDataException($"Invalid string table count: {stringCount}.");
            }
            var strings = new string[stringCount];
            for (int i = 0; i < stringCount; i++)
            {
                int byteLen = reader.ReadInt32();
                if (byteLen < 0)
                {
                    throw new InvalidDataException($"Invalid UTF-8 string length: {byteLen}.");
                }
                byte[] utf8 = reader.ReadBytes(byteLen);
                if (utf8.Length != byteLen)
                {
                    throw new EndOfStreamException("Unexpected end of stream while reading string table.");
                }
                strings[i] = Encoding.UTF8.GetString(utf8);
            }

            int typeCount = reader.ReadInt32();
            if (typeCount < 0)
            {
                throw new InvalidDataException($"Invalid type table count: {typeCount}.");
            }
            var types = new (string TypeName, SerializedValueKind Kind)[typeCount];
            for (int i = 0; i < typeCount; i++)
            {
                int nameIdx = reader.ReadInt32();
                var kind = (SerializedValueKind)reader.ReadByte();
                types[i] = (ReadStringRef(strings, nameIdx), kind);
            }

            int classId = reader.ReadInt32();
            long pathId = reader.ReadInt64();
            string typeName = ReadStringRef(strings, reader.ReadInt32());
            string assetName = ReadStringRef(strings, reader.ReadInt32());
            string sourceFile = ReadStringRef(strings, reader.ReadInt32());
            string unityVersion = ReadStringRef(strings, reader.ReadInt32());
            string platform = ReadStringRef(strings, reader.ReadInt32());

            var schemaNodes = Array.Empty<TypeTreeSchemaNode>();
            bool hasTypeTree = (flags & FlagHasTypeTree) != 0;
            if (hasTypeTree)
            {
                int nodeCount = reader.ReadInt32();
                if (nodeCount < 0)
                {
                    throw new InvalidDataException($"Invalid TypeTree node count: {nodeCount}.");
                }
                schemaNodes = new TypeTreeSchemaNode[nodeCount];
                for (int i = 0; i < nodeCount; i++)
                {
                    int level = reader.ReadInt32();
                    string nodeType = ReadStringRef(strings, reader.ReadInt32());
                    string nodeName = ReadStringRef(strings, reader.ReadInt32());
                    int byteSize = reader.ReadInt32();
                    int metaFlag = reader.ReadInt32();
                    schemaNodes[i] = new TypeTreeSchemaNode(level, nodeType, nodeName, byteSize, metaFlag);
                }
            }

            var root = ReadBinaryValue(reader, strings, types);

            return new SerializedAssetDocument
            {
                SchemaVersion = 1,
                ClassId = classId,
                TypeName = typeName,
                AssetName = assetName,
                PathId = pathId,
                SourceFile = sourceFile,
                UnityVersion = unityVersion,
                Platform = platform,
                HasTypeTree = hasTypeTree,
                TypeTreeSchema = schemaNodes,
                Root = root
            };
        }

        public static bool VerifyRoundTrip(
            SerializedAssetDocument expected,
            ReadOnlySpan<byte> binaryData,
            out string? mismatchReason)
        {
            ArgumentNullException.ThrowIfNull(expected);
            try
            {
                var actual = ReadBinary(binaryData);
                return AreDocumentsEqual(expected, actual, out mismatchReason);
            }
            catch (Exception ex)
            {
                mismatchReason = $"Binary read failed: {ex.Message}";
                return false;
            }
        }

        public static bool AreDocumentsEqual(
            SerializedAssetDocument expected,
            SerializedAssetDocument actual,
            out string? mismatchReason)
        {
            if (expected.ClassId != actual.ClassId) { mismatchReason = $"ClassId mismatch: {expected.ClassId} != {actual.ClassId}"; return false; }
            if (expected.PathId != actual.PathId) { mismatchReason = $"PathId mismatch: {expected.PathId} != {actual.PathId}"; return false; }
            if (!string.Equals(expected.TypeName, actual.TypeName, StringComparison.Ordinal)) { mismatchReason = $"TypeName mismatch: '{expected.TypeName}' != '{actual.TypeName}'"; return false; }
            if (!string.Equals(expected.AssetName, actual.AssetName, StringComparison.Ordinal)) { mismatchReason = $"AssetName mismatch: '{expected.AssetName}' != '{actual.AssetName}'"; return false; }
            if (!string.Equals(expected.SourceFile, actual.SourceFile, StringComparison.Ordinal)) { mismatchReason = $"SourceFile mismatch: '{expected.SourceFile}' != '{actual.SourceFile}'"; return false; }
            if (!string.Equals(expected.UnityVersion, actual.UnityVersion, StringComparison.Ordinal)) { mismatchReason = $"UnityVersion mismatch: '{expected.UnityVersion}' != '{actual.UnityVersion}'"; return false; }
            if (!string.Equals(expected.Platform, actual.Platform, StringComparison.Ordinal)) { mismatchReason = $"Platform mismatch: '{expected.Platform}' != '{actual.Platform}'"; return false; }
            if (expected.TypeTreeSchema.Count != actual.TypeTreeSchema.Count) { mismatchReason = $"TypeTreeSchema count mismatch: {expected.TypeTreeSchema.Count} != {actual.TypeTreeSchema.Count}"; return false; }

            for (int i = 0; i < expected.TypeTreeSchema.Count; i++)
            {
                if (expected.TypeTreeSchema[i] != actual.TypeTreeSchema[i])
                {
                    mismatchReason = $"TypeTreeSchema[{i}] mismatch.";
                    return false;
                }
            }

            return AreValuesEqual(expected.Root, actual.Root, "$", out mismatchReason);
        }

        private static bool AreValuesEqual(SerializedValue a, SerializedValue b, string path, out string? mismatchReason)
        {
            if (a.Kind != b.Kind)
            {
                mismatchReason = $"{path}: Kind mismatch ({a.Kind} != {b.Kind}).";
                return false;
            }

            switch (a.Kind)
            {
                case SerializedValueKind.Null:
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.Bool:
                    if (a.BoolValue != b.BoolValue) { mismatchReason = $"{path}: Bool mismatch."; return false; }
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.Int8:
                case SerializedValueKind.Int16:
                case SerializedValueKind.Int32:
                case SerializedValueKind.Int64:
                    if (a.IntValue != b.IntValue) { mismatchReason = $"{path}: Int mismatch ({a.IntValue} != {b.IntValue})."; return false; }
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.UInt8:
                case SerializedValueKind.UInt16:
                case SerializedValueKind.UInt32:
                case SerializedValueKind.UInt64:
                    if (a.UIntValue != b.UIntValue) { mismatchReason = $"{path}: UInt mismatch ({a.UIntValue} != {b.UIntValue})."; return false; }
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.Float32:
                    if (BitConverter.SingleToInt32Bits(a.Float32Value) != BitConverter.SingleToInt32Bits(b.Float32Value))
                    {
                        mismatchReason = $"{path}: Float32 mismatch ({a.Float32Value} != {b.Float32Value}).";
                        return false;
                    }
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.Float64:
                    if (BitConverter.DoubleToInt64Bits(a.Float64Value) != BitConverter.DoubleToInt64Bits(b.Float64Value))
                    {
                        mismatchReason = $"{path}: Float64 mismatch ({a.Float64Value} != {b.Float64Value}).";
                        return false;
                    }
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.String:
                    if (!string.Equals(a.StringValue, b.StringValue, StringComparison.Ordinal))
                    {
                        mismatchReason = $"{path}: String mismatch.";
                        return false;
                    }
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.ByteArray:
                    if (!a.BytesValue.AsSpan().SequenceEqual(b.BytesValue.AsSpan()))
                    {
                        mismatchReason = $"{path}: ByteArray mismatch.";
                        return false;
                    }
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.PPtr:
                    if (a.PPtrFileId != b.PPtrFileId || a.PPtrPathId != b.PPtrPathId || !string.Equals(a.TypeName, b.TypeName, StringComparison.Ordinal))
                    {
                        mismatchReason = $"{path}: PPtr mismatch (({a.PPtrFileId},{a.PPtrPathId}) != ({b.PPtrFileId},{b.PPtrPathId})).";
                        return false;
                    }
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.Array:
                    int countA = a.ArrayItems?.Count ?? 0;
                    int countB = b.ArrayItems?.Count ?? 0;
                    if (countA != countB)
                    {
                        mismatchReason = $"{path}: Array length mismatch ({countA} != {countB}).";
                        return false;
                    }
                    for (int i = 0; i < countA; i++)
                    {
                        if (!AreValuesEqual(a.ArrayItems![i], b.ArrayItems![i], $"{path}[{i}]", out mismatchReason))
                        {
                            return false;
                        }
                    }
                    mismatchReason = null;
                    return true;
                case SerializedValueKind.Object:
                    if (!string.Equals(a.TypeName, b.TypeName, StringComparison.Ordinal))
                    {
                        mismatchReason = $"{path}: Object TypeName mismatch ('{a.TypeName}' != '{b.TypeName}').";
                        return false;
                    }
                    int fCountA = a.ObjectFields?.Count ?? 0;
                    int fCountB = b.ObjectFields?.Count ?? 0;
                    if (fCountA != fCountB)
                    {
                        mismatchReason = $"{path}: Object field count mismatch ({fCountA} != {fCountB}).";
                        return false;
                    }
                    for (int i = 0; i < fCountA; i++)
                    {
                        var fa = a.ObjectFields![i];
                        var fb = b.ObjectFields![i];
                        if (!string.Equals(fa.Name, fb.Name, StringComparison.Ordinal))
                        {
                            mismatchReason = $"{path}: Field name mismatch ('{fa.Name}' != '{fb.Name}').";
                            return false;
                        }
                        if (!AreValuesEqual(fa.Value, fb.Value, $"{path}.{fa.Name}", out mismatchReason))
                        {
                            return false;
                        }
                    }
                    mismatchReason = null;
                    return true;
                default:
                    mismatchReason = $"{path}: Unknown value kind {a.Kind}.";
                    return false;
            }
        }

        private static List<TypeTreeSchemaNode> ExtractTypeTreeSchema(TypeTree? typeTree)
        {
            var nodes = new List<TypeTreeSchemaNode>();
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return nodes;
            }

            for (int i = 0; i < typeTree.m_Nodes.Count; i++)
            {
                var n = typeTree.m_Nodes[i];
                nodes.Add(new TypeTreeSchemaNode(
                    n.m_Level,
                    n.m_Type ?? string.Empty,
                    n.m_Name ?? string.Empty,
                    n.m_ByteSize,
                    n.m_MetaFlag));
            }
            return nodes;
        }

        private static SerializedValue ConvertOrderedDictionary(OrderedDictionary dict, string typeName)
        {
            if (TryExtractPPtr(dict, out int fileId, out long pathId))
            {
                return SerializedValue.FromPPtr(fileId, pathId, string.IsNullOrEmpty(typeName) ? "PPtr<Object>" : typeName);
            }

            var fields = new List<SerializedField>(dict.Count);
            foreach (DictionaryEntry entry in dict)
            {
                string key = entry.Key?.ToString() ?? string.Empty;
                fields.Add(new SerializedField(key, ConvertObject(entry.Value)));
            }

            return SerializedValue.FromObject(string.IsNullOrEmpty(typeName) ? "Object" : typeName, fields);
        }

        private static SerializedValue ConvertObject(object? value)
        {
            switch (value)
            {
                case null:
                    return SerializedValue.Null();
                case SerializedValue sv:
                    return sv;
                case bool b:
                    return SerializedValue.FromBool(b);
                case sbyte sb:
                    return SerializedValue.FromInt8(sb);
                case byte u8:
                    return SerializedValue.FromUInt8(u8);
                case short i16:
                    return SerializedValue.FromInt16(i16);
                case ushort u16:
                    return SerializedValue.FromUInt16(u16);
                case int i32:
                    return SerializedValue.FromInt32(i32);
                case uint u32:
                    return SerializedValue.FromUInt32(u32);
                case long i64:
                    return SerializedValue.FromInt64(i64);
                case ulong u64:
                    return SerializedValue.FromUInt64(u64);
                case float f32:
                    return SerializedValue.FromFloat32(f32);
                case double f64:
                    return SerializedValue.FromFloat64(f64);
                case char ch:
                    return SerializedValue.FromString(ch.ToString());
                case string str:
                    return SerializedValue.FromString(str);
                case byte[] bytes:
                    return SerializedValue.FromBytes(bytes);
                case OrderedDictionary od:
                    return ConvertOrderedDictionary(od, "Object");
                case KeyValuePair<object, object> kvp:
                    return SerializedValue.FromObject("Pair", new[]
                    {
                        new SerializedField("first", ConvertObject(kvp.Key)),
                        new SerializedField("second", ConvertObject(kvp.Value))
                    });
                case IEnumerable enumerable:
                {
                    var items = new List<SerializedValue>();
                    foreach (var item in enumerable)
                    {
                        items.Add(ConvertObject(item));
                    }
                    return SerializedValue.FromArray(items);
                }
                default:
                    return SerializedValue.FromString(value.ToString() ?? string.Empty);
            }
        }

        private static bool TryExtractPPtr(OrderedDictionary dict, out int fileId, out long pathId)
        {
            fileId = 0;
            pathId = 0;
            if (dict.Count != 2 || !dict.Contains("m_FileID") || !dict.Contains("m_PathID"))
            {
                return false;
            }

            object? rawFileId = dict["m_FileID"];
            object? rawPathId = dict["m_PathID"];
            if (!TryConvertInt32(rawFileId, out fileId) || !TryConvertInt64(rawPathId, out pathId))
            {
                return false;
            }

            return true;
        }

        private static bool TryConvertInt32(object? value, out int result)
        {
            switch (value)
            {
                case int i: result = i; return true;
                case uint u when u <= int.MaxValue: result = (int)u; return true;
                case short s: result = s; return true;
                case long l when l >= int.MinValue && l <= int.MaxValue: result = (int)l; return true;
                default: result = 0; return false;
            }
        }

        private static bool TryConvertInt64(object? value, out long result)
        {
            switch (value)
            {
                case long l: result = l; return true;
                case int i: result = i; return true;
                case uint u: result = u; return true;
                case ulong ul when ul <= long.MaxValue: result = (long)ul; return true;
                default: result = 0; return false;
            }
        }

        private static void WriteJsonValue(Utf8JsonWriter writer, SerializedValue value)
        {
            switch (value.Kind)
            {
                case SerializedValueKind.Null:
                    writer.WriteNullValue();
                    break;
                case SerializedValueKind.Bool:
                    writer.WriteBooleanValue(value.BoolValue);
                    break;
                case SerializedValueKind.Int8:
                case SerializedValueKind.Int16:
                case SerializedValueKind.Int32:
                case SerializedValueKind.Int64:
                    writer.WriteNumberValue(value.IntValue);
                    break;
                case SerializedValueKind.UInt8:
                case SerializedValueKind.UInt16:
                case SerializedValueKind.UInt32:
                case SerializedValueKind.UInt64:
                    writer.WriteNumberValue(value.UIntValue);
                    break;
                case SerializedValueKind.Float32:
                    if (float.IsFinite(value.Float32Value))
                        writer.WriteNumberValue(value.Float32Value);
                    else
                        writer.WriteStringValue(value.Float32Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case SerializedValueKind.Float64:
                    if (double.IsFinite(value.Float64Value))
                        writer.WriteNumberValue(value.Float64Value);
                    else
                        writer.WriteStringValue(value.Float64Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case SerializedValueKind.String:
                    writer.WriteStringValue(value.StringValue ?? string.Empty);
                    break;
                case SerializedValueKind.ByteArray:
                    writer.WriteStartObject();
                    writer.WriteString("$bytesBase64", Convert.ToBase64String(value.BytesValue ?? Array.Empty<byte>()));
                    writer.WriteNumber("length", value.BytesValue?.Length ?? 0);
                    writer.WriteEndObject();
                    break;
                case SerializedValueKind.PPtr:
                    writer.WriteStartObject();
                    writer.WriteBoolean("$pptr", true);
                    writer.WriteString("type", value.TypeName);
                    writer.WriteNumber("fileID", value.PPtrFileId);
                    writer.WriteNumber("pathID", value.PPtrPathId);
                    writer.WriteEndObject();
                    break;
                case SerializedValueKind.Array:
                    writer.WriteStartArray();
                    if (value.ArrayItems != null)
                    {
                        for (int i = 0; i < value.ArrayItems.Count; i++)
                        {
                            WriteJsonValue(writer, value.ArrayItems[i]);
                        }
                    }
                    writer.WriteEndArray();
                    break;
                case SerializedValueKind.Object:
                    writer.WriteStartObject();
                    if (value.ObjectFields != null)
                    {
                        for (int i = 0; i < value.ObjectFields.Count; i++)
                        {
                            var field = value.ObjectFields[i];
                            writer.WritePropertyName(field.Name);
                            WriteJsonValue(writer, field.Value);
                        }
                    }
                    writer.WriteEndObject();
                    break;
            }
        }

        private static void CollectStringsAndTypes(
            SerializedAssetDocument doc,
            HashSet<string> strings,
            HashSet<(string TypeName, SerializedValueKind Kind)> types)
        {
            strings.Add(doc.TypeName ?? string.Empty);
            strings.Add(doc.AssetName ?? string.Empty);
            strings.Add(doc.SourceFile ?? string.Empty);
            strings.Add(doc.UnityVersion ?? string.Empty);
            strings.Add(doc.Platform ?? string.Empty);

            for (int i = 0; i < doc.TypeTreeSchema.Count; i++)
            {
                strings.Add(doc.TypeTreeSchema[i].Type ?? string.Empty);
                strings.Add(doc.TypeTreeSchema[i].Name ?? string.Empty);
            }

            CollectValueStringsAndTypes(doc.Root, strings, types);
        }

        private static void CollectValueStringsAndTypes(
            SerializedValue value,
            HashSet<string> strings,
            HashSet<(string TypeName, SerializedValueKind Kind)> types)
        {
            switch (value.Kind)
            {
                case SerializedValueKind.String:
                    strings.Add(value.StringValue ?? string.Empty);
                    break;
                case SerializedValueKind.PPtr:
                    strings.Add(value.TypeName ?? string.Empty);
                    types.Add((value.TypeName ?? string.Empty, SerializedValueKind.PPtr));
                    break;
                case SerializedValueKind.Array:
                    if (value.ArrayItems != null)
                    {
                        for (int i = 0; i < value.ArrayItems.Count; i++)
                        {
                            CollectValueStringsAndTypes(value.ArrayItems[i], strings, types);
                        }
                    }
                    break;
                case SerializedValueKind.Object:
                    strings.Add(value.TypeName ?? string.Empty);
                    types.Add((value.TypeName ?? string.Empty, SerializedValueKind.Object));
                    if (value.ObjectFields != null)
                    {
                        for (int i = 0; i < value.ObjectFields.Count; i++)
                        {
                            strings.Add(value.ObjectFields[i].Name ?? string.Empty);
                            CollectValueStringsAndTypes(value.ObjectFields[i].Value, strings, types);
                        }
                    }
                    break;
            }
        }

        private static void WriteBinaryValue(
            BinaryWriter writer,
            SerializedValue value,
            Dictionary<string, int> stringIndex,
            Dictionary<(string TypeName, SerializedValueKind Kind), int> typeIndex)
        {
            writer.Write((byte)value.Kind);
            switch (value.Kind)
            {
                case SerializedValueKind.Null:
                    break;
                case SerializedValueKind.Bool:
                    writer.Write(value.BoolValue);
                    break;
                case SerializedValueKind.Int8:
                    writer.Write((sbyte)value.IntValue);
                    break;
                case SerializedValueKind.UInt8:
                    writer.Write((byte)value.UIntValue);
                    break;
                case SerializedValueKind.Int16:
                    writer.Write((short)value.IntValue);
                    break;
                case SerializedValueKind.UInt16:
                    writer.Write((ushort)value.UIntValue);
                    break;
                case SerializedValueKind.Int32:
                    writer.Write((int)value.IntValue);
                    break;
                case SerializedValueKind.UInt32:
                    writer.Write((uint)value.UIntValue);
                    break;
                case SerializedValueKind.Int64:
                    writer.Write(value.IntValue);
                    break;
                case SerializedValueKind.UInt64:
                    writer.Write(value.UIntValue);
                    break;
                case SerializedValueKind.Float32:
                    writer.Write(value.Float32Value);
                    break;
                case SerializedValueKind.Float64:
                    writer.Write(value.Float64Value);
                    break;
                case SerializedValueKind.String:
                    writer.Write(stringIndex[value.StringValue ?? string.Empty]);
                    break;
                case SerializedValueKind.ByteArray:
                    byte[] bytes = value.BytesValue ?? Array.Empty<byte>();
                    writer.Write(bytes.Length);
                    writer.Write(bytes);
                    break;
                case SerializedValueKind.Array:
                    int count = value.ArrayItems?.Count ?? 0;
                    writer.Write(count);
                    for (int i = 0; i < count; i++)
                    {
                        WriteBinaryValue(writer, value.ArrayItems![i], stringIndex, typeIndex);
                    }
                    break;
                case SerializedValueKind.Object:
                    writer.Write(typeIndex[(value.TypeName ?? string.Empty, SerializedValueKind.Object)]);
                    int fieldCount = value.ObjectFields?.Count ?? 0;
                    writer.Write(fieldCount);
                    for (int i = 0; i < fieldCount; i++)
                    {
                        var field = value.ObjectFields![i];
                        writer.Write(stringIndex[field.Name ?? string.Empty]);
                        WriteBinaryValue(writer, field.Value, stringIndex, typeIndex);
                    }
                    break;
                case SerializedValueKind.PPtr:
                    writer.Write(typeIndex[(value.TypeName ?? string.Empty, SerializedValueKind.PPtr)]);
                    writer.Write(value.PPtrFileId);
                    writer.Write(value.PPtrPathId);
                    break;
                default:
                    throw new InvalidDataException($"Unsupported SerializedValueKind: {value.Kind}.");
            }
        }

        private static SerializedValue ReadBinaryValue(
            BinaryReader reader,
            string[] strings,
            (string TypeName, SerializedValueKind Kind)[] types)
        {
            var kind = (SerializedValueKind)reader.ReadByte();
            switch (kind)
            {
                case SerializedValueKind.Null:
                    return SerializedValue.Null();
                case SerializedValueKind.Bool:
                    return SerializedValue.FromBool(reader.ReadBoolean());
                case SerializedValueKind.Int8:
                    return SerializedValue.FromInt8(reader.ReadSByte());
                case SerializedValueKind.UInt8:
                    return SerializedValue.FromUInt8(reader.ReadByte());
                case SerializedValueKind.Int16:
                    return SerializedValue.FromInt16(reader.ReadInt16());
                case SerializedValueKind.UInt16:
                    return SerializedValue.FromUInt16(reader.ReadUInt16());
                case SerializedValueKind.Int32:
                    return SerializedValue.FromInt32(reader.ReadInt32());
                case SerializedValueKind.UInt32:
                    return SerializedValue.FromUInt32(reader.ReadUInt32());
                case SerializedValueKind.Int64:
                    return SerializedValue.FromInt64(reader.ReadInt64());
                case SerializedValueKind.UInt64:
                    return SerializedValue.FromUInt64(reader.ReadUInt64());
                case SerializedValueKind.Float32:
                    return SerializedValue.FromFloat32(reader.ReadSingle());
                case SerializedValueKind.Float64:
                    return SerializedValue.FromFloat64(reader.ReadDouble());
                case SerializedValueKind.String:
                    return SerializedValue.FromString(ReadStringRef(strings, reader.ReadInt32()));
                case SerializedValueKind.ByteArray:
                {
                    int len = reader.ReadInt32();
                    if (len < 0)
                    {
                        throw new InvalidDataException($"Invalid ByteArray length: {len}.");
                    }
                    byte[] bytes = reader.ReadBytes(len);
                    if (bytes.Length != len)
                    {
                        throw new EndOfStreamException("Unexpected end of stream while reading ByteArray.");
                    }
                    return SerializedValue.FromBytes(bytes);
                }
                case SerializedValueKind.Array:
                {
                    int count = reader.ReadInt32();
                    if (count < 0)
                    {
                        throw new InvalidDataException($"Invalid Array count: {count}.");
                    }
                    var items = new SerializedValue[count];
                    for (int i = 0; i < count; i++)
                    {
                        items[i] = ReadBinaryValue(reader, strings, types);
                    }
                    return SerializedValue.FromArray(items);
                }
                case SerializedValueKind.Object:
                {
                    int typeIdx = reader.ReadInt32();
                    if ((uint)typeIdx >= (uint)types.Length)
                    {
                        throw new InvalidDataException($"Type index out of range: {typeIdx}.");
                    }
                    string objTypeName = types[typeIdx].TypeName;
                    int fieldCount = reader.ReadInt32();
                    if (fieldCount < 0)
                    {
                        throw new InvalidDataException($"Invalid Object field count: {fieldCount}.");
                    }
                    var fields = new SerializedField[fieldCount];
                    for (int i = 0; i < fieldCount; i++)
                    {
                        string fieldName = ReadStringRef(strings, reader.ReadInt32());
                        var fieldVal = ReadBinaryValue(reader, strings, types);
                        fields[i] = new SerializedField(fieldName, fieldVal);
                    }
                    return SerializedValue.FromObject(objTypeName, fields);
                }
                case SerializedValueKind.PPtr:
                {
                    int typeIdx = reader.ReadInt32();
                    if ((uint)typeIdx >= (uint)types.Length)
                    {
                        throw new InvalidDataException($"Type index out of range: {typeIdx}.");
                    }
                    string pptrTypeName = types[typeIdx].TypeName;
                    int fileId = reader.ReadInt32();
                    long pathId = reader.ReadInt64();
                    return SerializedValue.FromPPtr(fileId, pathId, pptrTypeName);
                }
                default:
                    throw new InvalidDataException($"Unknown SerializedValueKind in binary stream: {(byte)kind}.");
            }
        }

        private static string ReadStringRef(string[] strings, int index)
        {
            if ((uint)index >= (uint)strings.Length)
            {
                throw new InvalidDataException($"String table index out of range: {index}.");
            }
            return strings[index];
        }
    }
}
