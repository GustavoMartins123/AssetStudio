#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly List<Scene3DShaderDraw> _builtinDeferredPartitionScratch = new();
        private readonly List<Scene3DShaderDraw> _hdrpDeferredPartitionScratch = new();
        private readonly List<UrpDeferredPartitionKey> _urpDeferredSeenKeysScratch = new(4);

        private void DrawDeferredOpaques(
            SceneFrameContext frame,
            BitsetReadOnlySet rendered,
            CancellationToken token,
            List<Scene3DShaderDraw>? urpDeferredOverride = null,
            List<Scene3DShaderDraw>? builtinDeferredOverride = null,
            List<Scene3DShaderDraw>? hdrpDeferredOverride = null,
            bool isMainCamera = true)
        {
            var urpList = urpDeferredOverride ?? _opaqueDeferredScratch;
            var builtinList = builtinDeferredOverride ?? _builtinDeferredScratch;
            var hdrpList = hdrpDeferredOverride ?? _hdrpDeferredScratch;
            if (isMainCamera && urpDeferredOverride == null && builtinDeferredOverride == null && hdrpDeferredOverride == null)
            {
                _lastDeferredGBufferLayout = DeferredGBufferLayout.None;
                _lastDeferredGBufferLayouts = DeferredGBufferLayouts.None;
            }
            if (urpList.Count > 0)
            {
                DrawAndResolveUrpDeferredOpaques(frame, rendered, token, urpList, isMainCamera);
            }
            if (builtinList.Count > 0)
            {
                bool firstLinear = GetMaterialByKey(builtinList[0].MaterialKey).IsLinear;
                bool mixedColorSpace = false;
                for (int i = 1; i < builtinList.Count; i++)
                {
                    if (GetMaterialByKey(builtinList[i].MaterialKey).IsLinear != firstLinear)
                    {
                        mixedColorSpace = true;
                        break;
                    }
                }

                if (!mixedColorSpace)
                {
                    DrawDeferredGBufferList(builtinList, frame, rendered, token);
                    if (isMainCamera)
                    {
                        _lastDeferredGBufferLayout = DeferredGBufferLayout.BuiltInUnorm;
                        _lastDeferredGBufferLayouts |= DeferredGBufferLayouts.BuiltInUnorm;
                    }
                    ResolveBuiltInGBuffer(frame, builtinList);
                }
                else
                {
                    var partition = _builtinDeferredPartitionScratch;
                    for (int passIdx = 0; passIdx < 2; passIdx++)
                    {
                        bool wantLinear = passIdx == 0;
                        partition.Clear();
                        for (int i = 0; i < builtinList.Count; i++)
                        {
                            var draw = builtinList[i];
                            if (GetMaterialByKey(draw.MaterialKey).IsLinear == wantLinear)
                            {
                                partition.Add(draw);
                            }
                        }
                        if (partition.Count == 0)
                        {
                            continue;
                        }
                        DrawDeferredGBufferList(partition, frame, rendered, token);
                        if (isMainCamera)
                        {
                            _lastDeferredGBufferLayout = DeferredGBufferLayout.BuiltInUnorm;
                            _lastDeferredGBufferLayouts |= DeferredGBufferLayouts.BuiltInUnorm;
                        }
                        ResolveBuiltInGBuffer(frame, partition);
                    }
                }
            }
            if (hdrpList.Count > 0)
            {
                bool firstLightLayers = GetHdrpDrawUsesLightLayers(hdrpList[0], frame);
                bool mixedLightLayers = false;
                for (int i = 1; i < hdrpList.Count; i++)
                {
                    if (GetHdrpDrawUsesLightLayers(hdrpList[i], frame) != firstLightLayers)
                    {
                        mixedLightLayers = true;
                        break;
                    }
                }

                if (!mixedLightLayers)
                {
                    bool prevSsaoReady = frame.HdrpSsaoReady;
                    frame.HdrpSsaoReady = false;
                    DrawDeferredGBufferList(hdrpList, frame, rendered, token, isHdrpDeferred: true, hdrpLightLayersOverride: firstLightLayers);
                    if (isMainCamera)
                    {
                        _lastDeferredGBufferLayout = DeferredGBufferLayout.Hdrp;
                        _lastDeferredGBufferLayouts |= DeferredGBufferLayouts.Hdrp;
                    }
                    frame.HdrpSsaoReady = prevSsaoReady;
                    if (IsHdrpSsaoActive(frame) && !frame.HdrpSsaoReady)
                    {
                        RenderHdrpSsao(frame);
                    }
                    ResolveHdrpGBuffer(frame, hdrpList, firstLightLayers);
                }
                else
                {
                    if (IsHdrpSsaoActive(frame) && !frame.HdrpSsaoReady)
                    {
                        bool prevFullPrepass = _hdrpDecalFullPrepass;
                        _hdrpDecalFullPrepass = true;
                        if (IsGpuOcclusionCullingActive(frame.Options))
                        {
                            DrawOpaqueListGpuCulled(default, hdrpList, frame, rendered, token, depthOnly: true);
                        }
                        else
                        {
                            DrawGeometryList(hdrpList, frame, rendered, token, default, depthOnly: true);
                        }
                        _hdrpDecalFullPrepass = prevFullPrepass;
                        _device.ClearBindings();
                        RenderHdrpSsao(frame);
                    }
                    var partition = _hdrpDeferredPartitionScratch;
                    for (int passIdx = 0; passIdx < 2; passIdx++)
                    {
                        bool wantLayers = passIdx == 0;
                        partition.Clear();
                        for (int i = 0; i < hdrpList.Count; i++)
                        {
                            var draw = hdrpList[i];
                            if (GetHdrpDrawUsesLightLayers(draw, frame) == wantLayers)
                            {
                                partition.Add(draw);
                            }
                        }
                        if (partition.Count == 0)
                        {
                            continue;
                        }
                        bool prevSsaoReady = frame.HdrpSsaoReady;
                        frame.HdrpSsaoReady = false;
                        DrawDeferredGBufferList(partition, frame, rendered, token, isHdrpDeferred: true, hdrpLightLayersOverride: wantLayers);
                        if (isMainCamera)
                        {
                            _lastDeferredGBufferLayout = DeferredGBufferLayout.Hdrp;
                            _lastDeferredGBufferLayouts |= DeferredGBufferLayouts.Hdrp;
                        }
                        frame.HdrpSsaoReady = prevSsaoReady;
                        if (IsHdrpSsaoActive(frame) && !frame.HdrpSsaoReady)
                        {
                            RenderHdrpSsao(frame);
                        }
                        ResolveHdrpGBuffer(frame, partition, wantLayers);
                    }
                    partition.Clear();
                }
            }
        }

        private bool GetHdrpDrawUsesLightLayers(in Scene3DShaderDraw draw, SceneFrameContext frame) =>
            (GetMaterialByKey(draw.MaterialKey).Scene.HdrpSettings ?? frame.ResolvedHdrpFrameSettings) is { LightLayers: true };

        private readonly record struct UrpDeferredPartitionKey(
            bool UsesOctNormals,
            bool NeedsFallbackIbl,
            bool HasShadowmask,
            bool WritesRenderingLayers);

        private UrpDeferredPartitionKey ClassifyUrpDeferredMaterial(SceneMaterial mat)
        {
            bool usesOct = false;
            bool writesBakedGi = false;
            var passes = mat.Passes;
            for (int i = 0; i < passes.Length; i++)
            {
                var pass = passes[i].Operation.Pass;
                if (UrpDeferredLighting.UsesOctahedralNormals(pass))
                {
                    usesOct = true;
                }
                if (UrpDeferredLighting.WritesBakedGiOrIbl(pass))
                {
                    writesBakedGi = true;
                }
            }
            return new UrpDeferredPartitionKey(
                usesOct,
                !writesBakedGi,
                mat.UrpDeferredHasShadowmask,
                mat.UrpDeferredWritesRenderingLayers);
        }

        private void DrawAndResolveUrpDeferredOpaques(
            SceneFrameContext frame,
            BitsetReadOnlySet rendered,
            CancellationToken token,
            List<Scene3DShaderDraw>? urpDeferredOverride = null,
            bool trackMainCameraLayout = false)
        {
            var urpList = urpDeferredOverride ?? _opaqueDeferredScratch;
            var firstKey = ClassifyUrpDeferredMaterial(GetMaterialByKey(urpList[0].MaterialKey));
            bool mixed = false;
            for (int i = 1; i < urpList.Count; i++)
            {
                if (ClassifyUrpDeferredMaterial(GetMaterialByKey(urpList[i].MaterialKey)) != firstKey)
                {
                    mixed = true;
                    break;
                }
            }

            if (!mixed)
            {
                DrawDeferredGBufferList(urpList, frame, rendered, token,
                    urpShadowmask: firstKey.HasShadowmask,
                    urpRenderingLayers: firstKey.WritesRenderingLayers);
                if (firstKey.WritesRenderingLayers)
                {
                    frame.UrpRenderingLayersReady = true;
                }
                DrawUrpGBufferDecals(frame, token);
                if (trackMainCameraLayout)
                {
                    _lastDeferredGBufferLayout = firstKey.UsesOctNormals
                        ? DeferredGBufferLayout.UrpOctahedral
                        : DeferredGBufferLayout.UrpRawSigned;
                    _lastDeferredGBufferLayouts |= firstKey.UsesOctNormals
                        ? DeferredGBufferLayouts.UrpOctahedral
                        : DeferredGBufferLayouts.UrpRawSigned;
                }
                ResolveUrpGBuffer(frame, firstKey.UsesOctNormals, firstKey.NeedsFallbackIbl, firstKey.HasShadowmask, firstKey.WritesRenderingLayers);
                return;
            }

            // Mixed URP deferred scenes partition by (UsesOctNormals, NeedsFallbackIbl, HasShadowmask, WritesRenderingLayers)
            // so every render pass matches its pipeline MRT attachments exactly on D3D11, Vulkan, and OpenGL.
            var seenKeys = _urpDeferredSeenKeysScratch;
            seenKeys.Clear();
            for (int i = 0; i < urpList.Count; i++)
            {
                var key = ClassifyUrpDeferredMaterial(GetMaterialByKey(urpList[i].MaterialKey));
                if (!seenKeys.Contains(key))
                {
                    seenKeys.Add(key);
                }
            }

            for (int g = 0; g < seenKeys.Count; g++)
            {
                var targetKey = seenKeys[g];
                _urpDeferredBatchScratch.Clear();
                for (int i = 0; i < urpList.Count; i++)
                {
                    var draw = urpList[i];
                    if (ClassifyUrpDeferredMaterial(GetMaterialByKey(draw.MaterialKey)) == targetKey)
                    {
                        _urpDeferredBatchScratch.Add(draw);
                    }
                }
                if (_urpDeferredBatchScratch.Count == 0)
                {
                    continue;
                }

                DrawDeferredGBufferList(_urpDeferredBatchScratch, frame, rendered, token,
                    urpShadowmask: targetKey.HasShadowmask,
                    urpRenderingLayers: targetKey.WritesRenderingLayers);
                if (targetKey.WritesRenderingLayers)
                {
                    frame.UrpRenderingLayersReady = true;
                }
                DrawUrpGBufferDecals(frame, token, includeMeshDecals: true);
                if (trackMainCameraLayout)
                {
                    _lastDeferredGBufferLayout = targetKey.UsesOctNormals
                        ? DeferredGBufferLayout.UrpOctahedral
                        : DeferredGBufferLayout.UrpRawSigned;
                    _lastDeferredGBufferLayouts |= targetKey.UsesOctNormals
                        ? DeferredGBufferLayouts.UrpOctahedral
                        : DeferredGBufferLayouts.UrpRawSigned;
                }
                ResolveUrpGBuffer(frame, targetKey.UsesOctNormals, targetKey.NeedsFallbackIbl, targetKey.HasShadowmask, targetKey.WritesRenderingLayers);
            }
            _urpDeferredBatchScratch.Clear();
        }

        private void DrawDeferredGBufferList(
            List<Scene3DShaderDraw> deferredOpaques,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token,
            bool isHdrpDeferred = false,
            bool urpShadowmask = false,
            bool urpRenderingLayers = false,
            bool? hdrpLightLayersOverride = null)
        {
            bool layers = isHdrpDeferred && (hdrpLightLayersOverride ?? GetHdrpDrawUsesLightLayers(deferredOpaques[0], frameCtx));
            EnsureGBufferTargets(frameCtx.Width, frameCtx.Height, layers, urpShadowmask, urpRenderingLayers);
            _device.ClearBindings();
            _device.ClearColor(_gbuffer0, NumericsVector4.Zero);
            _device.ClearColor(_gbuffer1, NumericsVector4.Zero);
            // Both lighting passes discard untouched pixels marked in the floating-point RT2.
            _device.ClearColor(_gbuffer2, new NumericsVector4(-2f, -2f, -2f, -2f));
            _device.ClearColor(_gbuffer3, NumericsVector4.Zero);
            if (layers)
            {
                bool isHdrp17 = ResolveHdrpGeneration(frameCtx) >= 17;
                _device.ClearColor(_hdrpLightLayerTarget, isHdrp17
                    ? new NumericsVector4(0f, 1f / 255f, 0.5f, 0.5f)
                    : new NumericsVector4(0f, 0f, 0f, 1f / 255f));
            }
            if (urpShadowmask && _urpGbuffer5.IsValid)
            {
                _device.ClearColor(_urpGbuffer5, NumericsVector4.One);
            }
            if (urpRenderingLayers && _urpRenderingLayersTexture.IsValid && !frameCtx.UrpRenderingLayersReady)
            {
                _device.ClearColor(_urpRenderingLayersTexture, new NumericsVector4(1f / 255f, 0f, 0f, 0f));
            }
            IReadOnlyList<GpuTextureHandle> extraTargets = layers
                ? _hdrpGBufferExtra
                : (urpShadowmask, urpRenderingLayers) switch
                {
                    (true, true) => _urpGBufferShadowmaskLayersExtra,
                    (true, false) => _urpGBufferShadowmaskExtra,
                    (false, true) => _urpGBufferLayersExtra,
                    _ => _gbufferExtraTargets
                };
            if (IsGpuOcclusionCullingActive(frameCtx.Options))
            {
                DrawOpaqueListGpuCulled(_gbuffer0, deferredOpaques, frameCtx, rendered, token,
                    secondary: _gbuffer1, extra: extraTargets);
            }
            else
            {
                DrawGeometryList(deferredOpaques, frameCtx, rendered, token, _gbuffer0, _gbuffer1,
                    extraTargets);
            }
        }

        private void DrawGeometryList(List<Scene3DShaderDraw> items, SceneFrameContext frameCtx, BitsetReadOnlySet rendered,
            CancellationToken token, GpuTextureHandle colorTarget, GpuTextureHandle secondary = default,
            IReadOnlyList<GpuTextureHandle>? extra = null, bool depthOnly = false)
        {
            if (items.Count == 0)
            {
                return;
            }

            if (EnsureCbRingBuffer())
            {
                DrawGeometryListRingBuffered(items, frameCtx, rendered, token, colorTarget, secondary, extra, depthOnly);
                return;
            }

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            var span = CollectionsMarshal.AsSpan(items);

            for (int i = 0; i < span.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[i];
                if (depthOnly && item.IsFallbackPbr) continue;
                var material = GetMaterialByKey(item.MaterialKey);
                if (depthOnly && !ShouldDrawHdrpDepthPrepassItem(in item, material, frameCtx)) continue;
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);

                if (allowInstancing)
                {
                    if (depthOnly)
                    {
                        if (material.HdrpDepthPass?.InstancedPass is { MaxBatchInstances: >= 2 } instDepthPass)
                        {
                            int batchCount = 1;
                            while (i + batchCount < span.Length
                                && batchCount < instDepthPass.MaxBatchInstances
                                && !span[i + batchCount].IsFallbackPbr
                                && CanBatchRealDepthItems(in item, in span[i + batchCount], isMirrored, instDepthPass)
                                && ShouldDrawHdrpDepthPrepassItem(in span[i + batchCount], material, frameCtx))
                            {
                                batchCount++;
                            }
                            if (batchCount >= 2)
                            {
                                int unusedSlice = 0;
                                DrawInstancedRealBatchCore(
                                    colorTarget,
                                    material,
                                    instDepthPass,
                                    in mesh,
                                    span,
                                    i,
                                    batchCount,
                                    isMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: secondary,
                                    additionalColorTargets: extra,
                                    drawSeq: ++_drawSeq,
                                    depthOnly: true,
                                    useRingSlices: false,
                                    ref unusedSlice);
                                i += batchCount - 1;
                                continue;
                            }
                        }
                    }
                    else if (TryGetBatchableInstancedColorInfo(material, out int maxBatch))
                    {
                        int batchCount = 1;
                        while (i + batchCount < span.Length
                            && batchCount < maxBatch
                            && CanBatchAllMaterialPasses(material, in item, in span[i + batchCount], isMirrored, frameCtx))
                        {
                            batchCount++;
                        }
                        if (batchCount >= 2)
                        {
                            bool batchDrawn = false;
                            long batchSeq = ++_drawSeq;
                            int unusedSlice = 0;
                            for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                            {
                                var instPass = material.Passes[passIdx].InstancedPass!;
                                try
                                {
                                    DrawInstancedRealBatchCore(
                                        colorTarget,
                                        material,
                                        instPass,
                                        in mesh,
                                        span,
                                        i,
                                        batchCount,
                                        isMirrored,
                                        ref bindState,
                                        frameCtx,
                                        ref drawCtx,
                                        rebindPerDrawCbSlot,
                                        secondaryColorTarget: secondary,
                                        additionalColorTargets: extra,
                                        drawSeq: batchSeq,
                                        depthOnly: false,
                                        useRingSlices: false,
                                        ref unusedSlice);
                                    batchDrawn = true;
                                }
                                catch (Exception ex) when (!material.IsHdrpMeshDecal &&
                                    ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                                {
                                    bindState = default;
                                    bindState.LastLightmapIndex = int.MinValue;
                                    bindState.LastFallbackMaterialKey = int.MinValue;
                                    if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                    {
                                        Logger.Warning($"Scene deferred pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                    }
                                }
                            }
                            if (batchDrawn)
                            {
                                for (int b = 0; b < batchCount; b++)
                                {
                                    rendered.Add(span[i + b].ItemIndex);
                                }
                            }
                            i += batchCount - 1;
                            continue;
                        }
                    }
                }

                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = isMirrored
                };

                bool drawn = false;
                long deferredDrawSeq = ++_drawSeq;
                int passCount = depthOnly ? 1 : material.Passes.Length;
                for (int passIdx = 0; passIdx < passCount; passIdx++)
                {
                    var compiledPass = depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx];
                    try
                    {
                        DrawRealObject(
                            colorTarget,
                            material,
                            compiledPass,
                            in mesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            secondaryColorTarget: secondary,
                            additionalColorTargets: extra,
                            drawSeq: deferredDrawSeq, depthOnly: depthOnly);
                        drawn = true;
                    }
                    catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                        ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                        {
                            Logger.Warning($"Scene deferred pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                        }
                    }
                }

                if (drawn && !depthOnly)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void DrawGeometryListRingBuffered(
            List<Scene3DShaderDraw> items,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token,
            GpuTextureHandle colorTarget,
            GpuTextureHandle secondary,
            IReadOnlyList<GpuTextureHandle>? extra,
            bool depthOnly)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            int frameCbHeadroomBytes = AlignCbRingSize(Unsafe.SizeOf<SceneFrameCb>()) * 4;
            int chunkRingBudget = Math.Max(CbRingMaxSliceBytes, _cbRingCapacity - frameCbHeadroomBytes);
            var span = CollectionsMarshal.AsSpan(items);
            int totalCount = span.Length;
            int cursor = 0;

            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();
                int chunkCount = 0;
                int chunkNeededBytes = 0;

                while (cursor < totalCount)
                {
                    EnsureChunkCapacity(chunkCount + 1);
                    ref readonly var item = ref span[cursor];
                    if (depthOnly && item.IsFallbackPbr)
                    {
                        cursor++;
                        continue;
                    }
                    var material = GetMaterialByKey(item.MaterialKey);
                    if (depthOnly && !ShouldDrawHdrpDepthPrepassItem(in item, material, frameCtx))
                    {
                        cursor++;
                        continue;
                    }

                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    int passCount = depthOnly ? 1 : material.Passes.Length;
                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    bool includeFrag = true;
                    int itemBytes = 0;

                    if (depthOnly)
                    {
                        var depthPass = material.HdrpDepthPass!;
                        if (allowInstancing && depthPass.InstancedPass is { MaxBatchInstances: >= 2 } instDepthPass)
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < instDepthPass.MaxBatchInstances
                                && !span[cursor + batchCount].IsFallbackPbr
                                && CanBatchRealDepthItems(in item, in span[cursor + batchCount], isMirrored, instDepthPass)
                                && ShouldDrawHdrpDepthPrepassItem(in span[cursor + batchCount], material, frameCtx))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        var targetPass = isInstancedBatch ? depthPass.InstancedPass! : depthPass;
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, targetPass.Gpu.CanUseSplitDepth20);
                        (_, includeFrag) = GetHdrpDepthPipeline(targetPass, !isMirrored, layout);
                        itemBytes = isInstancedBatch
                            ? MeasureInstancedPassCbRingBytes(targetPass, includeFrag, batchCount)
                            : MeasurePassCbRingBytes(targetPass, includeFrag);
                    }
                    else
                    {
                        if (allowInstancing && TryGetBatchableInstancedColorInfo(material, out int maxBatch))
                        {
                            while (cursor + batchCount < totalCount
                                && batchCount < maxBatch
                                && CanBatchAllMaterialPasses(material, in item, in span[cursor + batchCount], isMirrored, frameCtx))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        for (int p = 0; p < passCount; p++)
                        {
                            itemBytes += isInstancedBatch
                                ? MeasureInstancedPassCbRingBytes(material.Passes[p].InstancedPass!, includeFragment: true, batchCount)
                                : MeasurePassCbRingBytes(material.Passes[p], includeFragment: true);
                        }
                    }

                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > chunkRingBudget)
                    {
                        break;
                    }

                    _chunkItemIndices[chunkCount] = cursor;
                    _chunkBatchCounts[chunkCount] = batchCount;
                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                    _chunkDrawContexts[chunkCount] = drawCtx;
                    _chunkMatrixCaches[chunkCount] = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };

                    byte flags = (byte)((includeFrag ? ChunkFlagIncludeFragment : 0) | (isInstancedBatch ? ChunkFlagInstanced : 0));
                    EnsureMaterialFrameValues(material, frameCtx);
                    for (int p = 0; p < passCount; p++)
                    {
                        var baseCp = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                        var cp = isInstancedBatch ? baseCp.InstancedPass! : baseCp;
                        try
                        {
                            EnsurePassPerDrawBaseDataFresh(material, cp, includeFrag,
                                frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx);
                        }
                        catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                            ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            flags |= ChunkFlagSkipped;
                            if (_warnedPassErrors.Add((item.MaterialKey, cp.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene deferred pass '{cp.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }
                    }

                    _chunkDrawFlags[chunkCount] = flags;
                    chunkNeededBytes += (flags & ChunkFlagSkipped) == 0 ? itemBytes : 0;
                    chunkCount++;
                    cursor += batchCount;
                }

                if (chunkCount == 0)
                {
                    break;
                }

                _chunkSliceCount = 0;
                if (chunkNeededBytes > 0)
                {
                    nint mappedBase = BeginCbRingChunkMap(chunkNeededBytes, out int startOffset);
                    int writeOffset = startOffset;
                    try
                    {
                        for (int k = 0; k < chunkCount; k++)
                        {
                            _chunkFirstSlice[k] = _chunkSliceCount;
                            byte flags = _chunkDrawFlags[k];
                            if ((flags & ChunkFlagSkipped) != 0) continue;
                            int firstIdx = _chunkItemIndices[k];
                            int batchCount = _chunkBatchCounts[k];
                            bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                            ref readonly var item = ref span[firstIdx];
                            var material = GetMaterialByKey(item.MaterialKey);
                            bool includeFrag = (flags & ChunkFlagIncludeFragment) != 0;
                            int passCount = depthOnly ? 1 : material.Passes.Length;
                            if (isInstanced)
                            {
                                bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                                for (int p = 0; p < passCount; p++)
                                {
                                    var instCp = (depthOnly ? material.HdrpDepthPass! : material.Passes[p]).InstancedPass!;
                                    PackInstancedPassToRing(mappedBase, ref writeOffset, instCp, includeFrag,
                                        span, firstIdx, batchCount, isMirrored, frameCtx.View, frameCtx.RenderProjection,
                                        frameCtx, ref _chunkDrawContexts[k], material.IsLinear);
                                }
                            }
                            else
                            {
                                int seenShared = 0;
                                for (int p = 0; p < passCount; p++)
                                {
                                    var cp = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                                    PackPassPerDrawToRing(mappedBase, ref writeOffset, cp, includeFrag,
                                        ref _chunkMatrixCaches[k], frameCtx.View, frameCtx.RenderProjection,
                                        frameCtx, ref _chunkDrawContexts[k], material.IsLinear, ref seenShared);
                                }
                            }
                        }
                    }
                    finally
                    {
                        _device.UnmapDynamicBuffer(_cbRingBuffer);
                        _cbRingOffset = writeOffset;
                    }
                }
                else
                {
                    for (int k = 0; k < chunkCount; k++)
                    {
                        _chunkFirstSlice[k] = 0;
                    }
                }

                for (int k = 0; k < chunkCount; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte flags = _chunkDrawFlags[k];
                    if ((flags & ChunkFlagSkipped) != 0) continue;
                    int firstIdx = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    ref readonly var item = ref span[firstIdx];
                    var material = GetMaterialByKey(item.MaterialKey);
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    int sliceCursor = _chunkFirstSlice[k];
                    bool drawn = false;
                    long deferredDrawSeq = ++_drawSeq;
                    int passCount = depthOnly ? 1 : material.Passes.Length;

                    if (isInstanced)
                    {
                        bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                        for (int passIdx = 0; passIdx < passCount; passIdx++)
                        {
                            var instPass = (depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx]).InstancedPass!;
                            try
                            {
                                DrawInstancedRealBatchCore(
                                    colorTarget,
                                    material,
                                    instPass,
                                    in mesh,
                                    span,
                                    firstIdx,
                                    batchCount,
                                    isMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref _chunkDrawContexts[k],
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: secondary,
                                    additionalColorTargets: extra,
                                    drawSeq: deferredDrawSeq,
                                    depthOnly: depthOnly,
                                    useRingSlices: true,
                                    ref sliceCursor);
                                drawn = true;
                            }
                            catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                                ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                bindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene deferred pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (drawn && !depthOnly)
                        {
                            for (int b = 0; b < batchCount; b++)
                            {
                                rendered.Add(span[firstIdx + b].ItemIndex);
                            }
                        }
                        continue;
                    }

                    for (int passIdx = 0; passIdx < passCount; passIdx++)
                    {
                        var compiledPass = depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx];
                        try
                        {
                            DrawRealObjectCore(
                                colorTarget,
                                material,
                                compiledPass,
                                in mesh,
                                ref _chunkMatrixCaches[k],
                                ref bindState,
                                frameCtx,
                                ref _chunkDrawContexts[k],
                                useOverlayTransparentBlend: false,
                                rebindPerDrawCbSlot,
                                secondaryColorTarget: secondary,
                                additionalColorTargets: extra,
                                drawSeq: deferredDrawSeq,
                                depthOnly: depthOnly,
                                useRingSlices: true,
                                ref sliceCursor);
                            drawn = true;
                        }
                        catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                            ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene deferred pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }
                    }

                    if (drawn && !depthOnly)
                    {
                        rendered.Add(item.ItemIndex);
                    }
                }
            }
        }
    }
}
