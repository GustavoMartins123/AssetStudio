#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using K4os.Compression.LZ4;

namespace AssetStudio
{
    public enum TpkCompressionType : byte
    {
        None = 0,
        Lz4 = 1,
        Lzma = 2,
        Brotli = 3
    }

    public enum TpkDataType : byte
    {
        TypeTreeInformation = 0
    }

    [Flags]
    public enum TpkUnityClassFlags : byte
    {
        None = 0,
        IsAbstract = 1 << 0,
        IsSealed = 1 << 1,
        IsEditorOnly = 1 << 2,
        IsReleaseOnly = 1 << 3,
        IsStripped = 1 << 4,
        Reserved = 1 << 5,
        HasEditorRootNode = 1 << 6,
        HasReleaseRootNode = 1 << 7
    }

    /// <summary>
    /// Packed Unity version matching the standard AssetRipper / AssetsTools TPK uint64 layout:
    /// (major &lt;&lt; 48) | (minor &lt;&lt; 32) | (build &lt;&lt; 16) | (type &lt;&lt; 8) | typeNumber.
    /// </summary>
    public readonly struct UnityVersionKey : IComparable<UnityVersionKey>, IEquatable<UnityVersionKey>
    {
        public const byte TypeAlpha = 0;
        public const byte TypeBeta = 1;
        public const byte TypeChina = 2;
        public const byte TypeFinal = 3;
        public const byte TypePatch = 4;
        public const byte TypeExperimental = 5;

        public ushort Major { get; }
        public ushort Minor { get; }
        public ushort Build { get; }
        public byte Type { get; }
        public byte TypeNumber { get; }

        public ulong PackedValue =>
            ((ulong)Major << 48) |
            ((ulong)Minor << 32) |
            ((ulong)Build << 16) |
            ((ulong)Type << 8) |
            TypeNumber;

        public bool IsZero => PackedValue == 0;

        public UnityVersionKey(ushort major, ushort minor, ushort build, byte type = TypeFinal, byte typeNumber = 0)
        {
            Major = major;
            Minor = minor;
            Build = build;
            Type = type;
            TypeNumber = typeNumber;
        }

        public static UnityVersionKey FromPacked(ulong packed) => new(
            (ushort)((packed >> 48) & 0xFFFF),
            (ushort)((packed >> 32) & 0xFFFF),
            (ushort)((packed >> 16) & 0xFFFF),
            (byte)((packed >> 8) & 0xFF),
            (byte)(packed & 0xFF));

        public static UnityVersionKey FromVersionArray(int[]? version, BuildType? buildType = null)
        {
            if (version == null || version.Length == 0)
            {
                return default;
            }

            ushort major = ClampToUInt16(version.Length > 0 ? version[0] : 0);
            ushort minor = ClampToUInt16(version.Length > 1 ? version[1] : 0);
            ushort build = ClampToUInt16(version.Length > 2 ? version[2] : 0);
            byte typeNumber = ClampToByte(version.Length > 3 ? version[3] : 0);

            if (major == 0 && minor == 0 && build == 0 && typeNumber == 0)
            {
                return default;
            }

            byte type = TypeFinal;
            if (buildType != null)
            {
                if (buildType.IsAlpha)
                {
                    type = TypeAlpha;
                }
                else if (buildType.IsPatch)
                {
                    type = TypePatch;
                }
            }

            return new UnityVersionKey(major, minor, build, type, typeNumber);
        }

        public static UnityVersionKey Parse(string versionText)
        {
            if (!TryParse(versionText, out var parsed))
            {
                throw new InvalidDataException($"Invalid Unity version string '{versionText}'.");
            }
            return parsed;
        }

        public static bool TryParse(string? versionText, out UnityVersionKey version) =>
            TryParseInternal(versionText, boundMode: 0, out version, out _);

        internal static bool TryParseWithDetail(string? versionText, out UnityVersionKey version, out bool hasExplicitBuildType) =>
            TryParseInternal(versionText, boundMode: 0, out version, out hasExplicitBuildType);

        internal static bool TryParseBound(string? versionText, bool isUpperBound, out UnityVersionKey version) =>
            TryParseInternal(versionText, boundMode: isUpperBound ? 1 : -1, out version, out _);

        private static bool TryParseInternal(string? versionText, int boundMode, out UnityVersionKey version, out bool hasExplicitBuildType)
        {
            version = default;
            hasExplicitBuildType = false;
            if (string.IsNullOrWhiteSpace(versionText))
            {
                return false;
            }

            ReadOnlySpan<char> span = versionText.AsSpan().Trim();
            int pos = 0;

            if (!TryReadNumber(span, ref pos, out int majorInt) || majorInt > ushort.MaxValue)
            {
                return false;
            }

            int minorInt = 0;
            int buildInt = boundMode > 0 ? ushort.MaxValue : 0;
            bool hasMinor = false;
            bool hasBuild = false;

            if (pos < span.Length && span[pos] == '.')
            {
                pos++;
                if (!TryReadNumber(span, ref pos, out minorInt) || minorInt > ushort.MaxValue)
                {
                    return false;
                }
                hasMinor = true;
            }

            if (pos < span.Length && span[pos] == '.')
            {
                pos++;
                if (!TryReadNumber(span, ref pos, out buildInt) || buildInt > ushort.MaxValue)
                {
                    return false;
                }
                hasBuild = true;
            }

            if (!hasMinor)
            {
                minorInt = boundMode > 0 ? ushort.MaxValue : 0;
                buildInt = boundMode > 0 ? ushort.MaxValue : 0;
            }
            else if (!hasBuild)
            {
                buildInt = boundMode > 0 ? ushort.MaxValue : 0;
            }

            byte type = boundMode switch
            {
                < 0 => 0,
                > 0 => byte.MaxValue,
                _ => TypeFinal
            };
            byte typeNumber = boundMode > 0 ? byte.MaxValue : (byte)0;

            if (pos < span.Length)
            {
                char ch = char.ToLowerInvariant(span[pos]);
                if (ch is 'a' or 'b' or 'c' or 'f' or 'p' or 'x' or 't')
                {
                    hasExplicitBuildType = true;
                    type = ch switch
                    {
                        'a' => TypeAlpha,
                        'b' => TypeBeta,
                        'c' => TypeChina,
                        'f' or 't' => TypeFinal,
                        'p' => TypePatch,
                        'x' => TypeExperimental,
                        _ => TypeFinal
                    };
                    pos++;
                    if (pos < span.Length)
                    {
                        if (!TryReadNumber(span, ref pos, out int typeNumInt) || typeNumInt > byte.MaxValue)
                        {
                            return false;
                        }
                        typeNumber = (byte)typeNumInt;
                    }
                    else
                    {
                        typeNumber = boundMode > 0 ? byte.MaxValue : (byte)0;
                    }
                }
                else if (span[pos] == '.')
                {
                    pos++;
                    if (!TryReadNumber(span, ref pos, out int typeNumInt) || typeNumInt > byte.MaxValue)
                    {
                        return false;
                    }
                    type = TypeFinal;
                    typeNumber = (byte)typeNumInt;
                }
                else
                {
                    return false;
                }
            }

            // Ignore optional suffix like "t1" after "2022.3.10f1" if present, otherwise require end of string.
            if (pos < span.Length)
            {
                char suffix = char.ToLowerInvariant(span[pos]);
                if (suffix == 't' && pos + 1 < span.Length && char.IsDigit(span[pos + 1]))
                {
                    pos++;
                    while (pos < span.Length && char.IsDigit(span[pos]))
                    {
                        pos++;
                    }
                }
            }

            if (pos != span.Length)
            {
                return false;
            }

            version = new UnityVersionKey((ushort)majorInt, (ushort)minorInt, (ushort)buildInt, type, typeNumber);
            return true;
        }

        private static bool TryReadNumber(ReadOnlySpan<char> span, ref int pos, out int value)
        {
            int start = pos;
            long acc = 0;
            while (pos < span.Length && span[pos] >= '0' && span[pos] <= '9')
            {
                acc = acc * 10 + (span[pos] - '0');
                if (acc > ushort.MaxValue)
                {
                    value = 0;
                    return false;
                }
                pos++;
            }
            if (pos == start)
            {
                value = 0;
                return false;
            }
            value = (int)acc;
            return true;
        }

        private static ushort ClampToUInt16(int value) => value <= 0 ? (ushort)0 : (value >= ushort.MaxValue ? ushort.MaxValue : (ushort)value);
        private static byte ClampToByte(int value) => value <= 0 ? (byte)0 : (value >= byte.MaxValue ? byte.MaxValue : (byte)value);

        public ulong DistanceTo(UnityVersionKey other) =>
            PackedValue >= other.PackedValue ? PackedValue - other.PackedValue : other.PackedValue - PackedValue;

        public int CompareTo(UnityVersionKey other) => PackedValue.CompareTo(other.PackedValue);
        public bool Equals(UnityVersionKey other) => PackedValue == other.PackedValue;
        public override bool Equals(object? obj) => obj is UnityVersionKey other && Equals(other);
        public override int GetHashCode() => PackedValue.GetHashCode();

        public static bool operator ==(UnityVersionKey left, UnityVersionKey right) => left.PackedValue == right.PackedValue;
        public static bool operator !=(UnityVersionKey left, UnityVersionKey right) => left.PackedValue != right.PackedValue;
        public static bool operator <(UnityVersionKey left, UnityVersionKey right) => left.PackedValue < right.PackedValue;
        public static bool operator <=(UnityVersionKey left, UnityVersionKey right) => left.PackedValue <= right.PackedValue;
        public static bool operator >(UnityVersionKey left, UnityVersionKey right) => left.PackedValue > right.PackedValue;
        public static bool operator >=(UnityVersionKey left, UnityVersionKey right) => left.PackedValue >= right.PackedValue;

        public override string ToString()
        {
            char typeChar = Type switch
            {
                TypeAlpha => 'a',
                TypeBeta => 'b',
                TypeChina => 'c',
                TypeFinal => 'f',
                TypePatch => 'p',
                TypeExperimental => 'x',
                _ => 'f'
            };
            return $"{Major}.{Minor}.{Build}{typeChar}{TypeNumber}";
        }
    }

