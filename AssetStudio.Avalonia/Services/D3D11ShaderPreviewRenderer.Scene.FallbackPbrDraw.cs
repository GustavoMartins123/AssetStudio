#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void DrawFallbackPbrObject(
            GpuTextureHandle colorTarget,
            in Scene3DShaderDraw draw,
            FallbackSceneMaterial material,
            in SceneMesh mesh,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            ref PassBindState bindState,
            CbRingSlice ringSlice = default)
        {
            EnsureFallbackPbrResources();

            bool isMirrored = IsMirroredTransform(draw.WorldUnity);
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, material, in drawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !material.Transparent && pass != PbrPass.Standard;
            var pipeline = GetFallbackPbrPipeline(material.PipelineStateKey, frontCounterClockwise: !isMirrored, layout, pass, ssr, material.Data.Stencil);

            byte stencilRef = material.Data.Stencil?.Reference ?? 0;
            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef;
            if (pipelineChanged)
            {
                var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr) with
                {
                    ViewportX = vpX,
                    ViewportY = vpY,
                    ViewportWidth = vpW,
                    ViewportHeight = vpH,
                    StencilReference = stencilRef
                });
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            // Refresh SceneFrameCb SpecCubeHdr only if a local reflection probe overrides it.
            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(drawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            bool useRing = ringSlice.ByteSize > 0;
            bool isOpenGl = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            var matSampler = material.MaterialSampler.IsValid ? material.MaterialSampler : _fallbackLinearWrapSampler;
            if (!bindState.IsFallbackBound || pipelineChanged)
            {
                BindCurrentFallbackFrameCb(ref bindState);
                if (!useRing && !isOpenGl)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb);
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb);
                }

                var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
                var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                BindHdrpLitTexture(frameCtx, material);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = matSampler;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
                bindState.LastSpecCube1Image = default;
            }
            else if (bindState.LastFallbackSampler != matSampler)
            {
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                bindState.LastFallbackSampler = matSampler;
            }

            // Bind per-material textures only when material key changes.
            if (bindState.LastFallbackMaterialKey != draw.MaterialKey)
            {
                BindFallbackMaterialTexturesAndExtendedState(material, matSampler, frameCtx, ref bindState);
                bindState.LastFallbackMaterialKey = draw.MaterialKey;
            }

            // Bind SpecCube0 only when probe/environment cubemap changes.
            var specImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            BindPbrReflection(frameCtx, material, in drawCtx, specImg, ref bindState);
            if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }

            // Bind Lightmap textures only when lightmap index changes.
            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (bindState.LastLightmapIndex != effectiveLmIdx)
            {
                var lm = drawCtx.Lightmap;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot,
                    lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot,
                    lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot,
                    lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image);
                bindState.LastLightmapIndex = effectiveLmIdx;
            }

            if (useRing)
            {
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
            }
            else
            {
                var objCb = BuildFallbackObjectCb(in draw, material, frameCtx, in drawCtx, isMirrored);
                _device.UpdateBuffer(_fallbackObjectCb, MemoryMarshal.CreateReadOnlySpan(ref objCb, 1));
                if (isOpenGl)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb, forceRebind: true);
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb, forceRebind: true);
                }
            }

            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
            LastFrameDrawCallCount++;
        }

        private void DrawFallbackPbrInstancedBatch(
            GpuTextureHandle colorTarget,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            FallbackSceneMaterial material,
            in SceneMesh mesh,
            SceneFrameContext frameCtx,
            in DrawContext firstDrawCtx,
            ref PassBindState bindState,
            CbRingSlice objectSlice,
            CbRingSlice instanceSlice)
        {
            EnsureFallbackPbrResources();

            ref readonly var first = ref items[startIndex];
            bool isMirrored = IsMirroredTransform(first.WorldUnity);
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, material, in firstDrawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !material.Transparent && pass != PbrPass.Standard;
            var pipeline = GetFallbackPbrInstancedPipeline(material.PipelineStateKey, frontCounterClockwise: !isMirrored, layout, pass, ssr, material.Data.Stencil);

            byte stencilRef = material.Data.Stencil?.Reference ?? 0;
            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef;
            if (pipelineChanged)
            {
                var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr) with
                {
                    ViewportX = vpX,
                    ViewportY = vpY,
                    ViewportWidth = vpW,
                    ViewportHeight = vpH,
                    StencilReference = stencilRef
                });
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(firstDrawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            bool useRing = objectSlice.ByteSize > 0 && instanceSlice.ByteSize > 0;
            bool isOpenGl = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            var matSampler = material.MaterialSampler.IsValid ? material.MaterialSampler : _fallbackLinearWrapSampler;
            if (!bindState.IsFallbackBound || pipelineChanged)
            {
                BindCurrentFallbackFrameCb(ref bindState);
                if (!useRing && !isOpenGl)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb);
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb);
                }

                var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
                var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                BindHdrpLitTexture(frameCtx, material);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = matSampler;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
                bindState.LastSpecCube1Image = default;
            }
            else if (bindState.LastFallbackSampler != matSampler)
            {
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                bindState.LastFallbackSampler = matSampler;
            }

            if (bindState.LastFallbackMaterialKey != first.MaterialKey)
            {
                BindFallbackMaterialTexturesAndExtendedState(material, matSampler, frameCtx, ref bindState);
                bindState.LastFallbackMaterialKey = first.MaterialKey;
            }

            var specImg = firstDrawCtx.SpecCube.Image.IsValid ? firstDrawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            BindPbrReflection(frameCtx, material, in firstDrawCtx, specImg, ref bindState);
            if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }

            int effectiveLmIdx = firstDrawCtx.Lightmap?.Index ?? -1;
            if (bindState.LastLightmapIndex != effectiveLmIdx)
            {
                var lm = firstDrawCtx.Lightmap;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot,
                    lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot,
                    lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot,
                    lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image);
                bindState.LastLightmapIndex = effectiveLmIdx;
            }

            if (useRing)
            {
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _cbRingBuffer, objectSlice.ByteOffset, objectSlice.ByteSize);
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _cbRingBuffer, objectSlice.ByteOffset, objectSlice.ByteSize);
                SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackInstanceData.Slot, _cbRingBuffer, instanceSlice.ByteOffset, instanceSlice.ByteSize);
            }
            else
            {
                var objCb = BuildFallbackObjectCb(in first, material, frameCtx, in firstDrawCtx, isMirrored);
                _device.UpdateBuffer(_fallbackObjectCb, MemoryMarshal.CreateReadOnlySpan(ref objCb, 1));
                if (!_fallbackInstanceCb.IsValid)
                {
                    _fallbackInstancePackScratch = new FallbackInstanceData[FallbackInstanceData.MaxInstances];
                    _fallbackInstanceCb = _device.CreateBuffer<FallbackInstanceData>(_fallbackInstancePackScratch, PreviewBufferKind.Constant, mutable: true);
                }
                var scratch = _fallbackInstancePackScratch!;
                bool hasLightmap = firstDrawCtx.Lightmap != null;
                var identitySt = new NumericsVector4(1f, 1f, 0f, 0f);
                for (int i = 0; i < instanceCount; i++)
                {
                    ref readonly var draw = ref items[startIndex + i];
                    if (!NumericsMatrix4x4.Invert(draw.WorldUnity, out var invWorld))
                    {
                        invWorld = NumericsMatrix4x4.Identity;
                    }
                    var st = draw.LightmapScaleOffset;
                    scratch[i] = new FallbackInstanceData
                    {
                        ObjectToWorld = draw.WorldUnity,
                        WorldToObject = invWorld,
                        LightmapST = hasLightmap && !(st.X == 0f && st.Y == 0f) ? st : identitySt
                    };
                }
                _device.UpdateBuffer<FallbackInstanceData>(_fallbackInstanceCb, scratch.AsSpan(0, instanceCount));
                SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackInstanceData.Slot, _fallbackInstanceCb);
                if (isOpenGl)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb, forceRebind: true);
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb, forceRebind: true);
                }
            }

            _device.DrawIndexedInstanced(mesh.Count, instanceCount, ResolveDrawStartIndex(in mesh), 0, 0);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
            LastFrameInstancedInstanceCount += instanceCount;
        }

        private void DrawFallbackPbrObjectIndirect(
            GpuTextureHandle colorTarget,
            in Scene3DShaderDraw draw,
            FallbackSceneMaterial material,
            in SceneMesh mesh,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            ref PassBindState bindState,
            CbRingSlice ringSlice,
            GpuIndirectBufferHandle indirectArgs,
            int argByteOffset)
        {
            EnsureFallbackPbrResources();

            bool isMirrored = IsMirroredTransform(draw.WorldUnity);
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, material, in drawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !material.Transparent && pass != PbrPass.Standard;
            var pipeline = GetFallbackPbrPipeline(material.PipelineStateKey, frontCounterClockwise: !isMirrored, layout, pass, ssr, material.Data.Stencil);

            byte stencilRef = material.Data.Stencil?.Reference ?? 0;
            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef;
            if (pipelineChanged)
            {
                var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr) with
                {
                    ViewportX = vpX,
                    ViewportY = vpY,
                    ViewportWidth = vpW,
                    ViewportHeight = vpH,
                    StencilReference = stencilRef
                });
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(drawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            BindFallbackPbrCommonResources(draw.MaterialKey, material, frameCtx, in drawCtx, pipelineChanged, ref bindState);

            SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
            SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);

            _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
            LastFrameDrawCallCount++;
        }

        private void DrawFallbackPbrInstancedIndirectBatch(
            GpuTextureHandle colorTarget,
            in Scene3DShaderDraw first,
            FallbackSceneMaterial material,
            in SceneMesh mesh,
            SceneFrameContext frameCtx,
            in DrawContext firstDrawCtx,
            ref PassBindState bindState,
            CbRingSlice objectSlice,
            CbRingSlice indirectBatchSlice,
            GpuBufferHandle fallbackInstancesBuffer,
            GpuComputeBufferHandle visibleIndicesBuffer,
            GpuIndirectBufferHandle indirectArgs,
            int argByteOffset,
            int instanceCount,
            ref bool indirectSrvsBound)
        {
            EnsureFallbackPbrResources();

            bool isMirrored = IsMirroredTransform(first.WorldUnity);
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, material, in firstDrawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !material.Transparent && pass != PbrPass.Standard;
            var pipeline = GetFallbackPbrInstancedIndirectPipeline(material.PipelineStateKey, frontCounterClockwise: !isMirrored, layout, pass, ssr, material.Data.Stencil);

            byte stencilRef = material.Data.Stencil?.Reference ?? 0;
            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef;
            if (pipelineChanged)
            {
                var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr) with
                {
                    ViewportX = vpX,
                    ViewportY = vpY,
                    ViewportWidth = vpW,
                    ViewportHeight = vpH,
                    StencilReference = stencilRef
                });
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(firstDrawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            BindFallbackPbrCommonResources(first.MaterialKey, material, frameCtx, in firstDrawCtx, pipelineChanged, ref bindState);

            if (!indirectSrvsBound || pipelineChanged)
            {
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, 0, fallbackInstancesBuffer);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, 1, visibleIndicesBuffer);
                indirectSrvsBound = true;
            }

            SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _cbRingBuffer, objectSlice.ByteOffset, objectSlice.ByteSize);
            SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _cbRingBuffer, objectSlice.ByteOffset, objectSlice.ByteSize);
            SetConstantBufferRangeTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Vertex, FallbackIndirectBatchCb.Slot, _cbRingBuffer, indirectBatchSlice.ByteOffset, indirectBatchSlice.ByteSize);

            _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
            LastFrameInstancedInstanceCount += instanceCount;
        }

        private void BindFallbackPbrCommonResources(
            int materialKey,
            FallbackSceneMaterial material,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool pipelineChanged,
            ref PassBindState bindState)
        {
            var matSampler = material.MaterialSampler.IsValid ? material.MaterialSampler : _fallbackLinearWrapSampler;
            if (!bindState.IsFallbackBound || pipelineChanged)
            {
                BindCurrentFallbackFrameCb(ref bindState);

                var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
                var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                BindHdrpLitTexture(frameCtx, material);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = matSampler;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
                bindState.LastSpecCube1Image = default;
            }
            else if (bindState.LastFallbackSampler != matSampler)
            {
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                bindState.LastFallbackSampler = matSampler;
            }

            if (bindState.LastFallbackMaterialKey != materialKey)
            {
                BindFallbackMaterialTexturesAndExtendedState(material, matSampler, frameCtx, ref bindState);
                bindState.LastFallbackMaterialKey = materialKey;
            }

            var specImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            BindPbrReflection(frameCtx, material, in drawCtx, specImg, ref bindState);
            if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }

            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (bindState.LastLightmapIndex != effectiveLmIdx)
            {
                var lm = drawCtx.Lightmap;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot,
                    lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot,
                    lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot,
                    lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image);
                bindState.LastLightmapIndex = effectiveLmIdx;
            }
        }

        private void BindFallbackMaterialTexturesAndExtendedState(
            FallbackSceneMaterial material,
            GpuSamplerHandle baseSampler,
            SceneFrameContext frameCtx,
            ref PassBindState bindState)
        {
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot,
                material.BaseMap.Image.IsValid ? material.BaseMap.Image : _fallbackWhiteTex.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot,
                material.NormalMap.Image.IsValid ? material.NormalMap.Image : _fallbackNormalTex.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot,
                material.MaskMap.Image.IsValid ? material.MaskMap.Image : _fallbackWhiteTex.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot,
                material.EmissionMap.Image.IsValid ? material.EmissionMap.Image : _fallbackWhiteTex.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailAlbedoMapSlot,
                material.DetailAlbedoMap.Image.IsValid ? material.DetailAlbedoMap.Image : _fallbackWhiteTex.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailNormalMapSlot,
                material.DetailNormalMap.Image.IsValid ? material.DetailNormalMap.Image : _fallbackNormalTex.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackHeightMapSlot,
                material.HeightMap.Image.IsValid ? material.HeightMap.Image : _fallbackWhiteTex.Image);

            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalSamplerSlot,
                material.NormalSampler.IsValid ? material.NormalSampler : baseSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskSamplerSlot,
                material.MaskSampler.IsValid ? material.MaskSampler : baseSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionSamplerSlot,
                material.EmissionSampler.IsValid ? material.EmissionSampler : baseSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailAlbedoSamplerSlot,
                material.DetailAlbedoSampler.IsValid ? material.DetailAlbedoSampler : baseSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailNormalSamplerSlot,
                material.DetailNormalSampler.IsValid ? material.DetailNormalSampler : baseSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackHeightSamplerSlot,
                material.HeightSampler.IsValid ? material.HeightSampler : baseSampler);

            var extCb = material.ExtendedCbBuffer.IsValid ? material.ExtendedCbBuffer : _fallbackDefaultExtendedCb;
            if (extCb.IsValid)
            {
                SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackExtendedCb.Slot, extCb);
            }

            if (material.HdrpLit is { } lit)
            {
                BindHdrpLitMaterial(frameCtx, lit);
            }
        }
    }
}
