#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio
{
    public enum AssetMaterializationLevel
    {
        FileHeader = 0,
        Metadata = 1,
        ObjectTable = 2,
        Identity = 3,
        Name = 4,
        Location = 5,
        References = 6,
        EssentialFields = 7,
        FullContent = 8,
        DecodedData = 9,
        PresentationResources = 10,
        GraphicsResources = 11
    }

    public readonly struct CompactObjectDescriptor
    {
        public readonly long PathId;
        public readonly int TypeId;
        public readonly ClassIDType ClassId;
        public readonly long ByteStart;
        public readonly uint ByteSize;
        public readonly int SerializedTypeIndex;
        public readonly bool IsStripped;
        public readonly AssetMaterializationLevel CurrentLevel;

        public CompactObjectDescriptor(
            long pathId,
            int typeId,
            ClassIDType classId,
            long byteStart,
            uint byteSize,
            int serializedTypeIndex,
            bool isStripped,
            AssetMaterializationLevel currentLevel)
        {
            PathId = pathId;
            TypeId = typeId;
            ClassId = classId;
            ByteStart = byteStart;
            ByteSize = byteSize;
            SerializedTypeIndex = serializedTypeIndex;
            IsStripped = isStripped;
            CurrentLevel = currentLevel;
        }
    }

    public readonly struct SelectiveObjectReference
    {
        public readonly int FileID;
        public readonly long PathID;

        public SelectiveObjectReference(int fileID, long pathID)
        {
            FileID = fileID;
            PathID = pathID;
        }

        public bool IsNull => PathID == 0 || FileID < 0;
    }

    public readonly struct SelectiveEssentialFields
    {
        public ClassIDType ClassId { get; init; }
        public string Name { get; init; }

        // Texture2D fields
        public int Width { get; init; }
        public int Height { get; init; }
        public TextureFormat TextureFormat { get; init; }
        public int MipCount { get; init; }
        public int InlineDataSize { get; init; }

        // AudioClip fields
        public int AudioFormat { get; init; }
        public int Channels { get; init; }
        public int Frequency { get; init; }
        public float Length { get; init; }

        // Shared streaming metadata (Texture2D / AudioClip)
        public long StreamOffset { get; init; }
        public long StreamSize { get; init; }
        public string? StreamPath { get; init; }
        public bool HasStreamData => StreamSize > 0 || !string.IsNullOrEmpty(StreamPath);

        // Mesh fields
        public int SubMeshCount { get; init; }
        public uint VertexCount { get; init; }

        // MonoBehaviour fields
        public int ScriptFileID { get; init; }
        public long ScriptPathID { get; init; }
    }

    public partial class SerializedFile
    {
        public static bool TryReadFileHeaderOnly(
            FileReader reader,
            out SerializedFileHeader header,
            out string unityVersion,
            out BuildTarget platform)
        {
            return TryReadFileHeaderOnly(reader, out header, out unityVersion, out platform, out _);
        }

        public static bool TryReadFileHeaderOnly(
            FileReader reader,
            out SerializedFileHeader header,
            out string unityVersion,
            out BuildTarget platform,
            out bool enableTypeTree)
        {
            header = new SerializedFileHeader();
            unityVersion = "2.5.0f5";
            platform = BuildTarget.UnknownPlatform;
            enableTypeTree = true;

            if (reader == null || reader.BaseStream == null || !reader.BaseStream.CanSeek)
            {
                return false;
            }

            long savedPosition = reader.Position;
            EndianType savedEndian = reader.Endian;
            try
            {
                long streamLength = reader.BaseStream.Length;
                if (streamLength - savedPosition < 16)
                {
                    return false;
                }

                reader.Endian = EndianType.BigEndian;
                header.m_MetadataSize = reader.ReadUInt32();
                header.m_FileSize = reader.ReadUInt32();
                uint rawFormatVersion = reader.ReadUInt32();
                header.m_Version = (SerializedFileFormatVersion)rawFormatVersion;
                if (!TryClassifyFormatVersion(rawFormatVersion, out _, out _))
                {
                    return false;
                }
                header.m_DataOffset = reader.ReadUInt32();

                long legacyMetadataPos = -1;
                byte endianess;
                if (header.m_Version >= SerializedFileFormatVersion.Unknown_9)
                {
                    if (streamLength - reader.Position < 4)
                    {
                        return false;
                    }
                    endianess = reader.ReadByte();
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
                }
                else
                {
                    legacyMetadataPos = header.m_FileSize - header.m_MetadataSize;
                    if (legacyMetadataPos < 0 || legacyMetadataPos >= streamLength)
                    {
                        return false;
                    }
                    reader.Position = legacyMetadataPos;
                    endianess = reader.ReadByte();
                }

                if (endianess > 1)
                {
                    return false;
                }
                header.m_Endianess = endianess;

                if (header.m_Version >= SerializedFileFormatVersion.LargeFilesSupport)
                {
                    if (streamLength - reader.Position < 28)
                    {
                        return false;
                    }
                    header.m_MetadataSize = reader.ReadUInt32();
                    header.m_FileSize = reader.ReadInt64();
                    header.m_DataOffset = reader.ReadInt64();
                    header.m_Unknown = reader.ReadInt64();
                }

                if (header.m_DataOffset < 0 || header.m_DataOffset > streamLength)
                {
                    return false;
                }

                if (header.m_Version is SerializedFileFormatVersion.ExtractableTypeTree
                        or SerializedFileFormatVersion.SharedTypeTreesFormat26
                        or SerializedFileFormatVersion.SharedTypeTrees
                    && 48L + header.m_MetadataSize > header.m_DataOffset)
                {
                    return false;
                }

                long metadataEnd = header.m_Version < SerializedFileFormatVersion.Unknown_9
                    ? Math.Min(header.m_FileSize, streamLength)
                    : Math.Min(reader.Position + header.m_MetadataSize, Math.Min(header.m_DataOffset, streamLength));

                reader.Endian = endianess == 0 ? EndianType.LittleEndian : EndianType.BigEndian;

                if (header.m_Version >= SerializedFileFormatVersion.Unknown_7 && reader.Position < metadataEnd)
                {
                    if (!TryReadNullTerminatedAsciiBounded(reader, metadataEnd, out string rawVersion))
                    {
                        return false;
                    }
                    unityVersion = SanitizeUnityVersion(rawVersion);
                }

                if (header.m_Version >= SerializedFileFormatVersion.Unknown_8 && metadataEnd - reader.Position >= 4)
                {
                    var rawPlatform = (BuildTarget)reader.ReadInt32();
                    platform = Enum.IsDefined(typeof(BuildTarget), rawPlatform) ? rawPlatform : BuildTarget.UnknownPlatform;
                }

                if (header.m_Version >= SerializedFileFormatVersion.HasTypeTreeHashes && metadataEnd - reader.Position >= 1)
                {
                    enableTypeTree = reader.ReadBoolean();
                }

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or NotSupportedException or OverflowException)
            {
                return false;
            }
            finally
            {
                reader.Endian = savedEndian;
                if (reader.BaseStream.CanSeek && reader.Position != savedPosition)
                {
                    reader.Position = savedPosition;
                }
            }
        }

        public bool TryGetCompactDescriptor(long pathId, out CompactObjectDescriptor descriptor)
        {
            if (!TryGetObjectMetadata(pathId, out long byteStart, out uint byteSize, out int classId, out int typeId))
            {
                descriptor = default;
                return false;
            }

            int serializedTypeIndex = -1;
            bool isStripped = false;
            if (header != null && header.m_Version >= SerializedFileFormatVersion.RefactoredClassId)
            {
                if (m_Types != null && (uint)typeId < (uint)m_Types.Count)
                {
                    serializedTypeIndex = typeId;
                    isStripped = m_Types[typeId]?.m_IsStrippedType ?? false;
                }
            }
            else if (m_Types != null)
            {
                for (int i = 0; i < m_Types.Count; i++)
                {
                    var candidate = m_Types[i];
                    if (candidate != null && candidate.classID == typeId)
                    {
                        serializedTypeIndex = i;
                        isStripped = candidate.m_IsStrippedType;
                        break;
                    }
                }
            }

            var level = TryGetObject(pathId, out var existingObj) && existingObj != null
                ? AssetMaterializationLevel.FullContent
                : AssetMaterializationLevel.Location;

            descriptor = new CompactObjectDescriptor(
                pathId,
                typeId,
                ClassIDTypeHelper.FromClassId(classId),
                byteStart,
                byteSize,
                serializedTypeIndex,
                isStripped,
                level);
            return true;
        }

        public bool TryReadObjectNameSelective(long pathId, out string name)
        {
            name = string.Empty;
            if (reader == null)
            {
                return false;
            }

            if (TryGetMaterializedName(pathId, out name))
            {
                return true;
            }

            using var cloned = reader.Clone();
            return TryReadObjectNameSelective(pathId, cloned, out name);
        }

        public bool TryReadObjectNameSelective(long pathId, FileReader sharedReader, out string name)
        {
            name = string.Empty;
            if (sharedReader == null)
            {
                return false;
            }

            if (TryGetMaterializedName(pathId, out name))
            {
                return true;
            }

            if (!TryCreateSelectiveObjectReader(pathId, sharedReader, out var objectReader))
            {
                return false;
            }

            if (objectReader.type == ClassIDType.ResourceManager)
            {
                name = "ResourceManager";
                return true;
            }

            var parsed = AssetHandle.TryReadObjectName(objectReader);
            if (parsed == null)
            {
                return false;
            }

            name = parsed;
            return true;
        }

        public bool TryReadObjectReferencesSelective(long pathId, List<SelectiveObjectReference> results)
        {
            ArgumentNullException.ThrowIfNull(results);
            if (reader == null)
            {
                return false;
            }

            using var cloned = reader.Clone();
            return TryReadObjectReferencesSelective(pathId, cloned, results);
        }

        public bool TryReadObjectReferencesSelective(long pathId, FileReader sharedReader, List<SelectiveObjectReference> results)
        {
            ArgumentNullException.ThrowIfNull(results);
            if (sharedReader == null || !TryCreateSelectiveObjectReader(pathId, sharedReader, out var r))
            {
                return false;
            }

            int initialCount = results.Count;
            try
            {
                r.Reset();
                if (r.platform == BuildTarget.NoTarget)
                {
                    r.ReadUInt32();
                }

                switch (r.type)
                {
                    case ClassIDType.GameObject:
                        return ScanGameObjectReferences(r, results);
                    case ClassIDType.Transform:
                    case ClassIDType.RectTransform:
                        return ScanTransformReferences(r, results);
                    case ClassIDType.Material:
                        return ScanMaterialReferences(r, results);
                    case ClassIDType.AssetBundle:
                        return ScanAssetBundleReferences(r, results);
                    case ClassIDType.ResourceManager:
                        return ScanResourceManagerReferences(r, results);
                    case ClassIDType.MeshRenderer:
                    case ClassIDType.SkinnedMeshRenderer:
                        return ScanRendererReferences(r, r.type == ClassIDType.SkinnedMeshRenderer, results);
                    case ClassIDType.Sprite:
                        return ScanSpriteReferences(r, results);
                    default:
                        return false;
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or OverflowException or ArgumentOutOfRangeException)
            {
                if (results.Count > initialCount)
                {
                    results.RemoveRange(initialCount, results.Count - initialCount);
                }
                return false;
            }
        }

        public bool TryReadEssentialFieldsSelective(long pathId, out SelectiveEssentialFields fields)
        {
            fields = default;
            if (reader == null)
            {
                return false;
            }

            using var cloned = reader.Clone();
            return TryReadEssentialFieldsSelective(pathId, cloned, out fields);
        }

        public bool TryReadEssentialFieldsSelective(long pathId, FileReader sharedReader, out SelectiveEssentialFields fields)
        {
            fields = default;
            if (sharedReader == null || !TryCreateSelectiveObjectReader(pathId, sharedReader, out var r))
            {
                return false;
            }

            try
            {
                r.Reset();
                if (r.platform == BuildTarget.NoTarget)
                {
                    r.ReadUInt32();
                }

                switch (r.type)
                {
                    case ClassIDType.Texture2D:
                        return TryReadTexture2DEssentialFields(r, out fields);
                    case ClassIDType.AudioClip:
                        return TryReadAudioClipEssentialFields(r, out fields);
                    case ClassIDType.Mesh:
                        return TryReadMeshEssentialFields(r, out fields);
                    case ClassIDType.MonoBehaviour:
                        return TryReadMonoBehaviourEssentialFields(r, out fields);
                    case ClassIDType.Shader:
                        return TryReadShaderEssentialFields(r, out fields);
                    default:
                        return false;
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or OverflowException or ArgumentOutOfRangeException)
            {
                fields = default;
                return false;
            }
        }

        internal static bool TryReadContainerReferencesSelective(
            ObjectReader reader,
            out string? name,
            ref List<AssetContainerReference>? containers)
        {
            name = null;
            int initialCount = containers?.Count ?? 0;
            try
            {
                reader.Reset();
                if (reader.platform == BuildTarget.NoTarget)
                {
                    reader.ReadUInt32();
                }

                if (reader.type == ClassIDType.ResourceManager)
                {
                    name = "ResourceManager";
                    int count = reader.ReadInt32();
                    int pptrBytes = GetPPtrByteSize(reader);
                    reader.CheckArrayLength(count, 4 + pptrBytes);
                    for (int i = 0; i < count; i++)
                    {
                        string path = reader.ReadAlignedString();
                        int fileId = reader.ReadInt32();
                        long pathId = reader.m_Version < SerializedFileFormatVersion.Unknown_14
                            ? reader.ReadInt32()
                            : reader.ReadInt64();
                        if (!string.IsNullOrEmpty(path) && pathId != 0 && fileId >= 0)
                        {
                            (containers ??= new List<AssetContainerReference>()).Add(
                                new AssetContainerReference(new PPtr<Object>(fileId, pathId, reader.assetsFile), path, IsPrimary: true));
                        }
                    }
                    return true;
                }

                if (reader.type != ClassIDType.AssetBundle)
                {
                    return false;
                }

                if (TypeTreeLayoutHelper.HasCustomAssetBundleLayout(TypeTreeLayoutHelper.ResolveTypeTree(reader)))
                {
                    return false;
                }

                SkipEditorExtension(reader);
                name = reader.ReadAlignedString();

                int pptrSize = GetPPtrByteSize(reader);
                int preloadCount = reader.ReadInt32();
                reader.CheckArrayLength(preloadCount, pptrSize);
                long preloadDataStart = reader.Position;
                SkipBytesChecked(reader, (long)preloadCount * pptrSize);

                int containerCount = reader.ReadInt32();
                reader.CheckArrayLength(containerCount, 12 + pptrSize);
                for (int i = 0; i < containerCount; i++)
                {
                    string path = reader.ReadAlignedString();
                    int preloadIndex = reader.ReadInt32();
                    int preloadSize = reader.ReadInt32();
                    int primaryFileId = reader.ReadInt32();
                    long primaryPathId = reader.m_Version < SerializedFileFormatVersion.Unknown_14
                        ? reader.ReadInt32()
                        : reader.ReadInt64();

                    if (string.IsNullOrEmpty(path))
                    {
                        continue;
                    }

                    if (primaryPathId != 0 && primaryFileId >= 0)
                    {
                        (containers ??= new List<AssetContainerReference>()).Add(
                            new AssetContainerReference(new PPtr<Object>(primaryFileId, primaryPathId, reader.assetsFile), path, IsPrimary: true));
                    }

                    if (preloadSize > 0 && preloadIndex >= 0 && preloadIndex < preloadCount)
                    {
                        long resumePos = reader.Position;
                        long end = Math.Min((long)preloadIndex + preloadSize, preloadCount);
                        reader.Position = preloadDataStart + (long)preloadIndex * pptrSize;
                        for (long p = preloadIndex; p < end; p++)
                        {
                            int fileId = reader.ReadInt32();
                            long targetPathId = reader.m_Version < SerializedFileFormatVersion.Unknown_14
                                ? reader.ReadInt32()
                                : reader.ReadInt64();
                            if (targetPathId != 0
                                && fileId >= 0
                                && (fileId != primaryFileId || targetPathId != primaryPathId))
                            {
                                (containers ??= new List<AssetContainerReference>()).Add(
                                    new AssetContainerReference(new PPtr<Object>(fileId, targetPathId, reader.assetsFile), path, IsPrimary: false));
                            }
                        }
                        reader.Position = resumePos;
                    }
                }

                return true;
            }
            catch
            {
                if (containers != null && containers.Count > initialCount)
                {
                    containers.RemoveRange(initialCount, containers.Count - initialCount);
                }
                name = null;
                return false;
            }
        }

        private bool TryGetMaterializedName(long pathId, out string name)
        {
            if (TryGetObject(pathId, out var existing) && existing != null)
            {
                switch (existing)
                {
                    case Shader shader:
                        name = shader.DisplayName;
                        return true;
                    case NamedObject named:
                        name = named.m_Name ?? string.Empty;
                        return true;
                    case GameObject go:
                        name = go.m_Name ?? string.Empty;
                        return true;
                    case MonoBehaviour mb:
                        name = mb.m_Name ?? string.Empty;
                        return true;
                    case ResourceManager:
                        name = "ResourceManager";
                        return true;
                }
            }

            name = string.Empty;
            return false;
        }

        private bool TryCreateSelectiveObjectReader(long pathId, FileReader sharedReader, out ObjectReader objectReader)
        {
            if (!TryGetObjectMetadata(pathId, out long byteStart, out uint byteSize, out int classId, out int typeId))
            {
                objectReader = null!;
                return false;
            }

            var resolvedType = ResolveSerializedTypeForObject(typeId, classId, pathId);
            var objectInfo = new ObjectInfo
            {
                m_PathID = pathId,
                byteStart = byteStart,
                byteSize = byteSize,
                classID = classId,
                typeID = typeId,
                serializedType = resolvedType
            };
            objectReader = new ObjectReader(sharedReader, this, objectInfo);
            return true;
        }

        private static bool ScanGameObjectReferences(ObjectReader r, List<SelectiveObjectReference> results)
        {
            SkipEditorExtension(r);
            int componentCount = r.ReadInt32();
            bool hasLegacyPairKey = r.version[0] < 5 || (r.version[0] == 5 && r.version[1] < 5);
            int entryBytes = (hasLegacyPairKey ? 4 : 0) + GetPPtrByteSize(r);
            r.CheckArrayLength(componentCount, entryBytes);
            for (int i = 0; i < componentCount; i++)
            {
                if (hasLegacyPairKey)
                {
                    r.ReadInt32();
                }
                ReadPPtrIfValid(r, results);
            }
            return true;
        }

        private static bool ScanTransformReferences(ObjectReader r, List<SelectiveObjectReference> results)
        {
            SkipEditorExtension(r);
            ReadPPtrIfValid(r, results); // m_GameObject
            SkipBytesChecked(r, 40); // rotation (16) + position (12) + scale (12)
            int childCount = r.ReadInt32();
            r.CheckArrayLength(childCount, GetPPtrByteSize(r));
            for (int i = 0; i < childCount; i++)
            {
                ReadPPtrIfValid(r, results);
            }
            ReadPPtrIfValid(r, results); // m_Father
            return true;
        }

        private static bool ScanMaterialReferences(ObjectReader r, List<SelectiveObjectReference> results)
        {
            var resolvedTypeTree = TypeTreeLayoutHelper.ResolveTypeTree(r);
            if (resolvedTypeTree?.m_Nodes is { Count: > 0 })
            {
                return TryScanMaterialReferencesFromTypeTree(r, resolvedTypeTree, results);
            }

            SkipEditorExtension(r);
            SkipAlignedString(r); // m_Name
            ReadPPtrIfValid(r, results); // m_Shader
            var v = r.version;
            if (v[0] == 4 && v[1] >= 1)
            {
                SkipStringArray(r);
            }
            if (v[0] >= 2021)
            {
                if (v[0] > 2021 || v[1] >= 3)
                {
                    SkipStringArray(r);
                    SkipStringArray(r);
                }
                else
                {
                    SkipAlignedString(r);
                }
            }
            else if (v[0] >= 5)
            {
                SkipAlignedString(r);
            }
            if (v[0] >= 5)
            {
                SkipBytesChecked(r, 4); // m_LightmapFlags
            }
            if (v[0] > 5 || (v[0] == 5 && v[1] >= 6))
            {
                SkipBytesChecked(r, v[0] >= 2017 ? 2 : 1);
                r.AlignStream();
            }
            if (v[0] > 4 || (v[0] == 4 && v[1] >= 3))
            {
                SkipBytesChecked(r, 4); // m_CustomRenderQueue
            }
            if (v[0] > 5 || (v[0] == 5 && v[1] >= 1))
            {
                int tagCount = r.ReadInt32();
                r.CheckArrayLength(tagCount, 8);
                for (int i = 0; i < tagCount; i++)
                {
                    SkipAlignedString(r);
                    SkipAlignedString(r);
                }
            }
            if (v[0] > 5 || (v[0] == 5 && v[1] >= 6))
            {
                SkipStringArray(r); // disabledShaderPasses
            }

            int texEnvCount = r.ReadInt32();
            r.CheckArrayLength(texEnvCount, 4 + GetPPtrByteSize(r) + 16);
            for (int i = 0; i < texEnvCount; i++)
            {
                SkipAlignedString(r);
                ReadPPtrIfValid(r, results);
                SkipBytesChecked(r, 16); // scale (8) + offset (8)
            }
            return true;
        }

        private static bool TryScanMaterialReferencesFromTypeTree(
            ObjectReader r,
            TypeTree typeTree,
            List<SelectiveObjectReference> results)
        {
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeLayoutHelper.GetNextSiblingTable(nodes);
            r.Reset();

            for (int i = 1; i < nodes.Count; i++)
            {
                string fieldName = nodes[i].m_Name;
                if (fieldName is "m_Shader" or "m_Parent")
                {
                    ReadPPtrIfValid(r, results);
                    if (TypeTreeLayoutHelper.ShouldAlign(nodes[i]))
                    {
                        r.AlignStream();
                    }
                    i = nextSibling[i] - 1;
                }
                else if (fieldName == "m_SavedProperties")
                {
                    bool outerAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[i]);
                    int propEnd = nextSibling[i];
                    for (int p = i + 1; p < propEnd; p++)
                    {
                        if (nodes[p].m_Name == "m_TexEnvs")
                        {
                            int texEnvsEnd = nextSibling[p];
                            bool texEnvsAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[p]);
                            int arrayIdx = p + 1;
                            if (arrayIdx < texEnvsEnd)
                            {
                                if (nodes[arrayIdx].m_Type != "Array")
                                {
                                    return false;
                                }
                                bool arrayAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[arrayIdx]);
                                int sizeIdx = arrayIdx + 1;
                                int dataIdx = arrayIdx + 2;
                                if (sizeIdx >= nextSibling[arrayIdx] || nodes[sizeIdx].m_Name != "size"
                                    || dataIdx >= nextSibling[arrayIdx] || nodes[dataIdx].m_Name != "data")
                                {
                                    return false;
                                }
                                if (dataIdx < nextSibling[arrayIdx])
                                {
                                    bool elemAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[dataIdx]);
                                    int count = r.ReadInt32();
                                    r.CheckArrayLength(count, 4 + GetPPtrByteSize(r) + 16);
                                    for (int e = 0; e < count; e++)
                                    {
                                        int pairEnd = nextSibling[dataIdx];
                                        for (int f = dataIdx + 1; f < pairEnd; f++)
                                        {
                                            if (nodes[f].m_Name == "second")
                                            {
                                                bool secAlign = TypeTreeLayoutHelper.ShouldAlign(nodes[f]);
                                                int secEnd = nextSibling[f];
                                                for (int sf = f + 1; sf < secEnd; sf++)
                                                {
                                                    if (nodes[sf].m_Name == "m_Texture")
                                                    {
                                                        ReadPPtrIfValid(r, results);
                                                        if (TypeTreeLayoutHelper.ShouldAlign(nodes[sf]))
                                                        {
                                                            r.AlignStream();
                                                        }
                                                        sf = nextSibling[sf] - 1;
                                                    }
                                                    else
                                                    {
                                                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, r, ref sf, depth: 3);
                                                    }
                                                }
                                                if (secAlign)
                                                {
                                                    r.AlignStream();
                                                }
                                                f = secEnd - 1;
                                            }
                                            else
                                            {
                                                TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, r, ref f, depth: 2);
                                            }
                                        }
                                        if (elemAlign)
                                        {
                                            r.AlignStream();
                                        }
                                    }
                                    if (arrayAlign)
                                    {
                                        r.AlignStream();
                                    }
                                }
                            }
                            if (texEnvsAlign)
                            {
                                r.AlignStream();
                            }
                            break;
                        }
                        TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, r, ref p, depth: 1);
                    }
                    if (outerAlign)
                    {
                        // Early exit after m_TexEnvs avoids scanning floats, ints, and colors.
                    }
                    return true;
                }
                else
                {
                    TypeTreeLayoutHelper.SkipNode(nodes, nextSibling, r, ref i);
                }
            }

            return true;
        }

        private static bool ScanAssetBundleReferences(ObjectReader r, List<SelectiveObjectReference> results)
        {
            if (TypeTreeLayoutHelper.HasCustomAssetBundleLayout(TypeTreeLayoutHelper.ResolveTypeTree(r)))
            {
                return false;
            }

            SkipEditorExtension(r);
            SkipAlignedString(r); // m_Name

            int pptrSize = GetPPtrByteSize(r);
            int preloadCount = r.ReadInt32();
            r.CheckArrayLength(preloadCount, pptrSize);
            for (int i = 0; i < preloadCount; i++)
            {
                ReadPPtrIfValid(r, results);
            }

            int containerCount = r.ReadInt32();
            r.CheckArrayLength(containerCount, 12 + pptrSize);
            for (int i = 0; i < containerCount; i++)
            {
                SkipAlignedString(r);
                SkipBytesChecked(r, 8); // preloadIndex + preloadSize
                ReadPPtrIfValid(r, results);
            }

            if (r.RemainingBytes >= 8 + pptrSize && (r.version[0] >= 5 && !(r.version[0] == 5 && r.version[1] == 4)))
            {
                SkipBytesChecked(r, 8);
                ReadPPtrIfValid(r, results);
            }

            return true;
        }

        private static bool ScanResourceManagerReferences(ObjectReader r, List<SelectiveObjectReference> results)
        {
            int count = r.ReadInt32();
            r.CheckArrayLength(count, 4 + GetPPtrByteSize(r));
            for (int i = 0; i < count; i++)
            {
                SkipAlignedString(r);
                ReadPPtrIfValid(r, results);
            }
            return true;
        }

        private static bool ScanRendererReferences(
            ObjectReader r,
            bool isSkinnedMeshRenderer,
            List<SelectiveObjectReference> results)
        {
            var probe = TypeTreeHelper.ProbeRendererBinaryLayout(r, isSkinnedMeshRenderer);
            if (!probe.UseDirectBinary)
            {
                return false;
            }

            r.Reset();
            if (r.platform == BuildTarget.NoTarget)
            {
                r.ReadUInt32();
            }

            SkipEditorExtension(r);
            ReadPPtrIfValid(r, results); // m_GameObject

            var v = r.version;
            if (v[0] < 5)
            {
                SkipBytesChecked(r, 4);
            }
            else
            {
                if (v[0] > 5 || (v[0] == 5 && v[1] >= 4))
                {
                    int byteCount = 6; // Enabled, CastShadows, ReceiveShadows, MotionVectors, LightProbeUsage, ReflectionProbeUsage
                    if (v[0] > 2017 || (v[0] == 2017 && v[1] >= 2)) byteCount++;
                    if (v[0] >= 2021) byteCount++;
                    if (v[0] > 2019 || (v[0] == 2019 && v[1] >= 3)) byteCount++;
                    if (v[0] >= 2020) byteCount++;
                    SkipBytesChecked(r, byteCount);
                    if (r.IsTuanjie)
                    {
                        SkipBytesChecked(r, 1);
                        r.AlignStream();
                        SkipBytesChecked(r, 3);
                        r.AlignStream();
                    }
                    if (v[0] > 2023 || (v[0] == 2023 && v[1] >= 2)) SkipBytesChecked(r, 2);
                    if (v[0] >= 6000) SkipBytesChecked(r, 1);
                    r.AlignStream();
                }
                else
                {
                    SkipBytesChecked(r, 1);
                    r.AlignStream();
                    SkipBytesChecked(r, 2);
                    r.AlignStream();
                }

                if (v[0] > 6000 || (v[0] == 6000 && v[1] >= 2))
                {
                    SkipBytesChecked(r, 2);
                    r.AlignStream();
                    SkipBytesChecked(r, 4);
                }
                if (v[0] >= 2018) SkipBytesChecked(r, 4);
                if (v[0] > 2018 || (v[0] == 2018 && v[1] >= 3)) SkipBytesChecked(r, 4);
                SkipBytesChecked(r, 4); // lightmap indices
            }

            if (v[0] >= 3) SkipBytesChecked(r, 16);
            if (v[0] >= 5) SkipBytesChecked(r, 16);

            int matCount = r.ReadInt32();
            r.CheckArrayLength(matCount, GetPPtrByteSize(r));
            for (int i = 0; i < matCount; i++)
            {
                ReadPPtrIfValid(r, results);
            }

            if (v[0] < 3)
            {
                SkipBytesChecked(r, 16);
            }
            else
            {
                if (v[0] > 5 || (v[0] == 5 && v[1] >= 5))
                {
                    SkipBytesChecked(r, 4); // StaticBatchInfo
                }
                else
                {
                    SkipCountedArray(r, 4); // m_SubsetIndices
                }
                ReadPPtrIfValid(r, results); // m_StaticBatchRoot
            }

            if (v[0] > 5 || (v[0] == 5 && v[1] >= 4))
            {
                ReadPPtrIfValid(r, results); // m_ProbeAnchor
                ReadPPtrIfValid(r, results); // m_LightProbeVolumeOverride
                if (r.m_Version >= SerializedFileFormatVersion.SharedTypeTrees)
                {
                    SkipBytesChecked(r, 2);
                    r.AlignStream();
                }
            }
            else if (v[0] > 3 || (v[0] == 3 && v[1] >= 5))
            {
                SkipBytesChecked(r, 1);
                r.AlignStream();
                if (v[0] >= 5) SkipBytesChecked(r, 4);
                ReadPPtrIfValid(r, results); // m_ProbeAnchor
            }

            if (v[0] > 4 || (v[0] == 4 && v[1] >= 3))
            {
                SkipBytesChecked(r, v[0] == 4 && v[1] == 3 ? 2 : 4);
                if (v[0] > 5 || (v[0] == 5 && v[1] >= 6)) SkipBytesChecked(r, 2);
                SkipBytesChecked(r, 2);
                r.AlignStream();
                if (v[0] > 6000 || (v[0] == 6000 && v[1] >= 3)) SkipBytesChecked(r, 4);
            }

            if (isSkinnedMeshRenderer)
            {
                SkipBytesChecked(r, 6); // m_Quality (4) + 2 bools
                r.AlignStream();
                if (v[0] == 2 && v[1] < 6)
                {
                    ReadPPtrIfValid(r, results); // m_DisableAnimationWhenOffscreen
                }
                ReadPPtrIfValid(r, results); // m_Mesh
                int boneCount = r.ReadInt32();
                r.CheckArrayLength(boneCount, GetPPtrByteSize(r));
                for (int i = 0; i < boneCount; i++)
                {
                    ReadPPtrIfValid(r, results);
                }
                if (v[0] > 4 || (v[0] == 4 && v[1] >= 3))
                {
                    SkipCountedArray(r, 4); // m_BlendShapeWeights
                }
                if (v[0] > 3 || (v[0] == 3 && v[1] >= 5))
                {
                    ReadPPtrIfValid(r, results); // m_RootBone
                }
            }
            else
            {
                if (v[0] >= 5) ReadPPtrIfValid(r, results); // m_AdditionalVertexStreams
                if (v[0] >= 2020) ReadPPtrIfValid(r, results); // m_EnlightenVertexStream
            }

            return true;
        }

        private static bool ScanSpriteReferences(ObjectReader r, List<SelectiveObjectReference> results)
        {
            SkipEditorExtension(r);
            SkipAlignedString(r); // m_Name
            var v = r.version;
            SkipBytesChecked(r, 24); // m_Rect (16) + m_Offset (8)
            if (v[0] > 4 || (v[0] == 4 && v[1] >= 5)) SkipBytesChecked(r, 16); // m_Border
            SkipBytesChecked(r, 4); // m_PixelsToUnits
            if (v[0] > 5
                || (v[0] == 5 && v[1] > 4)
                || (v[0] == 5 && v[1] == 4 && v[2] >= 2)
                || (v[0] == 5 && v[1] == 4 && v[2] == 1 && r.buildType?.IsPatch == true && v[3] >= 3))
            {
                SkipBytesChecked(r, 8); // m_Pivot
            }
            SkipBytesChecked(r, 4); // m_Extrude
            bool hasIsPolygon = v[0] < 6000 || (v[0] == 6000 && v[1] < 5);
            if ((v[0] > 5 || (v[0] == 5 && v[1] >= 3)) && hasIsPolygon)
            {
                SkipBytesChecked(r, 1);
                r.AlignStream();
            }
            if (v[0] >= 2017)
            {
                SkipBytesChecked(r, 24); // m_RenderDataKey (Guid 16 + long 8)
                SkipStringArray(r); // m_AtlasTags
                ReadPPtrIfValid(r, results); // m_SpriteAtlas
            }

            // SpriteRenderData texture PPtrs
            ReadPPtrIfValid(r, results); // texture
            if (v[0] > 5 || (v[0] == 5 && v[1] >= 2))
            {
                ReadPPtrIfValid(r, results); // alphaTexture
            }
            if (v[0] >= 2019)
            {
                int secondaryCount = r.ReadInt32();
                r.CheckArrayLength(secondaryCount, GetPPtrByteSize(r) + 4);
                for (int i = 0; i < secondaryCount; i++)
                {
                    ReadPPtrIfValid(r, results);
                    SkipAlignedString(r);
                }
            }

            return true;
        }

        private static bool TryReadTexture2DEssentialFields(ObjectReader r, out SelectiveEssentialFields fields)
        {
            fields = default;
            var typeTree = TypeTreeLayoutHelper.ResolveTypeTree(r);
            if (typeTree?.m_Nodes is { Count: > 0 }
                && !HasStandardTexture2DHeaderLayout(typeTree.m_Nodes, r.version, r.IsTuanjie))
            {
                return false;
            }

            SkipEditorExtension(r);
            string name = r.ReadAlignedString();
            var v = r.version;

            if (v[0] > 2017 || (v[0] == 2017 && v[1] >= 3))
            {
                if (v[0] < 2023 || (v[0] == 2023 && v[1] < 2))
                {
                    SkipBytesChecked(r, 5); // m_ForcedFallbackFormat (4) + m_DownscaleFallback (1)
                }
                if (v[0] > 2020 || (v[0] == 2020 && v[1] >= 2))
                {
                    SkipBytesChecked(r, 1); // m_IsAlphaChannelOptional
                }
                r.AlignStream();
            }

            int width = r.ReadInt32();
            int height = r.ReadInt32();
            SkipBytesChecked(r, 4); // m_CompleteImageSize
            if (v[0] >= 2020)
            {
                SkipBytesChecked(r, 4); // m_MipsStripped
            }
            if (r.IsTuanjie)
            {
                SkipBytesChecked(r, 32);
                SkipCountedArray(r, 4);
            }

            var format = (TextureFormat)r.ReadInt32();
            int mipCount;
            if (v[0] < 5 || (v[0] == 5 && v[1] < 2))
            {
                bool hasMipMap = r.ReadBoolean();
                mipCount = hasMipMap
                    ? Math.Max(1, (int)Math.Log2(Math.Max(1, Math.Max(width, height))) + 1)
                    : 1;
            }
            else
            {
                mipCount = r.ReadInt32();
            }

            if (v[0] > 2 || (v[0] == 2 && v[1] >= 6)) SkipBytesChecked(r, 1); // m_IsReadable
            if (v[0] >= 2020) SkipBytesChecked(r, 1); // m_IsPreProcessed
            if (v[0] > 2022 || (v[0] == 2022 && v[1] >= 2))
            {
                SkipBytesChecked(r, 1);
                r.AlignStream();
                SkipAlignedString(r); // m_MipmapLimitGroupName
            }
            else if (v[0] > 2019 || (v[0] == 2019 && v[1] >= 3))
            {
                SkipBytesChecked(r, 1);
            }
            if (v[0] >= 3 && (v[0] < 5 || (v[0] == 5 && v[1] <= 4)))
            {
                SkipBytesChecked(r, 1);
            }
            if (v[0] > 2018 || (v[0] == 2018 && v[1] >= 2))
            {
                SkipBytesChecked(r, 1);
            }
            r.AlignStream();
            if (v[0] > 2018 || (v[0] == 2018 && v[1] >= 2))
            {
                SkipBytesChecked(r, 4); // m_StreamingMipmapsPriority
            }

            SkipBytesChecked(r, 8); // m_ImageCount + m_TextureDimension
            SkipBytesChecked(r, v[0] >= 2017 ? 24 : 16); // GLTextureSettings
            if (v[0] >= 3) SkipBytesChecked(r, 4); // m_LightmapFormat
            if (v[0] > 3 || (v[0] == 3 && v[1] >= 5)) SkipBytesChecked(r, 4); // m_ColorSpace
            if (v[0] > 2020 || (v[0] == 2020 && v[1] >= 2))
            {
                SkipByteArray(r);
                r.AlignStream();
            }

            int inlineDataSize = r.ReadInt32();
            if (inlineDataSize < 0)
            {
                return false;
            }
            long streamOffset = 0;
            long streamSize = 0;
            string? streamPath = null;
            bool hasStreamDataField = v[0] > 5 || (v[0] == 5 && v[1] >= 3);
            if (inlineDataSize == 0 && hasStreamDataField && r.RemainingBytes >= 12)
            {
                streamOffset = v[0] >= 2020 ? r.ReadInt64() : r.ReadUInt32();
                uint rawSize = r.ReadUInt32();
                if (v[0] < 2020 && rawSize == 0 && streamOffset > 0 && r.RemainingBytes >= 4)
                {
                    rawSize = r.ReadUInt32();
                }
                streamSize = rawSize;
                streamPath = r.ReadAlignedString();
                if (!IsPlausibleStreamPath(streamPath))
                {
                    return false;
                }
            }
            else if (inlineDataSize > 0 && hasStreamDataField && inlineDataSize <= r.RemainingBytes)
            {
                SkipBytesChecked(r, inlineDataSize);
                r.AlignStream();
                if (r.RemainingBytes >= 12)
                {
                    streamOffset = v[0] >= 2020 ? r.ReadInt64() : r.ReadUInt32();
                    uint rawSize = r.ReadUInt32();
                    if (v[0] < 2020 && rawSize == 0 && streamOffset > 0 && r.RemainingBytes >= 4)
                    {
                        rawSize = r.ReadUInt32();
                    }
                    streamSize = rawSize;
                    streamPath = r.ReadAlignedString();
                    if (!IsPlausibleStreamPath(streamPath))
                    {
                        streamOffset = 0;
                        streamSize = 0;
                        streamPath = null;
                    }
                }
            }

            fields = new SelectiveEssentialFields
            {
                ClassId = ClassIDType.Texture2D,
                Name = name,
                Width = width,
                Height = height,
                TextureFormat = format,
                MipCount = mipCount,
                InlineDataSize = inlineDataSize,
                StreamOffset = streamOffset,
                StreamSize = streamSize,
                StreamPath = streamPath
            };
            return true;
        }

        private static bool TryReadAudioClipEssentialFields(ObjectReader r, out SelectiveEssentialFields fields)
        {
            SkipEditorExtension(r);
            string name = r.ReadAlignedString();
            var v = r.version;

            int audioFormat;
            int channels = 0;
            int frequency = 0;
            float length = 0f;
            long streamOffset = 0;
            long streamSize;
            string? streamPath = null;

            if (v[0] < 5)
            {
                audioFormat = r.ReadInt32();
                SkipBytesChecked(r, 6); // m_Type (4) + m_3D (1) + m_UseHardware (1)
                r.AlignStream();
                if (v[0] >= 4 || (v[0] == 3 && v[1] >= 2))
                {
                    SkipBytesChecked(r, 4); // m_Stream
                    streamSize = r.ReadInt32();
                    long tsize = streamSize % 4 != 0 ? streamSize + 4 - streamSize % 4 : streamSize;
                    if (r.byteSize + r.byteStart - r.Position != tsize)
                    {
                        streamOffset = r.ReadUInt32();
                        streamPath = r.assetsFile.fullName + ".resS";
                    }
                }
                else
                {
                    streamSize = r.ReadInt32();
                }
            }
            else
            {
                SkipBytesChecked(r, 4); // m_LoadType
                channels = r.ReadInt32();
                frequency = r.ReadInt32();
                SkipBytesChecked(r, 4); // m_BitsPerSample
                length = r.ReadSingle();
                SkipBytesChecked(r, 1); // m_IsTrackerFormat
                r.AlignStream();
                SkipBytesChecked(r, 4); // m_SubsoundIndex
                SkipBytesChecked(r, 3); // m_PreloadAudioData + m_LoadInBackground + m_Legacy3D
                r.AlignStream();

                streamPath = r.ReadAlignedString();
                streamOffset = r.ReadInt64();
                streamSize = r.ReadInt64();
                audioFormat = r.ReadInt32();
            }

            fields = new SelectiveEssentialFields
            {
                ClassId = ClassIDType.AudioClip,
                Name = name,
                AudioFormat = audioFormat,
                Channels = channels,
                Frequency = frequency,
                Length = length,
                StreamOffset = streamOffset,
                StreamSize = streamSize,
                StreamPath = streamPath
            };
            return true;
        }

        private static bool TryReadMeshEssentialFields(ObjectReader r, out SelectiveEssentialFields fields)
        {
            fields = default;
            if (!r.IsTuanjie && TypeTreeLayoutHelper.HasCustomMeshLayout(TypeTreeLayoutHelper.ResolveTypeTree(r)))
            {
                return false;
            }

            SkipEditorExtension(r);
            string name = r.ReadAlignedString();
            var v = r.version;

            if (v[0] < 3 || (v[0] == 3 && v[1] < 5))
            {
                SkipBytesChecked(r, 4); // m_Use16BitIndices
            }

            if (v[0] == 2 && v[1] <= 5)
            {
                SkipByteArray(r);
                r.AlignStream();
            }

            int subMeshCount = r.ReadInt32();
            int subMeshStride = v[0] < 3 ? 16 : (v[0] >= 4 && (v[0] < 2017 || (v[0] == 2017 && v[1] < 3)) ? 44 : 48);
            r.CheckArrayLength(subMeshCount, subMeshStride);
            SkipBytesChecked(r, (long)subMeshCount * subMeshStride);

            if (v[0] > 4 || (v[0] == 4 && v[1] >= 1))
            {
                SkipBlendShapeData(r);
            }

            if (v[0] > 4 || (v[0] == 4 && v[1] >= 3))
            {
                SkipCountedArray(r, 64); // m_BindPose
                SkipCountedArray(r, 4); // m_BoneNameHashes
                SkipBytesChecked(r, 4); // m_RootBoneNameHash
            }

            if (v[0] > 2 || (v[0] == 2 && v[1] >= 6))
            {
                if (v[0] >= 2019)
                {
                    SkipCountedArray(r, 24); // m_BonesAABB
                    SkipCountedArray(r, 4); // m_VariableBoneCountWeights
                }

                byte meshCompression = r.ReadByte();
                if (v[0] >= 4)
                {
                    SkipBytesChecked(r, v[0] < 5 ? 4 : 3);
                }
                r.AlignStream();

                if (r.IsTuanjie)
                {
                    SkipTuanjieMeshExtraData(r);
                }

                if ((v[0] > 2017 || (v[0] == 2017 && v[1] >= 4))
                    || (v[0] == 2017 && v[1] == 3 && v[2] == 1 && r.buildType?.IsPatch == true)
                    || (v[0] == 2017 && v[1] == 3 && meshCompression == 0))
                {
                    SkipBytesChecked(r, 4); // m_IndexFormat
                }

                SkipByteArray(r);
                r.AlignStream();
            }

            uint vertexCount;
            if (v[0] < 3 || (v[0] == 3 && v[1] < 5))
            {
                int rawVertexCount = r.ReadInt32();
                vertexCount = rawVertexCount > 0 ? (uint)rawVertexCount : 0u;
            }
            else
            {
                if (v[0] < 2018 || (v[0] == 2018 && v[1] < 2))
                {
                    SkipCountedArray(r, 32); // m_Skin (BoneWeights4)
                }
                if (v[0] == 3 || (v[0] == 4 && v[1] <= 2))
                {
                    SkipCountedArray(r, 64); // m_BindPose
                }
                if (v[0] < 2018)
                {
                    SkipBytesChecked(r, 4); // m_CurrentChannels
                }
                vertexCount = r.ReadUInt32();
            }

            fields = new SelectiveEssentialFields
            {
                ClassId = ClassIDType.Mesh,
                Name = name,
                SubMeshCount = subMeshCount,
                VertexCount = vertexCount
            };
            return true;
        }

        private static bool TryReadMonoBehaviourEssentialFields(ObjectReader r, out SelectiveEssentialFields fields)
        {
            SkipEditorExtension(r);
            SkipPPtr(r); // m_GameObject
            SkipBytesChecked(r, 1); // m_Enabled
            r.AlignStream();
            int scriptFileId = r.ReadInt32();
            long scriptPathId = r.m_Version < SerializedFileFormatVersion.Unknown_14
                ? r.ReadInt32()
                : r.ReadInt64();
            string name = r.ReadAlignedString();

            fields = new SelectiveEssentialFields
            {
                ClassId = ClassIDType.MonoBehaviour,
                Name = name,
                ScriptFileID = scriptFileId,
                ScriptPathID = scriptPathId
            };
            return true;
        }

        private static bool TryReadShaderEssentialFields(ObjectReader r, out SelectiveEssentialFields fields)
        {
            SkipEditorExtension(r);
            string name = r.ReadAlignedString();
            if (string.IsNullOrEmpty(name) && r.version is [> 5, ..] or [5, >= 5, ..])
            {
                name = Shader.ReadDisplayName(r);
            }

            fields = new SelectiveEssentialFields
            {
                ClassId = ClassIDType.Shader,
                Name = name
            };
            return true;
        }

        private static void SkipBlendShapeData(ObjectReader r)
        {
            var v = r.version;
            if (v[0] > 4 || (v[0] == 4 && v[1] >= 3))
            {
                SkipCountedArray(r, 40); // vertices
                SkipCountedArray(r, 12); // shapes
                int channelCount = r.ReadInt32();
                r.CheckArrayLength(channelCount, 16);
                for (int i = 0; i < channelCount; i++)
                {
                    SkipAlignedString(r);
                    SkipBytesChecked(r, 12); // nameHash + frameIndex + frameCount
                }
                SkipCountedArray(r, 4); // fullWeights
            }
            else
            {
                int shapeCount = r.ReadInt32();
                r.CheckArrayLength(shapeCount, 38);
                for (int i = 0; i < shapeCount; i++)
                {
                    SkipAlignedString(r);
                    SkipBytesChecked(r, 34); // firstVertex (4) + vertexCount (4) + 2x Vector3 (24) + 2 bool (2)
                }
                r.AlignStream();
                SkipCountedArray(r, 40); // vertices
            }
        }

        private static void SkipTuanjieMeshExtraData(ObjectReader r)
        {
            // GIFacetMesh
            SkipBytesChecked(r, 25); // MinMaxAABB (24) + m_doubleSide (1)
            r.AlignStream();
            int facetCount = r.ReadInt32();
            r.CheckArrayLength(facetCount, 52);
            for (int i = 0; i < facetCount; i++)
            {
                SkipBytesChecked(r, 49); // Matrix3x4f (48) + orientation (1)
                r.AlignStream();
            }

            // GISDFMesh
            SkipBytesChecked(r, 29); // AABB (24) + sdfGenBias (4) + is2Sided (1)
            r.AlignStream();
            int lodCount = r.ReadInt32();
            r.CheckArrayLength(lodCount, 52);
            for (int i = 0; i < lodCount; i++)
            {
                SkipBytesChecked(r, 44);
                SkipCountedArray(r, 4);
                SkipByteArray(r);
                r.AlignStream();
            }
            r.AlignStream();

            // SharedClusterData
            SkipBytesChecked(r, 4); // m_LightmapUseUV1
            SkipByteArray(r); // rootClusterPage
            r.AlignStream();
            SkipCountedArray(r, TuanjieVirtualGeometryDecoder.HierarchyNodeByteSize);
            SkipCountedArray(r, TuanjieVirtualGeometryDecoder.PageStreamingInfoByteSize);
            SkipCountedArray(r, 4); // depIndices
            SkipByteArray(r); // streamableClusterPageData
            r.AlignStream();
        }

        private static bool TryReadNullTerminatedAsciiBounded(FileReader reader, long endOffset, out string result)
        {
            long available = endOffset - reader.Position;
            if (available <= 0)
            {
                result = string.Empty;
                return false;
            }

            const int maxVersionLength = 32767;
            int maxRead = (int)Math.Min(available, maxVersionLength);
            byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxRead);
            try
            {
                int count = 0;
                while (count < maxRead)
                {
                    int b = reader.BaseStream.ReadByte();
                    if (b < 0)
                    {
                        result = string.Empty;
                        return false;
                    }
                    if (b == 0)
                    {
                        result = System.Text.Encoding.UTF8.GetString(rented, 0, count);
                        return true;
                    }
                    rented[count++] = (byte)b;
                }

                result = string.Empty;
                return false;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static bool HasStandardTexture2DHeaderLayout(List<TypeTreeNode> nodes, int[] v, bool isTuanjie)
        {
            int nextNode = 1;
            bool Expect(string expectedName)
            {
                while (nextNode < nodes.Count && nodes[nextNode].m_Level != 1)
                {
                    nextNode++;
                }
                if (nextNode >= nodes.Count || !string.Equals(nodes[nextNode].m_Name, expectedName, StringComparison.Ordinal))
                {
                    return false;
                }
                nextNode++;
                return true;
            }

            bool ExpectEither(string firstName, string secondName)
            {
                while (nextNode < nodes.Count && nodes[nextNode].m_Level != 1)
                {
                    nextNode++;
                }
                if (nextNode >= nodes.Count)
                {
                    return false;
                }
                string actual = nodes[nextNode].m_Name;
                if (!string.Equals(actual, firstName, StringComparison.Ordinal)
                    && !string.Equals(actual, secondName, StringComparison.Ordinal))
                {
                    return false;
                }
                nextNode++;
                return true;
            }

            if (!Expect("m_Name")) return false;
            if (v[0] > 2017 || (v[0] == 2017 && v[1] >= 3))
            {
                if (v[0] < 2023 || (v[0] == 2023 && v[1] < 2))
                {
                    if (!Expect("m_ForcedFallbackFormat") || !Expect("m_DownscaleFallback")) return false;
                }
                if (v[0] > 2020 || (v[0] == 2020 && v[1] >= 2))
                {
                    if (!Expect("m_IsAlphaChannelOptional")) return false;
                }
            }

            if (!Expect("m_Width") || !Expect("m_Height") || !Expect("m_CompleteImageSize")) return false;
            if (v[0] >= 2020 && !Expect("m_MipsStripped")) return false;
            if (isTuanjie && !Expect("m_StreamingEntry")) return false;
            if (!Expect("m_TextureFormat")) return false;

            if (v[0] < 5 || (v[0] == 5 && v[1] < 2))
            {
                if (!Expect("m_MipMap")) return false;
            }
            else if (!Expect("m_MipCount"))
            {
                return false;
            }

            if ((v[0] > 2 || (v[0] == 2 && v[1] >= 6)) && !Expect("m_IsReadable")) return false;
            if (v[0] >= 2020 && !Expect("m_IsPreProcessed")) return false;
            if (v[0] > 2022 || (v[0] == 2022 && v[1] >= 2))
            {
                if (!Expect("m_IgnoreMipmapLimit") || !Expect("m_MipmapLimitGroupName")) return false;
            }
            else if ((v[0] > 2019 || (v[0] == 2019 && v[1] >= 3)) && !Expect("m_IgnoreMasterTextureLimit"))
            {
                return false;
            }
            if (v[0] >= 3 && (v[0] < 5 || (v[0] == 5 && v[1] <= 4)) && !Expect("m_ReadAllowed")) return false;
            if ((v[0] > 2018 || (v[0] == 2018 && v[1] >= 2)) && !Expect("m_StreamingMipmaps")) return false;
            if ((v[0] > 2018 || (v[0] == 2018 && v[1] >= 2)) && !Expect("m_StreamingMipmapsPriority")) return false;
            if (!Expect("m_ImageCount") || !Expect("m_TextureDimension") || !Expect("m_TextureSettings")) return false;
            if (v[0] >= 3 && !Expect("m_LightmapFormat")) return false;
            if ((v[0] > 3 || (v[0] == 3 && v[1] >= 5)) && !Expect("m_ColorSpace")) return false;
            if ((v[0] > 2020 || (v[0] == 2020 && v[1] >= 2)) && !Expect("m_PlatformBlob")) return false;
            if (!ExpectEither("image data", "image_data")) return false;
            if ((v[0] > 5 || (v[0] == 5 && v[1] >= 3)) && !Expect("m_StreamData")) return false;

            return true;
        }

        private static bool IsPlausibleStreamPath(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return true;
            }
            if (path.Length > 260)
            {
                return false;
            }
            for (int i = 0; i < path.Length; i++)
            {
                if (char.IsControl(path[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static int GetPPtrByteSize(ObjectReader r) =>
            r.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;

        private static void SkipEditorExtension(ObjectReader r)
        {
            if (r.platform == BuildTarget.NoTarget)
            {
                SkipPPtr(r);
                SkipPPtr(r);
            }
        }

        private static void SkipPPtr(ObjectReader r) =>
            SkipBytesChecked(r, GetPPtrByteSize(r));

        private static void ReadPPtrIfValid(ObjectReader r, List<SelectiveObjectReference> results)
        {
            int fileId = r.ReadInt32();
            long pathId = r.m_Version < SerializedFileFormatVersion.Unknown_14
                ? r.ReadInt32()
                : r.ReadInt64();
            if (pathId != 0 && fileId >= 0)
            {
                results.Add(new SelectiveObjectReference(fileId, pathId));
            }
        }

        private static void SkipAlignedString(ObjectReader r)
        {
            int length = r.ReadInt32();
            SkipBytesChecked(r, length);
            r.AlignStream();
        }

        private static void SkipByteArray(ObjectReader r)
        {
            int length = r.ReadInt32();
            r.CheckArrayLength(length);
            SkipBytesChecked(r, length);
        }

        private static void SkipCountedArray(ObjectReader r, int elementBytes)
        {
            int count = r.ReadInt32();
            r.CheckArrayLength(count, elementBytes);
            SkipBytesChecked(r, (long)count * elementBytes);
        }

        private static void SkipStringArray(ObjectReader r)
        {
            int count = r.ReadInt32();
            r.CheckArrayLength(count, 4);
            for (int i = 0; i < count; i++)
            {
                SkipAlignedString(r);
            }
        }

        private static void SkipBytesChecked(ObjectReader r, long byteCount)
        {
            if (byteCount < 0 || byteCount > r.RemainingBytes)
            {
                throw new EndOfStreamException($"Cannot skip {byteCount} bytes; only {r.RemainingBytes} bytes remain in object {r.m_PathID}.");
            }
            if (r.BaseStream.CanSeek && byteCount > r.BaseStream.Length - r.Position)
            {
                throw new EndOfStreamException($"Cannot skip {byteCount} bytes past end of stream in object {r.m_PathID}.");
            }
            r.Position += byteCount;
        }
    }
}