    public sealed class ExternalTypeTreeSchemaDocument
    {
        public int SchemaVersion { get; set; } = JsonTypeTreeSchemaLoader.CurrentSchemaVersion;
        public string? UnityVersion { get; set; }
        public string? MinVersion { get; set; }
        public string? MaxVersion { get; set; }
        public List<ExternalTypeTreeClassSchema> Classes { get; set; } = new();
    }

    public sealed class ExternalTypeTreeClassSchema
    {
        public int ClassId { get; set; }
        public short? ScriptTypeIndex { get; set; }
        public string? ScriptHashHex { get; set; }
        public string? TypeHashHex { get; set; }
        public List<ExternalTypeTreeNodeSchema> Nodes { get; set; } = new();
    }

    public sealed class ExternalTypeTreeNodeSchema
    {
        public int Level { get; set; }
        public string Type { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int ByteSize { get; set; }
        public int? Index { get; set; }
        public int? TypeFlags { get; set; }
        public int Version { get; set; } = 1;
        public int MetaFlag { get; set; }
        public ulong? RefTypeHash { get; set; }
    }

    /// <summary>
    /// A single external TypeTree definition loaded from a JSON schema file or a binary .tpk package.
    /// Supports lazy materialization so large .tpk packages stay compact in memory.
    /// </summary>
    public sealed class ExternalTypeTreeEntry
    {
        private readonly TypeTree? materializedTree;
        private readonly Lazy<TypeTree>? lazyTree;

        public int ClassId { get; }
        public UnityVersionKey? UnityVersion { get; }
        public UnityVersionKey? MinVersion { get; }
        public UnityVersionKey? MaxVersion { get; }
        public short? ScriptTypeIndex { get; }
        public byte[]? ScriptHash { get; }
        public byte[]? TypeHash { get; }
        public string SourceName { get; }
        public bool IsFromTpk { get; }
        internal bool HasExplicitBuildType { get; }
        internal string? ScriptHashHex { get; }
        internal string? TypeHashHex { get; }

        public ExternalTypeTreeEntry(
            int classId,
            TypeTree tree,
            UnityVersionKey? unityVersion = null,
            UnityVersionKey? minVersion = null,
            UnityVersionKey? maxVersion = null,
            short? scriptTypeIndex = null,
            byte[]? scriptHash = null,
            byte[]? typeHash = null,
            string sourceName = "<memory>",
            bool isFromTpk = false,
            bool hasExplicitBuildType = true)
        {
            if (tree == null)
            {
                throw new ArgumentNullException(nameof(tree));
            }
            if (tree.m_Nodes == null || tree.m_Nodes.Count == 0)
            {
                throw new ArgumentException("External TypeTree must contain at least one node.", nameof(tree));
            }

            ClassId = classId;
            materializedTree = tree;
            UnityVersion = unityVersion;
            MinVersion = minVersion;
            MaxVersion = maxVersion;
            ScriptTypeIndex = scriptTypeIndex;
            ScriptHash = NormalizeHash(scriptHash, nameof(scriptHash));
            TypeHash = NormalizeHash(typeHash, nameof(typeHash));
            ScriptHashHex = ScriptHash != null ? Convert.ToHexString(ScriptHash) : null;
            TypeHashHex = TypeHash != null ? Convert.ToHexString(TypeHash) : null;
            SourceName = sourceName ?? "<memory>";
            IsFromTpk = isFromTpk;
            HasExplicitBuildType = hasExplicitBuildType;
        }

        internal ExternalTypeTreeEntry(
            int classId,
            Func<TypeTree> treeFactory,
            UnityVersionKey? unityVersion,
            string sourceName,
            bool isFromTpk)
        {
            ClassId = classId;
            lazyTree = new Lazy<TypeTree>(treeFactory, LazyThreadSafetyMode.ExecutionAndPublication);
            UnityVersion = unityVersion;
            SourceName = sourceName ?? "<memory>";
            IsFromTpk = isFromTpk;
            HasExplicitBuildType = true;
        }

        public TypeTree GetTypeTree() => materializedTree ?? lazyTree!.Value;

        internal bool HasVersionRange => MinVersion.HasValue || MaxVersion.HasValue;

        internal bool MatchesRange(UnityVersionKey target)
        {
            if (!HasVersionRange)
            {
                return false;
            }
            if (MinVersion.HasValue && target < MinVersion.Value)
            {
                return false;
            }
            if (MaxVersion.HasValue && target > MaxVersion.Value)
            {
                return false;
            }
            return true;
        }

        private static byte[]? NormalizeHash(byte[]? hash, string paramName)
        {
            if (hash == null || hash.Length == 0)
            {
                return null;
            }
            if (hash.Length != 16)
            {
                throw new ArgumentException($"Hash must be exactly 16 bytes, got {hash.Length}.", paramName);
            }
            if (IsAllZeroHash(hash))
            {
                return null;
            }
            return (byte[])hash.Clone();
        }

        internal static bool IsAllZeroHash(ReadOnlySpan<byte> hash)
        {
            for (int i = 0; i < hash.Length; i++)
            {
                if (hash[i] != 0)
                {
                    return false;
                }
            }
            return true;
        }
    }

    public static class JsonTypeTreeSchemaLoader
    {
        public const int CurrentSchemaVersion = 1;
        private const int MaxNodeDepth = 64;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static IReadOnlyList<ExternalTypeTreeEntry> LoadFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Schema file path must not be empty.", nameof(filePath));
            }
            string jsonText = File.ReadAllText(filePath, Encoding.UTF8);
            return LoadJson(jsonText, Path.GetFileName(filePath));
        }

