using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Scheduling;

namespace AssetStudio.Modding
{
    internal static class ProjectAssetItems
    {
        internal static ParallelOptions CreateStructureBuildParallelOptions()
            => CreateStructureBuildParallelOptions(CancellationToken.None);

        internal static ParallelOptions CreateStructureBuildParallelOptions(CancellationToken cancellationToken)
        {
            var requested = AssetsManager.GetConfiguredThreadCount("ASSETSTUDIO_STRUCTURE_THREADS", 0.4);
            var coordinated = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.CpuBound,
                WorkloadPriority.Background,
                requested);
            return new ParallelOptions
            {
                MaxDegreeOfParallelism = coordinated,
                CancellationToken = cancellationToken
            };
        }

        internal static bool IsLazyExportableType(ClassIDType type)
        {
            return type
                is ClassIDType.Texture2D
                or ClassIDType.Cubemap
                or ClassIDType.Texture2DArray
                or ClassIDType.AudioClip
                or ClassIDType.VideoClip
                or ClassIDType.VideoPlayer
                or ClassIDType.Shader
                or ClassIDType.ComputeShader
                or ClassIDType.Mesh
                or ClassIDType.Material
                or ClassIDType.TextAsset
                or ClassIDType.MonoScript
                or ClassIDType.MonoBehaviour
                or ClassIDType.Font
                or ClassIDType.Sprite
                or ClassIDType.MovieTexture
                or ClassIDType.AnimationClip
                or ClassIDType.Animator
                or ClassIDType.Avatar
                or ClassIDType.AnimatorController
                or ClassIDType.AnimatorOverrideController
                or ClassIDType.RuntimeAnimatorController
                or ClassIDType.Canvas
                or ClassIDType.ParticleSystem;
        }

