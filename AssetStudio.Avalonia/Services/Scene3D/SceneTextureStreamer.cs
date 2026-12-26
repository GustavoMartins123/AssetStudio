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
        bool IsMaskMap,
        string DiskPath = "",
        NormalMapDescriptor? NormalDescriptor = null);

    private readonly record struct PendingTextureBatchItem(
        int TextureIndex,
        byte[] Rgba,
        int Width,
        int Height,
        bool PreserveAlpha,
        Scene3DRepresentationKind RepresentationKind,
        bool IsFullResUpgradePass = false);

    public int StreamSnapshotTexturesToGpu(
        Scene3DPreviewSnapshot snapshot,
        Func<bool> shouldCancel,
        Action<int, int>? onProgress = null,
        bool forceGlUpload = false,
        Func<int, bool>? textureIndexFilter = null,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>>? onTextureBatch = null,
        CancellationToken cancellationToken = default,
        Func<Scene3DTextureRef, GpuResidencySignals>? residencySignalSelector = null,
        bool enableProgressiveFullResUpgrade = false,
        Func<Scene3DTextureRef, bool>? fullResUpgradeFilter = null,
        Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha, Scene3DRepresentationKind RepresentationKind)>>? onTextureBatchWithKind = null,
        Action<int>? onTextureCompleted = null,
        Action<int>? onTextureFullResCompleted = null,
        Action<int>? onTextureTerminalFailed = null,
        Func<bool>? shouldReprioritize = null,
        Action<int>? onTextureFullResDeferred = null,
        Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>>? onHighPrecisionTextureBatch = null)
    {
        if (snapshot == null || snapshot.UniqueTextures.Count == 0 || !_host.IsViewportAvailable)
        {
            return 0;
        }

        int totalTextures = snapshot.UniqueTextures.Count;
        var (baseMapTextureIndices, maskTextureIndices, prioritizedTextures, signalsByTextureIndex) =
            BuildPrioritizedTextureList(snapshot, textureIndexFilter, residencySignalSelector);
        var pendingBatch = new List<PendingTextureBatchItem>(24);
        var pendingHighPrecisionBatch = (onHighPrecisionTextureBatch != null
            || (onTextureBatch == null && onTextureBatchWithKind == null && _host.SupportsHighPrecisionTextureBatch))
            ? new List<(int TextureIndex, ShaderPreviewTexture Texture)>(8)
            : null;
        var coldMissesByDiskPath = new Dictionary<string, List<ColdTextureRequest>>(StringComparer.OrdinalIgnoreCase);
        var coldMissDiskOrder = new List<string>(32);
        var coldMissesNoDisk = new List<ColdTextureRequest>();
        var pendingFullResUpgrades = enableProgressiveFullResUpgrade ? new List<ColdTextureRequest>() : null;
        var pendingFullResUpgradeIndices = enableProgressiveFullResUpgrade ? new HashSet<int>() : null;
        int loadedTexCount = 0;

        bool ShouldStopLoop() =>
            shouldCancel()
            || cancellationToken.IsCancellationRequested
            || (shouldReprioritize != null && shouldReprioritize());

        void NotifyBatchDelivered(IReadOnlyList<PendingTextureBatchItem> delivered)
        {
            for (int i = 0; i < delivered.Count; i++)
            {
                var item = delivered[i];
                if (item.IsFullResUpgradePass)
                {
                    onTextureFullResCompleted?.Invoke(item.TextureIndex);
                }
                else
                {
                    onTextureCompleted?.Invoke(item.TextureIndex);
                    if (item.RepresentationKind == Scene3DRepresentationKind.FullQuality)
                    {
                        onTextureFullResCompleted?.Invoke(item.TextureIndex);
                    }
                    else if (pendingFullResUpgradeIndices == null || !pendingFullResUpgradeIndices.Contains(item.TextureIndex))
                    {
                        onTextureFullResDeferred?.Invoke(item.TextureIndex);
                    }
                }
            }
        }

        void FlushHighPrecisionBatch()
        {
            if (pendingHighPrecisionBatch is not { Count: > 0 })
            {
                return;
            }
            var hpCopy = pendingHighPrecisionBatch.ToArray();
            pendingHighPrecisionBatch.Clear();
            if (onHighPrecisionTextureBatch != null)
            {
                onHighPrecisionTextureBatch(hpCopy);
            }
            else if (_host.SupportsHighPrecisionTextureBatch)
            {
                _host.ApplyScene3DHighPrecisionTextureBatch(snapshot, hpCopy, forceGlUpload);
            }
            for (int i = 0; i < hpCopy.Length; i++)
            {
                onTextureCompleted?.Invoke(hpCopy[i].TextureIndex);
                onTextureFullResCompleted?.Invoke(hpCopy[i].TextureIndex);
            }
        }

        void FlushBatch(bool force, bool allowDuringReprioritize = false)
        {
            if (pendingHighPrecisionBatch is { Count: > 0 } && (force || pendingHighPrecisionBatch.Count >= 16))
            {
                FlushHighPrecisionBatch();
            }
            if (pendingBatch.Count == 0 || (!force && pendingBatch.Count < 16))
            {
                return;
            }

            if (!allowDuringReprioritize)
            {
                WaitForTextureBackpressure(ShouldStopLoop, cancellationToken);
            }
            if (shouldCancel() || (!allowDuringReprioritize && (cancellationToken.IsCancellationRequested || (shouldReprioritize != null && shouldReprioritize()))))
            {
                return;
            }

            var count = pendingBatch.Count;
            var deliveredItems = pendingBatch.ToArray();
            if (onTextureBatchWithKind != null)
            {
                var typedBatch = new (int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha, Scene3DRepresentationKind RepresentationKind)[count];
                for (int b = 0; b < count; b++)
                {
                    var e = deliveredItems[b];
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
                    var e = deliveredItems[b];
                    batchCopy[b] = (e.TextureIndex, e.Rgba, e.Width, e.Height, e.PreserveAlpha);
                }
                pendingBatch.Clear();
                if (onTextureBatch != null)
                    onTextureBatch(batchCopy);
                else
                    _host.ApplyScene3DTextureBatch(snapshot, batchCopy, forceGlUpload);
            }

            NotifyBatchDelivered(deliveredItems);
            onProgress?.Invoke(loadedTexCount, totalTextures);
        }

        ProcessWarmAndInMemoryTexturesPass(
            snapshot, prioritizedTextures, baseMapTextureIndices, maskTextureIndices,
            ShouldStopLoop, cancellationToken, pendingBatch, pendingHighPrecisionBatch, coldMissesByDiskPath, coldMissDiskOrder, coldMissesNoDisk,
            f => FlushBatch(f), ref loadedTexCount, onTextureTerminalFailed);
        if (ShouldStopLoop())
        {
            if (shouldReprioritize != null && shouldReprioritize() && !shouldCancel())
            {
                FlushBatch(force: true, allowDuringReprioritize: true);
            }
            return loadedTexCount;
        }

        FlushBatch(force: true);

        PrioritizeDiskBundles(coldMissDiskOrder, coldMissesByDiskPath, signalsByTextureIndex);
        StreamColdBundleTexturesPass(
            snapshot, coldMissDiskOrder, coldMissesByDiskPath, ShouldStopLoop, cancellationToken, pendingBatch, pendingHighPrecisionBatch, f => FlushBatch(f), ref loadedTexCount,
            pendingFullResUpgrades, pendingFullResUpgradeIndices, fullResUpgradeFilter, onTextureTerminalFailed);
        if (ShouldStopLoop())
        {
            if (shouldReprioritize != null && shouldReprioritize() && !shouldCancel())
            {
                FlushBatch(force: true, allowDuringReprioritize: true);
            }
            return loadedTexCount;
        }

        ProcessNonDiskTexturesPass(
            snapshot, coldMissesNoDisk, ShouldStopLoop, cancellationToken, pendingBatch, pendingHighPrecisionBatch, f => FlushBatch(f), ref loadedTexCount,
            pendingFullResUpgrades, pendingFullResUpgradeIndices, fullResUpgradeFilter, onTextureTerminalFailed);

        FlushBatch(
            force: true,
            allowDuringReprioritize: shouldReprioritize != null && shouldReprioritize() && !shouldCancel());

        if (pendingFullResUpgrades is { Count: > 0 } && !ShouldStopLoop())
        {
            StreamProgressiveFullResolutionUpgradesPass(
                pendingFullResUpgrades, signalsByTextureIndex, ShouldStopLoop, cancellationToken, pendingBatch, pendingHighPrecisionBatch, f => FlushBatch(f), onTextureTerminalFailed);
            FlushBatch(force: true, allowDuringReprioritize: shouldReprioritize != null && shouldReprioritize() && !shouldCancel());
        }

        if (!shouldCancel())
        {
            FlushHighPrecisionBatch();
        }

        if (_host.AssetsManager.LazyLoading && !ShouldStopLoop())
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
            maxWaitMs: Timeout.Infinite);
    }

    private static Vector3 ResolveFocusCenter(Scene3DPreviewSnapshot snapshot)
    {
        var min = snapshot.FocusBoundsMin;
        var max = snapshot.FocusBoundsMax;
        if (min == max)
        {
            min = snapshot.BoundsMin;
            max = snapshot.BoundsMax;
        }
        return (min + max) * 0.5f;
    }

    private static (
        HashSet<int> BaseMaps,
        HashSet<int> MaskMaps,
        List<Scene3DTextureRef> Prioritized,
        Dictionary<int, GpuResidencySignals> SignalsByIndex) BuildPrioritizedTextureList(
        Scene3DPreviewSnapshot snapshot,
        Func<int, bool>? textureIndexFilter,
        Func<Scene3DTextureRef, GpuResidencySignals>? residencySignalSelector)
    {
        var baseMapTextureIndices = new HashSet<int>();
        var maskTextureIndices = new HashSet<int>();
        var derivedSignals = new Dictionary<int, GpuResidencySignals>();
        var focusCenter = ResolveFocusCenter(snapshot);

        static void AccumulateTextureSignal(
            Dictionary<int, GpuResidencySignals> signalsMap,
            int texIndex,
            bool isVisible,
            bool isNeededNextFrame,
            float distSq)
        {
            if (texIndex < 0)
            {
                return;
            }

            if (!signalsMap.TryGetValue(texIndex, out var existing))
            {
                signalsMap[texIndex] = new GpuResidencySignals(
                    IsCurrentlyVisible: isVisible,
                    IsUsedBySelectedObject: false,
                    IsNeededForNextFrame: isNeededNextFrame,
                    ActiveOperationCount: 0,
                    CameraDistanceSq: distSq);
                return;
            }

            signalsMap[texIndex] = existing with
            {
                IsCurrentlyVisible = existing.IsCurrentlyVisible || isVisible,
                IsNeededForNextFrame = existing.IsNeededForNextFrame || isNeededNextFrame,
                CameraDistanceSq = MathF.Min(existing.CameraDistanceSq, distSq)
            };
        }

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var renderItem = snapshot.Items[i];
            if (renderItem == null) continue;
            bool isVisible = renderItem.IsActive && !renderItem.IsCollider;
            var itemCenter = (renderItem.WorldMin + renderItem.WorldMax) * 0.5f;
            float distSq = Vector3.DistanceSquared(focusCenter, itemCenter);
            if (!float.IsFinite(distSq))
            {
                distSq = float.PositiveInfinity;
            }

            if (renderItem.TextureIndex >= 0)
            {
                baseMapTextureIndices.Add(renderItem.TextureIndex);
                AccumulateTextureSignal(derivedSignals, renderItem.TextureIndex, isVisible, isNeededNextFrame: isVisible, distSq);
            }
            if (renderItem.NormalTextureIndex >= 0)
            {
                AccumulateTextureSignal(derivedSignals, renderItem.NormalTextureIndex, isVisible, isNeededNextFrame: false, distSq);
            }
            if (renderItem.MaskTextureIndex >= 0)
            {
                maskTextureIndices.Add(renderItem.MaskTextureIndex);
                AccumulateTextureSignal(derivedSignals, renderItem.MaskTextureIndex, isVisible, isNeededNextFrame: false, distSq);
            }
            if (renderItem.EmissionTextureIndex >= 0)
            {
                AccumulateTextureSignal(derivedSignals, renderItem.EmissionTextureIndex, isVisible, isNeededNextFrame: false, distSq);
            }
            if (renderItem.DetailAlbedoTextureIndex >= 0)
            {
                AccumulateTextureSignal(derivedSignals, renderItem.DetailAlbedoTextureIndex, isVisible, isNeededNextFrame: false, distSq);
            }
            if (renderItem.DetailNormalTextureIndex >= 0)
            {
                AccumulateTextureSignal(derivedSignals, renderItem.DetailNormalTextureIndex, isVisible, isNeededNextFrame: false, distSq);
            }
            if (renderItem.HeightTextureIndex >= 0)
            {
                AccumulateTextureSignal(derivedSignals, renderItem.HeightTextureIndex, isVisible, isNeededNextFrame: false, distSq);
            }
            if (renderItem.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps)
                {
                    (map.Srgb ? baseMapTextureIndices : maskTextureIndices).Add(map.TextureIndex);
                    AccumulateTextureSignal(derivedSignals, map.TextureIndex, isVisible, isNeededNextFrame: map.Srgb && isVisible, distSq);
                }
            }
        }

        int totalTextures = snapshot.UniqueTextures.Count;
        var filtered = new List<Scene3DTextureRef>(totalTextures);
        var signalsByIndex = new Dictionary<int, GpuResidencySignals>(totalTextures);
        for (int i = 0; i < totalTextures; i++)
        {
            var texRef = snapshot.UniqueTextures[i];
            if (textureIndexFilter != null && !textureIndexFilter(texRef.TextureIndex))
            {
                continue;
            }

            filtered.Add(texRef);
            signalsByIndex[texRef.TextureIndex] = residencySignalSelector != null
                ? residencySignalSelector(texRef)
                : (derivedSignals.TryGetValue(texRef.TextureIndex, out var derived) ? derived : default);
        }

        var prioritized = GpuResidencyManager.GetPrioritizedStreamingOrder(
            filtered,
            texRef => signalsByIndex.TryGetValue(texRef.TextureIndex, out var sig) ? sig : default);

        return (baseMapTextureIndices, maskTextureIndices, prioritized, signalsByIndex);
    }

    private static void PrioritizeDiskBundles(
        List<string> coldMissDiskOrder,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        Dictionary<int, GpuResidencySignals> signalsByTextureIndex)
    {
        if (coldMissDiskOrder.Count <= 1)
        {
            return;
        }

        var bundlePriorities = new (string DiskPath, GpuResidencySignals Signals)[coldMissDiskOrder.Count];
        for (int i = 0; i < coldMissDiskOrder.Count; i++)
        {
            string diskPath = coldMissDiskOrder[i];
            var requests = coldMissesByDiskPath[diskPath];
            var bestSignals = default(GpuResidencySignals);
            bool hasAny = false;
            for (int r = 0; r < requests.Count; r++)
            {
                if (!signalsByTextureIndex.TryGetValue(requests[r].TexIndex, out var candidate))
                {
                    continue;
                }
                if (!hasAny || GpuResidencyManager.ComparePriority(in candidate, in bestSignals) > 0)
                {
                    bestSignals = candidate;
                    hasAny = true;
                }
            }
            bundlePriorities[i] = (diskPath, bestSignals);
        }

        Array.Sort(bundlePriorities, static (left, right) =>
            GpuResidencyManager.ComparePriority(in right.Signals, in left.Signals));
        for (int i = 0; i < bundlePriorities.Length; i++)
        {
            coldMissDiskOrder[i] = bundlePriorities[i].DiskPath;
        }
    }

    internal static bool RequiresHighPrecisionDecode(TextureFormat format) =>
        HdrTextureExporter.IsHdrFormat(format)
        || format is TextureFormat.R16 or TextureFormat.RG32 or TextureFormat.RGB48 or TextureFormat.RGBA64
            or TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED;

    private void ProcessWarmAndInMemoryTexturesPass(
        Scene3DPreviewSnapshot snapshot,
        List<Scene3DTextureRef> prioritizedTextures,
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
        Action<int>? onTextureTerminalFailed)
    {
        for (int i = 0; i < prioritizedTextures.Count; i++)
        {
            if (shouldCancel() || cancellationToken.IsCancellationRequested) return;
            var texRef = prioritizedTextures[i];
            if (texRef.TerrainMeshIndex >= 0)
            {
                using var terrainAssets = new Scene3DShaderAssetSession(_host.AssetsManager, _host.ResolveDiskPath);
                var paint = terrainAssets.ReadTerrainAlbedo(
                    snapshot.UniqueMeshes[texRef.TerrainMeshIndex],
                    TerrainMeshConverter.DefaultMaxBakedTextureSize,
                    cancellationToken);
                _host.ConvertBgraToPreviewRgbaInPlace(paint.Bgra, false);
                pendingBatch.Add(new PendingTextureBatchItem(
                    texRef.TextureIndex, paint.Bgra, paint.Width, paint.Height, false, Scene3DRepresentationKind.FullQuality));
                loadedTexCount++;
                flushBatch(false);
                continue;
            }
            if (string.IsNullOrWhiteSpace(texRef.AssetUniqueId))
            {
                onTextureTerminalFailed?.Invoke(texRef.TextureIndex);
                continue;
            }

            bool isBaseMap = baseMapTextureIndices.Contains(texRef.TextureIndex);
            bool isMaskMap = maskTextureIndices.Contains(texRef.TextureIndex);
            bool preserveRawAlpha = texRef.PreserveAlpha || isBaseMap || isMaskMap;

            if (TryDecodeWarmOrDirectTexture(snapshot, texRef, preserveRawAlpha, pendingBatch, pendingHighPrecisionBatch))
            {
                loadedTexCount++;
                flushBatch(false);
                continue;
            }

            QueueColdTextureMiss(texRef, isBaseMap, isMaskMap, coldMissesByDiskPath, coldMissDiskOrder, coldMissesNoDisk, onTextureTerminalFailed);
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
        bool bypassThumbnail = hasDirect
            && pendingHighPrecisionBatch != null
            && RequiresHighPrecisionDecode(directTex!.m_TextureFormat);

        bool isObjectSpaceNormal = texRef.IsNormalMap && texRef.NormalDescriptor?.Space == NormalMapSpace.ObjectSpace;
        bool isTangentNormal = texRef.IsNormalMap && !isObjectSpaceNormal;
        var effectiveFormat = directTex?.m_TextureFormat ?? texRef.NormalDescriptor?.SourceFormat;
        bool isPixelHeuristicFormat = isTangentNormal && effectiveFormat is { } fmt
            && (fmt is TextureFormat.DXT5 or TextureFormat.DXT5Crunched
                || NormalMapReconstruction.IsAstcFormat(fmt));
        bool canUseCachedThumbnail = !bypassThumbnail
            && texRef.NormalDescriptor?.Encoding != NormalMapEncoding.Bc5SignedRg
            && !(isPixelHeuristicFormat && !(texRef.NormalDescriptor?.IsEncodingVerifiedFromPixels ?? false));
        if (_host.AssetsManager.LazyLoading && canUseCachedThumbnail)
        {
            try
            {
                using var cachedThumb = _host.TryLoadCachedTexturePreviewThumbnailByAssetId(
                    texRef.AssetUniqueId, _host.MaxCachedPreviewTextureDimension, isTangentNormal);
                var rgba = _host.ConvertPreviewImageToRgbaBytes(cachedThumb, out var tw, out var th, texRef.PreserveAlpha, preserveRawAlpha);
                if (rgba != null)
                {
                    pendingBatch.Add(new PendingTextureBatchItem(
                        texRef.TextureIndex, rgba, tw, th, texRef.PreserveAlpha, Scene3DRepresentationKind.ReducedMipTexture));
                    return true;
                }
            }
            catch
            {
            }
        }

        if (hasDirect && directTex != null)
        {
            try
            {
                if (bypassThumbnail
                    && pendingHighPrecisionBatch != null
                    && TryDecodeHighPrecisionTexture(directTex, out var hpTex))
                {
                    pendingHighPrecisionBatch.Add((texRef.TextureIndex, hpTex));
                    return true;
                }

                int maxDim = bypassThumbnail
                    ? Math.Max(directTex.m_Width, directTex.m_Height)
                    : _host.MaxCachedPreviewTextureDimension;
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
        List<ColdTextureRequest> coldMissesNoDisk,
        Action<int>? onTextureTerminalFailed)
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
            onTextureTerminalFailed?.Invoke(texRef.TextureIndex);
            return;
        }

        bool hasDisk = !string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath);
        var request = new ColdTextureRequest(
            texRef.TextureIndex, sfName, pathId, texRef.PreserveAlpha, texRef.IsNormalMap, isBaseMap, isMaskMap,
            hasDisk ? diskPath! : string.Empty,
            texRef.NormalDescriptor);
        if (hasDisk)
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

    private void StreamColdBundleTexturesPass(
        Scene3DPreviewSnapshot snapshot,
        List<string> coldMissDiskOrder,
        Dictionary<string, List<ColdTextureRequest>> coldMissesByDiskPath,
        Func<bool> shouldCancel,
        CancellationToken cancellationToken,
        List<PendingTextureBatchItem> pendingBatch,
        List<(int TextureIndex, ShaderPreviewTexture Texture)>? pendingHighPrecisionBatch,
        Action<bool> flushBatch,
        ref int loadedTexCount,
        List<ColdTextureRequest>? pendingFullResUpgrades,
        HashSet<int>? pendingFullResUpgradeIndices,
        Func<Scene3DTextureRef, bool>? fullResUpgradeFilter,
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
                            if (pendingFullResUpgrades != null
                                && wasDownscaled
                                && (fullResUpgradeFilter == null || ShouldUpgradeTexture(snapshot, item.TexIndex, fullResUpgradeFilter)))
                            {
                                pendingFullResUpgrades.Add(item);
                                pendingFullResUpgradeIndices?.Add(item.TexIndex);
                            }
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
        Scene3DPreviewSnapshot snapshot,
        List<ColdTextureRequest> coldMissesNoDisk,
        Func<bool> shouldCancel,
        CancellationToken cancellationToken,
        List<PendingTextureBatchItem> pendingBatch,
        List<(int TextureIndex, ShaderPreviewTexture Texture)>? pendingHighPrecisionBatch,
        Action<bool> flushBatch,
        ref int loadedTexCount,
        List<ColdTextureRequest>? pendingFullResUpgrades,
        HashSet<int>? pendingFullResUpgradeIndices,
        Func<Scene3DTextureRef, bool>? fullResUpgradeFilter,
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
                        if (pendingFullResUpgrades != null
                            && wasDownscaled
                            && (fullResUpgradeFilter == null || ShouldUpgradeTexture(snapshot, item.TexIndex, fullResUpgradeFilter)))
                        {
                            pendingFullResUpgrades.Add(item);
                            pendingFullResUpgradeIndices?.Add(item.TexIndex);
                        }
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
        List<ColdTextureRequest> upgrades,
        Dictionary<int, GpuResidencySignals> signalsByTextureIndex,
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
            if (!string.IsNullOrWhiteSpace(req.DiskPath) && File.Exists(req.DiskPath))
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

        PrioritizeDiskBundles(diskOrder, byDiskPath, signalsByTextureIndex);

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
                        if (fullDim <= _host.MaxCachedPreviewTextureDimension)
                        {
                            onTextureTerminalFailed?.Invoke(item.TexIndex);
                            continue;
                        }
                        if (TryConvertDecodedTexture(tex, item, fullDim, pendingBatch, pendingHighPrecisionBatch, out _, isFullResUpgradePass: true))
                        {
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

                    if (tex == null)
                    {
                        onTextureTerminalFailed?.Invoke(item.TexIndex);
                        continue;
                    }
                    int fullDim = Math.Max(tex.m_Width, tex.m_Height);
                    if (fullDim <= _host.MaxCachedPreviewTextureDimension)
                    {
                        onTextureTerminalFailed?.Invoke(item.TexIndex);
                        continue;
                    }
                    if (TryConvertDecodedTexture(tex, item, fullDim, pendingBatch, pendingHighPrecisionBatch, out _, isFullResUpgradePass: true))
                    {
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
            catch (Exception ex)
            {
                Logger.Warning($"Full-resolution texture upgrade failed for '{item.SfName}#{item.PathId}': {ex.Message}");
                onTextureTerminalFailed?.Invoke(item.TexIndex);
            }
        }
    }

    private static bool ShouldUpgradeTexture(
        Scene3DPreviewSnapshot snapshot,
        int texIndex,
        Func<Scene3DTextureRef, bool> filter)
    {
        for (int i = 0; i < snapshot.UniqueTextures.Count; i++)
        {
            var texRef = snapshot.UniqueTextures[i];
            if (texRef.TextureIndex == texIndex)
            {
                return filter(texRef);
            }
        }
        return false;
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
        bool highPrecision = RequiresHighPrecisionDecode(tex.m_TextureFormat);
        if (highPrecision
            && pendingHighPrecisionBatch != null
            && TryDecodeHighPrecisionTexture(tex, out var hpTex))
        {
            pendingHighPrecisionBatch.Add((item.TexIndex, hpTex));
            wasDownscaled = false;
            return true;
        }
        if (highPrecision)
        {
            maxDimension = Math.Max(maxDimension, Math.Max(tex.m_Width, tex.m_Height));
        }

        using var previewImg = item.IsNormalMap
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
        var kind = wasDownscaled
            ? Scene3DRepresentationKind.ReducedMipTexture
            : Scene3DRepresentationKind.FullQuality;
        pendingBatch.Add(new PendingTextureBatchItem(item.TexIndex, rgba, tw, th, item.PreserveAlpha, kind, isFullResUpgradePass));
        return true;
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

        var raw = tex.ConvertToImage(flip: true, unpackNormalMap: false);
        if (raw == null)
        {
            return null;
        }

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
