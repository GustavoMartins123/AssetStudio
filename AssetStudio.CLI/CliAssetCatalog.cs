#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Models;

namespace AssetStudio.CLI
{
    internal static class CliAssetCatalog
    {
        public static bool IsLazyExportableType(ClassIDType type)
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

        public static IEnumerable<(AssetHandle Handle, int Ordinal)> EnumerateAssetHandles(
            AssetsManager assetsManager,
            ClassIDType? type = null,
            long? pathId = null,
            CancellationToken cancellationToken = default)
        {
            var projectIndex = assetsManager.ProjectIndex;
            var ordinal = 0;
            var orderedFiles = assetsManager.SnapshotAssetsFiles()
                .OrderBy(static file => file.originalPath ?? file.fullName, StringComparer.Ordinal)
                .ThenBy(static file => file.fullName, StringComparer.Ordinal)
                .ThenBy(static file => file.fileName, StringComparer.Ordinal);

            foreach (var file in orderedFiles)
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

        public static AssetItem CreateAssetItem(AssetHandle handle, int ordinal, bool includeFullSize = false)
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
                    PopulateAssetPresentation(item, asset, file);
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
                    PopulateAssetPresentation(item, asset, file);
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
                PopulateAssetPresentation(item, asset, file);
            }
            else if (type == ClassIDType.Shader)
            {
                var file = handle.SourceFile
                    ?? throw new InvalidDataException($"Missing serialized file for asset {handle.UniqueID}.");
                if (file.ObjectInfoDic.TryGetValue(handle.PathID, out var info))
                {
                    using var reader = file.reader.Clone();
                    item.Name = Shader.ReadDisplayName(new ObjectReader(reader, file, info));
                }
            }
            else if (HasIndexedAssetName(type))
            {
                if (IsIndexedNameMissing(item))
                {
                    var file = handle.SourceFile
                        ?? throw new InvalidDataException($"Missing serialized file for asset {handle.UniqueID}.");
                    if (file.ObjectInfoDic.TryGetValue(handle.PathID, out var info))
                    {
                        using var reader = file.reader.Clone();
                        item.Name = AssetHandle.TryReadObjectName(new ObjectReader(reader, file, info)) ?? string.Empty;
                    }
                }
            }
            else
            {
                item.Name = string.Empty;
            }

            if (string.IsNullOrEmpty(item.Name))
            {
                item.Name = item.TypeString + item.UniqueID;
            }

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
                : (rented = ArrayPool<byte>.Shared.Rent(len));
            try
            {
                Span<byte> slice = buf.Slice(0, len);
                reader.BaseStream.ReadExactly(slice);
                value = Encoding.UTF8.GetString(slice);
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
                    ArrayPool<byte>.Shared.Return(rented);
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

        private static Object ReadPresentationObject(SerializedFile file, long pathId)
        {
            if (file.TryGetObject(pathId, out var loaded) && loaded != null)
            {
                return loaded;
            }

            var info = file.ObjectInfoDic[pathId];
            using var reader = file.reader.Clone();
            return AssetsManager.CreateObjectFromReader(new ObjectReader(reader, file, info));
        }

        private static void PopulateAssetPresentation(AssetItem assetItem, Object asset, SerializedFile file)
        {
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
                    break;
                case Cubemap cube:
                    assetItem.Name = cube.m_Name;
                    break;
                case Texture2DArray m_Texture2DArray:
                    if (!string.IsNullOrEmpty(m_Texture2DArray.m_StreamData?.path))
                    {
                        assetItem.FullSize = asset.byteSize + m_Texture2DArray.m_StreamData.size;
                    }
                    assetItem.Name = m_Texture2DArray.m_Name;
                    break;
                case AudioClip m_AudioClip:
                    if (!string.IsNullOrEmpty(m_AudioClip.m_Source))
                    {
                        assetItem.FullSize = asset.byteSize + m_AudioClip.m_Size;
                    }
                    assetItem.Name = m_AudioClip.m_Name;
                    break;
                case VideoClip m_VideoClip:
                    if (!string.IsNullOrEmpty(m_VideoClip.m_OriginalPath))
                    {
                        assetItem.FullSize = asset.byteSize + (long)m_VideoClip.m_ExternalResources.m_Size;
                    }
                    assetItem.Name = m_VideoClip.m_Name;
                    break;
                case VideoPlayer m_VideoPlayer:
                    var ownerName = TryResolveLocalObject(file, m_VideoPlayer.m_GameObject, out GameObject? owner)
                        ? owner.m_Name
                        : "VideoPlayer";
                    if (TryResolveLocalObject(file, m_VideoPlayer.m_VideoClip, out VideoClip? resolvedClip))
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
                    break;
                case Shader m_Shader:
                    assetItem.Name = AssetExportHelper.GetShaderName(m_Shader);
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
                    break;
                case MonoScript m_MonoScript:
                    assetItem.Name = m_MonoScript.m_Name;
                    break;
                case Animator m_Animator:
                    assetItem.Name = TryResolveLocalObject(file, m_Animator.m_GameObject, out GameObject? animatorGameObject)
                        ? animatorGameObject.m_Name
                        : string.Empty;
                    break;
                case MonoBehaviour m_MonoBehaviour:
                    assetItem.Name = m_MonoBehaviour.GetDisplayName();
                    break;
                case NamedObject m_NamedObject:
                    assetItem.Name = m_NamedObject.m_Name;
                    break;
            }
        }

        private static bool TryResolveLocalObject<T>(
            SerializedFile file,
            PPtr<T>? pointer,
            [NotNullWhen(true)] out T? result)
            where T : Object
        {
            result = null;
            if (pointer == null || pointer.m_FileID != 0 || pointer.m_PathID == 0)
            {
                return false;
            }

            if (file.TryGetObject(pointer.m_PathID, out var existing))
            {
                result = existing as T;
                return result != null;
            }

            if (file.ObjectInfoDic.TryGetValue(pointer.m_PathID, out var info) && file.reader != null)
            {
                using var reader = file.reader.Clone();
                result = AssetsManager.CreateObjectFromReader(new ObjectReader(reader, file, info)) as T;
                return result != null;
            }

            return false;
        }
    }
}
