using System;
using System.Collections.Generic;
using System.IO;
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
        private const int VolumetricFogGridW = 64;
        private const int VolumetricFogGridH = 36;
        private const int VolumetricFogGridD = 32;

        private GpuTextureHandle _volumetricFogFroxel3D;
        private GpuComputePipelineHandle _volumetricFogInjectPipeline;
        private GpuComputePipelineHandle _hdrpFogInjectPipeline;
        private GpuBufferHandle _hdrpFogCascades;
        private GpuGraphicsPipelineHandle _volumetricFogApplyPipeline;
        private GpuGraphicsPipelineHandle _volumetricFogRaymarchPipeline;
        private GpuBufferHandle _volumetricFogCb;
        private bool _volumetricFogComputeInitialized;
        private bool _volumetricFogRaymarchInitialized;

        // --- 5D. Volumetric Fog (3D Froxel Compute Grid + Trilinear Composite / PS Fallback) ---

        private void EnsureVolumetricFogResources(bool useCompute, bool hdrp)
        {
            EnsureFullscreenPostPipelines();
            if (!_volumetricFogCb.IsValid)
            {
                _volumetricFogCb = _device.CreateBuffer<VolumetricFogCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_volumetricFogCb, GpuMemoryCategory.ConstantBuffers);
            }

            if (useCompute)
            {
                if (hdrp && !_hdrpFogInjectPipeline.IsValid)
                    _hdrpFogInjectPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(HdrpDeferredLighting.VolumetricFog.Value));
                if (!hdrp && !_volumetricFogInjectPipeline.IsValid)
                    _volumetricFogInjectPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                        SceneRendererBuiltinShaders.CreateComputeKernel("VolumetricFogInjectCs",
                            AdvancedPostFxShaders.VolumetricFogInjectCsBytecode, 8, 8, 1)));
                if (!_volumetricFogFroxel3D.IsValid)
                {
                    _volumetricFogFroxel3D = _device.CreateTexture(new PreviewTextureDesc(
                        Width: VolumetricFogGridW,
                        Height: VolumetricFogGridH,
                        Format: PreviewTextureFormat.Rgba16Float,
                        Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess,
                        MipLevels: 1,
                        ArraySize: 1,
                        Dimension: ShaderPreviewTextureDimension.Texture3D,
                        Depth: VolumetricFogGridD));
                    _device.TagTextureCategory(_volumetricFogFroxel3D, GpuMemoryCategory.ComputeResources);
                }
                if (_volumetricFogComputeInitialized)
                {
                    return;
                }
                _volumetricFogApplyPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.VolumetricFogApplyPsBytecode);
                _volumetricFogComputeInitialized = true;
            }
            else
            {
                if (_volumetricFogRaymarchInitialized)
                {
                    return;
                }
                _volumetricFogRaymarchPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.VolumetricFogRaymarchPsBytecode);
                _volumetricFogRaymarchInitialized = true;
            }
        }

        private void BindHdrpFogCascades(SceneFrameContext frame, bool active)
        {
            if (active || !_hdrpFogCascades.IsValid)
            {
                Span<Vec4> data = stackalloc Vec4[20];
                data.Clear();
                for (int i = 0; active && i < frame.HdrpCascadeShadowCount; i++)
                {
                    // HDRP stores three packed rotation rows, followed by the camera-relative translation.
                    var shadow = _hdrpShadowDatasScratch.AsSpan(i * HdrpRenderPipelineProvider.HdShadowDataStride);
                    var rows = MemoryMarshal.Cast<byte, Vec3>(shadow[..48]);
                    var projection = MemoryMarshal.Read<Vec4>(shadow[48..]);
                    var tile = MemoryMarshal.Read<Vec2>(shadow[96..]);
                    var offset = MemoryMarshal.Read<Vec2>(shadow[64..]);
                    data[i * 5] = new Vec4(rows[0], rows[3].X);
                    data[i * 5 + 1] = new Vec4(rows[1], rows[3].Y);
                    data[i * 5 + 2] = new Vec4(rows[2], rows[3].Z);
                    data[i * 5 + 3] = projection;
                    data[i * 5 + 4] = new Vec4(offset, tile.X / _hdrpCascadeAtlasWidth, tile.Y / _hdrpCascadeAtlasHeight);
                }
                if (!_hdrpFogCascades.IsValid)
                {
                    _hdrpFogCascades = _device.CreateBuffer<Vec4>(data, PreviewBufferKind.Constant, mutable: true);
                    _device.TagBufferCategory(_hdrpFogCascades, GpuMemoryCategory.ConstantBuffers);
                }
                else
                    _device.UpdateBuffer<Vec4>(_hdrpFogCascades, data);
            }
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 1, _hdrpFogCascades);
        }

        private void RenderVolumetricFogPass(SceneFrameContext frameCtx)
        {
            var vf = frameCtx.AdvancedPostFx.VolumetricFog;
            if (!vf.IsActive || !frameCtx.Options.EnableFog)
            {
                return;
            }

            bool useCompute = _device.Capabilities.SupportsCompute;
            if (frameCtx.IsHdrpScene && !useCompute)
                throw new NotSupportedException("HDRP volumetric fog requires compute shaders.");
            EnsureVolumetricFogResources(useCompute, frameCtx.IsHdrpScene);
            var localLights = CollectVolumetricLocalLights(frameCtx);
            bool froxelHistoryValid = false;
            var froxelHistoryTex = frameCtx.IsHdrpScene ? default : EnsureVolumetricFroxelHistoryTexture(out froxelHistoryValid);

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float baseExt = 1f / MathF.Max(vf.MeanFreePath, 0.05f);
            float heightSpan = MathF.Max(vf.MaximumHeight - vf.BaseHeight, 0.01f);
            float heightFalloffExp = (frameCtx.IsHdrpScene ? MathF.Log(1000f) : 4.0f) / heightSpan;
            float nearD = MathF.Max(frameCtx.Near, 0.05f);
            float depthExtent = Math.Clamp(vf.DepthExtent, nearD + 0.5f, MathF.Max(frameCtx.Far, nearD + 1f));
            float exposureScale = frameCtx.IsHdrpScene
                ? (frameCtx.HdrpAutoExposureActive ? -1f : frameCtx.HdrpExposureMultiplier)
                : 1f;
            bool hasUrpShadow = !frameCtx.IsHdrpScene && frameCtx.ShadowActive && _shadowMap.IsValid;
            bool hasHdrpShadow = frameCtx.IsHdrpScene && frameCtx.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid;
            bool hasShadow = hasUrpShadow || hasHdrpShadow;

            // Accumulate local point/spot light scattering contribution into fog ambient + directional light budget
            // alongside per-camera temporal history stabilization.
            var localScatterBoost = Vec3.Zero;
            if (localLights.Length > 0)
            {
                var samplePoint = frameCtx.Eye + new Vec3(0f, 0f, MathF.Min(depthExtent * 0.25f, 8f));
                localScatterBoost = VolumetricFroxelIntegrator.EvaluateLocalLightInscattering(
                    samplePoint,
                    Vec3.UnitZ,
                    vf.Anisotropy,
                    localLights);
            }

            var light = frameCtx.MainLightColorLinear;
            var ambient = frameCtx.AmbientEquatorLinear;
            if (frameCtx.IsHdrpScene)
            {
                // The injection shader evaluates the angular term. Convert lux to
                // radiance with the normalized phase function before pre-exposure.
                const float invFourPi = 1f / (4f * MathF.PI);
                light = ResolveFallbackMainLightColorLinear(frameCtx, 1f) * invFourPi;
                localScatterBoost *= invFourPi;
                ambient = frameCtx.HasHdrpSky ? ambient : Vec3.Zero;
            }
            var cb = new VolumetricFogCb
            {
                InvViewProj = frameCtx.InvViewProj,
                ShadowMatrix = hasUrpShadow ? frameCtx.WorldToShadow0 : Mat4.Identity,
                CameraPosAndNear = new Vec4(frameCtx.Eye, nearD),
                Params0 = new Vec4(baseExt, vf.BaseHeight, heightFalloffExp, depthExtent),
                Params1 = new Vec4(
                    Math.Clamp(vf.Anisotropy, -0.92f, 0.92f),
                    Math.Clamp(vf.SliceDistributionUniformity, 0f, 1f),
                    Math.Clamp(vf.GlobalLightProbeDimmer, 0f, 4f),
                    hasHdrpShadow ? frameCtx.HdrpCascadeShadowCount : hasShadow ? 1f : 0f),
                AlbedoAndMaxDist = new Vec4(Vec3.Max(vf.AlbedoLinear, Vec3.Zero), MathF.Max(vf.MaxFogDistance, nearD + 0.5f)),
                MainLightDirAndShadow = new Vec4(frameCtx.MainLightDirLH, frameCtx.MainLightShadowStrength),
                MainLightColorAndExposure = new Vec4(light, exposureScale),
                AmbientColor = new Vec4(ambient + localScatterBoost, froxelHistoryValid ? 0.85f : 1f),
                GridDims = new Vec4(VolumetricFogGridW, VolumetricFogGridH, VolumetricFogGridD, 1f / VolumetricFogGridD),
                ScreenAndOrtho = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, isOrtho ? 1f : 0f)
            };
            _device.UpdateBuffer<VolumetricFogCb>(_volumetricFogCb, [cb]);

            _device.ClearBindings();
            CopyTargetToOpaqueCopy();

            if (useCompute)
            {
                _device.BindComputePipeline(frameCtx.IsHdrpScene ? _hdrpFogInjectPipeline : _volumetricFogInjectPipeline);
                if (frameCtx.IsHdrpScene)
                    BindHdrpFogCascades(frameCtx, hasHdrpShadow);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, VolumetricFogCb.Slot, _volumetricFogCb);
                _device.SetTexture(ShaderPreviewProgramKind.Compute, 0, hasUrpShadow ? _shadowMap : hasHdrpShadow ? _hdrpCascadeShadowAtlas : EnsureHdrpBlack2D());
                if (frameCtx.IsHdrpScene)
                    _device.SetTexture(ShaderPreviewProgramKind.Compute, 1, _hdrpExposureTexture.IsValid ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture());
                _device.SetSampler(ShaderPreviewProgramKind.Compute, 0, _depthCopy.Sampler);
                _device.SetComputeOutput(0, _volumetricFogFroxel3D);
                _device.Dispatch((uint)((VolumetricFogGridW + 7) >> 3), (uint)((VolumetricFogGridH + 7) >> 3), 1u);
                _device.SetComputeOutput(0, default(GpuTextureHandle));
                _device.ClearBindings();
                if (froxelHistoryTex.IsValid)
                {
                    _volumetricFroxelHistoryValid = true;
                }

                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _target,
                    DepthTarget: default,
                    Pipeline: _volumetricFogApplyPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, VolumetricFogCb.Slot, _volumetricFogCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _volumetricFogFroxel3D);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
                LastFrameVolumetricFogUsedCompute = true;
            }
            else
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _target,
                    DepthTarget: default,
                    Pipeline: _volumetricFogRaymarchPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, VolumetricFogCb.Slot, _volumetricFogCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
                LastFrameVolumetricFogUsedCompute = false;
            }

            LastFrameVolumetricFogActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }
    }
}
