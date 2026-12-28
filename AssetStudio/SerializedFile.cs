using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AssetStudio
{
    public partial class SerializedFile
    {
        public AssetsManager assetsManager;
        public FileReader reader;
        public string fullName;
        public string originalPath;
        public string fileName;
        public bool IsProcessed = false;
        public int[] version = { 0, 0, 0, 0 };
        public BuildType? buildType;
        public List<Object> Objects;
        public Dictionary<long, Object> ObjectsDic;
        private Dictionary<long, int>? _objectListIndexByPathId;
        public CompactObjectInfoDictionary ObjectInfoDic;
        private readonly object objectCollectionLock = new object();
        private long _objectsVersion;

        public long ObjectsVersion => System.Threading.Interlocked.Read(ref _objectsVersion);
        private long materializedClearEpoch;

        internal long MaterializedClearEpoch => System.Threading.Interlocked.Read(ref materializedClearEpoch);

        public SerializedFileHeader header;
        private byte m_FileEndianess;
        public string unityVersion = "2.5.0f5";
        public EngineVariant EngineVariant { get; private set; } = EngineVariant.Unknown;
        public bool IsTuanjie => EngineVariant == EngineVariant.Tuanjie;
        /// <summary>
        /// Effective Unity binary layout version components (maps Tuanjie 1.x product strings such as
        /// "Tuanjie 1.11.2" to their underlying Unity 2022.3 LTS layout version; standard Unity versions unchanged).
        /// </summary>
        public int[] EffectiveVersion => IsTuanjie ? TuanjieDetector.MapToUnityBaseVersion(unityVersion, version) : version;
        public BuildTarget m_TargetPlatform = BuildTarget.UnknownPlatform;
        private bool m_EnableTypeTree = true;
        internal bool IsTypeTreeEnabled => m_EnableTypeTree;
        public List<SerializedType> m_Types;
        public int bigIDEnabled = 0;
        public CompactObjectInfoList m_Objects;
        private List<LocalSerializedObjectIdentifier>? m_ScriptTypes;
        public List<FileIdentifier> m_Externals;
        public List<SerializedType>? m_RefTypes;
        public string? userInformation;
        /// <summary>Types whose TypeTree was extracted to a separate TypeTree data archive and is not resolved yet.</summary>
        public int ExternalTypeTreeCount;
        /// <summary>Number of stripped/empty types attached from externally loaded TypeTree schemas (.tpk / .json).</summary>
        public int ExternalSchemaAttachedCount { get; private set; }
        /// <summary>Number of file-local shared TypeTree definitions in formats 26 and 28.</summary>
        public int SharedTypeTreeDefinitionCount { get; private set; }
        /// <summary>End byte offset of the declared metadata region.</summary>
        public long MetadataEndPosition { get; private set; }
        internal long OriginalMetadataStartOffset { get; }
        internal long OriginalMetadataLength { get; }
        internal bool OriginalBigIdEnabled => bigIDEnabled != 0;
        internal bool IsBigEndian => header.m_Endianess != 0;
        /// <summary>Number of unread bytes remaining inside the declared metadata region after header/table parsing.</summary>
        public long UnreadMetadataByteCount { get; private set; }
        /// <summary>True when unread trailing metadata bytes contain non-zero data (indicating unrecognized trailer fields).</summary>
        public bool HasNonZeroUnreadMetadataTrailer { get; private set; }
        /// <summary>True when header reserved/unknown bytes are non-zero.</summary>
        public bool HasUnrecognizedHeaderReservedFlags => header?.HasNonZeroReservedFields ?? false;

        // Loose Unity player files resolve named siblings inside their own data directory.
        // A bundle entry has a different physical filename and uses its serialized dependencies.
        public string? GetStandaloneSiblingPath(string? name)
        {
            if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0
                || string.IsNullOrEmpty(originalPath) || !Path.IsPathFullyQualified(originalPath)
                || !string.Equals(fullName, originalPath, StringComparison.Ordinal))
                return null;

            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
                return originalPath;
            return Path.Combine(Path.GetDirectoryName(originalPath)!, name);
        }

        public string? GetStandaloneExternalPath(FileIdentifier external)
        {
            var name = string.IsNullOrEmpty(external.pathName) ? external.fileName : external.pathName;
            if (name?.EndsWith(".assets", StringComparison.OrdinalIgnoreCase) == true)
                return GetStandaloneSiblingPath(name);
            if (name != null && (name.Equals("Library/unity default resources", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Resources/unity_builtin_extra", StringComparison.OrdinalIgnoreCase))
                && UnityPlayerScope.GetDataDirectory(originalPath) is { } directory && Path.IsPathFullyQualified(directory))
                return Path.Join(directory.Replace('/', Path.DirectorySeparatorChar), "Resources", Path.GetFileName(name));
            return null;
        }

        public const uint MaxPlausibleFormatVersion = 99;

        /// <summary>
        /// Classifies a raw serialized file format version, separating supported Unity formats,
        /// plausible unrecognized/newer Unity format versions, and corrupt garbage values.
        /// </summary>
        public static AssetReadClassification ClassifyFormatVersion(uint rawVersion)
        {
            TryClassifyFormatVersion(rawVersion, out var classification, out _);
            return classification;
        }

        /// <summary>
        /// Classifies a raw serialized file format version and returns a diagnostic explanation.
        /// Returns <c>true</c> when <paramref name="rawVersion"/> is supported by <see cref="SerializedFile"/>.
        /// </summary>
        public static bool TryClassifyFormatVersion(
            uint rawVersion,
            out AssetReadClassification classification,
            out string diagnosticReason)
        {
            if (rawVersion == 0 || rawVersion > MaxPlausibleFormatVersion)
            {
                classification = AssetReadClassification.CorruptData;
                diagnosticReason = $"Format version 0x{rawVersion:X8} ({rawVersion}) is outside plausible Unity serialized file range (1..{MaxPlausibleFormatVersion}).";
                return false;
            }

            if (rawVersion is 2 or 3 or (>= 5 and <= 23) or 26 or 28)
            {
                classification = AssetReadClassification.Supported;
                diagnosticReason = rawVersion switch
                {
                    23 => "Supported Unity 6000.5+ ExtractableTypeTree serialized file format 23.",
                    26 => "Supported Unity 6000.7+ SharedTypeTrees serialized file format 26.",
                    28 => "Supported Unity 7000.0 alpha SharedTypeTrees serialized file format 28.",
                    _ => $"Supported Unity serialized file format {rawVersion}."
                };
                return true;
            }

            classification = AssetReadClassification.VersionIncompatible;
            diagnosticReason = rawVersion switch
            {
                > 28 => $"Unsupported future Unity serialized file format {rawVersion} (exceeds SharedTypeTrees format 28; supported formats: 2-3, 5-23, 26, 28).",
                24 or 25 or 27 => $"Unrecognized transitional Unity serialized file format {rawVersion} between ExtractableTypeTree (23) and SharedTypeTrees (26/28) (supported formats: 2-3, 5-23, 26, 28).",
                _ => $"Unrecognized or unsupported Unity serialized file format {rawVersion} (supported formats: 2-3, 5-23, 26, 28)."
            };
            return false;
        }

        public SerializedFile(FileReader reader, AssetsManager assetsManager)
            : this(reader, assetsManager, requireKnownFormat: false)
        {
        }

        internal SerializedFile(FileReader reader, AssetsManager assetsManager, bool requireKnownFormat,
            Dictionary<long, long>? objectOffsetFields = null, AssetReaderLimits? limits = null, TypeTreeStore? typeTreeStore = null)
        {
            this.assetsManager = assetsManager;
            // Parsing can outlive a project clear. Never attach later types to the replacement store.
            typeTreeStore ??= assetsManager?.TypeTreeStore;
            this.reader = reader;
            var sessionStrings = assetsManager?.SessionStrings;
            fullName = reader.FullPath;
            originalPath = reader.FullPath;
            fileName = sessionStrings != null ? sessionStrings.Intern(reader.FileName, SessionStringCategory.FileIdentifier) : reader.FileName;

            // ReadHeader
            header = new SerializedFileHeader();
            header.m_MetadataSize = reader.ReadUInt32();
            header.m_FileSize = reader.ReadUInt32();
            uint rawFormatVersion = reader.ReadUInt32();
            header.m_Version = (SerializedFileFormatVersion)rawFormatVersion;
            if (!TryClassifyFormatVersion(rawFormatVersion, out var formatClassification, out var formatReason))
            {
                if (formatClassification == AssetReadClassification.CorruptData)
                {
                    throw new InvalidDataException($"Corrupt serialized file format version 0x{rawFormatVersion:X8} ({rawFormatVersion}) in {fileName}: {formatReason}");
                }

                throw new NotSupportedException($"Unsupported serialized file format {rawFormatVersion} in {fileName}: {formatReason}");
            }
            if (requireKnownFormat && !EditFormatCapabilities.SupportsSerializedFile(header.m_Version))
                throw new NotSupportedException($"Unsupported serialized file format {rawFormatVersion} in {fileName}: {formatReason}");
            header.m_DataOffset = reader.ReadUInt32();

            long legacyMetadataPos = -1;
            if (header.m_Version >= SerializedFileFormatVersion.Unknown_9)
            {
                header.m_Endianess = reader.ReadByte();
                Span<byte> reserved = stackalloc byte[3];
                int reservedRead = reader.BaseStream.ReadAtLeast(reserved, 3, throwOnEndOfStream: false);
                bool hasNonZeroReserved = false;
                for (int i = 0; i < reservedRead; i++)
                {
                    if (reserved[i] != 0)
                    {
                        hasNonZeroReserved = true;
                        break;
                    }
                }
                header.m_Reserved = hasNonZeroReserved ? reserved.Slice(0, reservedRead).ToArray() : Array.Empty<byte>();
                m_FileEndianess = header.m_Endianess;
            }
            else
            {
                legacyMetadataPos = header.m_FileSize - header.m_MetadataSize;
                if (legacyMetadataPos < 0 || (reader.BaseStream.CanSeek && legacyMetadataPos > reader.BaseStream.Length))
                {
                    throw new InvalidDataException($"SerializedFile legacy metadata offset {legacyMetadataPos} is outside stream bounds.");
                }
                reader.Position = legacyMetadataPos;
                m_FileEndianess = reader.ReadByte();
                header.m_Endianess = m_FileEndianess;
            }

            if (m_FileEndianess > 1)
            {
                throw new InvalidDataException($"Invalid SerializedFile endianness flag 0x{m_FileEndianess:X2} in {fileName} (expected 0=LittleEndian or 1=BigEndian).");
            }

            if (header.m_Version >= SerializedFileFormatVersion.LargeFilesSupport)
            {
                header.m_MetadataSize = reader.ReadUInt32();
                header.m_FileSize = reader.ReadInt64();
                header.m_DataOffset = reader.ReadInt64();
                header.m_Unknown = reader.ReadInt64();
            }

            OriginalMetadataStartOffset = header.m_Version < SerializedFileFormatVersion.Unknown_9
                ? legacyMetadataPos
                : reader.Position;
            OriginalMetadataLength = header.m_MetadataSize;

            if (header.m_DataOffset < 0 || (reader.BaseStream.CanSeek && header.m_DataOffset > reader.BaseStream.Length))
            {
                throw new InvalidDataException($"SerializedFile dataOffset {header.m_DataOffset} is outside the stream bounds ({reader.BaseStream.Length} bytes).");
            }
            if (header.m_Version is SerializedFileFormatVersion.ExtractableTypeTree or SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees &&
                48L + header.m_MetadataSize > header.m_DataOffset)
                throw new InvalidDataException($"Unity format {(uint)header.m_Version} metadata overlaps the object data in {fileName}.");

            // Old files end with metadata. From format 9 onward its size excludes the header and data alignment.
            long metadataEnd = header.m_Version < SerializedFileFormatVersion.Unknown_9
                ? header.m_FileSize
                : Math.Min(reader.Position + header.m_MetadataSize, header.m_DataOffset);

            // ReadMetadata
            if (m_FileEndianess == 0)
            {
                reader.Endian = EndianType.LittleEndian;
            }
            if (header.m_Version >= SerializedFileFormatVersion.Unknown_7)
            {
                unityVersion = SanitizeUnityVersion(reader.ReadStringToNull());
                SetVersion(unityVersion);
            }
            if (header.m_Version >= SerializedFileFormatVersion.Unknown_8)
            {
                m_TargetPlatform = (BuildTarget)reader.ReadInt32();
                if (!Enum.IsDefined(typeof(BuildTarget), m_TargetPlatform))
                {
                    m_TargetPlatform = BuildTarget.UnknownPlatform;
                }
            }
            if (header.m_Version >= SerializedFileFormatVersion.HasTypeTreeHashes)
            {
                m_EnableTypeTree = reader.ReadBoolean();
            }

            // Read Types
            int typeCount = reader.ReadInt32();
            ValidateCount(typeCount, 4, "type");
            m_Types = [with(capacity: typeCount)];
            for (int i = 0; i < typeCount; i++)
            {
                m_Types.Add(ReadSerializedType(false, typeTreeStore));
            }
            Dictionary<int, SerializedType>? serializedTypeByClassId = null;
            if (header.m_Version < SerializedFileFormatVersion.RefactoredClassId)
            {
                serializedTypeByClassId = [with(capacity: typeCount)];
                foreach (var serializedType in m_Types)
                {
                    if (!serializedTypeByClassId.ContainsKey(serializedType.classID))
                    {
                        serializedTypeByClassId.Add(serializedType.classID, serializedType);
                    }
                }
            }

            if (header.m_Version >= SerializedFileFormatVersion.Unknown_7 && header.m_Version < SerializedFileFormatVersion.Unknown_14)
            {
                bigIDEnabled = reader.ReadInt32();
            }

            // Read Objects
            int objectCount = reader.ReadInt32();
            ValidateObjectTable(objectCount, metadataEnd, limits?.MaxObjectCount ?? assetsManager?.ReaderLimits.MaxObjectCount ?? AssetReaderLimits.DefaultMaxObjectCount);
            bool deferObjectCollections = assetsManager == null
                || assetsManager.LazyLoading
                || !assetsManager.AutoLoadExternalDependencies
                || objectOffsetFields != null;
            Objects = deferObjectCollections ? [] : [with(capacity: objectCount)];
            ObjectsDic = deferObjectCollections ? [] : [with(capacity: objectCount)];
            var objectStore = new CompactObjectInfoStore(objectCount, m_Types);
            m_Objects = new CompactObjectInfoList(objectStore);
            ObjectInfoDic = new CompactObjectInfoDictionary(objectStore);
            Dictionary<ExtraTypeDescriptor, int>? legacyExtraInternMap = null;

            bool canUseBulkObjectFastPath = objectCount >= 32
                && bigIDEnabled == 0
                && objectOffsetFields == null
                && header.m_Version >= SerializedFileFormatVersion.RefactorTypeData;

            if (canUseBulkObjectFastPath)
            {
                ReadModernObjectTableBulk(objectCount, objectStore, ref legacyExtraInternMap);
            }
            else
            {
                for (int i = 0; i < objectCount; i++)
                {
                    long pathId;
                    if (bigIDEnabled != 0)
                    {
                        pathId = reader.ReadInt64();
                    }
                    else if (header.m_Version < SerializedFileFormatVersion.Unknown_14)
                    {
                        pathId = reader.ReadInt32();
                    }
                    else
                    {
                        reader.AlignStream();
                        pathId = reader.ReadInt64();
                    }

                    if (objectOffsetFields != null && !objectOffsetFields.TryAdd(pathId, reader.Position))
                        throw new InvalidDataException($"Duplicate PathID {pathId} in {fileName}.");
                    long rawByteStart = header.m_Version >= SerializedFileFormatVersion.LargeFilesSupport
                        ? reader.ReadInt64()
                        : reader.ReadUInt32();

                    long byteStart = AddObjectTableOffset(header.m_DataOffset, rawByteStart, fileName);
                    uint byteSize = reader.ReadUInt32();
                    int typeId = reader.ReadInt32();
                    int classId;
                    SerializedType? serializedType;
                    bool canPackInline;
                    if (header.m_Version < SerializedFileFormatVersion.RefactoredClassId)
                    {
                        classId = reader.ReadUInt16();
                        serializedTypeByClassId!.TryGetValue(typeId, out serializedType);
                        canPackInline = false;
                    }
                    else
                    {
                        if (typeId < 0 || typeId >= m_Types.Count)
                        {
                            throw new InvalidDataException($"Object {pathId} references type index {typeId}, but only {m_Types.Count} types are defined.");
                        }
                        serializedType = m_Types[typeId];
                        classId = serializedType.classID;
                        canPackInline = typeId <= CompactObjectInfo.MaxInlineTypeIndex;
                    }

                    ushort isDestroyed = 0;
                    if (header.m_Version < SerializedFileFormatVersion.HasScriptTypeIndex)
                    {
                        isDestroyed = reader.ReadUInt16();
                        canPackInline = false;
                    }
                    if (header.m_Version >= SerializedFileFormatVersion.HasScriptTypeIndex && header.m_Version < SerializedFileFormatVersion.RefactorTypeData)
                    {
                        var m_ScriptTypeIndex = reader.ReadInt16();
                        if (serializedType != null)
                            serializedType.m_ScriptTypeIndex = m_ScriptTypeIndex;
                    }
                    byte stripped = 0;
                    if (header.m_Version == SerializedFileFormatVersion.SupportsStrippedObject || header.m_Version == SerializedFileFormatVersion.RefactoredClassId)
                    {
                        stripped = reader.ReadByte();
                    }

                    int packedTypeOrExt = canPackInline
                        ? CompactObjectInfo.PackInline(typeId, stripped)
                        : CompactObjectInfo.PackExtra(objectStore.InternExtraDuringLoad(
                            typeId, classId, isDestroyed, stripped, serializedType, ref legacyExtraInternMap));

                    objectStore.AddDuringLoad(new CompactObjectInfo(pathId, byteStart, byteSize, packedTypeOrExt));
                }
            }

            if (header.m_Version >= SerializedFileFormatVersion.HasScriptTypeIndex)
            {
                int scriptCount = reader.ReadInt32();
                ValidateCount(scriptCount, 8, "script type");
                m_ScriptTypes = [with(capacity: scriptCount)];
                for (int i = 0; i < scriptCount; i++)
                {
                    var m_ScriptType = new LocalSerializedObjectIdentifier();
                    m_ScriptType.localSerializedFileIndex = reader.ReadInt32();
                    if (header.m_Version < SerializedFileFormatVersion.Unknown_14)
                    {
                        m_ScriptType.localIdentifierInFile = reader.ReadInt32();
                    }
                    else
                    {
                        reader.AlignStream();
                        m_ScriptType.localIdentifierInFile = reader.ReadInt64();
                    }
                    m_ScriptTypes.Add(m_ScriptType);
                }
            }

            int externalsCount = reader.ReadInt32();
            ValidateCount(externalsCount, 1, "external");
            m_Externals = [with(capacity: externalsCount)];
            Span<byte> guidBytes = stackalloc byte[16];
            for (int i = 0; i < externalsCount; i++)
            {
                var m_External = new FileIdentifier();
                if (header.m_Version >= SerializedFileFormatVersion.Unknown_6)
                {
                    var tempEmpty = reader.ReadStringToNull();
                }
                if (header.m_Version >= SerializedFileFormatVersion.Unknown_5)
                {
                    reader.ReadExactly(guidBytes);
                    m_External.guid = new Guid(guidBytes);
                    m_External.type = reader.ReadInt32();
                }
                var rawPathName = reader.ReadStringToNull();
                var extStrings = assetsManager?.SessionStrings;
                m_External.pathName = extStrings != null
                    ? extStrings.Intern(rawPathName, SessionStringCategory.Path)
                    : rawPathName;
                var rawExternalName = Path.GetFileName(m_External.pathName.Replace('\\', '/'));
                m_External.fileName = extStrings != null
                    ? extStrings.Intern(rawExternalName, SessionStringCategory.FileIdentifier)
                    : rawExternalName;
                m_Externals.Add(m_External);
            }

            if (header.m_Version >= SerializedFileFormatVersion.SupportsRefObject)
            {
                int refTypesCount = reader.ReadInt32();
                ValidateCount(refTypesCount, 4, "reference type");
                m_RefTypes = [with(capacity: refTypesCount)];
                for (int i = 0; i < refTypesCount; i++)
                {
                    m_RefTypes.Add(ReadSerializedType(true, typeTreeStore));
                }
            }

            if (header.m_Version is SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees)
                ReadSharedTypeTrees();

            if (header.m_Version >= SerializedFileFormatVersion.Unknown_5)
            {
                userInformation = reader.ReadStringToNull();
            }

            MetadataEndPosition = metadataEnd;
            UnreadMetadataByteCount = Math.Max(0L, metadataEnd - reader.Position);
            if (UnreadMetadataByteCount > 0 && reader.BaseStream.CanSeek)
            {
                long savedMetaPos = reader.Position;
                long available = Math.Min(UnreadMetadataByteCount, Math.Max(0L, reader.BaseStream.Length - savedMetaPos));
                int toInspect = (int)Math.Min(available, 4096L);
                if (toInspect > 0)
                {
                    byte[] trailerBuf = ArrayPool<byte>.Shared.Rent(toInspect);
                    try
                    {
                        var span = trailerBuf.AsSpan(0, toInspect);
                        reader.ReadExactly(span);
                        for (int b = 0; b < span.Length; b++)
                        {
                            if (span[b] != 0)
                            {
                                HasNonZeroUnreadMetadataTrailer = true;
                                break;
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(trailerBuf);
                        reader.Position = savedMetaPos;
                    }
                }
            }

            //reader.AlignStream(16);
        }

        /// <summary>
        /// Produces a structured compatibility and capability assessment for this serialized file,
        /// covering engine variant, format version, partial/experimental feature status, and header anomalies.
        /// </summary>
        public EngineCapabilityReport GetCapabilityReport()
        {
            bool hasEmbeddedTrees = m_Types != null && m_Types.Any(t => t.HasEmbeddedTypeTree);
            return TuanjieDetector.AssessVersionAndFormat(
                versionString: unityVersion,
                rawFormatVersion: (uint)header.m_Version,
                headerReserved: header.m_Reserved,
                headerUnknown: header.m_Unknown,
                hasEmbeddedTypeTrees: hasEmbeddedTrees,
                unresolvedExternalTypeTreeCount: ExternalTypeTreeCount,
                unreadMetadataByteCount: UnreadMetadataByteCount,
                hasNonZeroUnreadMetadataTrailer: HasNonZeroUnreadMetadataTrailer);
        }

        private readonly record struct ParsedUnityVersionInfo(
            string CanonicalVersion,
            BuildType BuildType,
            int[] VersionComponents,
            EngineVariant Variant);

        private sealed class VersionSlruCache
        {
            private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ParsedUnityVersionInfo> _map = new(StringComparer.Ordinal);

            public ParsedUnityVersionInfo GetOrAdd(string key, Func<string, ParsedUnityVersionInfo> factory)
            {
                return _map.GetOrAdd(key, factory);
            }
        }

        private static readonly VersionSlruCache ParsedVersionCache = new();

        private void ReadModernObjectTableBulk(
            int objectCount,
            CompactObjectInfoStore objectStore,
            ref Dictionary<ExtraTypeDescriptor, int>? legacyExtraInternMap)
        {
            reader.AlignStream();
            bool largeFiles = header.m_Version >= SerializedFileFormatVersion.LargeFilesSupport;
            bool bigEndian = reader.Endian == EndianType.BigEndian;
            int entrySize = largeFiles ? 24 : 20;
            long dataOffset = header.m_DataOffset;
            int typeCount = m_Types.Count;

            const int chunkBufferBytes = 65_536;
            int maxEntriesPerChunk = Math.Max(1, chunkBufferBytes / entrySize);
            byte[] rented = ArrayPool<byte>.Shared.Rent(maxEntriesPerChunk * entrySize);
            try
            {
                int remaining = objectCount;
                while (remaining > 0)
                {
                    int batchCount = Math.Min(remaining, maxEntriesPerChunk);
                    int batchBytes = batchCount * entrySize;
                    reader.ReadExactly(rented.AsSpan(0, batchBytes));
                    ReadOnlySpan<byte> span = rented.AsSpan(0, batchBytes);

                    for (int b = 0; b < batchCount; b++)
                    {
                        var rec = span.Slice(b * entrySize, entrySize);
                        long pathId;
                        long byteStart;
                        uint byteSize;
                        int typeId;

                        if (bigEndian)
                        {
                            pathId = BinaryPrimitives.ReadInt64BigEndian(rec.Slice(0, 8));
                            if (largeFiles)
                            {
                                byteStart = AddObjectTableOffset(dataOffset, BinaryPrimitives.ReadInt64BigEndian(rec.Slice(8, 8)), fileName);
                                byteSize = BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(16, 4));
                                typeId = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(20, 4));
                            }
                            else
                            {
                                byteStart = AddObjectTableOffset(dataOffset, BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(8, 4)), fileName);
                                byteSize = BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(12, 4));
                                typeId = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(16, 4));
                            }
                        }
                        else
                        {
                            pathId = BinaryPrimitives.ReadInt64LittleEndian(rec.Slice(0, 8));
                            if (largeFiles)
                            {
                                byteStart = AddObjectTableOffset(dataOffset, BinaryPrimitives.ReadInt64LittleEndian(rec.Slice(8, 8)), fileName);
                                byteSize = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(16, 4));
                                typeId = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(20, 4));
                            }
                            else
                            {
                                byteStart = AddObjectTableOffset(dataOffset, BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(8, 4)), fileName);
                                byteSize = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(12, 4));
                                typeId = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(16, 4));
                            }
                        }

                        if ((uint)typeId >= (uint)typeCount)
                        {
                            throw new InvalidDataException($"Object {pathId} references type index {typeId}, but only {typeCount} types are defined.");
                        }

                        int packedTypeOrExt = typeId <= CompactObjectInfo.MaxInlineTypeIndex
                            ? CompactObjectInfo.PackInline(typeId, 0)
                            : CompactObjectInfo.PackExtra(objectStore.InternExtraDuringLoad(
                                typeId, m_Types[typeId].classID, 0, 0, m_Types[typeId], ref legacyExtraInternMap));

                        objectStore.AddDuringLoad(new CompactObjectInfo(pathId, byteStart, byteSize, packedTypeOrExt));
                    }

                    remaining -= batchCount;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public void SetVersion(string? stringVersion)
        {
            if (stringVersion != null)
            {
                string sanitized = SanitizeUnityVersion(stringVersion);
                if (sanitized != strippedVersion)
                {
                    var parsed = ParsedVersionCache.GetOrAdd(sanitized, static v => ParseUnityVersionNoRegex(v));

                    unityVersion = parsed.CanonicalVersion;
                    buildType = parsed.BuildType;
                    version = (int[])parsed.VersionComponents.Clone();
                    EngineVariant = parsed.Variant;
                }
            }
        }

        private static string SanitizeUnityVersion(string? raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return string.Empty;
            }

            int start = 0;
            while (start < raw.Length && (char.IsWhiteSpace(raw[start]) || char.IsControl(raw[start])))
            {
                start++;
            }

            int end = start;
            while (end < raw.Length && !char.IsControl(raw[end]))
            {
                end++;
            }

            while (end > start && char.IsWhiteSpace(raw[end - 1]))
            {
                end--;
            }

            if (start == 0 && end == raw.Length)
            {
                return raw;
            }

            return end > start ? raw.Substring(start, end - start) : string.Empty;
        }

        private static ParsedUnityVersionInfo ParseUnityVersionNoRegex(string stringVersion)
        {
            stringVersion = SanitizeUnityVersion(stringVersion);
            // Match exact behavior of Regex.Replace(stringVersion, @"\d", "").Split(".", RemoveEmptyEntries)[0]
            string firstBuildToken = string.Empty;
            char[]? rentedTokenChars = null;
            Span<char> tokenChars = stringVersion.Length <= 64
                ? stackalloc char[64]
                : (rentedTokenChars = ArrayPool<char>.Shared.Rent(stringVersion.Length));
            int tokenLength = 0;
            try
            {
                bool foundBuildToken = false;
                for (int i = 0; i < stringVersion.Length; i++)
                {
                    char ch = stringVersion[i];
                    if (ch is >= '0' and <= '9')
                    {
                        continue;
                    }

                    if (ch == '.')
                    {
                        if (tokenLength > 0)
                        {
                            firstBuildToken = new string(tokenChars.Slice(0, tokenLength));
                            foundBuildToken = true;
                            break;
                        }
                        continue;
                    }

                    tokenChars[tokenLength++] = ch;
                }

                if (!foundBuildToken && tokenLength > 0)
                {
                    firstBuildToken = new string(tokenChars.Slice(0, tokenLength));
                }
            }
            finally
            {
                if (rentedTokenChars != null)
                {
                    ArrayPool<char>.Shared.Return(rentedTokenChars);
                }
            }

            // Match exact behavior of Regex.Replace(stringVersion, @"\D", ".").Split(".", RemoveEmptyEntries)
            int partCount = 0;
            int idx = 0;
            while (idx < stringVersion.Length)
            {
                if (stringVersion[idx] is < '0' or > '9')
                {
                    idx++;
                    continue;
                }

                while (idx < stringVersion.Length && stringVersion[idx] is >= '0' and <= '9')
                {
                    idx++;
                }

                partCount++;
            }

            var parsedVersion = new int[Math.Max(4, partCount)];
            int outIndex = 0;
            idx = 0;
            while (idx < stringVersion.Length)
            {
                if (stringVersion[idx] is < '0' or > '9')
                {
                    idx++;
                    continue;
                }

                int start = idx;
                while (idx < stringVersion.Length && stringVersion[idx] is >= '0' and <= '9')
                {
                    idx++;
                }

                int.TryParse(stringVersion.AsSpan(start, idx - start), NumberStyles.None, CultureInfo.InvariantCulture, out parsedVersion[outIndex++]);
            }

            return new ParsedUnityVersionInfo(
                CanonicalVersion: stringVersion,
                BuildType: new BuildType(firstBuildToken),
                VersionComponents: parsedVersion,
                Variant: TuanjieDetector.DetectVariant(stringVersion));
        }

        private void ValidateObjectTable(int count, long metadataEnd, int maxObjects)
        {
            if (count > maxObjects)
                throw AssetLimitViolation.Create(AssetDiagnosticCode.LimitExceeded, AssetOperationStage.Read,
                    $"SerializedFile '{fileName}' contains {count} objects, exceeding configured MaxObjectCount ({maxObjects}).");

            var version = header.m_Version;
            int pathIdBytes = bigIDEnabled != 0 || version >= SerializedFileFormatVersion.Unknown_14 ? 8 : 4;
            int offsetBytes = version >= SerializedFileFormatVersion.LargeFilesSupport ? 8 : 4;
            int entryBytes = pathIdBytes + offsetBytes + 8; // byteSize and typeID
            if (version < SerializedFileFormatVersion.RefactoredClassId) entryBytes += 2;
            if (version < SerializedFileFormatVersion.RefactorTypeData) entryBytes += 2;
            if (version is SerializedFileFormatVersion.SupportsStrippedObject or SerializedFileFormatVersion.RefactoredClassId) entryBytes++;

            long position = reader.Position;
            long required = (long)count * entryBytes;
            if (count > 0 && version >= SerializedFileFormatVersion.Unknown_14)
            {
                // The path ID at the start of each entry is aligned to four bytes.
                required += (4 - position % 4) % 4;
                required += (long)(count - 1) * ((4 - entryBytes % 4) % 4);
            }

            long remaining = Math.Min(reader.BaseStream.Length, metadataEnd) - position;
            if (count < 0 || required > remaining)
                throw new InvalidDataException($"Invalid object count {count} in {fileName}: only {remaining} bytes remain for the object table.");
        }

        private void ValidateCount(int count, int minBytesPerItem, string name)
        {
            ValidateCount(reader, count, minBytesPerItem, name, fileName);
        }

        private static void ValidateCount(EndianBinaryReader reader, int count, int minBytesPerItem, string name, string sourceName)
        {
            var remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (count < 0 || (long)count * minBytesPerItem > remaining)
            {
                throw new InvalidDataException($"Invalid {name} count {count} in {sourceName}: only {remaining} bytes remain.");
            }
        }

        private SerializedType ReadSerializedType(bool isRefType, TypeTreeStore? typeTreeStore)
        {
            var type = new SerializedType();

            type.classID = reader.ReadInt32();

            if (header.m_Version >= SerializedFileFormatVersion.RefactoredClassId)
            {
                type.m_IsStrippedType = reader.ReadBoolean();
            }

            if (header.m_Version >= SerializedFileFormatVersion.RefactorTypeData)
            {
                type.m_ScriptTypeIndex = reader.ReadInt16();
            }

            if (header.m_Version >= SerializedFileFormatVersion.HasTypeTreeHashes)
            {
                if (isRefType && type.m_ScriptTypeIndex >= 0)
                {
                    type.m_ScriptID = reader.ReadBytes(16);
                }
                else if ((header.m_Version < SerializedFileFormatVersion.RefactoredClassId && type.classID < 0) || (header.m_Version >= SerializedFileFormatVersion.RefactoredClassId && type.classID == 114))
                {
                    type.m_ScriptID = reader.ReadBytes(16);
                }
                type.m_OldTypeHash = reader.ReadBytes(16);
            }

            if (m_EnableTypeTree)
            {
                type.m_Type = new TypeTree();
                type.m_Type.m_Nodes = [];
                if (header.m_Version >= SerializedFileFormatVersion.ExtractableTypeTree)
                {
                    type.m_TypeTreeHash = reader.ReadBytes(16);
                    if (!TypeTreeDataBlockRead(type.m_Type))
                    {
                        type.m_Type = null;
                        ExternalTypeTreeCount++;
                    }
                }
                else if (header.m_Version >= SerializedFileFormatVersion.Unknown_12 || header.m_Version == SerializedFileFormatVersion.Unknown_10)
                {
                    TypeTreeBlobRead(type.m_Type);
                }
                else
                {
                    ReadTypeTree(type.m_Type);
                    if (assetsManager != null && type.m_Type.m_Nodes.Count > 0)
                    {
                        type.m_Type.m_Nodes = assetsManager.GetOrInternCanonicalTypeTreeNodes(
                            type.m_Type.m_Nodes,
                            TypeTreeSchemaContext.FromSerializedFile(this));
                    }
                }
                type.HasEmbeddedTypeTree = type.m_Type?.m_Nodes.Count > 0;
                if (header.m_Version >= SerializedFileFormatVersion.StoresTypeDependencies)
                {
                    if (isRefType)
                    {
                        var refStrings = assetsManager?.SessionStrings;
                        var rawKlass = reader.ReadStringToNull();
                        var rawNs = reader.ReadStringToNull();
                        var rawAsm = reader.ReadStringToNull();
                        type.m_KlassName = refStrings != null ? refStrings.Intern(rawKlass, SessionStringCategory.ClassName) : rawKlass;
                        type.m_NameSpace = refStrings != null ? refStrings.Intern(rawNs, SessionStringCategory.ClassName) : rawNs;
                        type.m_AsmName = refStrings != null ? refStrings.Intern(rawAsm, SessionStringCategory.FileIdentifier) : rawAsm;
                    }
                    else
                    {
                        int depCount = reader.ReadInt32();
                        ValidateCount(depCount, 4, "type dependency");
                        type.m_TypeDependencies = reader.ReadInt32Array(depCount);
                    }
                }

                if (type.HasEmbeddedTypeTree && type.m_Type != null && type.m_OldTypeHash is { Length: 16 })
                {
                    typeTreeStore?.RegisterLearnedTypeTree(
                        type.classID,
                        type.m_OldTypeHash,
                        type.m_Type,
                        TypeTreeSchemaContext.FromSerializedFile(this));
                }
            }
            else if (type.m_OldTypeHash is { Length: 16 })
            {
                typeTreeStore?.AttachOrTrackStrippedType(type, TypeTreeSchemaContext.FromSerializedFile(this));
            }

            return type;
        }

        private const int MaxTypeTreeDepth = 64;

        private void ReadTypeTree(TypeTree m_Type, int level = 0)
        {
            if (level > MaxTypeTreeDepth)
            {
                throw new InvalidDataException($"TypeTree recursion depth exceeded limit ({MaxTypeTreeDepth}).");
            }
            var typeTreeNode = new TypeTreeNode();
            m_Type.m_Nodes.Add(typeTreeNode);
            typeTreeNode.m_Level = level;
            var stringPool = assetsManager?.TypeTreePool;
            var rawType = reader.ReadStringToNull();
            var rawName = reader.ReadStringToNull();
            typeTreeNode.m_Type = stringPool != null ? stringPool.InternString(rawType, SessionStringCategory.ClassName) : rawType;
            typeTreeNode.m_Name = stringPool != null ? stringPool.InternString(rawName, SessionStringCategory.PropertyName) : rawName;
            typeTreeNode.m_ByteSize = reader.ReadInt32();
            if (header.m_Version == SerializedFileFormatVersion.Unknown_2)
            {
                var variableCount = reader.ReadInt32();
            }
            if (header.m_Version != SerializedFileFormatVersion.Unknown_3)
            {
                typeTreeNode.m_Index = reader.ReadInt32();
            }
            typeTreeNode.m_TypeFlags = reader.ReadInt32();
            typeTreeNode.m_Version = reader.ReadInt32();
            if (header.m_Version != SerializedFileFormatVersion.Unknown_3)
            {
                typeTreeNode.m_MetaFlag = reader.ReadInt32();
            }

            int childrenCount = reader.ReadInt32();
            // Smallest legacy node: two empty strings + 4 Int32 fields.
            ValidateCount(childrenCount, 18, "TypeTree child");
            for (int i = 0; i < childrenCount; i++)
            {
                ReadTypeTree(m_Type, level + 1);
            }
        }

        // Format 23 stores each TypeTree as a block: u32 size, then 'tthm' magic, data version, node count,
        // string buffer size, the 32-byte nodes and the string buffer (the same layout an extracted TypeTree file uses).
        private const uint TypeTreeDataMagic = 0x7474686D;
        private const int TypeTreeDataHeaderSize = 16;
        private const int TypeTreeDataNodeSize = 32;

        // Returns false for an empty block: the build moved this TypeTree to a separate TypeTree data archive
        // and only its hash (m_TypeTreeHash) stays in the file.
        private bool TypeTreeDataBlockRead(TypeTree m_Type)
        {
            uint blockSize = reader.ReadUInt32();
            if (blockSize == 0)
            {
                return false;
            }
            if (header.m_Version is SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees)
                ReadSharedTreeBlock(blockSize, m_Type);
            else
                ReadTypeTreeData(
                    reader,
                    blockSize,
                    m_Type,
                    fileName,
                    assetsManager?.TypeTreePool,
                    TypeTreeSchemaContext.FromSerializedFile(this));
            return true;
        }

        /// <summary>
        /// Reads one 'tthm' TypeTree data block of <paramref name="blockSize"/> bytes at the reader position.
        /// Used for TypeTrees inside format 23 files and for the entries of an extracted TypeTree data archive.
        /// </summary>
        internal static void ReadTypeTreeData(EndianBinaryReader reader, long blockSize, TypeTree m_Type, string sourceName)
            => ReadTypeTreeData(reader, blockSize, m_Type, sourceName, shared: false, out _, canonicalPool: null, schemaContext: null);

        internal static void ReadTypeTreeData(
            EndianBinaryReader reader,
            long blockSize,
            TypeTree m_Type,
            string sourceName,
            TypeTreeCanonicalPool? canonicalPool,
            TypeTreeSchemaContext? schemaContext = null)
            => ReadTypeTreeData(reader, blockSize, m_Type, sourceName, shared: false, out _, canonicalPool, schemaContext);

        private static Guid[] ReadTypeTreeData(
            EndianBinaryReader reader,
            long blockSize,
            TypeTree m_Type,
            string sourceName,
            bool shared,
            out uint dataVersion,
            TypeTreeCanonicalPool? canonicalPool = null,
            TypeTreeSchemaContext? schemaContext = null)
        {
            long blockStart = reader.Position;
            long remaining = reader.BaseStream.Length - blockStart;
            if (blockSize < TypeTreeDataHeaderSize || blockSize > remaining)
            {
                throw new InvalidDataException($"Invalid TypeTree data block size {blockSize} in {sourceName}: only {remaining} bytes remain.");
            }
            uint magic = reader.ReadUInt32();
            if (magic != TypeTreeDataMagic)
            {
                throw new InvalidDataException($"Invalid TypeTree data block in {sourceName}: expected 'tthm' header, found 0x{magic:X8}.");
            }
            dataVersion = reader.ReadUInt32();
            bool validVersion = shared
                ? dataVersion is 33u or 35u
                : dataVersion == (uint)SerializedFileFormatVersion.ExtractableTypeTree;
            if (!validVersion)
            {
                uint expectedVersion = shared ? 35u : (uint)SerializedFileFormatVersion.ExtractableTypeTree;
                throw new InvalidDataException($"Unsupported TypeTree data version {dataVersion} in {sourceName} (expected {expectedVersion}).");
            }
            int numberOfNodes = reader.ReadInt32();
            int stringBufferSize = reader.ReadInt32();
            long tailSize = blockSize - TypeTreeDataHeaderSize - (long)numberOfNodes * TypeTreeDataNodeSize - stringBufferSize;
            if (numberOfNodes < 0 || stringBufferSize < 0 || (shared ? tailSize < 4 || (tailSize - 4) % 16 != 0 : tailSize != 0))
            {
                throw new InvalidDataException($"Invalid TypeTree data block in {sourceName}: {numberOfNodes} nodes and {stringBufferSize} string bytes do not fill {blockSize} bytes.");
            }
            ReadTypeTreeBlobNodes(
                reader,
                m_Type,
                numberOfNodes,
                stringBufferSize,
                hasRefTypeHash: true,
                sourceName,
                retainStringBuffer: shared,
                canonicalPool: canonicalPool,
                schemaContext: schemaContext);
            Guid[] hashes = Array.Empty<Guid>();
            if (shared)
            {
                int count = reader.ReadInt32();
                if (count != (tailSize - 4) / 16)
                    throw new InvalidDataException($"Invalid shared TypeTree hash count in {sourceName}.");
                hashes = new Guid[count];
                Span<byte> hashBytes = stackalloc byte[16];
                for (int i = 0; i < count; i++)
                {
                    reader.ReadExactly(hashBytes);
                    hashes[i] = new Guid(hashBytes);
                }
            }
            if (reader.Position != blockStart + blockSize)
            {
                throw new InvalidDataException($"TypeTree data block in {sourceName} ended at {reader.Position}, expected {blockStart + blockSize}.");
            }
            return hashes;
        }

        private void TypeTreeBlobRead(TypeTree m_Type)
        {
            int numberOfNodes = reader.ReadInt32();
            int stringBufferSize = reader.ReadInt32();
            ReadTypeTreeBlobNodes(
                reader,
                m_Type,
                numberOfNodes,
                stringBufferSize,
                header.m_Version >= SerializedFileFormatVersion.TypeTreeNodeWithTypeFlags,
                fileName,
                retainStringBuffer: false,
                canonicalPool: assetsManager?.TypeTreePool,
                schemaContext: TypeTreeSchemaContext.FromSerializedFile(this));
        }

        private static void ReadTypeTreeBlobNodes(
            EndianBinaryReader reader,
            TypeTree m_Type,
            int numberOfNodes,
            int stringBufferSize,
            bool hasRefTypeHash,
            string sourceName,
            bool retainStringBuffer = false,
            TypeTreeCanonicalPool? canonicalPool = null,
            TypeTreeSchemaContext? schemaContext = null)
        {
            int nodeSize = hasRefTypeHash ? 32 : 24;
            ValidateCount(reader, numberOfNodes, nodeSize, "TypeTree node", sourceName);
            ValidateCount(reader, stringBufferSize, 1, "TypeTree string buffer byte", sourceName);
            long totalBlobBytesLong = (long)numberOfNodes * nodeSize + stringBufferSize;
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (totalBlobBytesLong > remaining || totalBlobBytesLong > Array.MaxLength)
            {
                throw new InvalidDataException($"Invalid TypeTree blob in {sourceName}: {numberOfNodes} nodes and {stringBufferSize} string bytes exceed remaining {remaining} bytes.");
            }

            int totalBlobBytes = (int)totalBlobBytesLong;
            if (totalBlobBytes == 0)
            {
                m_Type.m_StringBuffer = Array.Empty<byte>();
                return;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(totalBlobBytes);
            try
            {
                var blobSpan = rented.AsSpan(0, totalBlobBytes);
                reader.ReadExactly(blobSpan);

                if (!retainStringBuffer && m_Type.m_Nodes.Count == 0 && canonicalPool != null)
                {
                    var effectiveContext = schemaContext ?? TypeTreeSchemaContext.ForBlob(hasRefTypeHash, reader.Endian);
                    m_Type.m_Nodes = canonicalPool.GetOrParseBlob(
                        blobSpan,
                        numberOfNodes,
                        stringBufferSize,
                        hasRefTypeHash,
                        reader.Endian,
                        effectiveContext);
                    m_Type.m_StringBuffer = Array.Empty<byte>();
                }
                else
                {
                    var parsedNodes = TypeTreeCanonicalPool.ParseBlobNodes(
                        blobSpan,
                        numberOfNodes,
                        stringBufferSize,
                        hasRefTypeHash,
                        reader.Endian,
                        canonicalPool);
                    if (m_Type.m_Nodes.Count == 0)
                    {
                        m_Type.m_Nodes = parsedNodes;
                    }
                    else
                    {
                        m_Type.m_Nodes.AddRange(parsedNodes);
                    }

                    if (retainStringBuffer && stringBufferSize > 0)
                    {
                        m_Type.m_StringBuffer = blobSpan.Slice(numberOfNodes * nodeSize, stringBufferSize).ToArray();
                    }
                    else
                    {
                        m_Type.m_StringBuffer = Array.Empty<byte>();
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Attaches TypeTrees from extracted TypeTree data archives (matched by m_TypeTreeHash)
        /// and from externally loaded schemas (.tpk / .json) for stripped types without embedded TypeTrees.
        /// Returns how many ExtractTypeTree types are still without their TypeTree.
        /// </summary>
        public int ResolveExternalTypeTrees(TypeTreeStore store)
        {
            if (store == null || !store.HasAnySchemas)
            {
                return ExternalTypeTreeCount;
            }

            var lookupVersion = EffectiveVersion;
            var schemaContext = TypeTreeSchemaContext.FromSerializedFile(this);

            if (ExternalTypeTreeCount > 0 && (store.Count > 0 || store.ExternalSchemaEntryCount > 0))
            {
                int missing = 0;
                foreach (var list in new[] { m_Types, m_RefTypes })
                {
                    if (list == null)
                    {
                        continue;
                    }
                    foreach (var type in list)
                    {
                        if ((type.m_Type != null && type.m_Type.m_Nodes.Count > 0) || type.m_TypeTreeHash == null)
                        {
                            continue;
                        }
                        if (store.TryGet(type.m_TypeTreeHash, out var tree) ||
                            (store.ExternalSchemaEntryCount > 0 &&
                             store.TryGetForType(type.classID, lookupVersion, buildType, type.m_TypeTreeHash, type.m_ScriptID, schemaContext, out tree)))
                        {
                            type.m_Type = tree;
                        }
                        else
                        {
                            missing++;
                        }
                    }
                }
                ExternalTypeTreeCount = missing;
            }

            if ((store.LearnedTypeTreeCount > 0 || store.ExternalSchemaEntryCount > 0) && m_Types != null)
            {
                int attached = 0;
                foreach (var type in m_Types)
                {
                    if (type.m_Type != null && type.m_Type.m_Nodes.Count > 0)
                    {
                        continue;
                    }
                    if (store.LearnedTypeTreeCount > 0
                        && type.m_OldTypeHash is { Length: 16 }
                        && store.TryGetLearnedTypeTree(type.classID, type.m_OldTypeHash, schemaContext, out var learned))
                    {
                        type.m_Type = learned;
                        attached++;
                        continue;
                    }
                    if (store.ExternalSchemaEntryCount > 0
                        && store.TryGetForType(type.classID, lookupVersion, buildType, type.m_OldTypeHash, type.m_ScriptID, schemaContext, out var resolved))
                    {
                        type.m_Type = resolved;
                        attached++;
                    }
                }
                ExternalSchemaAttachedCount += attached;
            }

            return ExternalTypeTreeCount;
        }

        public void WriteRawObject(ObjectInfo info, Stream destination, System.Threading.CancellationToken cancellationToken = default)
        {
            using var source = reader.Clone();
            if (info.byteStart < 0 || (source.BaseStream.CanSeek && info.byteStart > source.BaseStream.Length))
            {
                throw new EndOfStreamException($"Object {info.m_PathID} byteStart {info.byteStart} is outside stream bounds.");
            }
            source.Position = info.byteStart;
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                long remaining = info.byteSize;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(buffer.Length, remaining);
                    source.BaseStream.ReadExactly(buffer, 0, count);
                    destination.Write(buffer, 0, count);
                    remaining -= count;
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        }

        public string? DumpObject(ObjectInfo info, bool requireComplete = false) =>
            info.serializedType?.m_Type is { } tree ? DumpObject(info, tree, requireComplete) : null;

        private static long AddObjectTableOffset(long baseOffset, long relativeOffset, string sourceName)
        {
            if ((relativeOffset > 0 && baseOffset > long.MaxValue - relativeOffset)
                || (relativeOffset < 0 && baseOffset < long.MinValue - relativeOffset))
            {
                throw new InvalidDataException($"Invalid object offset ({baseOffset} + {relativeOffset}) in {sourceName}.");
            }
            return relativeOffset < 0 ? -1L : baseOffset + relativeOffset;
        }

        private static long CheckedAddOffset(long baseOffset, long relativeOffset, string context, string sourceName)
        {
            if (baseOffset < 0 || relativeOffset < 0 || relativeOffset > long.MaxValue - baseOffset)
                throw new InvalidDataException($"Invalid {context} offset ({baseOffset} + {relativeOffset}) in {sourceName}.");
            return baseOffset + relativeOffset;
        }

        internal string DumpObject(ObjectInfo info, TypeTree tree, bool requireComplete = false)
        {
            using var source = reader.Clone();
            var obj = new ObjectReader(source, this, info);
            var dump = TypeTreeHelper.ReadTypeString(tree, obj);
            if (requireComplete)
            {
                long expectedEnd = CheckedAddOffset(info.byteStart, info.byteSize, "object end", fileName);
                if (obj.Position != expectedEnd)
                    throw new InvalidDataException($"TypeTree did not consume the declared size of PathID {info.m_PathID}.");
            }
            return dump;
        }

        public void AddObject(Object obj)
        {
            lock (objectCollectionLock)
            {
                if (ObjectsDic.ContainsKey(obj.m_PathID))
                {
                    return;
                }

                int index = Objects.Count;
                Objects.Add(obj);
                ObjectsDic.Add(obj.m_PathID, obj);
                (_objectListIndexByPathId ??= new Dictionary<long, int>())[obj.m_PathID] = index;
                System.Threading.Interlocked.Increment(ref _objectsVersion);
            }
        }

        internal bool TryAddObjectIfEpochMatches(Object obj, long expectedEpoch, out Object? existing)
        {
            if (objectCollectionLock == null)
            {
                return TryAddObjectIfEpochMatchesCore(obj, expectedEpoch, out existing);
            }

            lock (objectCollectionLock)
            {
                return TryAddObjectIfEpochMatchesCore(obj, expectedEpoch, out existing);
            }
        }

        private bool TryAddObjectIfEpochMatchesCore(Object obj, long expectedEpoch, out Object? existing)
        {
            if (System.Threading.Interlocked.Read(ref materializedClearEpoch) != expectedEpoch)
            {
                existing = null;
                return false;
            }

            if (ObjectsDic.TryGetValue(obj.m_PathID, out existing) && existing != null)
            {
                return true;
            }

            int index = Objects.Count;
            Objects.Add(obj);
            ObjectsDic.Add(obj.m_PathID, obj);
            (_objectListIndexByPathId ??= new Dictionary<long, int>())[obj.m_PathID] = index;
            System.Threading.Interlocked.Increment(ref _objectsVersion);
            existing = obj;
            return true;
        }

        public bool TryGetObject(long pathID, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out Object obj)
        {
            lock (objectCollectionLock)
            {
                return ObjectsDic.TryGetValue(pathID, out obj);
            }
        }

        /// <summary>
        /// Looks up object table metadata for <paramref name="pathId"/> without allocating an <see cref="ObjectInfo"/> instance.
        /// </summary>
        public bool TryGetObjectMetadata(long pathId, out long byteStart, out uint byteSize, out int classId, out int typeId)
        {
            if (ObjectInfoDic != null)
            {
                return ObjectInfoDic.TryGetMetadata(pathId, out byteStart, out byteSize, out classId, out typeId);
            }

            byteStart = 0;
            byteSize = 0;
            classId = 0;
            typeId = 0;
            return false;
        }

        /// <summary>
        /// Looks up the Unity <c>classID</c> for <paramref name="pathId"/> without allocating an <see cref="ObjectInfo"/> instance.
        /// </summary>
        public bool TryGetObjectClassId(long pathId, out int classId)
        {
            if (ObjectInfoDic != null)
            {
                return ObjectInfoDic.TryGetClassId(pathId, out classId);
            }

            classId = 0;
            return false;
        }

        internal SerializedType? ResolveSerializedTypeForObject(int typeId, int classId, long pathId)
        {
            if (header != null && header.m_Version >= SerializedFileFormatVersion.RefactoredClassId)
            {
                if (m_Types != null && (uint)typeId < (uint)m_Types.Count)
                {
                    return m_Types[typeId];
                }
            }
            else if (m_Types != null)
            {
                for (int i = 0; i < m_Types.Count; i++)
                {
                    var candidate = m_Types[i];
                    if (candidate != null && candidate.classID == typeId)
                    {
                        return candidate;
                    }
                }
            }

            if (ObjectInfoDic != null && ObjectInfoDic.TryGetValue(pathId, out var info) && info != null)
            {
                return info.serializedType;
            }

            return null;
        }

        public void RemoveObject(Object obj)
        {
            if (obj == null)
            {
                return;
            }

            lock (objectCollectionLock)
            {
                bool removedFromDic = false;
                if (ObjectsDic.TryGetValue(obj.m_PathID, out var current) && ReferenceEquals(current, obj))
                {
                    ObjectsDic.Remove(obj.m_PathID);
                    removedFromDic = true;
                }

                bool removedFromList = false;
                if (_objectListIndexByPathId != null
                    && _objectListIndexByPathId.TryGetValue(obj.m_PathID, out int idx)
                    && (uint)idx < (uint)Objects.Count
                    && ReferenceEquals(Objects[idx], obj))
                {
                    _objectListIndexByPathId.Remove(obj.m_PathID);
                    int lastIdx = Objects.Count - 1;
                    if (idx != lastIdx)
                    {
                        var lastObj = Objects[lastIdx];
                        Objects[idx] = lastObj;
                        _objectListIndexByPathId[lastObj.m_PathID] = idx;
                    }
                    Objects.RemoveAt(lastIdx);
                    removedFromList = true;
                }
                else
                {
                    int fallbackIdx = Objects.IndexOf(obj);
                    if (fallbackIdx >= 0)
                    {
                        if (_objectListIndexByPathId != null
                            && _objectListIndexByPathId.TryGetValue(obj.m_PathID, out int mappedIdx)
                            && mappedIdx == fallbackIdx)
                        {
                            _objectListIndexByPathId.Remove(obj.m_PathID);
                        }

                        int lastIdx = Objects.Count - 1;
                        if (fallbackIdx != lastIdx)
                        {
                            var lastObj = Objects[lastIdx];
                            Objects[fallbackIdx] = lastObj;
                            if (_objectListIndexByPathId != null
                                && _objectListIndexByPathId.TryGetValue(lastObj.m_PathID, out int lastMappedIdx)
                                && lastMappedIdx == lastIdx)
                            {
                                _objectListIndexByPathId[lastObj.m_PathID] = fallbackIdx;
                            }
                        }
                        Objects.RemoveAt(lastIdx);
                        removedFromList = true;
                    }
                }

                if (!removedFromList && !removedFromDic)
                {
                    return;
                }

                System.Threading.Interlocked.Increment(ref _objectsVersion);

                if (Objects.Count == 0)
                {
                    Objects.TrimExcess();
                    ObjectsDic.TrimExcess();
                    _objectListIndexByPathId = null;
                }
                else if (Objects.Capacity > 65_536 && Objects.Count * 8 < Objects.Capacity)
                {
                    Objects.TrimExcess();
                    ObjectsDic.TrimExcess();
                    _objectListIndexByPathId?.TrimExcess();
                }
            }
        }

        /// <summary>
        /// Clears all materialized objects from <see cref="Objects"/> and <see cref="ObjectsDic"/>
        /// and trims their backing buffers back to zero while keeping metadata (<see cref="m_Objects"/>)
        /// and <see cref="reader"/> intact for subsequent on-demand materialization.
        /// </summary>
        public int ClearMaterializedObjects()
        {
            int cleared;
            if (objectCollectionLock == null)
            {
                cleared = ClearMaterializedObjectsCore();
            }
            else
            {
                lock (objectCollectionLock)
                {
                    cleared = ClearMaterializedObjectsCore();
                }
            }

            assetsManager?.OnSerializedFileMaterializedObjectsCleared(this);
            return cleared;
        }

        private int ClearMaterializedObjectsCore()
        {
            System.Threading.Interlocked.Increment(ref materializedClearEpoch);
            int objectsCount = Objects?.Count ?? 0;
            int objectsDicCount = ObjectsDic?.Count ?? 0;
            int cleared = Math.Max(objectsCount, objectsDicCount);
            if (Objects != null)
            {
                Objects.Clear();
                Objects.TrimExcess();
            }
            if (ObjectsDic != null)
            {
                ObjectsDic.Clear();
                ObjectsDic.TrimExcess();
            }
            _objectListIndexByPathId = null;
            System.Threading.Interlocked.Increment(ref _objectsVersion);
            return cleared;
        }

        public Object[] SnapshotObjects()
        {
            if (Objects == null)
            {
                return Array.Empty<Object>();
            }

            if (objectCollectionLock == null)
            {
                return Objects.ToArray();
            }

            lock (objectCollectionLock)
            {
                return Objects.ToArray();
            }
        }

        public bool IsVersionStripped => unityVersion == strippedVersion;

        [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:[abfp][0-9]+)?\z", RegexOptions.CultureInvariant)]
        private static partial Regex StandardReleaseVersion();

        internal static bool IsStandardReleaseVersion(string version) => StandardReleaseVersion().IsMatch(version);
        internal bool HasStandardReleaseVersion => IsStandardReleaseVersion(unityVersion);
        internal bool HasTuanjieReleaseVersion => TuanjieDetector.TryParseTuanjieVersion(unityVersion, out _);

        private const string strippedVersion = "0.0.0";
    }
}
