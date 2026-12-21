using System;
using System.Collections.Generic;
using System.IO;
using BitOperations = System.Numerics.BitOperations;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void RenderHdrpShadowTile(
            GpuTextureHandle atlasTarget,
            int viewportX,
            int viewportY,
            int tileSize,
            in Mat4 lightViewPureRot,
            in Mat4 lightProjRev,
            Vec3 shadowOriginWS,
            float tileNear,
            float tileFar,
            Vec3 dirToLightLH,
            float slopeBias,
            SceneFrameContext frameCtx,
            List<int> casterIndices,
            CancellationToken token)
        {
            if (casterIndices.Count == 0)
            {
                return;
            }

            long passFrameId = -(++_hdrpShadowPassSeq);
            var screen = new Vec4(tileSize, tileSize, 1f + 1f / tileSize, 1f + 1f / tileSize);
            _sharedHdrpShadowCasterFrameValues["_ScreenParams"] = screen;
            _sharedHdrpShadowCasterFrameValues["_ScaledScreenParams"] = screen;
            _sharedHdrpShadowCasterFrameValues["_ScreenSize"] = new Vec4(tileSize, tileSize, 1f / tileSize, 1f / tileSize);
            _sharedHdrpShadowCasterFrameValues["_ProjectionParams"] = new Vec4(-1f, tileNear, tileFar, 1f / MathF.Max(tileFar, 1e-4f));
            _sharedHdrpShadowCasterFrameValues["_ShadowBias"] = Vec4.Zero;
            _sharedHdrpShadowCasterFrameValues["_LightDirection"] = new Vec4(dirToLightLH, 0f);

            if (EnsureCbRingBuffer())
            {
                RenderHdrpShadowTileRingBuffered(
                    atlasTarget, viewportX, viewportY, tileSize,
                    in lightViewPureRot, in lightProjRev, shadowOriginWS,
                    slopeBias, frameCtx, passFrameId, casterIndices, token);
                return;
            }

            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            var castersSpan = CollectionsMarshal.AsSpan(_hdrpShadowCastersScratch);
            var indicesSpan = CollectionsMarshal.AsSpan(casterIndices);

            for (int ci = 0; ci < indicesSpan.Length; ci++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref castersSpan[indicesSpan[ci]];
                var mat = GetMaterialByKey(item.MaterialKey);
                var shadowPass = mat.ShadowCasterPass;
                if (shadowPass == null) continue;
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                bool frontCcw = !isMirrored;
                bool twoSided = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                if (allowInstancing && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
                {
                    int batchCount = 1;
                    while (ci + batchCount < indicesSpan.Length
                        && batchCount < instShadowPass.MaxBatchInstances
                        && CanBatchRealShadowItems(in item, in castersSpan[indicesSpan[ci + batchCount]], isMirrored, twoSided))
                    {
                        batchCount++;
                    }
                    if (batchCount >= 2)
                    {
                        try
                        {
                            var cull = twoSided ? ShaderPreviewCull.Off : instShadowPass.Operation.Pass.State.Cull;
                            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, instShadowPass.Gpu.CanUseSplitDepth20);
                            var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(instShadowPass.Operation.Pass, instShadowPass.Gpu, cull, frontCcw, slopeBias, layout);
                            if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                            {
                                _device.SetRenderPass(new PreviewRenderPassDesc(
                                    ColorTarget: default,
                                    DepthTarget: atlasTarget,
                                    Pipeline: pipe,
                                    ViewportX: viewportX,
                                    ViewportY: viewportY,
                                    ViewportWidth: tileSize,
                                    ViewportHeight: tileSize));
                                bindState.HasPipeline = true;
                                bindState.LastPipeline = pipe;
                                bindState.LastMaterialPass = null;
                                bindState.InvalidateConstantBuffers();
                            }

                            var topology = instShadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                            BindMeshGeometry(in mesh, layout, topology, ref bindState);

                            var shadowDrawCtx = default(DrawContext);
                            shadowDrawCtx.Draw = item;
                            if (!ReferenceEquals(bindState.LastMaterialPass, instShadowPass))
                            {
                                BindCompiledStageResources(mat, instShadowPass, instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                    instShadowPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                                if (keepFragment)
                                {
                                    BindCompiledStageResources(mat, instShadowPass, instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                        unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                        tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                                }
                                if (instShadowPass.Geometry != null)
                                {
                                    BindCompiledStageResources(mat, instShadowPass, instShadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                        null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                        tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                                }
                                bindState.LastMaterialPass = instShadowPass;
                            }

                            PopulateInstancedBatchMatrixCaches(castersSpan, ci, batchCount, isMirrored, indexMap: indicesSpan);
                            long drawSeq = ++_drawSeq;
                            if (instShadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                UpdateInstancedStagePerDrawBuffers(instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                    castersSpan, ci, batchCount, isMirrored, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot,
                                    frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap: indicesSpan);
                            }
                            if (keepFragment && instShadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                UpdateInstancedStagePerDrawBuffers(instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                    castersSpan, ci, batchCount, isMirrored, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot,
                                    frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap: indicesSpan);
                            }
                            if (instShadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                            {
                                UpdateInstancedStagePerDrawBuffers(igs, ShaderPreviewProgramKind.Geometry,
                                    castersSpan, ci, batchCount, isMirrored, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot,
                                    frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, trackBindState: false, drawSeq, indexMap: indicesSpan);
                            }

                            _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                            LastFrameHdrpShadowDrawCount++;
                            LastFrameDrawCallCount++;
                            LastFrameInstancedDrawCallCount++;
                            LastFrameInstancedInstanceCount += batchCount;
                            ci += batchCount - 1;
                            continue;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                            {
                                Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
                            }
                        }
                    }
                }

                try
                {
                    var cull = twoSided ? ShaderPreviewCull.Off : shadowPass.Operation.Pass.State.Cull;
                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, shadowPass.Gpu.CanUseSplitDepth20);
                    var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, slopeBias, layout);
                    if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: default,
                            DepthTarget: atlasTarget,
                            Pipeline: pipe,
                            ViewportX: viewportX,
                            ViewportY: viewportY,
                            ViewportWidth: tileSize,
                            ViewportHeight: tileSize));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = pipe;
                        bindState.LastMaterialPass = null;
                        bindState.InvalidateConstantBuffers();
                    }

                    var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                    BindMeshGeometry(in mesh, layout, topology, ref bindState);

                    var shadowDrawCtx = default(DrawContext);
                    shadowDrawCtx.Draw = item;
                    if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                    {
                        BindCompiledStageResources(mat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            shadowPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                            tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        if (keepFragment)
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        if (shadowPass.Geometry != null)
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        if (shadowPass.Hull != null)
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        if (shadowPass.Domain != null)
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        bindState.LastMaterialPass = shadowPass;
                    }

                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };
                    long drawSeq = ++_drawSeq;
                    if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (keepFragment && shadowPass.Fragment.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                    {
                        UpdateStagePerDrawBuffers(sgs, ShaderPreviewProgramKind.Geometry,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                    {
                        UpdateStagePerDrawBuffers(shs, ShaderPreviewProgramKind.Hull,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                    {
                        UpdateStagePerDrawBuffers(sds, ShaderPreviewProgramKind.Domain,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }

                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    LastFrameHdrpShadowDrawCount++;
                    LastFrameDrawCallCount++;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                    {
                        Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void RenderHdrpShadowTileRingBuffered(
            GpuTextureHandle atlasTarget,
            int viewportX,
            int viewportY,
            int tileSize,
            in Mat4 lightViewPureRot,
            in Mat4 lightProjRev,
            Vec3 shadowOriginWS,
            float slopeBias,
            SceneFrameContext frameCtx,
            long passFrameId,
            List<int> casterIndices,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            var castersSpan = CollectionsMarshal.AsSpan(_hdrpShadowCastersScratch);
            var indicesSpan = CollectionsMarshal.AsSpan(casterIndices);
            int totalCount = indicesSpan.Length;
            int cursor = 0;

            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();
                int chunkCount = 0;
                int chunkNeededBytes = 0;

                while (cursor < totalCount && chunkCount < CbRingChunkMaxDraws)
                {
                    int casterIdx = indicesSpan[cursor];
                    ref readonly var item = ref castersSpan[casterIdx];
                    var mat = GetMaterialByKey(item.MaterialKey);
                    var shadowPass = mat.ShadowCasterPass;
                    if (shadowPass == null)
                    {
                        cursor++;
                        continue;
                    }

                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    bool frontCcw = !isMirrored;
                    bool twoSided = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    if (allowInstancing && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
                    {
                        while (cursor + batchCount < totalCount
                            && batchCount < instShadowPass.MaxBatchInstances
                            && CanBatchRealShadowItems(in item, in castersSpan[indicesSpan[cursor + batchCount]], isMirrored, twoSided))
                        {
                            batchCount++;
                        }
                        isInstancedBatch = batchCount >= 2;
                    }

                    var targetPass = isInstancedBatch ? shadowPass.InstancedPass! : shadowPass;
                    var cull = twoSided ? ShaderPreviewCull.Off : targetPass.Operation.Pass.State.Cull;
                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, targetPass.Gpu.CanUseSplitDepth20);

                    bool keepFragment;
                    byte flags = isInstancedBatch ? ChunkFlagInstanced : (byte)0;
                    try
                    {
                        (_, keepFragment) = GetHdrpShadowCasterPipeline(targetPass.Operation.Pass, targetPass.Gpu, cull, frontCcw, slopeBias, layout);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                        {
                            Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
                        }
                        cursor += batchCount;
                        continue;
                    }

                    int itemBytes = isInstancedBatch
                        ? MeasureInstancedPassCbRingBytes(targetPass, includeFragment: keepFragment, batchCount)
                        : MeasurePassCbRingBytes(targetPass, includeFragment: keepFragment);
                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > _cbRingCapacity)
                    {
                        break;
                    }

                    if (keepFragment)
                    {
                        flags |= ChunkFlagIncludeFragment;
                    }

                    try
                    {
                        EnsurePassPerDrawBaseDataFresh(mat, targetPass, includeFragment: keepFragment,
                            lightViewPureRot, lightProjRev, shadowOriginWS,
                            tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        flags |= ChunkFlagSkipped;
                        if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                        {
                            Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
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
                    _chunkDrawFlags[chunkCount] = flags;
                    chunkNeededBytes += (flags & ChunkFlagSkipped) == 0 ? itemBytes : 0;
                    chunkCount++;
                    cursor += batchCount;
                }

                if (chunkCount == 0)
                {
                    break;
                }

                // Pack all per-draw and instanced CB slices for this chunk in ONE Map/Unmap.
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
                            if ((flags & ChunkFlagSkipped) != 0)
                            {
                                continue;
                            }

                            int startCursor = _chunkItemIndices[k];
                            int batchCount = _chunkBatchCounts[k];
                            bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                            bool keepFragment = (flags & ChunkFlagIncludeFragment) != 0;
                            ref readonly var item = ref castersSpan[indicesSpan[startCursor]];
                            var mat = GetMaterialByKey(item.MaterialKey);
                            if (isInstanced)
                            {
                                PackInstancedPassToRing(mappedBase, ref writeOffset, mat.ShadowCasterPass!.InstancedPass!, includeFragment: keepFragment,
                                    castersSpan, startCursor, batchCount, _chunkMatrixCaches[k].IsMirrored, lightViewPureRot, lightProjRev,
                                    frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, indexMap: indicesSpan);
                            }
                            else
                            {
                                var shadowPass = mat.ShadowCasterPass!;
                                int seenShared = 0;
                                PackPassPerDrawToRing(mappedBase, ref writeOffset, shadowPass, includeFragment: keepFragment,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev,
                                    frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref seenShared);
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

                // Issue draws for this chunk.
                for (int k = 0; k < chunkCount; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte flags = _chunkDrawFlags[k];
                    if ((flags & ChunkFlagSkipped) != 0)
                    {
                        continue;
                    }

                    int startCursor = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    ref readonly var item = ref castersSpan[indicesSpan[startCursor]];
                    var mat = GetMaterialByKey(item.MaterialKey);
                    var shadowPass = isInstanced ? mat.ShadowCasterPass!.InstancedPass! : mat.ShadowCasterPass!;
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    bool frontCcw = !_chunkMatrixCaches[k].IsMirrored;
                    bool twoSided = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                    try
                    {
                        var cull = twoSided ? ShaderPreviewCull.Off : shadowPass.Operation.Pass.State.Cull;
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, shadowPass.Gpu.CanUseSplitDepth20);
                        var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, slopeBias, layout);
                        if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: atlasTarget,
                                Pipeline: pipe,
                                ViewportX: viewportX,
                                ViewportY: viewportY,
                                ViewportWidth: tileSize,
                                ViewportHeight: tileSize));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = pipe;
                            bindState.LastMaterialPass = null;
                            bindState.InvalidateConstantBuffers();
                        }

                        var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, layout, topology, ref bindState);

                        if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                shadowPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            if (keepFragment)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                    unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Geometry != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Hull != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Domain != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            bindState.LastMaterialPass = shadowPass;
                        }

                        int sliceCursor = _chunkFirstSlice[k];
                        long drawSeq = ++_drawSeq;
                        if (isInstanced)
                        {
                            if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (keepFragment && shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(igs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                            LastFrameHdrpShadowDrawCount++;
                            LastFrameDrawCallCount++;
                            LastFrameInstancedDrawCallCount++;
                            LastFrameInstancedInstanceCount += batchCount;
                        }
                        else
                        {
                            if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (keepFragment && shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                            {
                                BindStagePerDrawBuffersFromRing(sgs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                            {
                                BindStagePerDrawBuffersFromRing(shs, ShaderPreviewProgramKind.Hull, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                            {
                                BindStagePerDrawBuffersFromRing(sds, ShaderPreviewProgramKind.Domain, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                            LastFrameHdrpShadowDrawCount++;
                            LastFrameDrawCallCount++;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                        {
                            Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
                        }
                    }
                }
            }
        }
    }
}
