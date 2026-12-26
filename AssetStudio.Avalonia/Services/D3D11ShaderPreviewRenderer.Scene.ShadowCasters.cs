#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void DrawDirectionalShadowCastersLegacy(
            SceneFrameContext frameCtx,
            NumericsMatrix4x4 lightView,
            NumericsMatrix4x4 lightOrthoRev,
            NumericsVector4 urpBiasVec,
            List<int> culledIndices,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            GpuTextureHandle lastFallbackAlphaTex = default;
            var castersSpan = CollectionsMarshal.AsSpan(_shadowCastersScratch);
            var culledSpan = CollectionsMarshal.AsSpan(culledIndices);

            for (int idx = 0; idx < culledSpan.Length; idx++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref castersSpan[culledSpan[idx]];
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                bool frontCcw = !isMirrored;
                bool twoSidedCaster = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                bool drewRealShadowCaster = false;
                if (!item.IsFallbackPbr && TryGetMaterial(item.MaterialKey, out var realMat) && realMat.ShadowCasterPass is { } shadowPass)
                {
                    bool hasExtraShadowPasses = realMat.AdditionalShadowCasterPasses is { Length: > 0 };
                    if (allowInstancing && !hasExtraShadowPasses && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
                    {
                        int batchCount = 1;
                        while (idx + batchCount < culledSpan.Length
                            && batchCount < instShadowPass.MaxBatchInstances
                            && CanBatchRealShadowItems(in item, in castersSpan[culledSpan[idx + batchCount]], isMirrored, twoSidedCaster))
                        {
                            batchCount++;
                        }

                        if (batchCount >= 2)
                        {
                            try
                            {
                                var cull = twoSidedCaster ? ShaderPreviewCull.Off : instShadowPass.Operation.Pass.State.Cull;
                                var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, instShadowPass.Gpu.CanUseSplitDepth20);
                                var pipe = GetRealShadowCasterPipeline(instShadowPass.Operation.Pass, instShadowPass.Gpu, cull, frontCcw, layout);
                                if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                                {
                                    _device.SetRenderPass(new PreviewRenderPassDesc(
                                        ColorTarget: default,
                                        DepthTarget: _shadowMap,
                                        Pipeline: pipe,
                                        ViewportX: 0,
                                        ViewportY: 0,
                                        ViewportWidth: ShadowMapSize,
                                        ViewportHeight: ShadowMapSize));
                                    bindState.HasPipeline = true;
                                    bindState.LastPipeline = pipe;
                                    bindState.LastMaterialPass = null;
                                }

                                var topology = instShadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                                BindMeshGeometry(in mesh, layout, topology, ref bindState);

                                var shadowDrawCtx = default(DrawContext);
                                shadowDrawCtx.Draw = item;
                                if (!ReferenceEquals(bindState.LastMaterialPass, instShadowPass))
                                {
                                    EnsureShadowCasterFrameValues(realMat, frameCtx);
                                    BindCompiledStageResources(realMat, instShadowPass, instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                        instShadowPass.Gpu.UnusedVertexParameter, lightView, lightOrthoRev, frameCtx.Eye,
                                        ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in shadowDrawCtx);
                                    BindCompiledStageResources(realMat, instShadowPass, instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                        unusedVertexParameter: null, lightView, lightOrthoRev, frameCtx.Eye,
                                        ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in shadowDrawCtx);
                                    if (instShadowPass.Geometry != null)
                                    {
                                        BindCompiledStageResources(realMat, instShadowPass, instShadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                            null, lightView, lightOrthoRev, frameCtx.Eye,
                                            ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in shadowDrawCtx);
                                    }
                                    bindState.LastMaterialPass = instShadowPass;
                                    bindState.InvalidateConstantBuffers();
                                }

                                PopulateInstancedBatchMatrixCaches(castersSpan, idx, batchCount, isMirrored, indexMap: culledSpan);
                                long drawSeq = ++_drawSeq;
                                if (instShadowPass.Vertex.PerDrawBuffers.Length > 0)
                                {
                                    UpdateInstancedStagePerDrawBuffers(instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                        castersSpan, idx, batchCount, isMirrored, lightView, lightOrthoRev,
                                        rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, realMat.IsLinear, ref bindState, trackBindState: false, drawSeq, indexMap: culledSpan);
                                }
                                if (instShadowPass.Fragment.PerDrawBuffers.Length > 0)
                                {
                                    UpdateInstancedStagePerDrawBuffers(instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                        castersSpan, idx, batchCount, isMirrored, lightView, lightOrthoRev,
                                        rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, realMat.IsLinear, ref bindState, trackBindState: false, drawSeq, indexMap: culledSpan);
                                }
                                if (instShadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                                {
                                    UpdateInstancedStagePerDrawBuffers(igs, ShaderPreviewProgramKind.Geometry,
                                        castersSpan, idx, batchCount, isMirrored, lightView, lightOrthoRev,
                                        rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, realMat.IsLinear, ref bindState, trackBindState: false, drawSeq, indexMap: culledSpan);
                                }

                                _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                                LastFrameDirShadowDrawCount++;
                                LastFrameDrawCallCount++;
                                LastFrameInstancedDrawCallCount++;
                                LastFrameInstancedInstanceCount += batchCount;
                                idx += batchCount - 1;
                                continue;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                            {
                                bindState = default;
                                lastFallbackAlphaTex = default;
                                if (_warnedPassErrors.Add((item.MaterialKey, "ShadowCaster")))
                                {
                                    Logger.Warning($"Scene shadow caster pass failed, using built-in shadow caster: {ex.Message}");
                                }
                            }
                        }
                    }

                    try
                    {
                        var cull = twoSidedCaster ? ShaderPreviewCull.Off : shadowPass.Operation.Pass.State.Cull;
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, shadowPass.Gpu.CanUseSplitDepth20);
                        var pipe = GetRealShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, layout);
                        if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: _shadowMap,
                                Pipeline: pipe,
                                ViewportX: 0,
                                ViewportY: 0,
                                ViewportWidth: ShadowMapSize,
                                ViewportHeight: ShadowMapSize));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = pipe;
                            bindState.LastMaterialPass = null;
                        }

                        var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, layout, topology, ref bindState);

                        if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                        {
                            EnsureShadowCasterFrameValues(realMat, frameCtx);
                            var shadowDrawCtx = default(DrawContext);
                            BindCompiledStageResources(realMat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                shadowPass.Gpu.UnusedVertexParameter, lightView, lightOrthoRev, frameCtx.Eye,
                                ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in shadowDrawCtx);
                            BindCompiledStageResources(realMat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                unusedVertexParameter: null, lightView, lightOrthoRev, frameCtx.Eye,
                                ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in shadowDrawCtx);
                            if (shadowPass.Geometry != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, lightView, lightOrthoRev, frameCtx.Eye,
                                    ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in shadowDrawCtx);
                            }
                            if (shadowPass.Hull != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, lightView, lightOrthoRev, frameCtx.Eye,
                                    ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in shadowDrawCtx);
                            }
                            if (shadowPass.Domain != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, lightView, lightOrthoRev, frameCtx.Eye,
                                    ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in shadowDrawCtx);
                            }
                            bindState.LastMaterialPass = shadowPass;
                            bindState.InvalidateConstantBuffers();
                        }

                        var matrixCache = new DrawMatrixCache
                        {
                            World = item.WorldUnity,
                            IsMirrored = isMirrored
                        };
                        var perDrawCtx = default(DrawContext);
                        if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            UpdateStagePerDrawBuffers(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }
                        if (shadowPass.Fragment.PerDrawBuffers.Length > 0)
                        {
                            UpdateStagePerDrawBuffers(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }
                        if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                        {
                            UpdateStagePerDrawBuffers(sgs, ShaderPreviewProgramKind.Geometry,
                                ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }
                        if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                        {
                            UpdateStagePerDrawBuffers(shs, ShaderPreviewProgramKind.Hull,
                                ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }
                        if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                        {
                            UpdateStagePerDrawBuffers(sds, ShaderPreviewProgramKind.Domain,
                                ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }

                        _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                        LastFrameDirShadowDrawCount++;
                        LastFrameDrawCallCount++;
                        drewRealShadowCaster = true;
                        if (hasExtraShadowPasses)
                        {
                            DrawAdditionalShadowCasterPasses(realMat, in item, in mesh, isMirrored, twoSidedCaster,
                                frameCtx, lightView, lightOrthoRev, rebindPerDrawCbSlot, ref bindState, ref lastFallbackAlphaTex);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        lastFallbackAlphaTex = default;
                        if (_warnedPassErrors.Add((item.MaterialKey, "ShadowCaster")))
                        {
                            Logger.Warning($"Scene shadow caster pass failed, using built-in shadow caster: {ex.Message}");
                        }
                    }
                }

                if (!drewRealShadowCaster)
                {
                    if (allowInstancing)
                    {
                        int fbBatch = 1;
                        while (idx + fbBatch < culledSpan.Length
                            && fbBatch < ShadowCasterInstanceCb.MaxInstances
                            && CanBatchFallbackShadowItems(in item, in castersSpan[culledSpan[idx + fbBatch]], isMirrored, twoSidedCaster))
                        {
                            fbBatch++;
                        }
                        if (fbBatch >= 2)
                        {
                            DrawFallbackShadowCasterInstancedBatch(castersSpan, culledSpan, idx, fbBatch, in mesh, isMirrored, twoSidedCaster,
                                frameCtx, urpBiasVec, ref bindState, ref lastFallbackAlphaTex, default, default);
                            idx += fbBatch - 1;
                            continue;
                        }
                    }

                    DrawFallbackShadowCasterItem(in item, in mesh, isMirrored, twoSidedCaster, frameCtx, urpBiasVec,
                        ref bindState, ref lastFallbackAlphaTex, ringSlice: default);
                    LastFrameDirShadowDrawCount++;
                    LastFrameDrawCallCount++;
                }
            }
        }

        private void DrawDirectionalShadowCastersRingBuffered(
            SceneFrameContext frameCtx,
            NumericsMatrix4x4 lightView,
            NumericsMatrix4x4 lightOrthoRev,
            NumericsVector4 urpBiasVec,
            List<int> culledIndices,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            GpuTextureHandle lastFallbackAlphaTex = default;
            int shadowCbAlignedBytes = AlignCbRingSize(Unsafe.SizeOf<ShadowCasterCb>());
            var castersSpan = CollectionsMarshal.AsSpan(_shadowCastersScratch);
            var culledSpan = CollectionsMarshal.AsSpan(culledIndices);
            int total = culledSpan.Length;
            int cursor = 0;

            while (cursor < total)
            {
                token.ThrowIfCancellationRequested();
                int chunkCount = 0;
                int chunkNeededBytes = 0;

                while (cursor < total && chunkCount < CbRingChunkMaxDraws)
                {
                    int casterIdx = culledSpan[cursor];
                    ref readonly var item = ref castersSpan[casterIdx];
                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    bool twoSidedCaster = item.CastShadows == Renderer.ShadowCastingModeTwoSided;
                    SceneMaterial? realMat = null;
                    bool useReal = !item.IsFallbackPbr && TryGetMaterial(item.MaterialKey, out realMat) && realMat.ShadowCasterPass != null;

                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    int itemBytes;
                    if (useReal)
                    {
                        var shadowPass = realMat!.ShadowCasterPass!;
                        bool hasExtraShadowPasses = realMat.AdditionalShadowCasterPasses is { Length: > 0 };
                        if (allowInstancing && !hasExtraShadowPasses && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
                        {
                            while (cursor + batchCount < total
                                && batchCount < instShadowPass.MaxBatchInstances
                                && CanBatchRealShadowItems(in item, in castersSpan[culledSpan[cursor + batchCount]], isMirrored, twoSidedCaster))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        itemBytes = isInstancedBatch
                            ? MeasureInstancedPassCbRingBytes(shadowPass.InstancedPass!, includeFragment: true, batchCount)
                            : MeasurePassCbRingBytes(shadowPass, includeFragment: true);
                    }
                    else
                    {
                        if (allowInstancing)
                        {
                            while (cursor + batchCount < total
                                && batchCount < ShadowCasterInstanceCb.MaxInstances
                                && CanBatchFallbackShadowItems(in item, in castersSpan[culledSpan[cursor + batchCount]], isMirrored, twoSidedCaster))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;
                        }
                        itemBytes = isInstancedBatch
                            ? shadowCbAlignedBytes + MeasureFallbackShadowInstancesCbRingBytes(batchCount)
                            : shadowCbAlignedBytes;
                    }

                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > _cbRingCapacity)
                    {
                        break;
                    }

                    byte flags = isInstancedBatch ? ChunkFlagInstanced : (byte)0;
                    if (useReal)
                    {
                        var targetPass = isInstancedBatch ? realMat!.ShadowCasterPass!.InstancedPass! : realMat!.ShadowCasterPass!;
                        EnsureShadowCasterFrameValues(realMat!, frameCtx);
                        try
                        {
                            EnsurePassPerDrawBaseDataFresh(realMat!, targetPass, includeFragment: true,
                                lightView, lightOrthoRev, frameCtx.Eye, ShadowMapSize, ShadowMapSize,
                                frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            useReal = false;
                            batchCount = 1;
                            isInstancedBatch = false;
                            flags = 0;
                            itemBytes = shadowCbAlignedBytes;
                            if (_warnedPassErrors.Add((item.MaterialKey, "ShadowCaster")))
                            {
                                Logger.Warning($"Scene shadow caster pass failed, using built-in shadow caster: {ex.Message}");
                            }
                        }
                    }

                    _chunkItemIndices[chunkCount] = cursor;
                    _chunkBatchCounts[chunkCount] = batchCount;
                    var drawCtx = default(DrawContext);
                    drawCtx.Draw = item;
                    _chunkDrawContexts[chunkCount] = drawCtx;
                    _chunkMatrixCaches[chunkCount] = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };

                    if (!useReal)
                    {
                        flags |= ChunkFlagFallback;
                        ResolveFallbackShadowCasterMaterial(in item, twoSidedCaster,
                            out _, out _, out var uvSt, out float cutoff, out float alphaScale, out _);
                        _chunkShadowCbs[chunkCount] = new ShadowCasterCb
                        {
                            LightViewProj = frameCtx.LightViewProj,
                            ObjectToWorld = item.WorldUnity,
                            ShadowBias = new NumericsVector4(urpBiasVec.X, urpBiasVec.Y, urpBiasVec.Z, 0f),
                            LightDir = new NumericsVector4(frameCtx.MainLightDirLH, 0f),
                            UvScaleOffset = uvSt,
                            Cutoff = new NumericsVector4(cutoff, alphaScale, 0f, 0f)
                        };
                    }

                    _chunkDrawFlags[chunkCount] = flags;
                    chunkNeededBytes += itemBytes;
                    chunkCount++;
                    cursor += batchCount;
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
                            int startCursor = _chunkItemIndices[k];
                            int batchCount = _chunkBatchCounts[k];
                            bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                            if ((flags & ChunkFlagFallback) != 0)
                            {
                                AppendChunkSlice(PackStructToRing(mappedBase, ref writeOffset, in _chunkShadowCbs[k]));
                                if (isInstanced)
                                {
                                    AppendChunkSlice(PackFallbackShadowInstancesToRing(mappedBase, ref writeOffset, castersSpan, culledSpan, startCursor, batchCount));
                                }
                            }
                            else
                            {
                                ref readonly var item = ref castersSpan[culledSpan[startCursor]];
                                var realMat = GetMaterialByKey(item.MaterialKey);
                                if (isInstanced)
                                {
                                    PackInstancedPassToRing(mappedBase, ref writeOffset, realMat.ShadowCasterPass!.InstancedPass!, includeFragment: true,
                                        castersSpan, startCursor, batchCount, _chunkMatrixCaches[k].IsMirrored, lightView, lightOrthoRev,
                                        frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, indexMap: culledSpan);
                                }
                                else
                                {
                                    int seenShared = 0;
                                    PackPassPerDrawToRing(mappedBase, ref writeOffset, realMat.ShadowCasterPass!, includeFragment: true,
                                        ref _chunkMatrixCaches[k], lightView, lightOrthoRev,
                                        frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref seenShared);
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

                for (int k = 0; k < chunkCount; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte flags = _chunkDrawFlags[k];
                    int startCursor = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    ref readonly var item = ref castersSpan[culledSpan[startCursor]];
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    bool isMirrored = _chunkMatrixCaches[k].IsMirrored;
                    bool frontCcw = !isMirrored;
                    bool twoSidedCaster = item.CastShadows == Renderer.ShadowCastingModeTwoSided;
                    int sliceCursor = _chunkFirstSlice[k];

                    if ((flags & ChunkFlagFallback) != 0)
                    {
                        if (isInstanced)
                        {
                            DrawFallbackShadowCasterInstancedBatch(castersSpan, culledSpan, startCursor, batchCount, in mesh, isMirrored, twoSidedCaster,
                                frameCtx, urpBiasVec, ref bindState, ref lastFallbackAlphaTex,
                                _chunkSlices[sliceCursor], _chunkSlices[sliceCursor + 1]);
                        }
                        else
                        {
                            DrawFallbackShadowCasterItem(in item, in mesh, isMirrored, twoSidedCaster, frameCtx, urpBiasVec,
                                ref bindState, ref lastFallbackAlphaTex, _chunkSlices[sliceCursor]);
                            LastFrameDirShadowDrawCount++;
                            LastFrameDrawCallCount++;
                        }
                        continue;
                    }

                    var realMat = GetMaterialByKey(item.MaterialKey);
                    var shadowPass = isInstanced ? realMat.ShadowCasterPass!.InstancedPass! : realMat.ShadowCasterPass!;
                    bool drewReal = false;
                    try
                    {
                        var cull = twoSidedCaster ? ShaderPreviewCull.Off : shadowPass.Operation.Pass.State.Cull;
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, shadowPass.Gpu.CanUseSplitDepth20);
                        var pipe = GetRealShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, layout);
                        if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: _shadowMap,
                                Pipeline: pipe,
                                ViewportX: 0,
                                ViewportY: 0,
                                ViewportWidth: ShadowMapSize,
                                ViewportHeight: ShadowMapSize));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = pipe;
                            bindState.LastMaterialPass = null;
                        }

                        var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, layout, topology, ref bindState);

                        if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                        {
                            EnsureShadowCasterFrameValues(realMat, frameCtx);
                            BindCompiledStageResources(realMat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                shadowPass.Gpu.UnusedVertexParameter, lightView, lightOrthoRev, frameCtx.Eye,
                                ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
                            BindCompiledStageResources(realMat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                unusedVertexParameter: null, lightView, lightOrthoRev, frameCtx.Eye,
                                ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
                            if (shadowPass.Geometry != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, lightView, lightOrthoRev, frameCtx.Eye,
                                    ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Hull != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, lightView, lightOrthoRev, frameCtx.Eye,
                                    ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Domain != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, lightView, lightOrthoRev, frameCtx.Eye,
                                    ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
                            }
                            bindState.LastMaterialPass = shadowPass;
                            bindState.InvalidateConstantBuffers();
                        }

                        long drawSeq = ++_drawSeq;
                        if (isInstanced)
                        {
                            if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(igs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                            LastFrameDirShadowDrawCount++;
                            LastFrameDrawCallCount++;
                            LastFrameInstancedDrawCallCount++;
                            LastFrameInstancedInstanceCount += batchCount;
                        }
                        else
                        {
                            if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                            {
                                BindStagePerDrawBuffersFromRing(sgs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                            {
                                BindStagePerDrawBuffersFromRing(shs, ShaderPreviewProgramKind.Hull, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                            {
                                BindStagePerDrawBuffersFromRing(sds, ShaderPreviewProgramKind.Domain, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                            LastFrameDirShadowDrawCount++;
                            LastFrameDrawCallCount++;
                            if (realMat.AdditionalShadowCasterPasses is { Length: > 0 })
                            {
                                DrawAdditionalShadowCasterPasses(realMat, in item, in mesh, isMirrored, twoSidedCaster,
                                    frameCtx, lightView, lightOrthoRev, rebindPerDrawCbSlot, ref bindState, ref lastFallbackAlphaTex);
                            }
                        }
                        drewReal = true;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        lastFallbackAlphaTex = default;
                        if (_warnedPassErrors.Add((item.MaterialKey, "ShadowCaster")))
                        {
                            Logger.Warning($"Scene shadow caster pass failed, using built-in shadow caster: {ex.Message}");
                        }
                    }

                    if (!drewReal)
                    {
                        for (int b = 0; b < batchCount; b++)
                        {
                            ref readonly var fbItem = ref castersSpan[culledSpan[startCursor + b]];
                            DrawFallbackShadowCasterItem(in fbItem, in mesh, isMirrored, twoSidedCaster, frameCtx, urpBiasVec,
                                ref bindState, ref lastFallbackAlphaTex, ringSlice: default);
                            LastFrameDirShadowDrawCount++;
                            LastFrameDrawCallCount++;
                        }
                    }
                }
            }
        }

        private void DrawAdditionalShadowCasterPasses(
            SceneMaterial realMat,
            in Scene3DShaderDraw item,
            in SceneMesh mesh,
            bool isMirrored,
            bool twoSidedCaster,
            SceneFrameContext frameCtx,
            NumericsMatrix4x4 lightView,
            NumericsMatrix4x4 lightOrthoRev,
            bool rebindPerDrawCbSlot,
            ref PassBindState bindState,
            ref GpuTextureHandle lastFallbackAlphaTex)
        {
            if (realMat.AdditionalShadowCasterPasses is not { Length: > 0 } extraPasses)
            {
                return;
            }

            bool frontCcw = !isMirrored;
            var matrixCache = new DrawMatrixCache
            {
                World = item.WorldUnity,
                IsMirrored = isMirrored
            };
            var perDrawCtx = default(DrawContext);
            perDrawCtx.Draw = item;
            EnsureShadowCasterFrameValues(realMat, frameCtx);

            for (int ep = 0; ep < extraPasses.Length; ep++)
            {
                var extraPass = extraPasses[ep];
                try
                {
                    var cull = twoSidedCaster ? ShaderPreviewCull.Off : extraPass.Operation.Pass.State.Cull;
                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, extraPass.Gpu.CanUseSplitDepth20);
                    var pipe = GetRealShadowCasterPipeline(extraPass.Operation.Pass, extraPass.Gpu, cull, frontCcw, layout);
                    if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: default,
                            DepthTarget: _shadowMap,
                            Pipeline: pipe,
                            ViewportX: 0,
                            ViewportY: 0,
                            ViewportWidth: ShadowMapSize,
                            ViewportHeight: ShadowMapSize));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = pipe;
                        bindState.LastMaterialPass = null;
                    }

                    var topology = extraPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                    BindMeshGeometry(in mesh, layout, topology, ref bindState);

                    if (!ReferenceEquals(bindState.LastMaterialPass, extraPass))
                    {
                        BindCompiledStageResources(realMat, extraPass, extraPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            extraPass.Gpu.UnusedVertexParameter, lightView, lightOrthoRev, frameCtx.Eye,
                            ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in perDrawCtx);
                        BindCompiledStageResources(realMat, extraPass, extraPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            unusedVertexParameter: null, lightView, lightOrthoRev, frameCtx.Eye,
                            ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in perDrawCtx);
                        if (extraPass.Geometry != null)
                        {
                            BindCompiledStageResources(realMat, extraPass, extraPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                null, lightView, lightOrthoRev, frameCtx.Eye,
                                ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in perDrawCtx);
                        }
                        if (extraPass.Hull != null)
                        {
                            BindCompiledStageResources(realMat, extraPass, extraPass.Hull, ShaderPreviewProgramKind.Hull,
                                null, lightView, lightOrthoRev, frameCtx.Eye,
                                ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in perDrawCtx);
                        }
                        if (extraPass.Domain != null)
                        {
                            BindCompiledStageResources(realMat, extraPass, extraPass.Domain, ShaderPreviewProgramKind.Domain,
                                null, lightView, lightOrthoRev, frameCtx.Eye,
                                ShadowMapSize, ShadowMapSize, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in perDrawCtx);
                        }
                        bindState.LastMaterialPass = extraPass;
                        bindState.InvalidateConstantBuffers();
                    }

                    if (extraPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(extraPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }
                    if (extraPass.Fragment.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(extraPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }
                    if (extraPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                    {
                        UpdateStagePerDrawBuffers(sgs, ShaderPreviewProgramKind.Geometry,
                            ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }
                    if (extraPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                    {
                        UpdateStagePerDrawBuffers(shs, ShaderPreviewProgramKind.Hull,
                            ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }
                    if (extraPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                    {
                        UpdateStagePerDrawBuffers(sds, ShaderPreviewProgramKind.Domain,
                            ref matrixCache, lightView, lightOrthoRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }

                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    LastFrameDirShadowDrawCount++;
                    LastFrameDrawCallCount++;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    lastFallbackAlphaTex = default;
                    if (_warnedPassErrors.Add((item.MaterialKey, $"ShadowCaster:{ep + 1}")))
                    {
                        Logger.Warning($"Additional shadow caster pass {ep + 1} failed and was skipped: {ex.Message}");
                    }
                }
            }
        }

        private void ResolveFallbackShadowCasterMaterial(
            in Scene3DShaderDraw item,
            bool twoSidedCaster,
            out bool alphaClip,
            out ShaderPreviewRenderer.GpuTexture alphaTex,
            out NumericsVector4 uvSt,
            out float cutoff,
            out float alphaScale,
            out ShaderPreviewCull cull)
        {
            alphaClip = false;
            alphaTex = _shadowFallbackWhiteTex;
            uvSt = new NumericsVector4(1f, 1f, 0f, 0f);
            cutoff = 0.5f;
            alphaScale = 1f;
            cull = twoSidedCaster ? ShaderPreviewCull.Off : ShaderPreviewCull.Back;

            if (item.IsFallbackPbr && TryGetFallbackMaterial(item.MaterialKey, out var fbMat))
            {
                bool fbAlphaClip = fbMat.Data.AlphaMode == 1 || fbMat.Data.AutoAlphaClip;
                cull = twoSidedCaster
                    ? ShaderPreviewCull.Off
                    : fbMat.Data.CullMode ?? ((fbMat.Data.IsDoubleSided || fbMat.Data.AutoAlphaClip) ? ShaderPreviewCull.Off : ShaderPreviewCull.Back);
                if (fbAlphaClip)
                {
                    alphaClip = true;
                    alphaTex = fbMat.BaseMap.Image.IsValid ? fbMat.BaseMap : _shadowFallbackWhiteTex;
                    uvSt = fbMat.Data.UvScaleOffset;
                    cutoff = fbMat.Data.AlphaCutoff;
                    alphaScale = fbMat.Data.BaseColorLinear.W > 0f ? fbMat.Data.BaseColorLinear.W : 1f;
                }
            }
            else if (!item.IsFallbackPbr && TryGetMaterial(item.MaterialKey, out var matFallback))
            {
                if (!twoSidedCaster && matFallback.Passes.Length > 0 && matFallback.Passes[0].Operation.Pass.State.Cull == ShaderPreviewCull.Off)
                {
                    cull = ShaderPreviewCull.Off;
                }
                if (matFallback.HasAlphaTestShadowFallback)
                {
                    alphaClip = true;
                    alphaTex = matFallback.AlphaTestShadowBaseMap.Image.IsValid ? matFallback.AlphaTestShadowBaseMap : _shadowFallbackWhiteTex;
                    uvSt = matFallback.AlphaTestShadowUvST;
                    cutoff = matFallback.AlphaTestShadowCutoff;
                    alphaScale = matFallback.AlphaTestShadowAlphaScale;
                }
            }
        }

        private void DrawFallbackShadowCasterItem(
            in Scene3DShaderDraw item,
            in SceneMesh mesh,
            bool isMirrored,
            bool twoSidedCaster,
            SceneFrameContext frameCtx,
            NumericsVector4 urpBiasVec,
            ref PassBindState bindState,
            ref GpuTextureHandle lastFallbackAlphaTex,
            CbRingSlice ringSlice)
        {
            ResolveFallbackShadowCasterMaterial(in item, twoSidedCaster,
                out bool alphaClip, out var alphaTex, out var uvSt, out float cutoff, out float alphaScale, out var cull);

            // Fallback shadow VS reads POSITION, NORMAL, TEXCOORD0 (for normal bias), so use SplitCompact64/SplitExtended240.
            var fbLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pipe = GetFallbackShadowCasterPipeline(alphaClip, cull, frontCounterClockwise: !isMirrored, fbLayout);
            if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: default,
                    DepthTarget: _shadowMap,
                    Pipeline: pipe,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: ShadowMapSize,
                    ViewportHeight: ShadowMapSize));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipe;
                bindState.LastMaterialPass = null;
                lastFallbackAlphaTex = default;
            }

            BindMeshGeometry(in mesh, fbLayout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            if (ringSlice.ByteSize > 0)
            {
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
                if (alphaClip)
                {
                    SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
                }
            }
            else
            {
                var cb = new ShadowCasterCb
                {
                    LightViewProj = frameCtx.LightViewProj,
                    ObjectToWorld = item.WorldUnity,
                    ShadowBias = new NumericsVector4(urpBiasVec.X, urpBiasVec.Y, urpBiasVec.Z, 0f),
                    LightDir = new NumericsVector4(frameCtx.MainLightDirLH, 0f),
                    UvScaleOffset = uvSt,
                    Cutoff = new NumericsVector4(cutoff, alphaScale, 0f, 0f)
                };
                _device.UpdateBuffer(_fallbackShadowCasterCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));
                SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
                if (alphaClip)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
                }
            }

            if (alphaClip && lastFallbackAlphaTex != alphaTex.Image)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterBaseMapSlot, alphaTex.Image);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterLinearSamplerSlot,
                    alphaTex.Sampler.IsValid ? alphaTex.Sampler : _shadowLinearWrapSampler);
                lastFallbackAlphaTex = alphaTex.Image;
            }

            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
        }

        private void DrawFallbackShadowCasterInstancedBatch(
            ReadOnlySpan<Scene3DShaderDraw> castersSpan,
            ReadOnlySpan<int> indexMap,
            int startCursor,
            int instanceCount,
            in SceneMesh mesh,
            bool isMirrored,
            bool twoSidedCaster,
            SceneFrameContext frameCtx,
            NumericsVector4 urpBiasVec,
            ref PassBindState bindState,
            ref GpuTextureHandle lastFallbackAlphaTex,
            CbRingSlice cbSlice,
            CbRingSlice instSlice)
        {
            ref readonly var first = ref castersSpan[indexMap[startCursor]];
            ResolveFallbackShadowCasterMaterial(in first, twoSidedCaster,
                out bool alphaClip, out var alphaTex, out var uvSt, out float cutoff, out float alphaScale, out var cull);

            var fbLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pipe = GetFallbackShadowCasterInstancedPipeline(alphaClip, cull, frontCounterClockwise: !isMirrored, fbLayout);
            if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: default,
                    DepthTarget: _shadowMap,
                    Pipeline: pipe,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: ShadowMapSize,
                    ViewportHeight: ShadowMapSize));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipe;
                bindState.LastMaterialPass = null;
                lastFallbackAlphaTex = default;
            }

            BindMeshGeometry(in mesh, fbLayout, PreviewPrimitiveTopology.TriangleList, ref bindState);


            if (cbSlice.ByteSize > 0 && instSlice.ByteSize > 0)
            {
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _cbRingBuffer, cbSlice.ByteOffset, cbSlice.ByteSize);
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, ShadowCasterInstanceCb.Slot, _cbRingBuffer, instSlice.ByteOffset, instSlice.ByteSize);
                if (alphaClip)
                {
                    SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _cbRingBuffer, cbSlice.ByteOffset, cbSlice.ByteSize);
                }
            }
            else
            {
                var cb = new ShadowCasterCb
                {
                    LightViewProj = frameCtx.LightViewProj,
                    ObjectToWorld = first.WorldUnity,
                    ShadowBias = new NumericsVector4(urpBiasVec.X, urpBiasVec.Y, urpBiasVec.Z, 0f),
                    LightDir = new NumericsVector4(frameCtx.MainLightDirLH, 0f),
                    UvScaleOffset = uvSt,
                    Cutoff = new NumericsVector4(cutoff, alphaScale, 0f, 0f)
                };
                _device.UpdateBuffer(_fallbackShadowCasterCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));
                SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
                if (alphaClip)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
                }

                if (!_fallbackShadowInstanceCb.IsValid)
                {
                    _fallbackShadowInstancePackScratch = new NumericsMatrix4x4[ShadowCasterInstanceCb.MaxInstances];
                    _fallbackShadowInstanceCb = _device.CreateBuffer<NumericsMatrix4x4>(_fallbackShadowInstancePackScratch, PreviewBufferKind.Constant, mutable: true);
                }
                var scratch = _fallbackShadowInstancePackScratch!;
                for (int i = 0; i < instanceCount; i++)
                {
                    scratch[i] = castersSpan[indexMap[startCursor + i]].WorldUnity;
                }
                _device.UpdateBuffer<NumericsMatrix4x4>(_fallbackShadowInstanceCb, scratch.AsSpan(0, instanceCount));
                SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, ShadowCasterInstanceCb.Slot, _fallbackShadowInstanceCb);
            }

            if (alphaClip && lastFallbackAlphaTex != alphaTex.Image)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterBaseMapSlot, alphaTex.Image);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterLinearSamplerSlot,
                    alphaTex.Sampler.IsValid ? alphaTex.Sampler : _shadowLinearWrapSampler);
                lastFallbackAlphaTex = alphaTex.Image;
            }

            _device.DrawIndexedInstanced(mesh.Count, instanceCount, ResolveDrawStartIndex(in mesh), 0, 0);
            LastFrameDirShadowDrawCount++;
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
            LastFrameInstancedInstanceCount += instanceCount;
        }
    }
}
