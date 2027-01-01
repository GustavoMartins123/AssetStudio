#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void DrawDirectionalShadowCasters(
            SceneFrameContext frameCtx,
            NumericsMatrix4x4 lightView,
            NumericsMatrix4x4 lightOrthoRev,
            NumericsVector4 urpBiasVec,
            List<int> culledIndices,
            CancellationToken token) =>
            DrawShadowCastersToTarget(
                _shadowMap,
                viewportX: 0,
                viewportY: 0,
                viewportWidth: _shadowMapWidth > 0 ? _shadowMapWidth : ShadowMapSize,
                viewportHeight: _shadowMapHeight > 0 ? _shadowMapHeight : ShadowMapSize,
                frameCtx,
                lightView,
                lightOrthoRev,
                lightView * lightOrthoRev,
                frameCtx.MainLightDirLH,
                urpBiasVec,
                frameCtx.ShadowBiasBuiltIn,
                passFrameId: -(++_dirShadowPassSeq),
                countAsDirShadowDraw: true,
                culledIndices,
                token);

        private void DrawShadowCastersToTarget(
            GpuTextureHandle depthTarget,
            int viewportX,
            int viewportY,
            int viewportWidth,
            int viewportHeight,
            SceneFrameContext frameCtx,
            NumericsMatrix4x4 lightView,
            NumericsMatrix4x4 lightProjRev,
            NumericsMatrix4x4 lightViewProj,
            NumericsVector3 lightDirLH,
            NumericsVector4 urpBiasVec,
            NumericsVector4 builtInBiasVec,
            long passFrameId,
            bool countAsDirShadowDraw,
            List<int> culledIndices,
            CancellationToken token)
        {
            if (culledIndices.Count == 0)
            {
                return;
            }
            if (EnsureCbRingBuffer())
            {
                DrawShadowCastersRingBuffered(
                    depthTarget, viewportX, viewportY, viewportWidth, viewportHeight,
                    frameCtx, lightView, lightProjRev, lightViewProj, lightDirLH,
                    urpBiasVec, builtInBiasVec, passFrameId, countAsDirShadowDraw, culledIndices, token);
            }
            else
            {
                DrawShadowCastersLegacy(
                    depthTarget, viewportX, viewportY, viewportWidth, viewportHeight,
                    frameCtx, lightView, lightProjRev, lightViewProj, lightDirLH,
                    urpBiasVec, builtInBiasVec, passFrameId, countAsDirShadowDraw, culledIndices, token);
            }
        }

        private void DrawShadowCastersLegacy(
            GpuTextureHandle depthTarget,
            int viewportX,
            int viewportY,
            int viewportWidth,
            int viewportHeight,
            SceneFrameContext frameCtx,
            NumericsMatrix4x4 lightView,
            NumericsMatrix4x4 lightProjRev,
            NumericsMatrix4x4 lightViewProj,
            NumericsVector3 lightDirLH,
            NumericsVector4 urpBiasVec,
            NumericsVector4 builtInBiasVec,
            long passFrameId,
            bool countAsDirShadowDraw,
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
                                        DepthTarget: depthTarget,
                                        Pipeline: pipe,
                                        ViewportX: viewportX,
                                        ViewportY: viewportY,
                                        ViewportWidth: viewportWidth,
                                        ViewportHeight: viewportHeight));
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
                                    EnsureShadowCasterFrameValues(realMat, passFrameId, viewportWidth, viewportHeight, in lightProjRev, lightDirLH, urpBiasVec, builtInBiasVec);
                                    BindCompiledStageResources(realMat, instShadowPass, instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                        instShadowPass.Gpu.UnusedVertexParameter, lightView, lightProjRev, frameCtx.Eye,
                                        viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx);
                                    BindCompiledStageResources(realMat, instShadowPass, instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                        unusedVertexParameter: null, lightView, lightProjRev, frameCtx.Eye,
                                        viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx);
                                    if (instShadowPass.Geometry != null)
                                    {
                                        BindCompiledStageResources(realMat, instShadowPass, instShadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                            null, lightView, lightProjRev, frameCtx.Eye,
                                            viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx);
                                    }
                                    bindState.LastMaterialPass = instShadowPass;
                                    bindState.InvalidateConstantBuffers();
                                }

                                PopulateInstancedBatchMatrixCaches(castersSpan, idx, batchCount, isMirrored, indexMap: culledSpan);
                                long drawSeq = ++_drawSeq;
                                if (instShadowPass.Vertex.PerDrawBuffers.Length > 0)
                                {
                                    UpdateInstancedStagePerDrawBuffers(instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                        castersSpan, idx, batchCount, isMirrored, lightView, lightProjRev,
                                        rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, realMat.IsLinear, ref bindState, trackBindState: false, drawSeq, indexMap: culledSpan);
                                }
                                if (instShadowPass.Fragment.PerDrawBuffers.Length > 0)
                                {
                                    UpdateInstancedStagePerDrawBuffers(instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                        castersSpan, idx, batchCount, isMirrored, lightView, lightProjRev,
                                        rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, realMat.IsLinear, ref bindState, trackBindState: false, drawSeq, indexMap: culledSpan);
                                }
                                if (instShadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                                {
                                    UpdateInstancedStagePerDrawBuffers(igs, ShaderPreviewProgramKind.Geometry,
                                        castersSpan, idx, batchCount, isMirrored, lightView, lightProjRev,
                                        rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, realMat.IsLinear, ref bindState, trackBindState: false, drawSeq, indexMap: culledSpan);
                                }

                                _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                                if (countAsDirShadowDraw) LastFrameDirShadowDrawCount++;
                                LastFrameDrawCallCount++;
                                LastFrameInstancedDrawCallCount++;
                                LastFrameInstancedInstanceCount += batchCount;
                                idx += batchCount - 1;
                                continue;
                            }
                            catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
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
                                DepthTarget: depthTarget,
                                Pipeline: pipe,
                                ViewportX: viewportX,
                                ViewportY: viewportY,
                                ViewportWidth: viewportWidth,
                                ViewportHeight: viewportHeight));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = pipe;
                            bindState.LastMaterialPass = null;
                        }

                        var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, layout, topology, ref bindState);

                        if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                        {
                            EnsureShadowCasterFrameValues(realMat, passFrameId, viewportWidth, viewportHeight, in lightProjRev, lightDirLH, urpBiasVec, builtInBiasVec);
                            var shadowDrawCtx = default(DrawContext);
                            BindCompiledStageResources(realMat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                shadowPass.Gpu.UnusedVertexParameter, lightView, lightProjRev, frameCtx.Eye,
                                viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx);
                            BindCompiledStageResources(realMat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                unusedVertexParameter: null, lightView, lightProjRev, frameCtx.Eye,
                                viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx);
                            if (shadowPass.Geometry != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, lightView, lightProjRev, frameCtx.Eye,
                                    viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx);
                            }
                            if (shadowPass.Hull != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, lightView, lightProjRev, frameCtx.Eye,
                                    viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx);
                            }
                            if (shadowPass.Domain != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, lightView, lightProjRev, frameCtx.Eye,
                                    viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx);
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
                                ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }
                        if (shadowPass.Fragment.PerDrawBuffers.Length > 0)
                        {
                            UpdateStagePerDrawBuffers(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }
                        if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                        {
                            UpdateStagePerDrawBuffers(sgs, ShaderPreviewProgramKind.Geometry,
                                ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }
                        if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                        {
                            UpdateStagePerDrawBuffers(shs, ShaderPreviewProgramKind.Hull,
                                ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }
                        if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                        {
                            UpdateStagePerDrawBuffers(sds, ShaderPreviewProgramKind.Domain,
                                ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                        }

                        _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                        if (countAsDirShadowDraw) LastFrameDirShadowDrawCount++;
                        LastFrameDrawCallCount++;
                        drewRealShadowCaster = true;
                        if (hasExtraShadowPasses)
                        {
                            DrawAdditionalShadowCasterPasses(
                                depthTarget, viewportX, viewportY, viewportWidth, viewportHeight,
                                realMat, in item, in mesh, isMirrored, twoSidedCaster,
                                frameCtx, lightView, lightProjRev, lightDirLH, urpBiasVec, builtInBiasVec,
                                passFrameId, countAsDirShadowDraw, rebindPerDrawCbSlot, ref bindState, ref lastFallbackAlphaTex);
                        }
                    }
                    catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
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
                            DrawFallbackShadowCasterInstancedBatch(
                                depthTarget, viewportX, viewportY, viewportWidth, viewportHeight,
                                castersSpan, culledSpan, idx, fbBatch, in mesh, isMirrored, twoSidedCaster,
                                lightViewProj, lightDirLH, urpBiasVec, countAsDirShadowDraw,
                                ref bindState, ref lastFallbackAlphaTex, default, default);
                            idx += fbBatch - 1;
                            continue;
                        }
                    }

                    if (DrawFallbackShadowCasterItem(
                        depthTarget, viewportX, viewportY, viewportWidth, viewportHeight,
                        in item, in mesh, isMirrored, twoSidedCaster, lightViewProj, lightDirLH, urpBiasVec,
                        ref bindState, ref lastFallbackAlphaTex, ringSlice: default))
                    {
                        if (countAsDirShadowDraw) LastFrameDirShadowDrawCount++;
                        LastFrameDrawCallCount++;
                    }
                }
            }
        }

        private void DrawShadowCastersRingBuffered(
            GpuTextureHandle depthTarget,
            int viewportX,
            int viewportY,
            int viewportWidth,
            int viewportHeight,
            SceneFrameContext frameCtx,
            NumericsMatrix4x4 lightView,
            NumericsMatrix4x4 lightProjRev,
            NumericsMatrix4x4 lightViewProj,
            NumericsVector3 lightDirLH,
            NumericsVector4 urpBiasVec,
            NumericsVector4 builtInBiasVec,
            long passFrameId,
            bool countAsDirShadowDraw,
            List<int> culledIndices,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            bool useRealMdi = UsesMultiDrawIndirect;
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
                int chunkMdiCmdCount = 0;

                while (cursor < total)
                {
                    EnsureChunkCapacity(chunkCount + 1);
                    int casterIdx = culledSpan[cursor];
                    ref readonly var item = ref castersSpan[casterIdx];
                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    bool twoSidedCaster = item.CastShadows == Renderer.ShadowCastingModeTwoSided;
                    SceneMaterial? realMat = null;
                    bool useReal = !item.IsFallbackPbr && TryGetMaterial(item.MaterialKey, out realMat) && realMat.ShadowCasterPass != null;

                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    bool isVulkanMdiBatch = false;
                    int mdiCmdOffsetLocal = 0;
                    int mdiCmdCountLocal = 0;
                    int itemBytes;
                    if (useReal)
                    {
                        var shadowPass = realMat!.ShadowCasterPass!;
                        bool hasExtraShadowPasses = realMat.AdditionalShadowCasterPasses is { Length: > 0 };
                        bool hasSameMatNext = allowInstancing && !hasExtraShadowPasses
                            && cursor + 1 < total
                            && !castersSpan[culledSpan[cursor + 1]].IsFallbackPbr
                            && castersSpan[culledSpan[cursor + 1]].MaterialKey == item.MaterialKey;
                        if (hasSameMatNext && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
                        {
                            while (cursor + batchCount < total
                                && batchCount < instShadowPass.MaxBatchInstances
                                && CanBatchRealShadowItems(in item, in castersSpan[culledSpan[cursor + batchCount]], isMirrored, twoSidedCaster))
                            {
                                batchCount++;
                            }
                            isInstancedBatch = batchCount >= 2;

                            if (useRealMdi && cursor + batchCount < total && batchCount < instShadowPass.MaxBatchInstances)
                            {
                                ref readonly var nextAfterSame = ref castersSpan[culledSpan[cursor + batchCount]];
                                if (!nextAfterSame.IsFallbackPbr
                                    && nextAfterSame.MaterialKey == item.MaterialKey
                                    && nextAfterSame.MeshKey != item.MeshKey
                                    && (nextAfterSame.CastShadows == Renderer.ShadowCastingModeTwoSided) == twoSidedCaster
                                    && IsMirroredTransform(nextAfterSame.WorldUnity) == isMirrored
                                    && CanUseMdiForInstancedRealPass(instShadowPass, includeFragment: true))
                                {
                                    ref readonly var firstMesh = ref GetMeshByKey(item.MeshKey);
                                    var firstLayout = ResolveMeshVertexLayout(in firstMesh, depthOrShadowPass: true, instShadowPass.Gpu.CanUseSplitDepth20);
                                    ref readonly var nextMesh = ref GetMeshByKey(nextAfterSame.MeshKey);
                                    var nextLayout = ResolveMeshVertexLayout(in nextMesh, depthOrShadowPass: true, instShadowPass.Gpu.CanUseSplitDepth20);
                                    uint deviceMaxMdi = _device.Capabilities.MaxMultiDrawIndirectCount;
                                    int maxSubRuns = deviceMaxMdi > 0u
                                        ? (int)Math.Min(deviceMaxMdi, (uint)instShadowPass.MaxBatchInstances)
                                        : instShadowPass.MaxBatchInstances;
                                    if (maxSubRuns >= 2 && SameSharedGeometryBuffers(in firstMesh, in nextMesh, firstLayout, nextLayout))
                                    {
                                        int scanCount = batchCount + 1;
                                        int subRunCount = 2;
                                        int prevMeshKey = nextAfterSame.MeshKey;

                                        while (cursor + scanCount < total && scanCount < instShadowPass.MaxBatchInstances)
                                        {
                                            ref readonly var cand = ref castersSpan[culledSpan[cursor + scanCount]];
                                            if (cand.IsFallbackPbr
                                                || cand.MaterialKey != item.MaterialKey
                                                || (cand.CastShadows == Renderer.ShadowCastingModeTwoSided) != twoSidedCaster
                                                || IsMirroredTransform(cand.WorldUnity) != isMirrored)
                                            {
                                                break;
                                            }
                                            ref readonly var candMesh = ref GetMeshByKey(cand.MeshKey);
                                            var candLayout = ResolveMeshVertexLayout(in candMesh, depthOrShadowPass: true, instShadowPass.Gpu.CanUseSplitDepth20);
                                            if (!SameSharedGeometryBuffers(in firstMesh, in candMesh, firstLayout, candLayout))
                                            {
                                                break;
                                            }
                                            if (cand.MeshKey != prevMeshKey)
                                            {
                                                if (subRunCount >= maxSubRuns)
                                                {
                                                    break;
                                                }
                                                subRunCount++;
                                                prevMeshKey = cand.MeshKey;
                                            }
                                            scanCount++;
                                        }

                                        batchCount = scanCount;
                                        isInstancedBatch = true;
                                        isVulkanMdiBatch = true;
                                        mdiCmdOffsetLocal = chunkMdiCmdCount;
                                        mdiCmdCountLocal = subRunCount;
                                        EnsureArrayCapacity(ref _cpuMdiCommands, (chunkMdiCmdCount + subRunCount) * 5, 1280);

                                        int localInst = 0;
                                        while (localInst < scanCount)
                                        {
                                            int subMeshKey = castersSpan[culledSpan[cursor + localInst]].MeshKey;
                                            int subStart = localInst;
                                            localInst++;
                                            while (localInst < scanCount && castersSpan[culledSpan[cursor + localInst]].MeshKey == subMeshKey)
                                            {
                                                localInst++;
                                            }
                                            ref readonly var subMesh = ref GetMeshByKey(subMeshKey);
                                            int cw = chunkMdiCmdCount * 5;
                                            _cpuMdiCommands[cw] = checked((uint)subMesh.Count);
                                            _cpuMdiCommands[cw + 1] = checked((uint)(localInst - subStart));
                                            _cpuMdiCommands[cw + 2] = checked((uint)subMesh.StartIndex);
                                            _cpuMdiCommands[cw + 3] = 0u;
                                            _cpuMdiCommands[cw + 4] = checked((uint)subStart);
                                            chunkMdiCmdCount++;
                                        }
                                    }
                                }
                            }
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
                        if (isVulkanMdiBatch)
                        {
                            chunkMdiCmdCount = mdiCmdOffsetLocal;
                        }
                        break;
                    }

                    byte flags = (byte)((isInstancedBatch ? ChunkFlagInstanced : 0)
                        | (isVulkanMdiBatch ? ChunkFlagVulkanMdi : 0));
                    if (useReal)
                    {
                        var targetPass = isInstancedBatch ? realMat!.ShadowCasterPass!.InstancedPass! : realMat!.ShadowCasterPass!;
                        EnsureShadowCasterFrameValues(realMat!, passFrameId, viewportWidth, viewportHeight, in lightProjRev, lightDirLH, urpBiasVec, builtInBiasVec);
                        try
                        {
                            EnsurePassPerDrawBaseDataFresh(realMat!, targetPass, includeFragment: true,
                                lightView, lightProjRev, frameCtx.Eye, viewportWidth, viewportHeight,
                                frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            if (isVulkanMdiBatch)
                            {
                                chunkMdiCmdCount = mdiCmdOffsetLocal;
                                isVulkanMdiBatch = false;
                                mdiCmdOffsetLocal = 0;
                                mdiCmdCountLocal = 0;
                            }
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
                    _chunkMdiCmdOffsets[chunkCount] = mdiCmdOffsetLocal;
                    _chunkMdiCmdCounts[chunkCount] = mdiCmdCountLocal;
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
                            out _, out _, out var uvSt, out float cutoff, out float alphaScale, out _, out bool skipEvicted);
                        if (skipEvicted)
                        {
                            flags |= ChunkFlagSkipped;
                        }
                        else
                        {
                            _chunkShadowCbs[chunkCount] = new ShadowCasterCb
                            {
                                LightViewProj = lightViewProj,
                                ObjectToWorld = item.WorldUnity,
                                ShadowBias = new NumericsVector4(urpBiasVec.X, urpBiasVec.Y, urpBiasVec.Z, 0f),
                                LightDir = new NumericsVector4(lightDirLH, 0f),
                                UvScaleOffset = uvSt,
                                Cutoff = new NumericsVector4(cutoff, alphaScale, 0f, 0f)
                            };
                        }
                    }

                    _chunkDrawFlags[chunkCount] = flags;
                    chunkNeededBytes += (flags & ChunkFlagSkipped) == 0 ? itemBytes : 0;
                    chunkCount++;
                    cursor += batchCount;
                }

                int chunkMdiCmdBase = chunkMdiCmdCount > 0
                    ? UploadVulkanMdiCommandsArena(_cpuMdiCommands.AsSpan(0, chunkMdiCmdCount * 5))
                    : 0;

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
                                        castersSpan, startCursor, batchCount, _chunkMatrixCaches[k].IsMirrored, lightView, lightProjRev,
                                        frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, indexMap: culledSpan);
                                }
                                else
                                {
                                    int seenShared = 0;
                                    PackPassPerDrawToRing(mappedBase, ref writeOffset, realMat.ShadowCasterPass!, includeFragment: true,
                                        ref _chunkMatrixCaches[k], lightView, lightProjRev,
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
                    if ((flags & ChunkFlagSkipped) != 0)
                    {
                        continue;
                    }
                    int startCursor = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    bool isRealMdiShadow = (flags & ChunkFlagVulkanMdi) != 0;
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
                            DrawFallbackShadowCasterInstancedBatch(
                                depthTarget, viewportX, viewportY, viewportWidth, viewportHeight,
                                castersSpan, culledSpan, startCursor, batchCount, in mesh, isMirrored, twoSidedCaster,
                                lightViewProj, lightDirLH, urpBiasVec, countAsDirShadowDraw,
                                ref bindState, ref lastFallbackAlphaTex,
                                _chunkSlices[sliceCursor], _chunkSlices[sliceCursor + 1]);
                        }
                        else if (DrawFallbackShadowCasterItem(
                            depthTarget, viewportX, viewportY, viewportWidth, viewportHeight,
                            in item, in mesh, isMirrored, twoSidedCaster, lightViewProj, lightDirLH, urpBiasVec,
                            ref bindState, ref lastFallbackAlphaTex, _chunkSlices[sliceCursor]))
                        {
                            if (countAsDirShadowDraw) LastFrameDirShadowDrawCount++;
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
                        bool useD3D12InstIdStream = isRealMdiShadow && UsesD3D12RootConstantMdi;
                        var pipe = useD3D12InstIdStream
                            ? GetD3D12MdiRealShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, layout)
                            : GetRealShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, layout);
                        if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: depthTarget,
                                Pipeline: pipe,
                                ViewportX: viewportX,
                                ViewportY: viewportY,
                                ViewportWidth: viewportWidth,
                                ViewportHeight: viewportHeight));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = pipe;
                            bindState.LastMaterialPass = null;
                        }

                        var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        if (isRealMdiShadow)
                        {
                            if (useD3D12InstIdStream)
                            {
                                EnsureD3D12InstanceIdBuffer(batchCount);
                            }
                            BindMeshGeometryZeroIndexOffset(in mesh, layout, topology, ref bindState, bindInstanceIdStream: useD3D12InstIdStream);
                        }
                        else
                        {
                            BindMeshGeometry(in mesh, layout, topology, ref bindState);
                        }

                        if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                        {
                            EnsureShadowCasterFrameValues(realMat, passFrameId, viewportWidth, viewportHeight, in lightProjRev, lightDirLH, urpBiasVec, builtInBiasVec);
                            BindCompiledStageResources(realMat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                shadowPass.Gpu.UnusedVertexParameter, lightView, lightProjRev, frameCtx.Eye,
                                viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
                            BindCompiledStageResources(realMat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                unusedVertexParameter: null, lightView, lightProjRev, frameCtx.Eye,
                                viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
                            if (shadowPass.Geometry != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, lightView, lightProjRev, frameCtx.Eye,
                                    viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Hull != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, lightView, lightProjRev, frameCtx.Eye,
                                    viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Domain != null)
                            {
                                BindCompiledStageResources(realMat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, lightView, lightProjRev, frameCtx.Eye,
                                    viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], skipRingPerDrawBind: true);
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
                                    ref _chunkMatrixCaches[k], lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(igs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            if (isRealMdiShadow)
                            {
                                _device.MultiDrawIndexedIndirect(_vkMdiIndirectBuffer, checked((chunkMdiCmdBase + _chunkMdiCmdOffsets[k]) * 20), _chunkMdiCmdCounts[k]);
                                RecordVulkanMdiTelemetry(batchCount, bindlessActive: false, indirectCountActive: false, commandCount: _chunkMdiCmdCounts[k]);
                            }
                            else
                            {
                                _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                            }
                            if (countAsDirShadowDraw) LastFrameDirShadowDrawCount++;
                            LastFrameDrawCallCount++;
                            LastFrameInstancedDrawCallCount++;
                            LastFrameInstancedInstanceCount += batchCount;
                        }
                        else
                        {
                            if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                            {
                                BindStagePerDrawBuffersFromRing(sgs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                            {
                                BindStagePerDrawBuffersFromRing(shs, ShaderPreviewProgramKind.Hull, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                            {
                                BindStagePerDrawBuffersFromRing(sds, ShaderPreviewProgramKind.Domain, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], realMat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                            if (countAsDirShadowDraw) LastFrameDirShadowDrawCount++;
                            LastFrameDrawCallCount++;
                            if (realMat.AdditionalShadowCasterPasses is { Length: > 0 })
                            {
                                DrawAdditionalShadowCasterPasses(
                                    depthTarget, viewportX, viewportY, viewportWidth, viewportHeight,
                                    realMat, in item, in mesh, isMirrored, twoSidedCaster,
                                    frameCtx, lightView, lightProjRev, lightDirLH, urpBiasVec, builtInBiasVec,
                                    passFrameId, countAsDirShadowDraw, rebindPerDrawCbSlot, ref bindState, ref lastFallbackAlphaTex);
                            }
                        }
                        drewReal = true;
                    }
                    catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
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
                            if (DrawFallbackShadowCasterItem(
                                depthTarget, viewportX, viewportY, viewportWidth, viewportHeight,
                                in fbItem, in mesh, isMirrored, twoSidedCaster, lightViewProj, lightDirLH, urpBiasVec,
                                ref bindState, ref lastFallbackAlphaTex, ringSlice: default))
                            {
                                if (countAsDirShadowDraw) LastFrameDirShadowDrawCount++;
                                LastFrameDrawCallCount++;
                            }
                        }
                    }
                }
            }
        }

        private void DrawAdditionalShadowCasterPasses(
            GpuTextureHandle depthTarget,
            int viewportX,
            int viewportY,
            int viewportWidth,
            int viewportHeight,
            SceneMaterial realMat,
            in Scene3DShaderDraw item,
            in SceneMesh mesh,
            bool isMirrored,
            bool twoSidedCaster,
            SceneFrameContext frameCtx,
            NumericsMatrix4x4 lightView,
            NumericsMatrix4x4 lightProjRev,
            NumericsVector3 lightDirLH,
            NumericsVector4 urpBiasVec,
            NumericsVector4 builtInBiasVec,
            long passFrameId,
            bool countAsDirShadowDraw,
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
            EnsureShadowCasterFrameValues(realMat, passFrameId, viewportWidth, viewportHeight, in lightProjRev, lightDirLH, urpBiasVec, builtInBiasVec);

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
                            DepthTarget: depthTarget,
                            Pipeline: pipe,
                            ViewportX: viewportX,
                            ViewportY: viewportY,
                            ViewportWidth: viewportWidth,
                            ViewportHeight: viewportHeight));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = pipe;
                        bindState.LastMaterialPass = null;
                    }

                    var topology = extraPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                    BindMeshGeometry(in mesh, layout, topology, ref bindState);

                    if (!ReferenceEquals(bindState.LastMaterialPass, extraPass))
                    {
                        BindCompiledStageResources(realMat, extraPass, extraPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            extraPass.Gpu.UnusedVertexParameter, lightView, lightProjRev, frameCtx.Eye,
                            viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in perDrawCtx);
                        BindCompiledStageResources(realMat, extraPass, extraPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            unusedVertexParameter: null, lightView, lightProjRev, frameCtx.Eye,
                            viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in perDrawCtx);
                        if (extraPass.Geometry != null)
                        {
                            BindCompiledStageResources(realMat, extraPass, extraPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                null, lightView, lightProjRev, frameCtx.Eye,
                                viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in perDrawCtx);
                        }
                        if (extraPass.Hull != null)
                        {
                            BindCompiledStageResources(realMat, extraPass, extraPass.Hull, ShaderPreviewProgramKind.Hull,
                                null, lightView, lightProjRev, frameCtx.Eye,
                                viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in perDrawCtx);
                        }
                        if (extraPass.Domain != null)
                        {
                            BindCompiledStageResources(realMat, extraPass, extraPass.Domain, ShaderPreviewProgramKind.Domain,
                                null, lightView, lightProjRev, frameCtx.Eye,
                                viewportWidth, viewportHeight, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in perDrawCtx);
                        }
                        bindState.LastMaterialPass = extraPass;
                        bindState.InvalidateConstantBuffers();
                    }

                    if (extraPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(extraPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }
                    if (extraPass.Fragment.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(extraPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }
                    if (extraPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                    {
                        UpdateStagePerDrawBuffers(sgs, ShaderPreviewProgramKind.Geometry,
                            ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }
                    if (extraPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                    {
                        UpdateStagePerDrawBuffers(shs, ShaderPreviewProgramKind.Hull,
                            ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }
                    if (extraPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                    {
                        UpdateStagePerDrawBuffers(sds, ShaderPreviewProgramKind.Domain,
                            ref matrixCache, lightView, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref perDrawCtx, realMat.IsLinear);
                    }

                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    if (countAsDirShadowDraw) LastFrameDirShadowDrawCount++;
                    LastFrameDrawCallCount++;
                }
                catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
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
            out ShaderPreviewCull cull,
            out bool skipEvictedCutout)
        {
            alphaClip = false;
            alphaTex = _shadowFallbackWhiteTex;
            uvSt = new NumericsVector4(1f, 1f, 0f, 0f);
            cutoff = 0.5f;
            alphaScale = 1f;
            cull = twoSidedCaster ? ShaderPreviewCull.Off : ShaderPreviewCull.Back;
            skipEvictedCutout = false;

            if (item.IsFallbackPbr && TryGetFallbackMaterial(item.MaterialKey, out var fbMat))
            {
                bool fbAlphaClip = fbMat.Data.AlphaMode == 1 || fbMat.Data.AutoAlphaClip;
                cull = twoSidedCaster
                    ? ShaderPreviewCull.Off
                    : fbMat.Data.CullMode ?? ((fbMat.Data.IsDoubleSided || fbMat.Data.AutoAlphaClip) ? ShaderPreviewCull.Off : ShaderPreviewCull.Back);
                if (fbAlphaClip)
                {
                    if (!fbMat.BaseMap.Image.IsValid)
                    {
                        skipEvictedCutout = true;
                        return;
                    }
                    alphaClip = true;
                    alphaTex = fbMat.BaseMap;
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
                    if (!matFallback.AlphaTestShadowBaseMap.Image.IsValid
                        && matFallback.AlphaTestShadowMapEvicted
                        && matFallback.AlphaTestShadowTextureName != null
                        && matFallback.Textures.TryGetValue(matFallback.AlphaTestShadowTextureName, out var dictTex)
                        && dictTex.Image.IsValid)
                    {
                        matFallback.AlphaTestShadowBaseMap = dictTex;
                        matFallback.AlphaTestShadowMapEvicted = false;
                        _warnedPassErrors.Remove((matFallback.Key, "AlphaTestShadowEvicted"));
                    }

                    if (!matFallback.AlphaTestShadowBaseMap.Image.IsValid)
                    {
                        skipEvictedCutout = true;
                        return;
                    }

                    alphaClip = true;
                    alphaTex = matFallback.AlphaTestShadowBaseMap;
                    uvSt = matFallback.AlphaTestShadowUvST;
                    cutoff = matFallback.AlphaTestShadowCutoff;
                    alphaScale = matFallback.AlphaTestShadowAlphaScale;
                }
            }
        }

        private bool DrawFallbackShadowCasterItem(
            GpuTextureHandle depthTarget,
            int viewportX,
            int viewportY,
            int viewportWidth,
            int viewportHeight,
            in Scene3DShaderDraw item,
            in SceneMesh mesh,
            bool isMirrored,
            bool twoSidedCaster,
            NumericsMatrix4x4 lightViewProj,
            NumericsVector3 lightDirLH,
            NumericsVector4 urpBiasVec,
            ref PassBindState bindState,
            ref GpuTextureHandle lastFallbackAlphaTex,
            CbRingSlice ringSlice)
        {
            ResolveFallbackShadowCasterMaterial(in item, twoSidedCaster,
                out bool alphaClip, out var alphaTex, out var uvSt, out float cutoff, out float alphaScale, out var cull, out bool skipEvicted);
            if (skipEvicted)
            {
                return false;
            }

            var fbLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pipe = GetFallbackShadowCasterPipeline(alphaClip, cull, frontCounterClockwise: !isMirrored, fbLayout);
            if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: default,
                    DepthTarget: depthTarget,
                    Pipeline: pipe,
                    ViewportX: viewportX,
                    ViewportY: viewportY,
                    ViewportWidth: viewportWidth,
                    ViewportHeight: viewportHeight));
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
                    LightViewProj = lightViewProj,
                    ObjectToWorld = item.WorldUnity,
                    ShadowBias = new NumericsVector4(urpBiasVec.X, urpBiasVec.Y, urpBiasVec.Z, 0f),
                    LightDir = new NumericsVector4(lightDirLH, 0f),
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
            return true;
        }

        private bool DrawFallbackShadowCasterInstancedBatch(
            GpuTextureHandle depthTarget,
            int viewportX,
            int viewportY,
            int viewportWidth,
            int viewportHeight,
            ReadOnlySpan<Scene3DShaderDraw> castersSpan,
            ReadOnlySpan<int> indexMap,
            int startCursor,
            int instanceCount,
            in SceneMesh mesh,
            bool isMirrored,
            bool twoSidedCaster,
            NumericsMatrix4x4 lightViewProj,
            NumericsVector3 lightDirLH,
            NumericsVector4 urpBiasVec,
            bool countAsDirShadowDraw,
            ref PassBindState bindState,
            ref GpuTextureHandle lastFallbackAlphaTex,
            CbRingSlice cbSlice,
            CbRingSlice instSlice)
        {
            ref readonly var first = ref castersSpan[indexMap[startCursor]];
            ResolveFallbackShadowCasterMaterial(in first, twoSidedCaster,
                out bool alphaClip, out var alphaTex, out var uvSt, out float cutoff, out float alphaScale, out var cull, out bool skipEvicted);
            if (skipEvicted)
            {
                return false;
            }

            var fbLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pipe = GetFallbackShadowCasterInstancedPipeline(alphaClip, cull, frontCounterClockwise: !isMirrored, fbLayout);
            if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: default,
                    DepthTarget: depthTarget,
                    Pipeline: pipe,
                    ViewportX: viewportX,
                    ViewportY: viewportY,
                    ViewportWidth: viewportWidth,
                    ViewportHeight: viewportHeight));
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
                    LightViewProj = lightViewProj,
                    ObjectToWorld = first.WorldUnity,
                    ShadowBias = new NumericsVector4(urpBiasVec.X, urpBiasVec.Y, urpBiasVec.Z, 0f),
                    LightDir = new NumericsVector4(lightDirLH, 0f),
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
            if (countAsDirShadowDraw) LastFrameDirShadowDrawCount++;
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
            LastFrameInstancedInstanceCount += instanceCount;
            return true;
        }
    }
}
