#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void EmitGpuCulledIndirectDraws(
            GpuTextureHandle colorTarget,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int batchCount,
            int indirectArgByteBase,
            int unityCbByteBase,
            int mdiOutCmdPassBase,
            int mdiCounterPassBase,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            bool markRendered,
            GpuTextureHandle secondary,
            IReadOnlyList<GpuTextureHandle>? extra,
            bool depthOnly,
            bool isBuiltInDepthPrePass,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool fallbackIndirectSrvsBound = false;
            var vkDevice = _device as VulkanPreviewDevice;
            bool vkBindlessBound = false;
            bool useIndirectCount = UsesVulkanIndirectCount;

            for (int b = 0; b < batchCount; b++)
            {
                token.ThrowIfCancellationRequested();
                ref var rec = ref _cpuBatchRecords[b];
                if (rec.Skipped)
                {
                    continue;
                }

                ref readonly var item = ref items[rec.FirstItemIndex];
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                int argByteOffset = indirectArgByteBase + rec.IndirectArgSlot * 20;
                int ringCursor = rec.FirstRingSlice;

                if (rec.Kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                {
                    var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                    DrawFallbackPbrVulkanMdiGroup(
                        vkDevice!,
                        colorTarget,
                        in item,
                        fbMat,
                        in mesh,
                        frameCtx,
                        in rec.DrawCtx,
                        rec.IsMirrored,
                        rec.MdiBindless,
                        _vkGpuCullMdiOutBuffer,
                        mdiOutCmdPassBase + rec.MdiOutCmdBase,
                        rec.BatchCount,
                        rec.BatchCount,
                        useIndirectCount ? _vkGpuCullMdiCountsBuffer : default,
                        mdiCounterPassBase + rec.MdiGroupCounterSlot,
                        ref bindState,
                        ref vkBindlessBound);
                    LastIndirectDrawCount++;
                    if (markRendered)
                    {
                        for (int i = 0; i < rec.BatchCount; i++)
                        {
                            rendered.Add(items[rec.FirstItemIndex + i].ItemIndex);
                        }
                    }
                    continue;
                }

                if (rec.Kind is GpuCullBatchKind.FallbackSingle or GpuCullBatchKind.FallbackInstanced)
                {
                    var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                    var objSlice = _chunkSlices[ringCursor];
                    if (rec.Kind == GpuCullBatchKind.FallbackInstanced)
                    {
                        var batchSlice = _chunkSlices[ringCursor + 1];
                        DrawFallbackPbrInstancedIndirectBatch(
                            colorTarget,
                            in item,
                            fbMat,
                            in mesh,
                            frameCtx,
                            in rec.DrawCtx,
                            ref bindState,
                            objSlice,
                            batchSlice,
                            _cullFallbackInstancesBuffer,
                            _cullVisibleIndicesBuffer,
                            _cullIndirectArgsBuffer,
                            argByteOffset,
                            ref fallbackIndirectSrvsBound);
                    }
                    else
                    {
                        DrawFallbackPbrObjectIndirect(
                            colorTarget,
                            in item,
                            fbMat,
                            in mesh,
                            frameCtx,
                            in rec.DrawCtx,
                            ref bindState,
                            objSlice,
                            _cullIndirectArgsBuffer,
                            argByteOffset);
                    }

                    LastIndirectDrawCount++;
                    if (markRendered)
                    {
                        for (int i = 0; i < rec.BatchCount; i++)
                        {
                            rendered.Add(items[rec.FirstItemIndex + i].ItemIndex);
                        }
                    }
                    continue;
                }

                if (bindState.IsFallbackBound)
                {
                    bindState.IsFallbackBound = false;
                    bindState.InvalidateConstantBuffers();
                }
                fallbackIndirectSrvsBound = false;

                var material = GetMaterialByKey(item.MaterialKey);
                long drawSeq = ++_drawSeq;
                int passCount = (depthOnly || isBuiltInDepthPrePass) ? 1 : material.Passes.Length;

                if (rec.Kind == GpuCullBatchKind.RealInstanced)
                {
                    int unitySliceCursor = rec.FirstUnityCbSlice;
                    bool drawn = false;
                    for (int p = 0; p < passCount; p++)
                    {
                        var baseCp = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                        var instPass = baseCp.InstancedPass!;
                        try
                        {
                            DrawInstancedRealIndirectBatch(
                                colorTarget,
                                material,
                                instPass,
                                in mesh,
                                rec.IsMirrored,
                                ref rec.MatrixCache,
                                ref bindState,
                                frameCtx,
                                ref rec.DrawCtx,
                                secondary,
                                extra,
                                drawSeq,
                                depthOnly,
                                isBuiltInDepthPrePass,
                                ref ringCursor,
                                ref unitySliceCursor,
                                unityCbByteBase,
                                _cullIndirectArgsBuffer,
                                argByteOffset);
                            LastIndirectDrawCount++;
                            drawn = true;
                        }
                        catch (Exception ex) when (!depthOnly && !isBuiltInDepthPrePass && !material.IsHdrpMeshDecal &&
                            ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene shader pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }
                    }
                    if (drawn && markRendered)
                    {
                        for (int i = 0; i < rec.BatchCount; i++)
                        {
                            rendered.Add(items[rec.FirstItemIndex + i].ItemIndex);
                        }
                    }
                    continue;
                }

                // RealSingle
                bool singleDrawn = false;
                for (int p = 0; p < passCount; p++)
                {
                    var compiledPass = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                    try
                    {
                        DrawRealSingleIndirectObject(
                            colorTarget,
                            material,
                            compiledPass,
                            in mesh,
                            ref rec.MatrixCache,
                            ref bindState,
                            frameCtx,
                            ref rec.DrawCtx,
                            secondary,
                            extra,
                            drawSeq,
                            depthOnly,
                            isBuiltInDepthPrePass,
                            ref ringCursor,
                            _cullIndirectArgsBuffer,
                            argByteOffset);
                        LastIndirectDrawCount++;
                        singleDrawn = true;
                    }
                    catch (Exception ex) when (!depthOnly && !isBuiltInDepthPrePass && !material.IsHdrpMeshDecal &&
                        ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                        {
                            Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                        }
                    }
                }

                if (singleDrawn && !depthOnly && !isBuiltInDepthPrePass && !material.IsLinear
                    && material.ForwardAddPass is { } forwardAddPass
                    && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } addLights)
                {
                    DrawBuiltInForwardAddPasses(
                        colorTarget,
                        material,
                        forwardAddPass,
                        in item,
                        in mesh,
                        ref rec.MatrixCache,
                        ref bindState,
                        frameCtx,
                        addLights,
                        rebindPerDrawCbSlot: false,
                        _cullIndirectArgsBuffer,
                        argByteOffset);
                }

                if (singleDrawn && markRendered)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void DrawRealSingleIndirectObject(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass compiledPass,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            GpuTextureHandle secondaryColorTarget,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets,
            long drawSeq,
            bool depthOnly,
            bool isBuiltInDepthPrePass,
            ref int ringSliceCursor,
            GpuIndirectBufferHandle indirectArgs,
            int argByteOffset)
        {
            var pass = compiledPass.Operation.Pass;
            bool frontCounterClockwise = !matrixCache.IsMirrored;
            bool isDepthPass = depthOnly || isBuiltInDepthPrePass;
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: isDepthPass, compiledPass.Gpu.CanUseSplitDepth20);
            GpuGraphicsPipelineHandle pipeline;
            bool bindFragment;
            if (isBuiltInDepthPrePass)
            {
                pipeline = GetDepthOnlyPipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = false;
            }
            else if (depthOnly)
            {
                (pipeline, bindFragment) = GetHdrpDepthPipeline(compiledPass, frontCounterClockwise, layout);
            }
            else if (_hdrpSinglePassGBufferActive
                && material.CanUseSinglePassHdrpGBuffer
                && pass.State.ZTest == ShaderPreviewDepth.Equal)
            {
                pipeline = GetSinglePassHdrpGBufferPipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = GetOpaquePipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: isDepthPass ? default : colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: isDepthPass ? default : secondaryColorTarget,
                    AdditionalColorTargets: isDepthPass ? null : additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
            BindMeshGeometry(in mesh, layout, topology, ref bindState);

            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);
                BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                if (bindFragment)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                }
                if (compiledPass.Geometry != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                }
                if (compiledPass.Hull != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                }
                if (compiledPass.Domain != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                }
                bindState.LastMaterialPass = compiledPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
            }
            else if (compiledPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx || bindState.LastSpecCubeImage != drawCtx.SpecCube.Image))
            {
                RebindDynamicPerDrawTextures(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in drawCtx);
                if (bindFragment)
                {
                    RebindDynamicPerDrawTextures(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in drawCtx);
                }
                if (compiledPass.Geometry != null) RebindDynamicPerDrawTextures(compiledPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in drawCtx);
                if (compiledPass.Hull != null) RebindDynamicPerDrawTextures(compiledPass.Hull, ShaderPreviewProgramKind.Hull, frameCtx, in drawCtx);
                if (compiledPass.Domain != null) RebindDynamicPerDrawTextures(compiledPass.Domain, ShaderPreviewProgramKind.Domain, frameCtx, in drawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
            }

            bool rebindSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
            {
                BindStagePerDrawBuffersFromRing(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }
            if (bindFragment && compiledPass.Fragment.PerDrawBuffers.Length > 0)
            {
                BindStagePerDrawBuffersFromRing(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }
            if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } rgs)
            {
                BindStagePerDrawBuffersFromRing(rgs, ShaderPreviewProgramKind.Geometry, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }
            if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } rhs)
            {
                BindStagePerDrawBuffersFromRing(rhs, ShaderPreviewProgramKind.Hull, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }
            if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } rds)
            {
                BindStagePerDrawBuffersFromRing(rds, ShaderPreviewProgramKind.Domain, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }

            _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
            LastFrameDrawCallCount++;
        }

        private void DrawInstancedRealIndirectBatch(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass instPass,
            in SceneMesh mesh,
            bool isMirrored,
            ref DrawMatrixCache firstMatrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            GpuTextureHandle secondaryColorTarget,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets,
            long drawSeq,
            bool depthOnly,
            bool isBuiltInDepthPrePass,
            ref int ringSliceCursor,
            ref int unitySliceCursor,
            int unityCbByteBase,
            GpuIndirectBufferHandle indirectArgs,
            int argByteOffset)
        {
            var pass = instPass.Operation.Pass;
            bool frontCounterClockwise = !isMirrored;
            bool isDepthPass = depthOnly || isBuiltInDepthPrePass;
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: isDepthPass, instPass.Gpu.CanUseSplitDepth20);
            GpuGraphicsPipelineHandle pipeline;
            bool bindFragment;
            if (isBuiltInDepthPrePass)
            {
                pipeline = GetDepthOnlyPipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = false;
            }
            else if (depthOnly)
            {
                (pipeline, bindFragment) = GetHdrpDepthPipeline(instPass, frontCounterClockwise, layout);
            }
            else if (_hdrpSinglePassGBufferActive
                && material.CanUseSinglePassHdrpGBuffer
                && pass.State.ZTest == ShaderPreviewDepth.Equal)
            {
                pipeline = GetSinglePassHdrpGBufferPipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = GetOpaquePipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: isDepthPass ? default : colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: isDepthPass ? default : secondaryColorTarget,
                    AdditionalColorTargets: isDepthPass ? null : additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            int effectiveLmIdx = firstDrawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, instPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);
                BindCompiledStageResources(material, instPass, instPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    instPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, true);
                if (bindFragment)
                {
                    BindCompiledStageResources(material, instPass, instPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, true);
                }
                if (instPass.Geometry != null)
                {
                    BindCompiledStageResources(material, instPass, instPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, true);
                }
                bindState.LastMaterialPass = instPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
            }
            else if (instPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx || bindState.LastSpecCubeImage != firstDrawCtx.SpecCube.Image))
            {
                RebindDynamicPerDrawTextures(instPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in firstDrawCtx);
                if (bindFragment)
                {
                    RebindDynamicPerDrawTextures(instPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in firstDrawCtx);
                }
                if (instPass.Geometry != null) RebindDynamicPerDrawTextures(instPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in firstDrawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
            }

            BindInstancedIndirectStageBuffers(instPass.Vertex, ShaderPreviewProgramKind.Vertex,
                ref ringSliceCursor, ref unitySliceCursor, unityCbByteBase, ref firstMatrixCache,
                frameCtx.View, frameCtx.RenderProjection, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, drawSeq);
            if (bindFragment)
            {
                BindInstancedIndirectStageBuffers(instPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    ref ringSliceCursor, ref unitySliceCursor, unityCbByteBase, ref firstMatrixCache,
                    frameCtx.View, frameCtx.RenderProjection, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, drawSeq);
            }
            if (instPass.Geometry != null)
            {
                BindInstancedIndirectStageBuffers(instPass.Geometry, ShaderPreviewProgramKind.Geometry,
                    ref ringSliceCursor, ref unitySliceCursor, unityCbByteBase, ref firstMatrixCache,
                    frameCtx.View, frameCtx.RenderProjection, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, drawSeq);
            }

            _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
        }

        private void BindInstancedIndirectStageBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref int ringSliceCursor,
            ref int unitySliceCursor,
            int unityCbByteBase,
            ref DrawMatrixCache firstCache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ref PassBindState bindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays || cb.InstanceCountSlot.HasValue)
                {
                    var slice = _cpuUnityCbSlices[unitySliceCursor++];
                    _device.SetConstantBufferRange(kind, cb.Slot, _cullUnityDefaultCbPool, unityCbByteBase + slice.ByteOffset, slice.ByteSize);
                    InvalidateBindStateCbSlot(kind, cb.Slot, ref bindState);
                }
                else if (CanUseCbRingForBuffer(cb))
                {
                    var slice = _chunkSlices[ringSliceCursor++];
                    _device.SetConstantBufferRange(kind, cb.Slot, _cbRingBuffer, slice.ByteOffset, slice.ByteSize);
                    InvalidateBindStateCbSlot(kind, cb.Slot, ref bindState);
                }
                else
                {
                    UpdateSinglePerDrawBufferCore(cb, kind, ref firstCache, view, projection, rebindSlot: _device.BackendKind == ShaderPreviewBackendKind.OpenGL,
                        frameCtx, ref firstDrawCtx, isLinear, ref bindState, trackBindState: true, drawSeq);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void InvalidateBindStateCbSlot(ShaderPreviewProgramKind kind, int slot, ref PassBindState bindState)
        {
            if (kind == ShaderPreviewProgramKind.Vertex && (uint)slot < 16u)
            {
                bindState.LastVsCbIds[slot] = -1;
            }
            else if (kind == ShaderPreviewProgramKind.Pixel && (uint)slot < 16u)
            {
                bindState.LastPsCbIds[slot] = -1;
            }
        }
    }
}