        public static IReadOnlyList<ExternalTypeTreeEntry> LoadJson(string jsonText, string sourceName = "<memory>")
        {
            if (string.IsNullOrWhiteSpace(jsonText))
            {
                throw new InvalidDataException($"External TypeTree schema JSON '{sourceName}' is empty.");
            }

            ExternalTypeTreeSchemaDocument? doc;
            try
            {
                doc = JsonSerializer.Deserialize<ExternalTypeTreeSchemaDocument>(jsonText, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Failed to parse TypeTree schema JSON '{sourceName}': {ex.Message}", ex);
            }

            if (doc == null)
            {
                throw new InvalidDataException($"External TypeTree schema JSON '{sourceName}' deserialized to null.");
            }

            if (doc.SchemaVersion <= 0)
            {
                throw new InvalidDataException($"Invalid schemaVersion {doc.SchemaVersion} in '{sourceName}'.");
            }
            if (doc.SchemaVersion != CurrentSchemaVersion)
            {
                throw new NotSupportedException($"Unsupported external TypeTree schemaVersion {doc.SchemaVersion} in '{sourceName}' (supported: {CurrentSchemaVersion}).");
            }

            UnityVersionKey? exactVersion = null;
            bool hasExplicitBuildType = true;
            if (!string.IsNullOrWhiteSpace(doc.UnityVersion))
            {
                if (!UnityVersionKey.TryParseWithDetail(doc.UnityVersion, out var parsed, out hasExplicitBuildType))
                {
                    throw new InvalidDataException($"Invalid unityVersion '{doc.UnityVersion}' in '{sourceName}'.");
                }
                exactVersion = parsed;
            }

            UnityVersionKey? minVersion = null;
            if (!string.IsNullOrWhiteSpace(doc.MinVersion))
            {
                if (!UnityVersionKey.TryParseBound(doc.MinVersion, isUpperBound: false, out var parsedMin))
                {
                    throw new InvalidDataException($"Invalid minVersion '{doc.MinVersion}' in '{sourceName}'.");
                }
                minVersion = parsedMin;
            }

            UnityVersionKey? maxVersion = null;
            if (!string.IsNullOrWhiteSpace(doc.MaxVersion))
            {
                if (!UnityVersionKey.TryParseBound(doc.MaxVersion, isUpperBound: true, out var parsedMax))
                {
                    throw new InvalidDataException($"Invalid maxVersion '{doc.MaxVersion}' in '{sourceName}'.");
                }
                maxVersion = parsedMax;
            }

            if (minVersion.HasValue && maxVersion.HasValue && minVersion.Value > maxVersion.Value)
            {
                throw new InvalidDataException($"minVersion '{doc.MinVersion}' is greater than maxVersion '{doc.MaxVersion}' in '{sourceName}'.");
            }

            if (doc.Classes == null)
            {
                throw new InvalidDataException($"External TypeTree schema JSON '{sourceName}' is missing the 'classes' array.");
            }

            var entries = new List<ExternalTypeTreeEntry>(doc.Classes.Count);
            for (int c = 0; c < doc.Classes.Count; c++)
            {
                var cls = doc.Classes[c];
                if (cls == null)
                {
                    throw new InvalidDataException($"Class entry #{c} in '{sourceName}' is null.");
                }
                if (cls.Nodes == null || cls.Nodes.Count == 0)
                {
                    throw new InvalidDataException($"Class entry #{c} (classId={cls.ClassId}) in '{sourceName}' has no nodes.");
                }

                byte[]? scriptHash = ParseOptionalHash16(cls.ScriptHashHex, "scriptHashHex", sourceName, c);
                byte[]? typeHash = ParseOptionalHash16(cls.TypeHashHex, "typeHashHex", sourceName, c);

                var tree = new TypeTree
                {
                    m_Nodes = new List<TypeTreeNode>(cls.Nodes.Count)
                };

                for (int i = 0; i < cls.Nodes.Count; i++)
                {
                    var nodeSchema = cls.Nodes[i]
                        ?? throw new InvalidDataException($"Node #{i} of classId={cls.ClassId} in '{sourceName}' is null.");
                    if (nodeSchema.Level < 0 || nodeSchema.Level > MaxNodeDepth)
                    {
                        throw new InvalidDataException($"Node #{i} of classId={cls.ClassId} in '{sourceName}' has invalid level {nodeSchema.Level}.");
                    }
                    if (string.IsNullOrEmpty(nodeSchema.Type))
                    {
                        throw new InvalidDataException($"Node #{i} of classId={cls.ClassId} in '{sourceName}' has an empty type name.");
                    }

                    tree.m_Nodes.Add(new TypeTreeNode
                    {
                        m_Level = nodeSchema.Level,
                        m_Type = nodeSchema.Type,
                        m_Name = nodeSchema.Name ?? string.Empty,
                        m_ByteSize = nodeSchema.ByteSize,
                        m_Index = nodeSchema.Index ?? i,
                        m_TypeFlags = nodeSchema.TypeFlags ?? 0,
                        m_Version = nodeSchema.Version,
                        m_MetaFlag = nodeSchema.MetaFlag,
                        m_RefTypeHash = nodeSchema.RefTypeHash ?? 0UL
                    });
                }

                entries.Add(new ExternalTypeTreeEntry(
                    classId: cls.ClassId,
                    tree: tree,
                    unityVersion: exactVersion,
                    minVersion: minVersion,
                    maxVersion: maxVersion,
                    scriptTypeIndex: cls.ScriptTypeIndex,
                    scriptHash: scriptHash,
                    typeHash: typeHash,
                    sourceName: sourceName,
                    isFromTpk: false,
                    hasExplicitBuildType: hasExplicitBuildType));
            }

            return entries;
        }

        public static string WriteJson(ExternalTypeTreeSchemaDocument doc)
        {
            if (doc == null)
            {
                throw new ArgumentNullException(nameof(doc));
            }
            return JsonSerializer.Serialize(doc, JsonOptions);
        }

        public static ExternalTypeTreeClassSchema CreateEntryFromTypeTree(
            int classId,
            TypeTree tree,
            short? scriptTypeIndex = null,
            byte[]? scriptHash = null,
            byte[]? typeHash = null)
        {
            if (tree == null)
            {
                throw new ArgumentNullException(nameof(tree));
            }
            if (tree.m_Nodes == null || tree.m_Nodes.Count == 0)
            {
                throw new ArgumentException("TypeTree must contain at least one node.", nameof(tree));
            }
            if (scriptHash != null && scriptHash.Length != 16)
            {
                throw new ArgumentException($"Script hash must be 16 bytes, got {scriptHash.Length}.", nameof(scriptHash));
            }
            if (typeHash != null && typeHash.Length != 16)
            {
                throw new ArgumentException($"Type hash must be 16 bytes, got {typeHash.Length}.", nameof(typeHash));
            }

            var nodes = new List<ExternalTypeTreeNodeSchema>(tree.m_Nodes.Count);
            for (int i = 0; i < tree.m_Nodes.Count; i++)
            {
                var n = tree.m_Nodes[i];
                nodes.Add(new ExternalTypeTreeNodeSchema
                {
                    Level = n.m_Level,
                    Type = n.m_Type,
                    Name = n.m_Name,
                    ByteSize = n.m_ByteSize,
                    Index = n.m_Index != i ? n.m_Index : i,
                    TypeFlags = n.m_TypeFlags != 0 ? n.m_TypeFlags : null,
                    Version = n.m_Version,
                    MetaFlag = n.m_MetaFlag,
                    RefTypeHash = n.m_RefTypeHash != 0 ? n.m_RefTypeHash : null
                });
            }

            return new ExternalTypeTreeClassSchema
            {
                ClassId = classId,
                ScriptTypeIndex = scriptTypeIndex,
                ScriptHashHex = scriptHash != null && !ExternalTypeTreeEntry.IsAllZeroHash(scriptHash)
                    ? Convert.ToHexString(scriptHash).ToLowerInvariant()
                    : null,
                TypeHashHex = typeHash != null && !ExternalTypeTreeEntry.IsAllZeroHash(typeHash)
                    ? Convert.ToHexString(typeHash).ToLowerInvariant()
                    : null,
                Nodes = nodes
            };
        }

        private static byte[]? ParseOptionalHash16(string? hex, string fieldName, string sourceName, int classIndex)
        {
            if (string.IsNullOrWhiteSpace(hex))
            {
                return null;
            }
            string trimmed = hex.Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[2..];
            }
            if (trimmed.Length != 32)
            {
                throw new InvalidDataException($"Invalid {fieldName} length ({trimmed.Length} chars, expected 32 hex chars) at class entry #{classIndex} in '{sourceName}'.");
            }
            try
            {
                return Convert.FromHexString(trimmed);
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException($"Invalid hex in {fieldName} at class entry #{classIndex} in '{sourceName}': {ex.Message}", ex);
            }
        }
    }

    public sealed class TpkUnityNode
    {
        public ushort TypeName { get; init; }
        public ushort Name { get; init; }
        public int ByteSize { get; init; }
        public short Version { get; init; }
        public byte TypeFlags { get; init; }
        public uint MetaFlag { get; init; }
        public ushort[] SubNodes { get; init; } = Array.Empty<ushort>();
    }

    public sealed class TpkUnityClass
    {
        public ushort Name { get; init; }
        public ushort Base { get; init; }
        public TpkUnityClassFlags Flags { get; init; }
        public ushort? EditorRootNode { get; init; }
        public ushort? ReleaseRootNode { get; init; }
    }

    public sealed class TpkClassInformation
    {
        public int Id { get; init; }
        public IReadOnlyList<(UnityVersionKey Version, TpkUnityClass? Class)> Classes { get; init; } =
            Array.Empty<(UnityVersionKey, TpkUnityClass?)>();
    }

    public sealed class TpkCommonString
    {
        public IReadOnlyList<(UnityVersionKey Version, byte Count)> VersionInformation { get; init; } =
            Array.Empty<(UnityVersionKey, byte)>();
        public IReadOnlyList<ushort> StringBufferIndices { get; init; } = Array.Empty<ushort>();
    }

    public sealed class TpkTypeTreePackage
    {
        private const int MaxTypeTreeDepth = 64;
        private const int MaxMaterializedNodes = 65536;

        public string SourceName { get; }
        public long CreationTime { get; }
        public TpkCompressionType CompressionType { get; }
        public IReadOnlyList<UnityVersionKey> Versions { get; }
        public IReadOnlyList<TpkClassInformation> ClassInformation { get; }
        public TpkCommonString CommonString { get; }
        public IReadOnlyList<TpkUnityNode> NodeBuffer { get; }
        public IReadOnlyList<string> StringBuffer { get; }

        private readonly Dictionary<int, TpkClassInformation> classMap;

        internal TpkTypeTreePackage(
            string sourceName,
            long creationTime,
            TpkCompressionType compressionType,
            IReadOnlyList<UnityVersionKey> versions,
            IReadOnlyList<TpkClassInformation> classInformation,
            TpkCommonString commonString,
            IReadOnlyList<TpkUnityNode> nodeBuffer,
            IReadOnlyList<string> stringBuffer)
        {
            SourceName = sourceName;
            CreationTime = creationTime;
            CompressionType = compressionType;
            Versions = versions;
            ClassInformation = classInformation;
            CommonString = commonString;
            NodeBuffer = nodeBuffer;
            StringBuffer = stringBuffer;

            classMap = new Dictionary<int, TpkClassInformation>(classInformation.Count);
            foreach (var info in classInformation)
            {
                classMap[info.Id] = info;
            }
        }

        public bool TryBuildTypeTree(
            int classId,
            int[]? unityVersion,
            [NotNullWhen(true)] out TypeTree? tree,
            bool preferEditor = false) =>
            TryBuildTypeTree(classId, UnityVersionKey.FromVersionArray(unityVersion), out tree, preferEditor);

        public bool TryBuildTypeTree(
            int classId,
            UnityVersionKey targetVersion,
            [NotNullWhen(true)] out TypeTree? tree,
            bool preferEditor = false)
        {
            tree = null;
            if (!classMap.TryGetValue(classId, out var info) || info.Classes.Count == 0)
            {
                return false;
            }

            TpkUnityClass? selected = SelectClassForVersion(info.Classes, targetVersion);
            if (selected == null)
            {
                return false;
            }

            ushort? rootIndex = GetRootNodeIndex(selected, preferEditor);
            if (!rootIndex.HasValue)
            {
                return false;
            }

            tree = BuildTypeTreeFromNode(rootIndex.Value);
            return true;
        }

        public TypeTree BuildTypeTreeFromNode(ushort rootNodeIndex)
        {
            if (rootNodeIndex >= NodeBuffer.Count)
            {
                throw new InvalidDataException($"TPK root node index {rootNodeIndex} is out of bounds (node count {NodeBuffer.Count}) in '{SourceName}'.");
            }

            var nodes = new List<TypeTreeNode>();
            var activePath = new HashSet<ushort>();
            ExpandNode(rootNodeIndex, level: 0, nodes, activePath);
            return new TypeTree { m_Nodes = nodes };
        }

        public IReadOnlyList<ExternalTypeTreeEntry> ToExternalEntries(bool preferEditor = false)
        {
            var entries = new List<ExternalTypeTreeEntry>();
            foreach (var info in ClassInformation)
            {
                foreach (var (version, unityClass) in info.Classes)
                {
                    if (unityClass == null)
                    {
                        continue;
                    }
                    ushort? rootIndex = GetRootNodeIndex(unityClass, preferEditor);
                    if (!rootIndex.HasValue)
                    {
                        continue;
                    }
                    ushort capturedRoot = rootIndex.Value;
                    entries.Add(new ExternalTypeTreeEntry(
                        classId: info.Id,
                        treeFactory: () => BuildTypeTreeFromNode(capturedRoot),
                        unityVersion: version,
                        sourceName: SourceName,
                        isFromTpk: true));
                }
            }
            return entries;
        }

        private void ExpandNode(ushort nodeIndex, int level, List<TypeTreeNode> output, HashSet<ushort> activePath)
        {
            if (level > MaxTypeTreeDepth)
            {
                throw new InvalidDataException($"TPK TypeTree depth exceeded limit ({MaxTypeTreeDepth}) in '{SourceName}'.");
            }
            if (output.Count >= MaxMaterializedNodes)
            {
                throw new InvalidDataException($"TPK TypeTree node count exceeded limit ({MaxMaterializedNodes}) in '{SourceName}'.");
            }
            if (nodeIndex >= NodeBuffer.Count)
            {
                throw new InvalidDataException($"TPK node index {nodeIndex} is out of bounds (node count {NodeBuffer.Count}) in '{SourceName}'.");
            }
            if (!activePath.Add(nodeIndex))
            {
                throw new InvalidDataException($"Cycle detected in TPK node graph at node index {nodeIndex} in '{SourceName}'.");
            }

            try
            {
                var node = NodeBuffer[nodeIndex];
                if (node.TypeName >= StringBuffer.Count)
                {
                    throw new InvalidDataException($"TPK node TypeName string index {node.TypeName} is out of bounds (string count {StringBuffer.Count}) in '{SourceName}'.");
                }
                if (node.Name >= StringBuffer.Count)
                {
                    throw new InvalidDataException($"TPK node Name string index {node.Name} is out of bounds (string count {StringBuffer.Count}) in '{SourceName}'.");
                }

                output.Add(new TypeTreeNode
                {
                    m_Level = level,
                    m_Type = StringBuffer[node.TypeName],
                    m_Name = StringBuffer[node.Name],
                    m_ByteSize = node.ByteSize,
                    m_Index = output.Count,
                    m_TypeFlags = node.TypeFlags,
                    m_Version = node.Version,
                    m_MetaFlag = unchecked((int)node.MetaFlag)
                });

                foreach (ushort subNode in node.SubNodes)
                {
                    ExpandNode(subNode, level + 1, output, activePath);
                }
            }
            finally
            {
                activePath.Remove(nodeIndex);
            }
        }

        private static ushort? GetRootNodeIndex(TpkUnityClass unityClass, bool preferEditor) =>
            preferEditor
                ? unityClass.EditorRootNode ?? unityClass.ReleaseRootNode
                : unityClass.ReleaseRootNode ?? unityClass.EditorRootNode;

        private static TpkUnityClass? SelectClassForVersion(
            IReadOnlyList<(UnityVersionKey Version, TpkUnityClass? Class)> classes,
            UnityVersionKey targetVersion)
        {
            if (targetVersion.IsZero)
            {
                for (int i = classes.Count - 1; i >= 0; i--)
                {
                    if (classes[i].Class != null)
                    {
                        return classes[i].Class;
                    }
                }
                return null;
            }

            // 1. Exact version match or highest version <= targetVersion
            bool foundLessOrEqual = false;
            UnityVersionKey bestLeVersion = default;
            TpkUnityClass? bestLeClass = null;

            for (int i = 0; i < classes.Count; i++)
            {
                var (ver, cls) = classes[i];
                if (ver <= targetVersion && (!foundLessOrEqual || ver >= bestLeVersion))
                {
                    foundLessOrEqual = true;
                    bestLeVersion = ver;
                    bestLeClass = cls;
                }
            }

            if (foundLessOrEqual)
            {
                return bestLeClass;
            }

            // 2. Fallback to earliest available non-null version (> targetVersion)
            UnityVersionKey bestGtVersion = default;
            TpkUnityClass? bestGtClass = null;
            for (int i = 0; i < classes.Count; i++)
            {
                var (ver, cls) = classes[i];
                if (cls != null && (bestGtClass == null || ver < bestGtVersion))
                {
                    bestGtVersion = ver;
                    bestGtClass = cls;
                }
            }
            return bestGtClass;
        }
    }

    public static class TpkTypeTreeLoader
    {
        public const uint Magic = 0x2A4B5054; // "TPK*" little-endian
        public const byte SupportedVersion = 1;
        private const int HeaderSize = 16;
        private const int MaxDecompressedPayloadSize = 256 * 1024 * 1024; // 256 MiB safety bound

        public static bool HasTpkMagic(ReadOnlySpan<byte> header) =>
            header.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(header) == Magic;

        public static TpkTypeTreePackage LoadFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("TPK file path must not be empty.", nameof(filePath));
            }
            using var fs = File.OpenRead(filePath);
            return Load(fs, Path.GetFileName(filePath));
        }

        public static IReadOnlyList<ExternalTypeTreeEntry> LoadEntries(string filePath, bool preferEditor = false) =>
            LoadFile(filePath).ToExternalEntries(preferEditor);

        public static IReadOnlyList<ExternalTypeTreeEntry> LoadEntries(byte[] data, string sourceName = "<memory>", bool preferEditor = false) =>
            Load(data, sourceName).ToExternalEntries(preferEditor);

        public static TpkTypeTreePackage Load(byte[] data, string sourceName = "<memory>")
        {
            if (data == null)
            {
                throw new ArgumentNullException(nameof(data));
            }
            using var ms = new MemoryStream(data, writable: false);
            return Load(ms, sourceName);
        }

        public static TpkTypeTreePackage Load(Stream stream, string sourceName = "<memory>")
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }

            Span<byte> header = stackalloc byte[HeaderSize];
            int headerRead = ReadAtMost(stream, header);
            if (headerRead < HeaderSize)
            {
                throw new InvalidDataException($"TPK file '{sourceName}' is truncated: header requires {HeaderSize} bytes, found {headerRead}.");
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (magic != Magic)
            {
                throw new InvalidDataException($"Invalid TPK magic in '{sourceName}': expected 0x{Magic:X8} ('TPK*'), found 0x{magic:X8}.");
            }

            byte versionNumber = header[4];
            if (versionNumber != SupportedVersion)
            {
                throw new NotSupportedException($"Unsupported TPK format version {versionNumber} in '{sourceName}' (supported: {SupportedVersion}).");
            }

            byte compressionRaw = header[5];
            if (compressionRaw > (byte)TpkCompressionType.Brotli)
            {
                throw new NotSupportedException($"Unsupported TPK compression type {compressionRaw} in '{sourceName}'.");
            }
            var compressionType = (TpkCompressionType)compressionRaw;

            byte dataTypeRaw = header[6];
            if (dataTypeRaw != (byte)TpkDataType.TypeTreeInformation)
            {
                throw new NotSupportedException($"Unsupported TPK data type {dataTypeRaw} in '{sourceName}' (only TypeTreeInformation=0 is supported).");
            }

            int compressedSize = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4));
            int decompressedSize = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(12, 4));

            if (compressedSize < 0)
            {
                throw new InvalidDataException($"Invalid negative TPK compressedSize {compressedSize} in '{sourceName}'.");
            }
            if (decompressedSize < 0 || decompressedSize > MaxDecompressedPayloadSize)
            {
                throw new InvalidDataException($"Invalid TPK decompressedSize {decompressedSize} in '{sourceName}' (limit {MaxDecompressedPayloadSize} bytes).");
            }
            if (stream.CanSeek)
            {
                long remaining = stream.Length - stream.Position;
                if (compressedSize > remaining)
                {
                    throw new InvalidDataException($"TPK payload truncated in '{sourceName}': header declares {compressedSize} compressed bytes, only {remaining} remain.");
                }
            }

            byte[] compressedPayload = new byte[compressedSize];
            if (compressedSize > 0)
            {
                try
                {
                    stream.ReadExactly(compressedPayload);
                }
                catch (EndOfStreamException ex)
                {
                    throw new InvalidDataException($"TPK payload truncated in '{sourceName}': expected {compressedSize} compressed bytes.", ex);
                }
            }

            byte[] blobBytes = DecompressPayload(compressedPayload, decompressedSize, compressionType, sourceName);
            return ParseTypeTreeBlob(blobBytes, compressionType, sourceName);
        }

        private static byte[] DecompressPayload(byte[] compressed, int decompressedSize, TpkCompressionType compressionType, string sourceName)
        {
            switch (compressionType)
            {
                case TpkCompressionType.None:
                    if (compressed.Length != decompressedSize)
                    {
                        throw new InvalidDataException($"Uncompressed TPK '{sourceName}' has mismatched sizes: compressedSize={compressed.Length}, decompressedSize={decompressedSize}.");
                    }
                    return compressed;

                case TpkCompressionType.Lz4:
                {
                    if (decompressedSize == 0)
                    {
                        if (compressed.Length != 0)
                        {
                            throw new InvalidDataException($"Invalid empty LZ4 TPK payload in '{sourceName}'.");
                        }
                        return Array.Empty<byte>();
                    }
                    byte[] output = new byte[decompressedSize];
                    int decoded = LZ4Codec.Decode(compressed, 0, compressed.Length, output, 0, output.Length);
                    if (decoded != decompressedSize)
                    {
                        throw new InvalidDataException($"LZ4 decompression failed in TPK '{sourceName}': decoded {decoded} bytes, expected {decompressedSize}.");
                    }
                    return output;
                }

                case TpkCompressionType.Lzma:
                {
                    if (compressed.Length < 5)
                    {
                        throw new InvalidDataException($"LZMA TPK payload in '{sourceName}' is too short ({compressed.Length} bytes, minimum 5 for properties).");
                    }
                    try
                    {
                        using var inMs = new MemoryStream(compressed, writable: false);
                        using var outMs = new MemoryStream(Math.Min(decompressedSize, 4 * 1024 * 1024));
                        SevenZipHelper.StreamDecompress(inMs, outMs, compressed.Length, decompressedSize);
                        return outMs.ToArray();
                    }
                    catch (InvalidDataException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidDataException($"LZMA decompression failed in TPK '{sourceName}': {ex.Message}", ex);
                    }
                }

                case TpkCompressionType.Brotli:
                {
                    byte[] output = decompressedSize == 0 ? Array.Empty<byte>() : new byte[decompressedSize];
                    if (!BrotliDecoder.TryDecompress(compressed, output, out int bytesWritten) || bytesWritten != decompressedSize)
                    {
                        throw new InvalidDataException($"Brotli decompression failed in TPK '{sourceName}': decoded {bytesWritten} bytes, expected {decompressedSize}.");
                    }
                    return output;
                }

                default:
                    throw new NotSupportedException($"Unsupported TPK compression type {compressionType} in '{sourceName}'.");
            }
        }

        private static TpkTypeTreePackage ParseTypeTreeBlob(byte[] blobBytes, TpkCompressionType compressionType, string sourceName)
        {
            using var ms = new MemoryStream(blobBytes, writable: false);
            using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            try
            {
                EnsureRemaining(ms, 8, "CreationTime", sourceName);
                long creationTime = reader.ReadInt64();

                // 1. Versions[]
                EnsureRemaining(ms, 4, "Versions count", sourceName);
                int versionCount = reader.ReadInt32();
                ValidateItemCount(ms, versionCount, 8, "Versions", sourceName);
                var versions = new UnityVersionKey[versionCount];
                for (int i = 0; i < versionCount; i++)
                {
                    versions[i] = UnityVersionKey.FromPacked(reader.ReadUInt64());
                }

                // 2. ClassInformation[]
                EnsureRemaining(ms, 4, "ClassInformation count", sourceName);
                int classInfoCount = reader.ReadInt32();
                ValidateItemCount(ms, classInfoCount, 8, "ClassInformation", sourceName);
                var classInfos = new TpkClassInformation[classInfoCount];
                for (int i = 0; i < classInfoCount; i++)
                {
                    EnsureRemaining(ms, 8, "ClassInformation header", sourceName);
                    int classId = reader.ReadInt32();
                    int classCount = reader.ReadInt32();
                    ValidateItemCount(ms, classCount, 9, $"ClassInformation[{classId}].Classes", sourceName);

                    var classes = new (UnityVersionKey Version, TpkUnityClass? Class)[classCount];
                    for (int j = 0; j < classCount; j++)
                    {
                        EnsureRemaining(ms, 9, "ClassInformation entry", sourceName);
                        var ver = UnityVersionKey.FromPacked(reader.ReadUInt64());
                        bool hasClass = reader.ReadByte() != 0;
                        TpkUnityClass? unityClass = null;
                        if (hasClass)
                        {
                            EnsureRemaining(ms, 5, "TpkUnityClass", sourceName);
                            ushort nameIdx = reader.ReadUInt16();
                            ushort baseIdx = reader.ReadUInt16();
                            var flags = (TpkUnityClassFlags)reader.ReadByte();
                            ushort? editorRoot = null;
                            ushort? releaseRoot = null;
                            if ((flags & TpkUnityClassFlags.HasEditorRootNode) != 0)
                            {
                                EnsureRemaining(ms, 2, "EditorRootNode", sourceName);
                                editorRoot = reader.ReadUInt16();
                            }
                            if ((flags & TpkUnityClassFlags.HasReleaseRootNode) != 0)
                            {
                                EnsureRemaining(ms, 2, "ReleaseRootNode", sourceName);
                                releaseRoot = reader.ReadUInt16();
                            }
                            unityClass = new TpkUnityClass
                            {
                                Name = nameIdx,
                                Base = baseIdx,
                                Flags = flags,
                                EditorRootNode = editorRoot,
                                ReleaseRootNode = releaseRoot
                            };
                        }
                        classes[j] = (ver, unityClass);
                    }

                    classInfos[i] = new TpkClassInformation
                    {
                        Id = classId,
                        Classes = classes
                    };
                }

                // 3. CommonString
                EnsureRemaining(ms, 4, "CommonString.VersionInformation count", sourceName);
                int commonVersionCount = reader.ReadInt32();
                ValidateItemCount(ms, commonVersionCount, 9, "CommonString.VersionInformation", sourceName);
                var commonVersions = new (UnityVersionKey Version, byte Count)[commonVersionCount];
                for (int i = 0; i < commonVersionCount; i++)
                {
                    commonVersions[i] = (UnityVersionKey.FromPacked(reader.ReadUInt64()), reader.ReadByte());
                }

                EnsureRemaining(ms, 4, "CommonString.StringBufferIndices count", sourceName);
                int commonIndicesCount = reader.ReadInt32();
                ValidateItemCount(ms, commonIndicesCount, 2, "CommonString.StringBufferIndices", sourceName);
                var commonIndices = new ushort[commonIndicesCount];
                for (int i = 0; i < commonIndicesCount; i++)
                {
                    commonIndices[i] = reader.ReadUInt16();
                }

                var commonString = new TpkCommonString
                {
                    VersionInformation = commonVersions,
                    StringBufferIndices = commonIndices
                };

                // 4. NodeBuffer
                EnsureRemaining(ms, 4, "NodeBuffer count", sourceName);
                int nodeCount = reader.ReadInt32();
                ValidateItemCount(ms, nodeCount, 17, "NodeBuffer", sourceName);
                var nodes = new TpkUnityNode[nodeCount];
                for (int i = 0; i < nodeCount; i++)
                {
                    EnsureRemaining(ms, 17, "TpkUnityNode", sourceName);
                    ushort typeName = reader.ReadUInt16();
                    ushort name = reader.ReadUInt16();
                    int byteSize = reader.ReadInt32();
                    short nodeVersion = reader.ReadInt16();
                    byte typeFlags = reader.ReadByte();
                    uint metaFlag = reader.ReadUInt32();
                    ushort subCount = reader.ReadUInt16();
                    ValidateItemCount(ms, subCount, 2, $"TpkUnityNode[{i}].SubNodes", sourceName);
                    ushort[] subNodes = subCount == 0 ? Array.Empty<ushort>() : new ushort[subCount];
                    for (int s = 0; s < subCount; s++)
                    {
                        subNodes[s] = reader.ReadUInt16();
                    }
                    nodes[i] = new TpkUnityNode
                    {
                        TypeName = typeName,
                        Name = name,
                        ByteSize = byteSize,
                        Version = nodeVersion,
                        TypeFlags = typeFlags,
                        MetaFlag = metaFlag,
                        SubNodes = subNodes
                    };
                }

                // 5. StringBuffer
                EnsureRemaining(ms, 4, "StringBuffer count", sourceName);
                int stringCount = reader.ReadInt32();
                ValidateItemCount(ms, stringCount, 1, "StringBuffer", sourceName);
                var strings = new string[stringCount];
                for (int i = 0; i < stringCount; i++)
                {
                    strings[i] = ReadBoundedLengthPrefixedString(ms, reader, sourceName);
                }

                // Validate cross-references eagerly so malformed packages fail immediately on load.
                ValidateCrossReferences(classInfos, commonString, nodes, strings, sourceName);

                return new TpkTypeTreePackage(
                    sourceName,
                    creationTime,
                    compressionType,
                    versions,
                    classInfos,
                    commonString,
                    nodes,
                    strings);
            }
            catch (EndOfStreamException ex)
            {
                throw new InvalidDataException($"Unexpected end of TPK blob in '{sourceName}'.", ex);
            }
        }

        private static void ValidateCrossReferences(
            TpkClassInformation[] classInfos,
            TpkCommonString commonString,
            TpkUnityNode[] nodes,
            string[] strings,
            string sourceName)
        {
            foreach (var info in classInfos)
            {
                foreach (var (_, cls) in info.Classes)
                {
                    if (cls == null)
                    {
                        continue;
                    }
                    if (cls.Name >= strings.Length)
                    {
                        throw new InvalidDataException($"TPK class {info.Id} Name index {cls.Name} out of bounds (string count {strings.Length}) in '{sourceName}'.");
                    }
                    if (cls.Base >= strings.Length)
                    {
                        throw new InvalidDataException($"TPK class {info.Id} Base index {cls.Base} out of bounds (string count {strings.Length}) in '{sourceName}'.");
                    }
                    if (cls.EditorRootNode.HasValue && cls.EditorRootNode.Value >= nodes.Length)
                    {
                        throw new InvalidDataException($"TPK class {info.Id} EditorRootNode index {cls.EditorRootNode.Value} out of bounds (node count {nodes.Length}) in '{sourceName}'.");
                    }
                    if (cls.ReleaseRootNode.HasValue && cls.ReleaseRootNode.Value >= nodes.Length)
                    {
                        throw new InvalidDataException($"TPK class {info.Id} ReleaseRootNode index {cls.ReleaseRootNode.Value} out of bounds (node count {nodes.Length}) in '{sourceName}'.");
                    }
                }
            }

            foreach (ushort idx in commonString.StringBufferIndices)
            {
                if (idx >= strings.Length)
                {
                    throw new InvalidDataException($"TPK CommonString index {idx} out of bounds (string count {strings.Length}) in '{sourceName}'.");
                }
            }

            for (int i = 0; i < nodes.Length; i++)
            {
                var node = nodes[i];
                if (node.TypeName >= strings.Length)
                {
                    throw new InvalidDataException($"TPK node {i} TypeName index {node.TypeName} out of bounds (string count {strings.Length}) in '{sourceName}'.");
                }
                if (node.Name >= strings.Length)
                {
                    throw new InvalidDataException($"TPK node {i} Name index {node.Name} out of bounds (string count {strings.Length}) in '{sourceName}'.");
                }
                foreach (ushort sub in node.SubNodes)
                {
                    if (sub >= nodes.Length)
                    {
                        throw new InvalidDataException($"TPK node {i} SubNode index {sub} out of bounds (node count {nodes.Length}) in '{sourceName}'.");
                    }
                }
            }
        }

        private static string ReadBoundedLengthPrefixedString(MemoryStream ms, BinaryReader reader, string sourceName)
        {
            int length = 0;
            int shift = 0;
            while (true)
            {
                if (shift >= 35)
                {
                    throw new InvalidDataException($"Malformed 7-bit encoded string length in TPK '{sourceName}'.");
                }
                if (ms.Position >= ms.Length)
                {
                    throw new InvalidDataException($"Unexpected end of TPK StringBuffer in '{sourceName}'.");
                }
                byte b = reader.ReadByte();
                length |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    break;
                }
                shift += 7;
            }

            if (length < 0 || length > ms.Length - ms.Position)
            {
                throw new InvalidDataException($"Invalid string length {length} in TPK '{sourceName}': only {ms.Length - ms.Position} bytes remain.");
            }
            if (length == 0)
            {
                return string.Empty;
            }

            byte[] bytes = reader.ReadBytes(length);
            return Encoding.UTF8.GetString(bytes);
        }

        private static void EnsureRemaining(MemoryStream ms, int requiredBytes, string fieldName, string sourceName)
        {
            long remaining = ms.Length - ms.Position;
            if (remaining < requiredBytes)
            {
                throw new InvalidDataException($"Truncated TPK '{sourceName}' while reading {fieldName}: need {requiredBytes} bytes, only {remaining} remain.");
            }
        }

        private static void ValidateItemCount(MemoryStream ms, int count, int minBytesPerItem, string sectionName, string sourceName)
        {
            long remaining = ms.Length - ms.Position;
            if (count < 0 || (long)count * minBytesPerItem > remaining)
            {
                throw new InvalidDataException($"Invalid TPK {sectionName} count {count} in '{sourceName}': only {remaining} bytes remain.");
            }
        }

        private static int ReadAtMost(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int read = stream.Read(destination.Slice(total));
                if (read == 0)
                {
                    break;
                }
                total += read;
            }
            return total;
        }
    }

    public sealed class TpkClassBuildEntry
    {
        public int ClassId { get; init; }
        public string ClassName { get; init; } = string.Empty;
        public string BaseClassName { get; init; } = string.Empty;
        public UnityVersionKey UnityVersion { get; init; }
        public TypeTree? ReleaseTypeTree { get; init; }
        public TypeTree? EditorTypeTree { get; init; }
        public TpkUnityClassFlags Flags { get; init; }
    }

    /// <summary>
    /// Builds standard TPK* v1 binary packages (None, LZ4, or Brotli) from AssetStudio TypeTrees.
    /// </summary>
    public static class TpkTypeTreeWriter
    {
        public static byte[] BuildTpkBytes(
            IEnumerable<TpkClassBuildEntry> entries,
            TpkCompressionType compressionType = TpkCompressionType.None,
            long? creationTimeTicks = null,
            IReadOnlyList<string>? commonStrings = null)
        {
            if (entries == null)
            {
                throw new ArgumentNullException(nameof(entries));
            }
            if (compressionType == TpkCompressionType.Lzma)
            {
                throw new NotSupportedException("LZMA compression is not supported for writing TPK packages; use None, Lz4, or Brotli.");
            }
            if (compressionType is not (TpkCompressionType.None or TpkCompressionType.Lz4 or TpkCompressionType.Brotli))
            {
                throw new NotSupportedException($"Unsupported TPK compression type {compressionType}.");
            }

            var entryList = entries.ToList();
            var strings = new List<string>();
            var stringIndexMap = new Dictionary<string, ushort>(StringComparer.Ordinal);
            var nodes = new List<TpkUnityNode>();
            var nodeIndexMap = new Dictionary<string, ushort>(StringComparer.Ordinal);

            ushort InternString(string value)
            {
                value ??= string.Empty;
                if (stringIndexMap.TryGetValue(value, out ushort existing))
                {
                    return existing;
                }
                if (strings.Count > ushort.MaxValue)
                {
                    throw new InvalidOperationException("TPK StringBuffer exceeded 65535 entries.");
                }
                ushort idx = (ushort)strings.Count;
                strings.Add(value);
                stringIndexMap[value] = idx;
                return idx;
            }

            ushort InternTypeTree(TypeTree tree)
            {
                if (tree.m_Nodes == null || tree.m_Nodes.Count == 0)
                {
                    throw new InvalidDataException("Cannot write an empty TypeTree to TPK.");
                }
                if (tree.m_Nodes[0].m_Level != 0)
                {
                    throw new InvalidDataException("TypeTree root node must have level 0.");
                }

                var nextSibling = TypeTreeHelper.GetNextSiblingTable(tree.m_Nodes);
                if (nextSibling[0] != tree.m_Nodes.Count)
                {
                    throw new InvalidDataException("TypeTree must have a single level-0 root node.");
                }

                return InternSubtree(tree.m_Nodes, nextSibling, 0);
            }

            ushort InternSubtree(List<TypeTreeNode> flatNodes, int[] nextSibling, int index)
            {
                var node = flatNodes[index];
                int end = nextSibling[index];
                var childIndices = new List<ushort>();
                int cursor = index + 1;
                while (cursor < end)
                {
                    if (flatNodes[cursor].m_Level != node.m_Level + 1)
                    {
                        throw new InvalidDataException($"Invalid TypeTree nesting at node index {cursor}: expected level {node.m_Level + 1}, got {flatNodes[cursor].m_Level}.");
                    }
                    childIndices.Add(InternSubtree(flatNodes, nextSibling, cursor));
                    cursor = nextSibling[cursor];
                }

                ushort typeIdx = InternString(node.m_Type);
                ushort nameIdx = InternString(node.m_Name);
                short version = checked((short)node.m_Version);
                byte typeFlags = checked((byte)node.m_TypeFlags);
                uint metaFlag = unchecked((uint)node.m_MetaFlag);
                ushort[] subNodes = childIndices.Count == 0 ? Array.Empty<ushort>() : childIndices.ToArray();

                string key = BuildNodeKey(typeIdx, nameIdx, node.m_ByteSize, version, typeFlags, metaFlag, subNodes);
                if (nodeIndexMap.TryGetValue(key, out ushort existing))
                {
                    return existing;
                }
                if (nodes.Count > ushort.MaxValue)
                {
                    throw new InvalidOperationException("TPK NodeBuffer exceeded 65535 entries.");
                }
                ushort nodeIdx = (ushort)nodes.Count;
                nodes.Add(new TpkUnityNode
                {
                    TypeName = typeIdx,
                    Name = nameIdx,
                    ByteSize = node.m_ByteSize,
                    Version = version,
                    TypeFlags = typeFlags,
                    MetaFlag = metaFlag,
                    SubNodes = subNodes
                });
                nodeIndexMap[key] = nodeIdx;
                return nodeIdx;
            }

            var versionsSet = new SortedSet<UnityVersionKey>();
            var grouped = entryList
                .GroupBy(e => e.ClassId)
                .OrderBy(g => g.Key)
                .ToList();

            var builtClassInfos = new List<TpkClassInformation>(grouped.Count);
            foreach (var group in grouped)
            {
                var perVersion = new List<(UnityVersionKey Version, TpkUnityClass? Class)>();
                foreach (var item in group.OrderBy(e => e.UnityVersion))
                {
                    versionsSet.Add(item.UnityVersion);
                    if (item.ReleaseTypeTree == null && item.EditorTypeTree == null)
                    {
                        perVersion.Add((item.UnityVersion, null));
                        continue;
                    }

                    string className = !string.IsNullOrEmpty(item.ClassName)
                        ? item.ClassName
                        : (item.ReleaseTypeTree ?? item.EditorTypeTree)!.m_Nodes[0].m_Type;

                    ushort nameIdx = InternString(className);
                    ushort baseIdx = InternString(item.BaseClassName);

                    var flags = item.Flags & ~(TpkUnityClassFlags.HasEditorRootNode | TpkUnityClassFlags.HasReleaseRootNode);
                    ushort? editorRoot = null;
                    ushort? releaseRoot = null;
                    if (item.EditorTypeTree != null)
                    {
                        editorRoot = InternTypeTree(item.EditorTypeTree);
                        flags |= TpkUnityClassFlags.HasEditorRootNode;
                    }
                    if (item.ReleaseTypeTree != null)
                    {
                        releaseRoot = InternTypeTree(item.ReleaseTypeTree);
                        flags |= TpkUnityClassFlags.HasReleaseRootNode;
                    }

                    perVersion.Add((item.UnityVersion, new TpkUnityClass
                    {
                        Name = nameIdx,
                        Base = baseIdx,
                        Flags = flags,
                        EditorRootNode = editorRoot,
                        ReleaseRootNode = releaseRoot
                    }));
                }

                builtClassInfos.Add(new TpkClassInformation
                {
                    Id = group.Key,
                    Classes = perVersion
                });
            }

            var commonIndices = new List<ushort>();
            var commonVersions = new List<(UnityVersionKey Version, byte Count)>();
            if (commonStrings != null && commonStrings.Count > 0)
            {
                foreach (string s in commonStrings)
                {
                    commonIndices.Add(InternString(s));
                }
                if (versionsSet.Count > 0)
                {
                    commonVersions.Add((versionsSet.Min, (byte)Math.Min(commonIndices.Count, byte.MaxValue)));
                }
            }

            byte[] decompressedBlob;
            using (var blobMs = new MemoryStream())
            using (var bw = new BinaryWriter(blobMs, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(creationTimeTicks ?? DateTime.UtcNow.Ticks);

                // Versions
                bw.Write(versionsSet.Count);
                foreach (var v in versionsSet)
                {
                    bw.Write(v.PackedValue);
                }

                // ClassInformation
                bw.Write(builtClassInfos.Count);
                foreach (var info in builtClassInfos)
                {
                    bw.Write(info.Id);
                    bw.Write(info.Classes.Count);
                    foreach (var (ver, cls) in info.Classes)
                    {
                        bw.Write(ver.PackedValue);
                        bw.Write(cls != null);
                        if (cls != null)
                        {
                            bw.Write(cls.Name);
                            bw.Write(cls.Base);
                            bw.Write((byte)cls.Flags);
                            if (cls.EditorRootNode.HasValue)
                            {
                                bw.Write(cls.EditorRootNode.Value);
                            }
                            if (cls.ReleaseRootNode.HasValue)
                            {
                                bw.Write(cls.ReleaseRootNode.Value);
                            }
                        }
                    }
                }

                // CommonString
                bw.Write(commonVersions.Count);
                foreach (var (ver, count) in commonVersions)
                {
                    bw.Write(ver.PackedValue);
                    bw.Write(count);
                }
                bw.Write(commonIndices.Count);
                foreach (ushort idx in commonIndices)
                {
                    bw.Write(idx);
                }

                // NodeBuffer
                bw.Write(nodes.Count);
                foreach (var node in nodes)
                {
                    bw.Write(node.TypeName);
                    bw.Write(node.Name);
                    bw.Write(node.ByteSize);
                    bw.Write(node.Version);
                    bw.Write(node.TypeFlags);
                    bw.Write(node.MetaFlag);
                    bw.Write((ushort)node.SubNodes.Length);
                    foreach (ushort sub in node.SubNodes)
                    {
                        bw.Write(sub);
                    }
                }

                // StringBuffer
                bw.Write(strings.Count);
                foreach (string s in strings)
                {
                    bw.Write(s);
                }

                bw.Flush();
                decompressedBlob = blobMs.ToArray();
            }

            byte[] compressedPayload = CompressPayload(decompressedBlob, compressionType);

            byte[] finalBytes = new byte[16 + compressedPayload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(finalBytes.AsSpan(0, 4), TpkTypeTreeLoader.Magic);
            finalBytes[4] = TpkTypeTreeLoader.SupportedVersion;
            finalBytes[5] = (byte)compressionType;
            finalBytes[6] = (byte)TpkDataType.TypeTreeInformation;
            finalBytes[7] = 0; // reserved
            BinaryPrimitives.WriteInt32LittleEndian(finalBytes.AsSpan(8, 4), compressedPayload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(finalBytes.AsSpan(12, 4), decompressedBlob.Length);
            compressedPayload.CopyTo(finalBytes.AsSpan(16));
            return finalBytes;
        }

        private static byte[] CompressPayload(byte[] decompressed, TpkCompressionType compressionType)
        {
            switch (compressionType)
            {
                case TpkCompressionType.None:
                    return decompressed;

                case TpkCompressionType.Lz4:
                {
                    if (decompressed.Length == 0)
                    {
                        return Array.Empty<byte>();
                    }
                    byte[] buffer = new byte[LZ4Codec.MaximumOutputSize(decompressed.Length)];
                    int encoded = LZ4Codec.Encode(decompressed, 0, decompressed.Length, buffer, 0, buffer.Length);
                    if (encoded < 0)
                    {
                        throw new InvalidDataException("LZ4 compression failed while building TPK payload.");
                    }
                    return buffer.AsSpan(0, encoded).ToArray();
                }

                case TpkCompressionType.Brotli:
                {
                    int maxSize = BrotliEncoder.GetMaxCompressedLength(decompressed.Length);
                    byte[] buffer = new byte[Math.Max(maxSize, 16)];
                    if (!BrotliEncoder.TryCompress(decompressed, buffer, out int bytesWritten, quality: 5, window: 22))
                    {
                        throw new InvalidDataException("Brotli compression failed while building TPK payload.");
                    }
                    return buffer.AsSpan(0, bytesWritten).ToArray();
                }

                default:
                    throw new NotSupportedException($"Unsupported TPK compression type {compressionType}.");
            }
        }

        private static string BuildNodeKey(
            ushort typeIdx,
            ushort nameIdx,
            int byteSize,
            short version,
            byte typeFlags,
            uint metaFlag,
            ushort[] subNodes)
        {
            var sb = new StringBuilder(64 + subNodes.Length * 6);
            sb.Append(typeIdx).Append('|')
              .Append(nameIdx).Append('|')
              .Append(byteSize).Append('|')
              .Append(version).Append('|')
              .Append(typeFlags).Append('|')
              .Append(metaFlag).Append(':');
            for (int i = 0; i < subNodes.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(subNodes[i]);
            }
            return sb.ToString();
        }
    }
}
