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
using AssetStudio.Modding;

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
        bool IsMaskMap,
        string DiskPath = "",
        NormalMapDescriptor? NormalDescriptor = null);

    private readonly record struct PendingTextureBatchItem(
        int TextureIndex,
        byte[] Rgba,
        int Width,
        int Height,
        bool PreserveAlpha,
        Scene3DRepresentationKind RepresentationKind);

    public int StreamSnapshotTexturesToGpu(
        Scene3DPreviewSnapshot snapshot,
        Func<bool> shouldCancel,
        Action<int, int>? onProgress = null,
        bool forceGlUpload = false,
        Func<int, bool>? textureIndexFilter = null,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>>? onTextureBatch = null,
        CancellationToken cancellationToken = default,
        bool enableProgressiveFullResUpgrade = false,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha, Scene3DRepresentationKind RepresentationKind)>>? onTextureBatchWithKind = null,
        Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>>? onHighPrecisionTextureBatch = null,
        bool sourceResolutionOnly = false)
    {
        if (snapshot == null || snapshot.UniqueTextures.Count == 0 || !_host.IsViewportAvailable)
        {
            return 0;
        }

        int totalTextures = snapshot.UniqueTextures.Count;
        var (baseMapTextureIndices, maskTextureIndices) = CollectTextureRoles(snapshot);
        var pendingBatch = new List<PendingTextureBatchItem>(24);
        var pendingHighPrecisionBatch = (onHighPrecisionTextureBatch != null
            || (onTextureBatch == null && onTextureBatchWithKind == null && _host.SupportsHighPrecisionTextureBatch))
            ? new List<(int TextureIndex, ShaderPreviewTexture Texture)>(8)
            : null;
        var coldMissesByDiskPath = new Dictionary<string, List<ColdTextureRequest>>(StringComparer.OrdinalIgnoreCase);
        var coldMissDiskOrder = new List<string>(32);
        var coldMissesNoDisk = new List<ColdTextureRequest>();
        var pendingFullResUpgrades = enableProgressiveFullResUpgrade || sourceResolutionOnly ? new List<ColdTextureRequest>() : null;
        int loadedTexCount = 0;
        int reportedTexCount = 0;
        bool ShouldStopLoop() => shouldCancel() || cancellationToken.IsCancellationRequested;

        void ReportProgress()
        {
            if (reportedTexCount == loadedTexCount) return;
            reportedTexCount = loadedTexCount;
            onProgress?.Invoke(loadedTexCount, totalTextures);
        }

        void ReportFailure(int index) =>
            Logger.Warning($"Scene texture {index} could not be loaded at its source resolution.");

        void FlushHighPrecisionBatch()
        {
            if (pendingHighPrecisionBatch is not { Count: > 0 })
            {
                return;
            }
            var hpCopy = pendingHighPrecisionBatch.ToArray();
            pendingHighPrecisionBatch.Clear();
            if (sourceResolutionOnly) loadedTexCount += hpCopy.Length;
            if (onHighPrecisionTextureBatch != null)
            {
                onHighPrecisionTextureBatch(hpCopy);
            }
            else if (_host.SupportsHighPrecisionTextureBatch)
            {
                _host.ApplyScene3DHighPrecisionTextureBatch(snapshot, hpCopy, forceGlUpload);
            }
        }

        void FlushBatch(bool force)
        {
            bool highPrecisionReady = pendingHighPrecisionBatch is { Count: > 0 };
            bool rgbaReady = pendingBatch.Count > 0 &&
                (force || pendingBatch.Count >= Scene3DShaderViewSessionState.MaterialUploadBatchSize);
            if (!rgbaReady && !highPrecisionReady) return;
            WaitForTextureBackpressure(ShouldStopLoop, cancellationToken);
            if (ShouldStopLoop()) return;

            if (highPrecisionReady) FlushHighPrecisionBatch();
            if (!rgbaReady)
            {
                ReportProgress();
                return;
            }

            var count = pendingBatch.Count;
            if (sourceResolutionOnly) loadedTexCount += count;
            if (onTextureBatchWithKind != null)
            {
                var typedBatch = new (int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha, Scene3DRepresentationKind RepresentationKind)[count];
                for (int b = 0; b < count; b++)
                {
                    var e = pendingBatch[b];
                    typedBatch[b] = (e.TextureIndex, e.Rgba, e.Width, e.Height, e.PreserveAlpha, e.RepresentationKind);
                }
                pendingBatch.Clear();
                onTextureBatchWithKind(typedBatch);
            }
            else
            {
                var batchCopy = new (int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)[count];
                for (int b = 0; b < count; b++)
                {
                    var e = pendingBatch[b];
                    batchCopy[b] = (e.TextureIndex, e.Rgba, e.Width, e.Height, e.PreserveAlpha);
                }
                pendingBatch.Clear();
                if (onTextureBatch != null)
                    onTextureBatch(batchCopy);
                else
                    _host.ApplyScene3DTextureBatch(snapshot, batchCopy, forceGlUpload);
            }

            ReportProgress();
        }

        ProcessWarmAndInMemoryTexturesPass(
            snapshot, textureIndexFilter, baseMapTextureIndices, maskTextureIndices,
            ShouldStopLoop, cancellationToken, pendingBatch, pendingHighPrecisionBatch, coldMissesByDiskPath, coldMissDiskOrder, coldMissesNoDisk,
            FlushBatch, ref loadedTexCount, pendingFullResUpgrades, sourceResolutionOnly, ReportFailure);
        if (ShouldStopLoop()) return loadedTexCount;
        FlushBatch(force: true);

        StreamColdBundleTexturesPass(
            coldMissDiskOrder, coldMissesByDiskPath, ShouldStopLoop, cancellationToken, pendingBatch, pendingHighPrecisionBatch, FlushBatch, ref loadedTexCount,
            pendingFullResUpgrades, ReportFailure);
        if (ShouldStopLoop()) return loadedTexCount;

        ProcessNonDiskTexturesPass(
            coldMissesNoDisk, ShouldStopLoop, cancellationToken, pendingBatch, pendingHighPrecisionBatch, FlushBatch, ref loadedTexCount,
            pendingFullResUpgrades, ReportFailure);
        FlushBatch(force: true);

        if (pendingFullResUpgrades is { Count: > 0 } && !ShouldStopLoop())
        {
            StreamProgressiveFullResolutionUpgradesPass(
                snapshot, pendingFullResUpgrades, ShouldStopLoop, cancellationToken, pendingBatch, pendingHighPrecisionBatch, FlushBatch, ReportFailure);
            FlushBatch(force: true);
        }

        if (_host.AssetsManager.LazyLoading && !ShouldStopLoop())
        {
            snapshot.ReleaseRetainedUnityAssets();
        }

        return loadedTexCount;
    }

    private void WaitForTextureBackpressure(Func<bool> shouldCancel, CancellationToken cancellationToken)
    {
        if (_host.GetPendingScene3DTextureUploadBytes() == 0) return;
        Scene3DStreamingSceneAssembler.WaitForUploadCapacity(
            shouldWait: () =>
            {
                long pending = _host.GetPendingScene3DTextureUploadBytes();
                if (pending == 0) return false;
                var memory = GC.GetGCMemoryInfo();
                return memory.HighMemoryLoadThresholdBytes > 0 &&
                    pending >= memory.HighMemoryLoadThresholdBytes - memory.MemoryLoadBytes;
            },
            shouldCancel: shouldCancel,
            cancellationToken: cancellationToken,
            maxWaitMs: Timeout.Infinite);
    }

    private static (HashSet<int> BaseMaps, HashSet<int> MaskMaps) CollectTextureRoles(Scene3DPreviewSnapshot snapshot)
    {
        var baseMapTextureIndices = new HashSet<int>();
        var maskTextureIndices = new HashSet<int>();
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var renderItem = snapshot.Items[i];
            if (renderItem == null) continue;
            if (renderItem.TextureIndex >= 0) baseMapTextureIndices.Add(renderItem.TextureIndex);
            if (renderItem.DetailAlbedoTextureIndex >= 0) baseMapTextureIndices.Add(renderItem.DetailAlbedoTextureIndex);
            if (renderItem.DetailNormalTextureIndex >= 0) maskTextureIndices.Add(renderItem.DetailNormalTextureIndex);
            if (renderItem.HeightTextureIndex >= 0) maskTextureIndices.Add(renderItem.HeightTextureIndex);
            if (renderItem.MaskTextureIndex >= 0) maskTextureIndices.Add(renderItem.MaskTextureIndex);
            if (renderItem.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps)
                {
                    (map.Srgb ? baseMapTextureIndices : maskTextureIndices).Add(map.TextureIndex);
                }
            }
        }
        return (baseMapTextureIndices, maskTextureIndices);
    }

    internal static bool RequiresHighPrecisionDecode(TextureFormat format) =>
        HdrTextureExporter.IsHdrFormat(format)
        || format is TextureFormat.R16 or TextureFormat.RG32 or TextureFormat.RGB48 or TextureFormat.RGBA64
            or TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED;

    private void ProcessWarmAndInMemoryTexturesPass(
        Scene3DPreviewSnapshot snapshot,
        Func<int, bool>? textureIndexFilter,
        HashSet<int> baseMapTextureIndices,
        HashSet<int> maskTextureIndices,
        Func<bool> shouldCancel,
        CancellationToken cancellationToken,
        List<PendingTextureBatchItem> pendingBatch,
        List<(int TextureIndex, ShaderPreviewTexture Texture)>? pendingHighPrecisionBatch,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        List<string> coldMissDiskOrder,
        List<ColdTextureRequest> coldMissesNoDisk,
        Action<bool> flushBatch,
        ref int loadedTexCount,
        List<ColdTextureRequest>? upgrades,
        bool sourceResolutionOnly,
        Action<int> onTextureTerminalFailed)
    {
        for (int i = 0; i < snapshot.UniqueTextures.Count; i++)
        {
            if (shouldCancel() || cancellationToken.IsCancellationRequested) return;
            var texRef = snapshot.UniqueTextures[i];
            if (textureIndexFilter != null && !textureIndexFilter(texRef.TextureIndex)) continue;
            if (texRef.TerrainMeshIndex >= 0)
            {
                try
                {
                    using var terrainAssets = new Scene3DShaderAssetSession(_host.AssetsManager, _host.ResolveDiskPath)
                    {
                        ReferrerOriginalPath = _host.Scene3DPreview.ActiveSourcePath
                    };
                    var paint = terrainAssets.ReadTerrainAlbedo(
                        snapshot.UniqueMeshes[texRef.TerrainMeshIndex],
                        TerrainMeshConverter.DefaultMaxBakedTextureSize,
                        cancellationToken);
                    _host.ConvertBgraToPreviewRgbaInPlace(paint.Bgra, false);
                    pendingBatch.Add(new PendingTextureBatchItem(
                        texRef.TextureIndex, paint.Bgra, paint.Width, paint.Height, false, Scene3DRepresentationKind.FullQuality));
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    Logger.Warning($"Scene terrain {texRef.TerrainMeshIndex} texture failed: {ex.Message}");
                    continue;
                }
                if (!sourceResolutionOnly) loadedTexCount++;
                flushBatch(true);
                continue;
            }
            if (string.IsNullOrWhiteSpace(texRef.AssetUniqueId) && snapshot.DirectTexturesByIndex?.ContainsKey(texRef.TextureIndex) != true)
            {
                onTextureTerminalFailed(texRef.TextureIndex);
                continue;
            }

            bool isBaseMap = baseMapTextureIndices.Contains(texRef.TextureIndex);
            bool isMaskMap = maskTextureIndices.Contains(texRef.TextureIndex);
            bool preserveRawAlpha = texRef.PreserveAlpha || isBaseMap || isMaskMap;
            if (sourceResolutionOnly)
            {
                QueueOriginal();
                continue;
            }

            int before = pendingBatch.Count;
            bool decoded = TryDecodeWarmOrDirectTexture(snapshot, texRef, preserveRawAlpha, pendingBatch, pendingHighPrecisionBatch);
            if (decoded)
            {
                loadedTexCount++;
                bool needsOriginal = upgrades != null && pendingBatch.Count != before &&
                    pendingBatch[^1].RepresentationKind == Scene3DRepresentationKind.ReducedMipTexture;
                flushBatch(false);
                if (needsOriginal) QueueOriginal();
                continue;
            }
            if (snapshot.DirectTexturesByIndex?.ContainsKey(texRef.TextureIndex) == true)
            {
                onTextureTerminalFailed(texRef.TextureIndex);
                continue;
            }
            QueueColdTextureMiss(texRef, isBaseMap, isMaskMap, coldMissesByDiskPath, coldMissDiskOrder, coldMissesNoDisk,
                null, onTextureTerminalFailed);

            void QueueOriginal()
            {
                if (snapshot.DirectTexturesByIndex?.ContainsKey(texRef.TextureIndex) == true)
                {
                    upgrades!.Add(new ColdTextureRequest(texRef.TextureIndex, texRef.AssetUniqueId, 0,
                        texRef.PreserveAlpha, texRef.IsNormalMap, isBaseMap, isMaskMap, NormalDescriptor: texRef.NormalDescriptor));
                    return;
                }
                QueueColdTextureMiss(texRef, isBaseMap, isMaskMap, coldMissesByDiskPath, coldMissDiskOrder, coldMissesNoDisk,
                    upgrades, onTextureTerminalFailed);
            }
        }
    }

    private bool TryDecodeWarmOrDirectTexture(
        Scene3DPreviewSnapshot snapshot,
        Scene3DTextureRef texRef,
        bool preserveRawAlpha,
        List<PendingTextureBatchItem> pendingBatch,
        List<(int TextureIndex, ShaderPreviewTexture Texture)>? pendingHighPrecisionBatch)
    {
        Texture2D? directTex = null;
        bool hasDirect = snapshot.DirectTexturesByIndex != null
            && snapshot.DirectTexturesByIndex.TryGetValue(texRef.TextureIndex, out directTex)
            && directTex != null;
        bool bypassThumbnail = hasDirect && RequiresHighPrecisionDecode(directTex!.m_TextureFormat);

        bool isObjectSpaceNormal = texRef.IsNormalMap && texRef.NormalDescriptor?.Space == NormalMapSpace.ObjectSpace;
        bool isTangentNormal = texRef.IsNormalMap && !isObjectSpaceNormal;
        var effectiveFormat = directTex?.m_TextureFormat ?? texRef.NormalDescriptor?.SourceFormat;
        bool isPixelHeuristicFormat = isTangentNormal && effectiveFormat is { } fmt
            && (fmt is TextureFormat.DXT5 or TextureFormat.DXT5Crunched
                || NormalMapReconstruction.IsAstcFormat(fmt));
        bool canUseCachedThumbnail = !bypassThumbnail
            && texRef.NormalDescriptor?.Encoding != NormalMapEncoding.Bc5SignedRg
            && !(isPixelHeuristicFormat && !(texRef.NormalDescriptor?.IsEncodingVerifiedFromPixels ?? false));
        if (_host.AssetsManager.LazyLoading && canUseCachedThumbnail && !string.IsNullOrWhiteSpace(texRef.AssetUniqueId))
        {
            try
            {
                using var cachedThumb = _host.TryLoadCachedTexturePreviewThumbnailByAssetId(
                    texRef.AssetUniqueId, _host.MaxCachedPreviewTextureDimension, isTangentNormal);
                var rgba = _host.ConvertPreviewImageToRgbaBytes(cachedThumb, out var tw, out var th, texRef.PreserveAlpha, preserveRawAlpha);
                if (rgba != null)
                {
                    bool complete = cachedThumb is { Downscaled: false, SourceWidth: > 0, SourceHeight: > 0 }
                        && cachedThumb.SourceWidth == tw && cachedThumb.SourceHeight == th
                        && directTex != null && !IsDownscaled(directTex, tw, th);
                    pendingBatch.Add(new PendingTextureBatchItem(
                        texRef.TextureIndex, rgba, tw, th, texRef.PreserveAlpha, complete
                            ? Scene3DRepresentationKind.FullQuality : Scene3DRepresentationKind.ReducedMipTexture));
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                Logger.Warning($"Scene texture preview cache read failed for '{texRef.AssetUniqueId}': {ex.Message}");
            }
        }

        if (hasDirect && directTex != null)
        {
            try
            {
                if (bypassThumbnail)
                {
                    if (pendingHighPrecisionBatch == null)
                        throw new InvalidOperationException($"Texture {texRef.TextureIndex} requires a high-precision upload.");
                    if (!TryDecodeHighPrecisionTexture(directTex, out var hpTex))
                        throw new InvalidDataException($"Unable to decode {directTex.m_TextureFormat} at source precision.");
                    pendingHighPrecisionBatch.Add((texRef.TextureIndex, hpTex));
                    return true;
                }

                int maxDim = _host.MaxCachedPreviewTextureDimension;
                using var previewImg = texRef.IsNormalMap
                    ? DecodeUnpackedNormalThumbnail(directTex, maxDim, texRef.NormalDescriptor)
                    : _host.LoadTexturePreviewThumbnail(directTex, maxDim, isNormalMap: false);
                var rgba = _host.ConvertPreviewImageToRgbaBytes(previewImg, out var tw, out var th, texRef.PreserveAlpha, preserveRawAlpha);
                if (rgba != null)
                {
                    var kind = IsDownscaled(directTex, tw, th)
                        ? Scene3DRepresentationKind.ReducedMipTexture
                        : Scene3DRepresentationKind.FullQuality;
                    pendingBatch.Add(new PendingTextureBatchItem(
                        texRef.TextureIndex, rgba, tw, th, texRef.PreserveAlpha, kind));
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                Logger.Warning($"Scene texture decode failed for '{texRef.AssetUniqueId}': {ex.Message}");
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
        List<ColdTextureRequest> coldMissesNoDisk,
        List<ColdTextureRequest>? upgrades,
        Action<int> onTextureTerminalFailed)
    {
        string? sfName = null;
        long pathId = 0;
        string? diskPath = null;

        string? activeSourcePath = _host.Scene3DPreview.ActiveSourcePath;
        var handle = _host.AssetsManager.ProjectIndex.GetHandle(texRef.AssetUniqueId);
        if (handle != null)
        {
            sfName = handle.SerializedFileName;
            pathId = handle.PathID;
            diskPath = _host.ResolveLazyHandleSourcePath(handle)
                ?? (!string.IsNullOrWhiteSpace(sfName) ? ResolveScopedDiskPath(sfName, activeSourcePath) : null);
        }
        else if (SceneSnapshotBuilder.TryParseSceneAssetUniqueId(texRef.AssetUniqueId, out var parsedSf, out var parsedPid))
        {
            sfName = parsedSf;
            pathId = parsedPid;
            diskPath = ResolveScopedDiskPath(parsedSf, activeSourcePath);
        }

        if (string.IsNullOrWhiteSpace(sfName) || pathId == 0)
        {
            onTextureTerminalFailed?.Invoke(texRef.TextureIndex);
            return;
        }

        bool hasDisk = !string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath);
        var request = new ColdTextureRequest(
            texRef.TextureIndex, sfName, pathId, texRef.PreserveAlpha, texRef.IsNormalMap, isBaseMap, isMaskMap,
            hasDisk ? diskPath! : string.Empty,
            texRef.NormalDescriptor);
        if (upgrades != null)
        {
            upgrades.Add(request);
        }
        else if (hasDisk)
        {
            if (!coldMissesByDiskPath.TryGetValue(diskPath!, out var list))
            {
                list = new List<ColdTextureRequest>(4);
                coldMissesByDiskPath[diskPath!] = list;
                coldMissDiskOrder.Add(diskPath!);
            }
            list.Add(request);
        }
        else
        {
            coldMissesNoDisk.Add(request);
        }
    }

    private string? ResolveScopedDiskPath(string serializedFileName, string? activeSourcePath)
    {
        if (!string.IsNullOrWhiteSpace(activeSourcePath)
            && UnityPlayerScope.GetDataDirectory(activeSourcePath) != null)
        {
            if (_host.AssetsManager.ProjectIndex.Arena.TryGetSourcePath(serializedFileName, activeSourcePath, null, out var scoped)
                && File.Exists(scoped))
            {
                return scoped;
            }

            string? fallback = _host.ResolveDiskPath(serializedFileName);
            return !string.IsNullOrWhiteSpace(fallback) && UnityPlayerScope.IsSamePlayer(activeSourcePath, fallback)
                ? fallback
                : null;
        }

        return _host.ResolveDiskPath(serializedFileName);
    }

    private void StreamColdBundleTexturesPass(
        List<string> coldMissDiskOrder,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        Func<bool> shouldCancel,
        CancellationToken cancellationToken,
        List<PendingTextureBatchItem> pendingBatch,
        List<(int TextureIndex, ShaderPreviewTexture Texture)>? pendingHighPrecisionBatch,
        Action<bool> flushBatch,
        ref int loadedTexCount,
        List<ColdTextureRequest>? pendingFullResUpgrades,
        Action<int>? onTextureTerminalFailed)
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
                if (scope == null)
                {
                    if (onTextureTerminalFailed != null)
                    {
                        for (int i = 0; i < items.Count; i++) onTextureTerminalFailed(items[i].TexIndex);
                    }
                    continue;
                }

                for (int i = 0; i < items.Count; i++)
                {
                    if (shouldCancel() || cancellationToken.IsCancellationRequested) return;
                    var item = items[i];
                    try
                    {
                        var tex = scope.MaterializeObject<Texture2D>(item.SfName, item.PathId, cacheInSerializedFile: false);
                        if (tex != null && TryConvertDecodedTexture(
                                tex, item, _host.MaxCachedPreviewTextureDimension, pendingBatch, pendingHighPrecisionBatch, out bool wasDownscaled, isFullResUpgradePass: false))
                        {
                            loadedTexCount++;
                            if (wasDownscaled) pendingFullResUpgrades?.Add(item);
                            flushBatch(false);
                        }
                        else
                        {
                            onTextureTerminalFailed?.Invoke(item.TexIndex);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        onTextureTerminalFailed?.Invoke(item.TexIndex);
                    }
                }
            }
        }
    }

    private void ProcessNonDiskTexturesPass(
        List<ColdTextureRequest> coldMissesNoDisk,
        Func<bool> shouldCancel,
        CancellationToken cancellationToken,
        List<PendingTextureBatchItem> pendingBatch,
        List<(int TextureIndex, ShaderPreviewTexture Texture)>? pendingHighPrecisionBatch,
        Action<bool> flushBatch,
        ref int loadedTexCount,
        List<ColdTextureRequest>? pendingFullResUpgrades,
        Action<int>? onTextureTerminalFailed)
    {
        for (int i = 0; i < coldMissesNoDisk.Count; i++)
        {
            if (shouldCancel() || cancellationToken.IsCancellationRequested) return;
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

                    if (tex != null && TryConvertDecodedTexture(
                            tex, item, _host.MaxCachedPreviewTextureDimension, pendingBatch, pendingHighPrecisionBatch, out bool wasDownscaled, isFullResUpgradePass: false))
                    {
                        loadedTexCount++;
                        if (wasDownscaled) pendingFullResUpgrades?.Add(item);
                        flushBatch(false);
                    }
                    else
                    {
                        onTextureTerminalFailed?.Invoke(item.TexIndex);
                    }
                }
                else
                {
                    onTextureTerminalFailed?.Invoke(item.TexIndex);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                onTextureTerminalFailed?.Invoke(item.TexIndex);
            }
        }
    }

    private void StreamProgressiveFullResolutionUpgradesPass(
        Scene3DPreviewSnapshot snapshot,
        List<ColdTextureRequest> upgrades,
        Func<bool> shouldCancel,
        CancellationToken cancellationToken,
        List<PendingTextureBatchItem> pendingBatch,
        List<(int TextureIndex, ShaderPreviewTexture Texture)>? pendingHighPrecisionBatch,
        Action<bool> flushBatch,
        Action<int>? onTextureTerminalFailed)
    {
        var byDiskPath = new Dictionary<string, List<ColdTextureRequest>>(StringComparer.OrdinalIgnoreCase);
        var diskOrder = new List<string>();
        var noDisk = new List<ColdTextureRequest>();

        for (int i = 0; i < upgrades.Count; i++)
        {
            var req = upgrades[i];
            if (!string.IsNullOrEmpty(req.DiskPath))
            {
                if (!byDiskPath.TryGetValue(req.DiskPath, out var list))
                {
                    list = new List<ColdTextureRequest>(4);
                    byDiskPath[req.DiskPath] = list;
                    diskOrder.Add(req.DiskPath);
                }
                list.Add(req);
            }
            else
            {
                noDisk.Add(req);
            }
        }

        for (int g = 0; g < diskOrder.Count; g++)
        {
            if (shouldCancel() || cancellationToken.IsCancellationRequested) return;
            string diskPath = diskOrder[g];
            var items = byDiskPath[diskPath];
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
                if (scope == null)
                {
                    if (onTextureTerminalFailed != null)
                    {
                        for (int i = 0; i < items.Count; i++) onTextureTerminalFailed(items[i].TexIndex);
                    }
                    continue;
                }
                for (int i = 0; i < items.Count; i++)
                {
                    if (shouldCancel() || cancellationToken.IsCancellationRequested) return;
                    var item = items[i];
                    try
                    {
                        var tex = scope.MaterializeObject<Texture2D>(item.SfName, item.PathId, cacheInSerializedFile: false);
                        if (tex == null)
                        {
                            onTextureTerminalFailed?.Invoke(item.TexIndex);
                            continue;
                        }
                        int fullDim = Math.Max(tex.m_Width, tex.m_Height);
                        if (TryConvertDecodedTexture(tex, item, fullDim, pendingBatch, pendingHighPrecisionBatch, out _, isFullResUpgradePass: true))
                        {
                            flushBatch(true);
                        }
                        else
                        {
                            onTextureTerminalFailed?.Invoke(item.TexIndex);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Full-resolution texture upgrade failed for '{item.SfName}#{item.PathId}': {ex.Message}");
                        onTextureTerminalFailed?.Invoke(item.TexIndex);
                    }
                }
            }
        }

        for (int i = 0; i < noDisk.Count; i++)
        {
            if (shouldCancel() || cancellationToken.IsCancellationRequested) return;
            var item = noDisk[i];
            try
            {
                if (snapshot.DirectTexturesByIndex != null && snapshot.DirectTexturesByIndex.TryGetValue(item.TexIndex, out var direct))
                {
                    if (TryConvertDecodedTexture(direct, item, Math.Max(direct.m_Width, direct.m_Height),
                        pendingBatch, pendingHighPrecisionBatch, out _, isFullResUpgradePass: true))
                    {
                        flushBatch(true);
                    }
                    else
                    {
                        onTextureTerminalFailed?.Invoke(item.TexIndex);
                    }
                }
                else if (_host.AssetsManager.TryFindSerializedFile(item.SfName, null, out var sf) && sf != null)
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

                    if (tex == null)
                    {
                        onTextureTerminalFailed?.Invoke(item.TexIndex);
                        continue;
                    }
                    int fullDim = Math.Max(tex.m_Width, tex.m_Height);
                    if (TryConvertDecodedTexture(tex, item, fullDim, pendingBatch, pendingHighPrecisionBatch, out _, isFullResUpgradePass: true))
                    {
                        flushBatch(true);
                    }
                    else
                    {
                        onTextureTerminalFailed?.Invoke(item.TexIndex);
                    }
                }
                else
                {
                    onTextureTerminalFailed?.Invoke(item.TexIndex);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Full-resolution texture upgrade failed for '{item.SfName}#{item.PathId}': {ex.Message}");
                onTextureTerminalFailed?.Invoke(item.TexIndex);
            }
        }
    }

    private static bool IsDownscaled(Texture2D tex, int decodedWidth, int decodedHeight) =>
        (tex.m_Width > 0 && decodedWidth < tex.m_Width)
        || (tex.m_Height > 0 && decodedHeight < tex.m_Height);

    internal static bool TryDecodeHighPrecisionTexture(Texture2D tex, out ShaderPreviewTexture texture)
    {
        try
        {
            var (filterMode, wrapU, wrapV, wrapW, aniso, mipBias) =
                Shaders.Textures.ShaderTextureDecoder.ClampTextureSettings(tex.m_TextureSettings);

            if (tex.m_TextureFormat == TextureFormat.BC6H && tex.m_Width > 0 && tex.m_Height > 0)
            {
                byte[] raw = tex.image_data.GetData();
                int mip0Bytes = checked(((tex.m_Width + 3) / 4) * ((tex.m_Height + 3) / 4) * 16);
                if (raw.Length >= mip0Bytes)
                {
                    byte[] rgba16 = new byte[checked(tex.m_Width * tex.m_Height * 8)];
                    Shaders.Textures.ShaderTextureFallbackDecoder.DecodeBc6hToRgba16Float(
                        raw.AsSpan(0, mip0Bytes), tex.m_Width, tex.m_Height, rgba16, isSigned: false);
                    texture = new ShaderPreviewTexture(
                        tex.m_Width,
                        tex.m_Height,
                        MipCount: 1,
                        PreviewTextureFormat.Rgba16Float,
                        BytesPerBlock: 8,
                        BlockCompressed: false,
                        Pixels: rgba16,
                        Filter: filterMode,
                        Wrap: wrapU,
                        Anisotropy: aniso,
                        MipBias: mipBias,
                        Srgb: false,
                        WrapV: wrapV,
                        WrapW: wrapW);
                    return true;
                }
            }

            if (Shaders.Textures.ShaderTextureFallbackDecoder.TryReadHighPrecisionFallback(
                    tex,
                    mips: 1,
                    faces: 1,
                    ShaderPreviewTextureDimension.Texture2D,
                    filterMode,
                    wrapU,
                    wrapV,
                    wrapW,
                    aniso,
                    mipBias,
                    assetCacheKey: null,
                    out var fallback)
                && fallback != null
                && PreviewTextureFormatInfo.IsUncompressedHighPrecisionFormat(fallback.Format))
            {
                texture = fallback;
                return true;
            }

            var decoded = Shaders.Textures.ShaderTextureDecoder.ReadTexture(
                tex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false);
            if (PreviewTextureFormatInfo.IsUncompressedHighPrecisionFormat(decoded.Format))
            {
                texture = decoded;
                return true;
            }
        }
        catch
        {
        }

        texture = null!;
        return false;
    }

    private bool TryConvertDecodedTexture(
        Texture2D tex,
        ColdTextureRequest item,
        int maxDimension,
        List<PendingTextureBatchItem> pendingBatch,
        List<(int TextureIndex, ShaderPreviewTexture Texture)>? pendingHighPrecisionBatch,
        out bool wasDownscaled,
        bool isFullResUpgradePass)
    {
        if (RequiresHighPrecisionDecode(tex.m_TextureFormat))
        {
            if (pendingHighPrecisionBatch == null)
                throw new InvalidOperationException($"Texture {item.TexIndex} requires a high-precision upload.");
            if (!TryDecodeHighPrecisionTexture(tex, out var hpTex))
            {
                wasDownscaled = false;
                return false;
            }
            pendingHighPrecisionBatch.Add((item.TexIndex, hpTex));
            wasDownscaled = false;
            return true;
        }
        using var previewImg = isFullResUpgradePass
            ? DecodeOriginal(tex, item)
            : item.IsNormalMap
                ? DecodeUnpackedNormalThumbnail(tex, maxDimension, item.NormalDescriptor)
                : _host.LoadTexturePreviewThumbnail(tex, maxDimension, isNormalMap: false);
        var rgba = _host.ConvertPreviewImageToRgbaBytes(
            previewImg, out var tw, out var th, item.PreserveAlpha,
            preserveRawAlpha: item.PreserveAlpha || item.IsBaseMap || item.IsMaskMap);
        if (rgba == null)
        {
            wasDownscaled = false;
            return false;
        }
        wasDownscaled = IsDownscaled(tex, tw, th);
        if (isFullResUpgradePass && (tw != tex.m_Width || th != tex.m_Height)) return false;
        var kind = wasDownscaled
            ? Scene3DRepresentationKind.ReducedMipTexture
            : Scene3DRepresentationKind.FullQuality;
        pendingBatch.Add(new PendingTextureBatchItem(item.TexIndex, rgba, tw, th, item.PreserveAlpha, kind));
        return true;
    }

    private static TexturePreviewImageResult? DecodeOriginal(Texture2D tex, ColdTextureRequest item)
    {
        if (item.IsNormalMap && item.NormalDescriptor != null)
            return DecodeNormalSource(tex, Math.Max(tex.m_Width, tex.m_Height), item.NormalDescriptor);

        var image = ProjectPreviewCache.DecodeTexturePreviewBitmap(tex, item.IsNormalMap);
        return image == null ? null : new TexturePreviewImageResult(image, false, false, tex.m_Width, tex.m_Height);
    }

    private TexturePreviewImageResult? DecodeUnpackedNormalThumbnail(
        Texture2D tex,
        int maxDimension,
        NormalMapDescriptor? descriptor)
    {
        if (descriptor?.Space == NormalMapSpace.ObjectSpace)
        {
            var objectSpaceRaw = tex.ConvertToImage(flip: true, unpackNormalMap: false);
            return objectSpaceRaw != null ? ResizeNormalThumbnail(objectSpaceRaw, maxDimension) : null;
        }

        if (descriptor == null)
        {
            return _host.LoadTexturePreviewThumbnail(tex, maxDimension, isNormalMap: true);
        }

        bool isPixelHeuristicFormat = tex.m_TextureFormat is TextureFormat.DXT5 or TextureFormat.DXT5Crunched
            || NormalMapReconstruction.IsAstcFormat(tex.m_TextureFormat);
        bool canCacheViaHost = maxDimension <= _host.MaxCachedPreviewTextureDimension
            && descriptor.Encoding != NormalMapEncoding.Bc5SignedRg
            && !(isPixelHeuristicFormat && !descriptor.IsEncodingVerifiedFromPixels);
        if (canCacheViaHost)
        {
            return _host.LoadTexturePreviewThumbnail(tex, maxDimension, isNormalMap: true);
        }

        return DecodeNormalSource(tex, maxDimension, descriptor);
    }

    private static TexturePreviewImageResult? DecodeNormalSource(Texture2D tex, int maxDimension, NormalMapDescriptor descriptor)
    {
        var raw = tex.ConvertToImage(flip: true, unpackNormalMap: false);
        if (raw == null)
        {
            return null;
        }

        if (descriptor.Space == NormalMapSpace.ObjectSpace) return ResizeNormalThumbnail(raw, maxDimension);
        var effectiveDescriptor = descriptor with
        {
            Scale = 1f,
            VerticalOrientation = NormalMapVerticalOrientation.OpenGLPositiveY,
            SourceFormat = tex.m_TextureFormat
        };
        Texture2DConverter.UnpackNormalMapBgra32(raw.GetPixelSpan(), effectiveDescriptor, forceUnpack: true);

        return ResizeNormalThumbnail(raw, maxDimension);
    }

    private static TexturePreviewImageResult ResizeNormalThumbnail(SkiaSharp.SKBitmap raw, int maxDimension)
    {
        int sourceWidth = raw.Width;
        int sourceHeight = raw.Height;
        bool downscaled = false;
        if (maxDimension > 0)
        {
            int maxSide = Math.Max(raw.Width, raw.Height);
            if (maxSide > maxDimension)
            {
                float scale = maxDimension / (float)maxSide;
                int width = Math.Max(1, (int)Math.Round(raw.Width * scale));
                int height = Math.Max(1, (int)Math.Round(raw.Height * scale));
                var resizedInfo = new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Unpremul);
                var resized = raw.Resize(resizedInfo, new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear, SkiaSharp.SKMipmapMode.Linear));
                if (resized != null)
                {
                    raw.Dispose();
                    raw = resized;
                    downscaled = true;
                }
            }
        }

        return new TexturePreviewImageResult(raw, fromCache: false, downscaled: downscaled, sourceWidth: sourceWidth, sourceHeight: sourceHeight);
    }
}
