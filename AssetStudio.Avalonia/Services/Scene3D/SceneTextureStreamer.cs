#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed class SceneTextureStreamer(ISceneStreamHost _host)
{
    private readonly record struct ColdTextureRequest(
        int TexIndex,
        string SfName,
        long PathId,
        bool PreserveAlpha,
        bool IsNormalMap,
        bool IsBaseMap,
        bool IsMaskMap);

    public int StreamSnapshotTexturesToGpu(
        Scene3DPreviewSnapshot snapshot,
        Func<bool> shouldCancel,
        Action<int, int>? onProgress = null,
        bool forceGlUpload = false,
        Func<int, bool>? textureIndexFilter = null,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>>? onTextureBatch = null,
        CancellationToken cancellationToken = default)
    {
        if (snapshot == null || snapshot.UniqueTextures.Count == 0 || !_host.IsViewportAvailable)
        {
            return 0;
        }

        int totalTextures = snapshot.UniqueTextures.Count;
        var (baseMapTextureIndices, maskTextureIndices, prioritizedTextures) = BuildPrioritizedTextureList(snapshot, textureIndexFilter);
        var pendingBatch = new List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>(24);
        var coldMissesByDiskPath = new Dictionary<string, List<ColdTextureRequest>>(StringComparer.OrdinalIgnoreCase);
        var coldMissDiskOrder = new List<string>(32);
        var coldMissesNoDisk = new List<ColdTextureRequest>();
        int loadedTexCount = 0;

        void FlushBatch(bool force)
        {
            if (pendingBatch.Count == 0 || (!force && pendingBatch.Count < 16))
            {
                return;
            }

            WaitForTextureBackpressure(shouldCancel, cancellationToken);
            if (shouldCancel() || cancellationToken.IsCancellationRequested) return;

            var batchCopy = pendingBatch.ToArray();
            pendingBatch.Clear();
            if (onTextureBatch != null)
                onTextureBatch(batchCopy);
            else
                _host.ApplyScene3DTextureBatch(snapshot, batchCopy, forceGlUpload);
            onProgress?.Invoke(loadedTexCount, totalTextures);
        }

        ProcessWarmAndInMemoryTexturesPass(
            snapshot, prioritizedTextures, baseMapTextureIndices, maskTextureIndices,
            shouldCancel, cancellationToken, pendingBatch, coldMissesByDiskPath, coldMissDiskOrder, coldMissesNoDisk,
            FlushBatch, ref loadedTexCount);
        if (shouldCancel()) return loadedTexCount;

        FlushBatch(force: true);

        StreamColdBundleTexturesPass(
            coldMissDiskOrder, coldMissesByDiskPath, shouldCancel, cancellationToken, pendingBatch, FlushBatch, ref loadedTexCount);
        if (shouldCancel() || cancellationToken.IsCancellationRequested) return loadedTexCount;

        ProcessNonDiskTexturesPass(
            coldMissesNoDisk, shouldCancel, pendingBatch, FlushBatch, ref loadedTexCount);

        FlushBatch(force: true);
        if (_host.AssetsManager.LazyLoading)
        {
            snapshot.ReleaseRetainedUnityAssets();
        }

        return loadedTexCount;
    }

    private void WaitForTextureBackpressure(Func<bool> shouldCancel, CancellationToken cancellationToken)
    {
        Scene3DStreamingSceneAssembler.WaitForUploadCapacity(
            shouldWait: () => _host.GetPendingScene3DTextureUploadCount() >= 24,
            shouldCancel: shouldCancel,
            cancellationToken: cancellationToken,
            maxWaitMs: 2500);
    }

    private static (HashSet<int> BaseMaps, HashSet<int> MaskMaps, List<Scene3DTextureRef> Prioritized) BuildPrioritizedTextureList(
        Scene3DPreviewSnapshot snapshot,
        Func<int, bool>? textureIndexFilter)
    {
        var baseMapTextureIndices = new HashSet<int>();
        var maskTextureIndices = new HashSet<int>();
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var renderItem = snapshot.Items[i];
            if (renderItem == null) continue;
            if (renderItem.TextureIndex >= 0) baseMapTextureIndices.Add(renderItem.TextureIndex);
            if (renderItem.MaskTextureIndex >= 0) maskTextureIndices.Add(renderItem.MaskTextureIndex);
            if (renderItem.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps)
                {
                    (map.Srgb ? baseMapTextureIndices : maskTextureIndices).Add(map.TextureIndex);
                }
            }
        }

        int totalTextures = snapshot.UniqueTextures.Count;
        var prioritized = new List<Scene3DTextureRef>(totalTextures);
        for (int i = 0; i < totalTextures; i++)
        {
            var texRef = snapshot.UniqueTextures[i];
            if ((textureIndexFilter == null || textureIndexFilter(texRef.TextureIndex))
                && baseMapTextureIndices.Contains(texRef.TextureIndex))
            {
                prioritized.Add(texRef);
            }
        }
        for (int i = 0; i < totalTextures; i++)
        {
            var texRef = snapshot.UniqueTextures[i];
            if ((textureIndexFilter == null || textureIndexFilter(texRef.TextureIndex))
                && !baseMapTextureIndices.Contains(texRef.TextureIndex))
            {
                prioritized.Add(texRef);
            }
        }

        return (baseMapTextureIndices, maskTextureIndices, prioritized);
    }

    private void ProcessWarmAndInMemoryTexturesPass(
        Scene3DPreviewSnapshot snapshot,
        List<Scene3DTextureRef> prioritizedTextures,
        HashSet<int> baseMapTextureIndices,
        HashSet<int> maskTextureIndices,
        Func<bool> shouldCancel,
        CancellationToken cancellationToken,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        List<string> coldMissDiskOrder,
        List<ColdTextureRequest> coldMissesNoDisk,
        Action<bool> flushBatch,
        ref int loadedTexCount)
    {
        for (int i = 0; i < prioritizedTextures.Count; i++)
        {
            if (shouldCancel()) return;
            var texRef = prioritizedTextures[i];
            if (texRef.TerrainMeshIndex >= 0)
            {
                using var terrainAssets = new Scene3DShaderAssetSession(_host.AssetsManager, _host.ResolveDiskPath);
                var paint = terrainAssets.ReadTerrainAlbedo(
                    snapshot.UniqueMeshes[texRef.TerrainMeshIndex],
                    TerrainMeshConverter.DefaultMaxBakedTextureSize,
                    cancellationToken);
                _host.ConvertBgraToPreviewRgbaInPlace(paint.Bgra, false);
                pendingBatch.Add((texRef.TextureIndex, paint.Bgra, paint.Width, paint.Height, false));
                loadedTexCount++;
                flushBatch(false);
                continue;
            }
            if (string.IsNullOrWhiteSpace(texRef.AssetUniqueId)) continue;

            bool isBaseMap = baseMapTextureIndices.Contains(texRef.TextureIndex);
            bool isMaskMap = maskTextureIndices.Contains(texRef.TextureIndex);
            bool preserveRawAlpha = texRef.PreserveAlpha || isBaseMap || isMaskMap;

            if (TryDecodeWarmOrDirectTexture(snapshot, texRef, preserveRawAlpha, pendingBatch))
            {
                loadedTexCount++;
                flushBatch(false);
                continue;
            }

            QueueColdTextureMiss(texRef, isBaseMap, isMaskMap, coldMissesByDiskPath, coldMissDiskOrder, coldMissesNoDisk);
        }
    }

    private bool TryDecodeWarmOrDirectTexture(
        Scene3DPreviewSnapshot snapshot,
        Scene3DTextureRef texRef,
        bool preserveRawAlpha,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch)
    {
        if (_host.AssetsManager.LazyLoading)
        {
            try
            {
                using var cachedThumb = _host.TryLoadCachedTexturePreviewThumbnailByAssetId(
                    texRef.AssetUniqueId, _host.MaxCachedPreviewTextureDimension, texRef.IsNormalMap);
                var rgba = _host.ConvertPreviewImageToRgbaBytes(cachedThumb, out var tw, out var th, texRef.PreserveAlpha, preserveRawAlpha);
                if (rgba != null)
                {
                    pendingBatch.Add((texRef.TextureIndex, rgba, tw, th, texRef.PreserveAlpha));
                    return true;
                }
            }
            catch
            {
            }
        }

        if (snapshot.DirectTexturesByIndex != null
            && snapshot.DirectTexturesByIndex.TryGetValue(texRef.TextureIndex, out var directTex)
            && directTex != null)
        {
            try
            {
                using var previewImg = _host.LoadTexturePreviewThumbnail(
                    directTex, _host.MaxCachedPreviewTextureDimension, texRef.IsNormalMap);
                var rgba = _host.ConvertPreviewImageToRgbaBytes(previewImg, out var tw, out var th, texRef.PreserveAlpha, preserveRawAlpha);
                if (rgba != null)
                {
                    pendingBatch.Add((texRef.TextureIndex, rgba, tw, th, texRef.PreserveAlpha));
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    private void QueueColdTextureMiss(
        Scene3DTextureRef texRef,
        bool isBaseMap,
        bool isMaskMap,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        List<string> coldMissDiskOrder,
        List<ColdTextureRequest> coldMissesNoDisk)
    {
        string? sfName = null;
        long pathId = 0;
        string? diskPath = null;

        var handle = _host.AssetsManager.ProjectIndex.GetHandle(texRef.AssetUniqueId);
        if (handle != null)
        {
            sfName = handle.SerializedFileName;
            pathId = handle.PathID;
            diskPath = _host.ResolveLazyHandleSourcePath(handle)
                ?? (!string.IsNullOrWhiteSpace(sfName) ? _host.ResolveDiskPath(sfName) : null);
        }
        else if (SceneSnapshotBuilder.TryParseSceneAssetUniqueId(texRef.AssetUniqueId, out var parsedSf, out var parsedPid))
        {
            sfName = parsedSf;
            pathId = parsedPid;
            diskPath = _host.ResolveDiskPath(parsedSf);
        }

        if (string.IsNullOrWhiteSpace(sfName) || pathId == 0)
        {
            return;
        }

        var request = new ColdTextureRequest(texRef.TextureIndex, sfName, pathId, texRef.PreserveAlpha, texRef.IsNormalMap, isBaseMap, isMaskMap);
        if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
        {
            if (!coldMissesByDiskPath.TryGetValue(diskPath, out var list))
            {
                list = new List<ColdTextureRequest>(4);
                coldMissesByDiskPath[diskPath] = list;
                coldMissDiskOrder.Add(diskPath);
            }
            list.Add(request);
        }
        else
        {
            coldMissesNoDisk.Add(request);
        }
    }

    private void StreamColdBundleTexturesPass(
        List<string> coldMissDiskOrder,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        Func<bool> shouldCancel,
        CancellationToken cancellationToken,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch,
        Action<bool> flushBatch,
        ref int loadedTexCount)
    {
        for (int g = 0; g < coldMissDiskOrder.Count; g++)
        {
            if (shouldCancel() || cancellationToken.IsCancellationRequested) return;
            string diskPath = coldMissDiskOrder[g];
            var items = coldMissesByDiskPath[diskPath];
            IDisposable fileReadLock;
            try
            {
                fileReadLock = ResourceAccessCoordinator.Shared.AcquireRead(
                    ResourceAccessCoordinator.FileKey(diskPath),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            using (fileReadLock)
            using (var scope = Scene3DEphemeralBundleReader.Open(
                diskPath,
                projectRoot: _host.AssetsManager.ProjectRoot,
                specifyUnityVersion: _host.AssetsManager.SpecifyUnityVersion,
                externalTypeTreeStore: _host.AssetsManager.TypeTreeStore,
                serializedFilesOnly: false,
                lazyBlockDecompression: true))
            {
                if (scope == null) continue;

                for (int i = 0; i < items.Count; i++)
                {
                    if (shouldCancel() || cancellationToken.IsCancellationRequested) return;
                    var item = items[i];
                    try
                    {
                        var tex = scope.MaterializeObject<Texture2D>(item.SfName, item.PathId, cacheInSerializedFile: false);
                        if (tex != null && TryConvertDecodedTexture(tex, item, pendingBatch))
                        {
                            loadedTexCount++;
                            flushBatch(false);
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    private void ProcessNonDiskTexturesPass(
        List<ColdTextureRequest> coldMissesNoDisk,
        Func<bool> shouldCancel,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch,
        Action<bool> flushBatch,
        ref int loadedTexCount)
    {
        for (int i = 0; i < coldMissesNoDisk.Count; i++)
        {
            if (shouldCancel()) return;
            var item = coldMissesNoDisk[i];
            try
            {
                if (_host.AssetsManager.TryFindSerializedFile(item.SfName, null, out var sf) && sf != null)
                {
                    Texture2D? tex = null;
                    if (sf.TryGetObject(item.PathId, out var existing) && existing is Texture2D existingTex)
                    {
                        tex = existingTex;
                    }
                    else if (sf.reader != null && sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(item.PathId, out var info))
                    {
                        using var localReader = sf.reader.Clone();
                        tex = AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, sf, info)) as Texture2D;
                    }

                    if (tex != null && TryConvertDecodedTexture(tex, item, pendingBatch))
                    {
                        loadedTexCount++;
                        flushBatch(false);
                    }
                }
            }
            catch
            {
            }
        }
    }

    private bool TryConvertDecodedTexture(
        Texture2D tex,
        ColdTextureRequest item,
        List<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> pendingBatch)
    {
        using var previewImg = _host.LoadTexturePreviewThumbnail(tex, _host.MaxCachedPreviewTextureDimension, item.IsNormalMap);
        var rgba = _host.ConvertPreviewImageToRgbaBytes(
            previewImg, out var tw, out var th, item.PreserveAlpha,
            preserveRawAlpha: item.PreserveAlpha || item.IsBaseMap || item.IsMaskMap);
        if (rgba == null) return false;
        pendingBatch.Add((item.TexIndex, rgba, tw, th, item.PreserveAlpha));
        return true;
    }
}