        internal static IEnumerable<(AssetHandle Handle, int Ordinal)> EnumerateAssetHandles(
            AssetsManager assetsManager,
            ClassIDType? type = null,
            long? pathId = null,
            CancellationToken cancellationToken = default)
        {
            var projectIndex = assetsManager.ProjectIndex;
            var ordinal = 0;
            foreach (var file in OrderSerializedFiles(assetsManager.SnapshotAssetsFiles()))
            {
                var origin = AssetHandleOrigin.Intern(file);
                foreach (var info in file.m_Objects)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var index = ordinal++;
                    if ((pathId.HasValue && info.m_PathID != pathId.Value)
                        || (type.HasValue && ClassIDTypeHelper.FromClassId(info.classID) != type.Value))
                    {
                        continue;
                    }

                    var handle = projectIndex.Arena.TryGetHandleByKey(new AssetHandleKey(origin.KeyOriginId, info.m_PathID), out var found)
                        ? found
                        : null;
                    if (handle != null)
                    {
                        yield return (handle, index);
                    }
                }
            }
        }

        internal static AssetItem CreateAssetItem(AssetHandle handle, int ordinal, bool includeFullSize = false)
        {
            var item = new AssetItem(handle, ordinal);
            var type = item.Type;
            if (includeFullSize && type is ClassIDType.AudioClip or ClassIDType.VideoClip)
            {
                var file = handle.SourceFile
                    ?? throw new InvalidDataException($"Missing serialized file for asset {handle.UniqueID}.");
                if (file.ObjectInfoDic.TryGetValue(handle.PathID, out var info)
                    && TryReadStreamedAudioOrVideoMetadata(file, info, type, out var streamedName, out var fullSize))
                {
                    item.Name = streamedName;
                    item.FullSize = fullSize;
                }
                else
                {
                    var asset = ReadPresentationObject(file, handle.PathID);
                    PopulateAssetPresentation(item, asset, file, readUnloadedReferences: true);
                }
            }
            else if (includeFullSize && type is ClassIDType.Texture2D or ClassIDType.Texture2DArray)
            {
                var file = handle.SourceFile
                    ?? throw new InvalidDataException($"Missing serialized file for asset {handle.UniqueID}.");
                bool canHaveStreamData = file.version.Length >= 2 && (file.version[0] > 5 || (file.version[0] == 5 && file.version[1] >= 3));
                if (canHaveStreamData)
                {
                    var asset = ReadPresentationObject(file, handle.PathID);
                    PopulateAssetPresentation(item, asset, file, readUnloadedReferences: true);
                }
                else if (IsIndexedNameMissing(item) && file.ObjectInfoDic.TryGetValue(handle.PathID, out var info))
                {
                    using var reader = file.reader.Clone();
                    item.Name = AssetHandle.TryReadObjectName(new ObjectReader(reader, file, info)) ?? string.Empty;
                }
            }
            else if (type is ClassIDType.Animator or ClassIDType.VideoPlayer
                || (type == ClassIDType.MonoBehaviour && IsIndexedNameMissing(item)))
            {
                var file = handle.SourceFile
                    ?? throw new InvalidDataException($"Missing serialized file for asset {handle.UniqueID}.");
                var asset = ReadPresentationObject(file, handle.PathID);
                PopulateAssetPresentation(item, asset, file, readUnloadedReferences: true);
            }
            else if (type == ClassIDType.Shader)
            {
                var file = handle.SourceFile
                    ?? throw new InvalidDataException($"Missing serialized file for asset {handle.UniqueID}.");
                using var reader = file.reader.Clone();
                item.Name = Shader.ReadDisplayName(new ObjectReader(reader, file, file.ObjectInfoDic[handle.PathID]));
            }
            else if (HasIndexedAssetName(type))
            {
                if (IsIndexedNameMissing(item))
                {
                    var file = handle.SourceFile
                        ?? throw new InvalidDataException($"Missing serialized file for asset {handle.UniqueID}.");
                    using var reader = file.reader.Clone();
                    var info = file.ObjectInfoDic[handle.PathID];
                    item.Name = AssetHandle.TryReadObjectName(new ObjectReader(reader, file, info)) ?? string.Empty;
                }
            }
            else
            {
                item.Name = string.Empty;
            }

            ApplyDefaultAssetName(item);
            return item;
        }

        private static bool TryReadStreamedAudioOrVideoMetadata(
            SerializedFile file,
            ObjectInfo info,
            ClassIDType type,
            out string name,
            out long fullSize)
        {
            name = string.Empty;
            fullSize = info.byteSize;
            if (file.reader == null || file.version == null || file.version.Length < 1)
            {
                return false;
            }

            if (type == ClassIDType.AudioClip && file.version[0] < 5)
            {
                return false;
            }

            try
            {
                using var cloned = file.reader.Clone();
                var reader = new ObjectReader(cloned, file, info);
                reader.Reset();
                if (reader.byteStart < 0 || reader.byteStart > long.MaxValue - reader.byteSize)
                {
                    return false;
                }

                long objectEnd = Math.Min(reader.byteStart + reader.byteSize, reader.BaseStream.Length);
                if (reader.Position < 0 || reader.Position > objectEnd)
                {
                    return false;
                }

                int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
                if (reader.platform == BuildTarget.NoTarget)
                {
                    int editorHeaderBytes = 4 + pptrSize * 2;
                    if (editorHeaderBytes > objectEnd - reader.Position) return false;
                    reader.Position += editorHeaderBytes;
                }

                if (!TryReadBoundedAlignedString(reader, objectEnd, out name))
                {
                    return false;
                }

                if (type == ClassIDType.AudioClip)
                {
                    if (32 > objectEnd - reader.Position) return false;
                    reader.Position += 32;
                    if (!TryReadBoundedAlignedString(reader, objectEnd, out string source))
                    {
                        return false;
                    }

                    if (16 > objectEnd - reader.Position) return false;
                    reader.Position += 8;
                    long streamSize = reader.ReadInt64();
                    if (!string.IsNullOrEmpty(source) && streamSize >= 0)
                    {
                        fullSize = (long)info.byteSize + streamSize;
                    }
                    return true;
                }

                if (type == ClassIDType.VideoClip)
                {
                    if (!TryReadBoundedAlignedString(reader, objectEnd, out string originalPath))
                    {
                        return false;
                    }

                    int fixedBytes = (file.version.Length >= 2 && (file.version[0] > 2017 || (file.version[0] == 2017 && file.version[1] >= 2)))
                        ? 44
                        : 36;
                    if (fixedBytes > objectEnd - reader.Position) return false;
                    reader.Position += fixedBytes;

                    if (4 > objectEnd - reader.Position) return false;
                    int channelCount = reader.ReadInt32();
                    if (channelCount < 0) return false;
                    long channelBytes = (long)channelCount * 2;
                    if (channelBytes > objectEnd - reader.Position) return false;
                    reader.Position += channelBytes;
                    if (!TryAlignStreamBounded(reader, objectEnd)) return false;

                    if (4 > objectEnd - reader.Position) return false;
                    int rateCount = reader.ReadInt32();
                    if (rateCount < 0) return false;
                    long rateBytes = (long)rateCount * 4;
                    if (rateBytes > objectEnd - reader.Position) return false;
                    reader.Position += rateBytes;

                    if (4 > objectEnd - reader.Position) return false;
                    int langCount = reader.ReadInt32();
                    if (langCount < 0 || (long)langCount * 4 > objectEnd - reader.Position) return false;
                    for (int i = 0; i < langCount; i++)
                    {
                        if (!TrySkipBoundedAlignedString(reader, objectEnd))
                        {
                            return false;
                        }
                    }

                    if (file.version[0] >= 2020)
                    {
                        if (4 > objectEnd - reader.Position) return false;
                        int shaderCount = reader.ReadInt32();
                        if (shaderCount < 0) return false;
                        long shaderBytes = (long)shaderCount * pptrSize;
                        if (shaderBytes > objectEnd - reader.Position) return false;
                        reader.Position += shaderBytes;
                    }

                    if (!TrySkipBoundedAlignedString(reader, objectEnd))
                    {
                        return false;
                    }

                    if (16 > objectEnd - reader.Position) return false;
                    reader.Position += 8;
                    long extSize = reader.ReadInt64();
                    if (!string.IsNullOrEmpty(originalPath) && extSize >= 0)
                    {
                        fullSize = (long)info.byteSize + extSize;
                    }
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryReadBoundedAlignedString(ObjectReader reader, long objectEnd, out string value)
        {
            value = string.Empty;
            if (4 > objectEnd - reader.Position)
            {
                return false;
            }

            int len = reader.ReadInt32();
            if (len < 0)
            {
                return false;
            }

            long aligned = (len + 3L) & ~3L;
            if (aligned > objectEnd - reader.Position)
            {
                return false;
            }

            if (len == 0)
            {
                return true;
            }

            byte[]? rented = null;
            Span<byte> buf = len <= 256
                ? stackalloc byte[256]
                : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(len));
            try
            {
                Span<byte> slice = buf.Slice(0, len);
                reader.BaseStream.ReadExactly(slice);
                value = System.Text.Encoding.UTF8.GetString(slice);
                if (aligned > len)
                {
                    reader.Position += aligned - len;
                }

                return true;
            }
            finally
            {
                if (rented != null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private static bool TrySkipBoundedAlignedString(ObjectReader reader, long objectEnd)
        {
            if (4 > objectEnd - reader.Position)
            {
                return false;
            }

            int len = reader.ReadInt32();
            if (len < 0)
            {
                return false;
            }

            long aligned = (len + 3L) & ~3L;
            if (aligned > objectEnd - reader.Position)
            {
                return false;
            }

            reader.Position += aligned;
            return true;
        }

        private static bool TryAlignStreamBounded(ObjectReader reader, long objectEnd)
        {
            long pos = reader.Position;
            long mod = pos & 3L;
            if (mod == 0)
            {
                return true;
            }

            long pad = 4L - mod;
            if (pad > objectEnd - pos)
            {
                return false;
            }

            reader.Position = pos + pad;
            return true;
        }

        private static IOrderedEnumerable<SerializedFile> OrderSerializedFiles(IEnumerable<SerializedFile> files) =>
            files.OrderBy(static file => file.originalPath ?? file.fullName, StringComparer.Ordinal)
                .ThenBy(static file => file.fullName, StringComparer.Ordinal)
                .ThenBy(static file => file.fileName, StringComparer.Ordinal);

        private static bool IsIndexedNameMissing(AssetItem item)
        {
            if (item.Name.Length == 0)
            {
                return true;
            }

            Span<char> name = stackalloc char[128];
            return name.TryWrite(CultureInfo.InvariantCulture, $"Unnamed_{item.TypeString}_{item.PathID}", out int length)
                && item.Name.AsSpan().SequenceEqual(name[..length]);
        }

        private static bool HasIndexedAssetName(ClassIDType type) =>
            type is ClassIDType.GameObject or ClassIDType.MonoBehaviour or ClassIDType.MonoScript
                or ClassIDType.AnimationClip or ClassIDType.AnimatorController or ClassIDType.AnimatorOverrideController
                or ClassIDType.AssetBundle or ClassIDType.AudioClip or ClassIDType.Avatar or ClassIDType.ComputeShader or ClassIDType.Cubemap
                or ClassIDType.Font or ClassIDType.LightProbes or ClassIDType.Material or ClassIDType.Mesh
                or ClassIDType.MovieTexture or ClassIDType.Sprite or ClassIDType.SpriteAtlas or ClassIDType.TerrainData
                or ClassIDType.TerrainLayer or ClassIDType.TextAsset or ClassIDType.Texture2D
                or ClassIDType.Texture2DArray or ClassIDType.Texture3D or ClassIDType.VideoClip;

        private static AssetStudio.Object ReadPresentationObject(SerializedFile file, long pathId)
        {
            if (file.TryGetObject(pathId, out var loaded) && loaded != null)
            {
                return loaded;
            }

            var info = file.ObjectInfoDic[pathId];
            using var reader = file.reader.Clone();
            return AssetsManager.CreateObjectFromReader(new ObjectReader(reader, file, info));
        }

        private static void ApplyDefaultAssetName(AssetItem item)
        {
            if (string.IsNullOrEmpty(item.Name))
            {
                item.Name = item.TypeString + item.UniqueID;
            }
        }

        internal static void BuildLazyAssetItemsBackground(
            IReadOnlyList<AssetHandle> handles,
            bool displayAllChecked,
            Dictionary<string, AssetItem> pathIDAssetItemDic,
            Dictionary<AssetStudio.Object, AssetItem> objectAssetItemDic,
            List<AssetItem> exportableAssets,
            List<AssetItem> newExportableAssets,
            bool populatePathIdDictionary = true,
            CancellationToken cancellationToken = default)
        {
            var assetItems = new AssetItem?[handles.Count];
            var includeItems = new bool[handles.Count];
            var newItems = new bool[handles.Count];

            Parallel.For(0, handles.Count, CreateStructureBuildParallelOptions(cancellationToken), index =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var handle = handles[index];
                AssetItem assetItem;
                bool isNewHandle = false;
                if (handle.Tag is AssetItem existingItem)
                {
                    assetItem = existingItem;
                    if (!assetItem.HasOrdinalOrUniqueId)
                    {
                        assetItem.SetOrdinal(index);
                    }
                }
                else
                {
                    assetItem = new AssetItem(handle, index);
                    handle.Tag = assetItem;
                    isNewHandle = true;
                }

                assetItems[index] = assetItem;
                includeItems[index] = displayAllChecked || IsLazyExportableType(handle.Type);
                newItems[index] = isNewHandle;
            });

            for (int index = 0; index < handles.Count; index++)
            {
                var handle = handles[index];
                var assetItem = assetItems[index];
                if (assetItem == null)
                {
                    continue;
                }

                if (populatePathIdDictionary)
                {
                    pathIDAssetItemDic[handle.UniqueID] = assetItem;
                }
                if (handle.RealObject != null)
                {
                    objectAssetItemDic[handle.RealObject] = assetItem;
                }

                if (!includeItems[index])
                {
                    continue;
                }

                exportableAssets.Add(assetItem);
                if (newItems[index])
                {
                    newExportableAssets.Add(assetItem);
                }
            }
        }

        internal static void BuildExportableAssetIndexesBackground(
            IEnumerable<AssetItem> exportableAssets,
            out Dictionary<AssetHandleKey, AssetItem> lazyItemsByHandleId,
            out HashSet<AssetHandleKey> exportableHandleIds,
            out HashSet<ClassIDType> exportableTypes)
        {
            lazyItemsByHandleId = new Dictionary<AssetHandleKey, AssetItem>();
            exportableHandleIds = new HashSet<AssetHandleKey>();
            exportableTypes = new HashSet<ClassIDType>();

            foreach (var item in exportableAssets)
            {
                if (item == null)
                {
                    continue;
                }

                if (item.Handle != null && item.Handle.TryGetKey(out var handleKey))
                {
                    lazyItemsByHandleId[handleKey] = item;
                    exportableHandleIds.Add(handleKey);
                }

                exportableTypes.Add(item.Type);
            }
        }

        internal static string GetSerializedTypeName(SerializedType type)
        {
            if (!string.IsNullOrEmpty(type.m_KlassName))
            {
                return type.m_KlassName;
            }

            var rootNode = type.m_Type?.m_Nodes?.FirstOrDefault();
            if (!string.IsNullOrEmpty(rootNode?.m_Type))
            {
                return rootNode.m_Type;
            }

            return ClassIDTypeHelper.IsDefined(type.classID)
                ? ClassIDTypeHelper.FromClassId(type.classID).ToString()
                : $"Class {type.classID}";
        }

        internal static void AddSerializedTypesBackground(
            SerializedFile assetsFile,
            IEnumerable<SerializedType>? types,
            string sourceKind,
            Dictionary<(string UnityVersion, int ClassID), int> objectCounts,
            HashSet<string> seen,
            List<AssetClassItem> localAssetClassItems)
        {
            if (types == null)
            {
                return;
            }

            foreach (var type in types)
            {
                var name = GetSerializedTypeName(type);
                var ns = type.m_NameSpace ?? string.Empty;
                var asm = type.m_AsmName ?? string.Empty;
                var key = string.Join("\u001f", assetsFile.unityVersion, type.classID.ToString(CultureInfo.InvariantCulture), name, ns, asm, sourceKind);
                if (!seen.Add(key))
                {
                    continue;
                }

                objectCounts.TryGetValue((assetsFile.unityVersion, type.classID), out var objectCount);

                var item = new AssetClassItem
                {
                    ClassID = type.classID,
                    Name = name,
                    Namespace = ns,
                    Assembly = asm,
                    UnityVersion = assetsFile.unityVersion,
                    SourceFile = assetsFile.fileName,
                    ObjectCount = objectCount,
                    SourceKind = type.m_IsStrippedType ? $"{sourceKind} stripped" : sourceKind,
                    SerializedType = type
                };
                localAssetClassItems.Add(item);
            }
        }


        internal static void BuildEagerAssetItemsBackground(
            IReadOnlyList<SerializedFile> assetsFileList,
            bool displayAllChecked,
            Dictionary<GameObject, GameObjectNode> treeNodeDictionary,
            Dictionary<AssetStudio.Object, AssetItem> objectAssetItemDic,
            List<AssetContainerReference> containers,
            List<AssetItem> exportableAssets,
            List<GameObjectNode> sceneTreeNodes,
            out string? productName,
            CancellationToken cancellationToken = default)
        {
            var workItems = new List<EagerAssetWorkItem>();
            foreach (var assetsFile in OrderSerializedFiles(assetsFileList))
            {
                foreach (var asset in assetsFile.SnapshotObjects())
                {
                    workItems.Add(new EagerAssetWorkItem(assetsFile, asset, workItems.Count));
                }
            }

            var records = new EagerAssetRecord[workItems.Count];
            Parallel.For(0, workItems.Count, CreateStructureBuildParallelOptions(cancellationToken), index =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                records[index] = BuildEagerAssetRecord(workItems[index], displayAllChecked);
            });

            productName = null;
            for (int index = 0; index < records.Length; index++)
            {
                var record = records[index];
                var item = record.Item;
                objectAssetItemDic[record.Asset] = item;

                if (record.GameObject != null && !treeNodeDictionary.ContainsKey(record.GameObject))
                {
                    treeNodeDictionary[record.GameObject] = new GameObjectNode
                    {
                        Name = record.GameObject.m_Name,
                        GameObject = record.GameObject
                    };
                }

                if (record.Containers != null)
                {
                    containers.AddRange(record.Containers);
                }

                if (productName == null && !string.IsNullOrEmpty(record.ProductName))
                {
                    productName = record.ProductName;
                }

                if (record.IncludeInExportable)
                {
                    exportableAssets.Add(item);
                }
            }

            SerializedFile? currentFile = null;
            GameObjectNode? fileNode = null;
            for (int index = 0; index < records.Length; index++)
            {
                var record = records[index];
                if (!ReferenceEquals(currentFile, record.File))
                {
                    if (fileNode?.ChildCount > 0)
                    {
                        sceneTreeNodes.Add(fileNode);
                    }

                    currentFile = record.File;
                    fileNode = new GameObjectNode { Name = record.File.fileName };
                }

                if (record.GameObject == null || fileNode == null)
                {
                    continue;
                }

                var currentNode = treeNodeDictionary[record.GameObject];
                var parentNode = fileNode;

                if (record.GameObject.m_Transform != null
                    && record.GameObject.m_Transform.m_Father.TryGet(out var father)
                    && father.m_GameObject.TryGet(out var parentGameObject)
                    && treeNodeDictionary.TryGetValue(parentGameObject, out var parentGameObjectNode))
                {
                    parentNode = parentGameObjectNode;
                }

                parentNode.AddChild(currentNode);
            }

            if (fileNode?.ChildCount > 0)
            {
                sceneTreeNodes.Add(fileNode);
            }
        }

        private static EagerAssetRecord BuildEagerAssetRecord(EagerAssetWorkItem workItem, bool displayAllChecked)
        {
            var asset = workItem.Asset;
            var assetItem = new AssetItem(asset);
            assetItem.SetOrdinal(workItem.Index);
            var exportable = PopulateAssetPresentation(assetItem, asset, workItem.File);
            ApplyDefaultAssetName(assetItem);

            var containers = asset is AssetBundle or ResourceManager ? AssetContainerProjection.CollectReferences(asset) : null;
            return new EagerAssetRecord(
                workItem.File,
                asset,
                assetItem,
                asset as GameObject,
                containers,
                (asset as PlayerSettings)?.productName,
                displayAllChecked || exportable);
        }

        private static bool PopulateAssetPresentation(
            AssetItem assetItem, AssetStudio.Object asset, SerializedFile file, bool readUnloadedReferences = false)
        {
            var exportable = false;

            switch (asset)
            {
                case GameObject m_GameObject:
                    assetItem.Name = m_GameObject.m_Name;
                    break;
                case Texture2D m_Texture2D:
                    if (!string.IsNullOrEmpty(m_Texture2D.m_StreamData?.path))
                    {
                        assetItem.FullSize = asset.byteSize + m_Texture2D.m_StreamData.size;
                    }
                    assetItem.Name = m_Texture2D.m_Name;
                    exportable = true;
                    break;
                case Cubemap cube:
                    assetItem.Name = cube.m_Name;
                    exportable = true;
                    break;
                case Texture2DArray m_Texture2DArray:
                    if (!string.IsNullOrEmpty(m_Texture2DArray.m_StreamData?.path))
                    {
                        assetItem.FullSize = asset.byteSize + m_Texture2DArray.m_StreamData.size;
                    }
                    assetItem.Name = m_Texture2DArray.m_Name;
                    exportable = true;
                    break;
                case AudioClip m_AudioClip:
                    if (!string.IsNullOrEmpty(m_AudioClip.m_Source))
                    {
                        assetItem.FullSize = asset.byteSize + m_AudioClip.m_Size;
                    }
                    assetItem.Name = m_AudioClip.m_Name;
                    exportable = true;
                    break;
                case VideoClip m_VideoClip:
                    if (!string.IsNullOrEmpty(m_VideoClip.m_OriginalPath))
                    {
                        assetItem.FullSize = asset.byteSize + (long)m_VideoClip.m_ExternalResources.m_Size;
                    }
                    assetItem.Name = m_VideoClip.m_Name;
                    exportable = true;
                    break;
                case VideoPlayer m_VideoPlayer:
                    var ownerName = TryResolveLocalObject(file, m_VideoPlayer.m_GameObject, out GameObject? owner, readUnloadedReferences)
                        ? owner.m_Name
                        : "VideoPlayer";
                    if (TryResolveLocalObject(file, m_VideoPlayer.m_VideoClip, out VideoClip? resolvedClip, readUnloadedReferences))
                    {
                        if (!string.IsNullOrEmpty(resolvedClip.m_OriginalPath))
                        {
                            assetItem.FullSize = asset.byteSize + (long)resolvedClip.m_ExternalResources.m_Size;
                        }
                        assetItem.Name = $"{ownerName} (Clip: {resolvedClip.m_Name})";
                    }
                    else
                    {
                        assetItem.Name = ownerName;
                    }
                    exportable = true;
                    break;
                case Shader m_Shader:
                    assetItem.Name = AssetExportHelper.GetShaderName(m_Shader);
                    exportable = true;
                    break;
                case ComputeShader _:
                case Mesh _:
                case Material _:
                case TextAsset _:
                case AnimationClip _:
                case Font _:
                case MovieTexture _:
                case Sprite _:
                case Avatar _:
                case RuntimeAnimatorController _:
                    assetItem.Name = ((NamedObject)asset).m_Name;
                    exportable = true;
                    break;
                case MonoScript m_MonoScript:
                    assetItem.Name = m_MonoScript.m_Name;
                    exportable = true;
                    break;
                case Animator m_Animator:
                    assetItem.Name = string.Empty;
                    if (TryResolveLocalObject(file, m_Animator.m_GameObject, out GameObject? animatorGameObject, readUnloadedReferences))
                    {
                        assetItem.Name = animatorGameObject.m_Name;
                    }
                    exportable = true;
                    break;
                case MonoBehaviour m_MonoBehaviour:
                    assetItem.Name = m_MonoBehaviour.GetDisplayName();
                    exportable = true;
                    break;
                case AssetStudio.Object uiOrParticle when uiOrParticle.type is ClassIDType.Canvas or ClassIDType.ParticleSystem:
                    assetItem.Name = TryReadComponentOwnerGameObjectName(uiOrParticle, file, readUnloadedReferences)
                        ?? uiOrParticle.type.ToString();
                    exportable = true;
                    break;
                case NamedObject m_NamedObject:
                    assetItem.Name = m_NamedObject.m_Name;
                    break;
            }

            return exportable;
        }

        private static string? TryReadComponentOwnerGameObjectName(
            AssetStudio.Object componentObj,
            SerializedFile file,
            bool readUnloadedReferences)
        {
            if (componentObj == null || file == null)
            {
                return null;
            }

            try
            {
                if (file.ObjectInfoDic.TryGetValue(componentObj.m_PathID, out var info))
                {
                    using var cloned = file.reader.Clone();
                    var reader = new ObjectReader(cloned, file, info);
                    reader.Reset();
                    if (reader.platform == BuildTarget.NoTarget)
                    {
                        reader.ReadUInt32(); // m_ObjectHideFlags
                    }
                    var goPtr = new PPtr<GameObject>(reader);
                    if (TryResolveLocalObject(file, goPtr, out GameObject? ownerGo, readUnloadedReferences)
                        && ownerGo != null
                        && !string.IsNullOrWhiteSpace(ownerGo.m_Name))
                    {
                        return ownerGo.m_Name;
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        internal static List<(PPtr<AssetStudio.Object>, string)> CollectAssetBundleContainers(AssetBundle assetBundle)
        {
            var containers = new List<(PPtr<AssetStudio.Object>, string)>();
            CollectSafeAssetBundleContainers(assetBundle, containers);
            return containers;
        }

        internal static void CollectSafeAssetBundleContainers(
            AssetBundle? assetBundle,
            List<(PPtr<AssetStudio.Object>, string)> containers)
        {
            ArgumentNullException.ThrowIfNull(containers);
            AssetsManager.CollectSafeAssetBundleContainersForLazyIndex(assetBundle, containers);
        }

        internal static void ApplyAssetContainers(
            IReadOnlyList<SerializedFile> files,
            IEnumerable<AssetContainerReference> references,
            Dictionary<AssetStudio.Object, AssetItem> items)
        {
            var projection = new AssetContainerProjection(files);
            var selected = new Dictionary<AssetHandleKey, AssetContainerPath>();
            foreach (var reference in references)
            {
                if (projection.TryResolve(reference, out var key, out var container)
                    && (!selected.TryGetValue(key, out var current) || container.IsPreferredTo(current.Priority, current.Path)))
                {
                    selected[key] = container;
                }
            }

            var filesByOrigin = new Dictionary<int, SerializedFile>(files.Count);
            foreach (var file in files)
            {
                filesByOrigin.TryAdd(AssetHandleOrigin.Intern(file).KeyOriginId, file);
            }

            foreach (var (key, container) in selected)
            {
                if (filesByOrigin.TryGetValue(key.SourceOriginId, out var file)
                    && file.TryGetObject(key.PathID, out var asset)
                    && items.TryGetValue(asset, out var item))
                {
                    item.Container = container.Path;
                }
            }
        }

        internal static bool TryResolveLocalObject<T>(
            SerializedFile file, PPtr<T>? pointer, [NotNullWhen(true)] out T? result, bool readUnloaded = false)
            where T : AssetStudio.Object
        {
            result = null;
            if (pointer == null || pointer.IsNull || pointer.m_FileID != 0)
            {
                return false;
            }

            if (file.TryGetObject(pointer.m_PathID, out var obj))
            {
                result = obj as T;
            }
            else if (readUnloaded && file.ObjectInfoDic.ContainsKey(pointer.m_PathID))
            {
                result = ReadPresentationObject(file, pointer.m_PathID) as T;
            }

            return result != null;
        }

        private readonly record struct EagerAssetWorkItem(SerializedFile File, AssetStudio.Object Asset, int Index);

        private sealed record EagerAssetRecord(
            SerializedFile File,
            AssetStudio.Object Asset,
            AssetItem Item,
            GameObject? GameObject,
            IEnumerable<AssetContainerReference>? Containers,
            string? ProductName,
            bool IncludeInExportable);
    }
}
