#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct Scene3DGpuPickCandidate(
    int ItemIndex,
    int MeshKey,
    int MaterialKey,
    bool IsFallbackPbr,
    NumericsMatrix4x4 WorldUnity,
    bool FallbackDoubleSided);

internal readonly record struct Scene3DGpuPickResult(
    int ItemIndex,
    float ReversedZDepth,
    NumericsVector3 WorldHitRH,
    float Distance);

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly Dictionary<(bool DoubleSided, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _pickPipelines = new();
        private GpuTextureHandle _pickColorTarget;
        private GpuTextureHandle _pickDepthTarget;
        private GpuTextureHandle _pickPackedTarget;
        private GpuGraphicsPipelineHandle _pickResolvePipeline;
        private GpuSamplerHandle _pickPointSampler;
        private bool _pickTargetsAllocated;

        /// <summary>
        /// Renders only the ray-AABB candidate meshes into a 1x1 GPU Object-ID + Depth32Float target zoomed
        /// onto the exact clicked viewport pixel. Uses hardware triangle rasterization, Reversed-Z depth testing,
        /// and exact front/back face culling so clicking objects inside rooms/houses selects the exact visible
        /// surface under the cursor with zero extra CPU mesh retention.
        /// </summary>
        public Scene3DGpuPickResult? PickItemAtPixel(
            IReadOnlyList<Scene3DGpuPickCandidate> candidates,
            float clickX,
            float clickY,
            float viewportWidth,
            float viewportHeight,
            NumericsMatrix4x4 viewRightHanded,
            NumericsMatrix4x4 openGlProjection,
            NumericsVector3 eyeRightHanded,
            float cameraNear,
            float cameraFar,
            CancellationToken token = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (candidates == null
                || candidates.Count == 0
                || viewportWidth <= 1e-3f
                || viewportHeight <= 1e-3f
                || !float.IsFinite(clickX)
                || !float.IsFinite(clickY))
            {
                return null;
            }

            int candidateCount = Math.Min(candidates.Count, 0x00FF_FFFE);
            float ndcX = (2f * clickX / viewportWidth) - 1f;
            float ndcY = 1f - (2f * clickY / viewportHeight);

            var (viewUnity, reversedZProj, eyeUnity) = ConvertSceneCameraReversedZ(
                viewRightHanded,
                openGlProjection,
                eyeRightHanded,
                cameraNear,
                cameraFar);
            var fullViewProjUnity = viewUnity * reversedZProj;

            // Zoom a 1x1 sub-frustum onto the exact clicked pixel in NDC so a 1x1 RT rasterizes
            // only that pixel with identical Reversed-Z depth and near/far clip planes.
            var pickZoom = NumericsMatrix4x4.Identity;
            pickZoom.M11 = viewportWidth;
            pickZoom.M41 = -ndcX * viewportWidth;
            pickZoom.M22 = viewportHeight;
            pickZoom.M42 = -ndcY * viewportHeight;

            var pickViewProj = fullViewProjUnity * pickZoom;
            var viewProjRh = viewRightHanded * openGlProjection;
            if (!Scene3DRayPicker.CreateCameraRayFromViewportPoint(
                clickX,
                clickY,
                viewportWidth,
                viewportHeight,
                in viewProjRh,
                out var rayOriginRh,
                out var rayDirRh))
            {
                return null;
            }

            using (_device.EnterContextScope())
            {
                EnsureFallbackPbrResources();
                EnsurePickTargets();

                _device.ClearBindings();
                _device.ClearColor(_pickColorTarget, NumericsVector4.Zero);
                _device.ClearDepth(_pickDepthTarget, 0f);

                var frameCb = new SceneFrameCb
                {
                    ViewProj = pickViewProj,
                    CameraPos = new NumericsVector4(eyeUnity, 1f),
                    FogParams = new NumericsVector4(0f, 0f, 0f, 1f)
                };
                _device.UpdateBuffer<SceneFrameCb>(_fallbackFrameCb, [frameCb]);

                var bindState = default(PassBindState);
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bool commonBound = false;
                bool anyDrawn = false;
                bool rebindPerDrawCb = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;

                for (int i = 0; i < candidateCount; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var c = candidates[i];
                    if (!TryGetMesh(c.MeshKey, out var mesh) || mesh.Count <= 0)
                    {
                        continue;
                    }

                    bool doubleSided = ResolvePickDoubleSided(in c);
                    bool isMirrored = IsMirroredTransform(c.WorldUnity);
                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                    var pipeline = GetPickPipeline(doubleSided, frontCounterClockwise: !isMirrored, layout);

                    bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline;
                    if (pipelineChanged)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: _pickColorTarget,
                            DepthTarget: _pickDepthTarget,
                            Pipeline: pipeline,
                            ViewportX: 0,
                            ViewportY: 0,
                            ViewportWidth: 1,
                            ViewportHeight: 1));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = pipeline;
                        bindState.LastStencilRef = 0;
                        bindState.LastMaterialPass = null;
                    }

                    BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

                    if (!commonBound || pipelineChanged)
                    {
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _fallbackFrameCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _fallbackFrameCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb);

                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot, _fallbackWhiteTex.Image);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot, _fallbackNormalTex.Image);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot, _fallbackWhiteTex.Image);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot, _fallbackWhiteTex.Image);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, _fallbackEmptyShadowMap);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot, _fallbackWhiteTex.Image);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot, _fallbackDirLightmapTex.Image);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot, _fallbackWhiteTex.Image);
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, _fallbackLinearClampSampler);
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, _fallbackShadowCmpSampler);
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                        commonBound = true;
                    }

                    uint encodedId = (uint)(i + 1);
                    var objCb = FallbackObjectCb.CreateDefault();
                    objCb.ObjectToWorld = c.WorldUnity;
                    objCb.WorldToObject = NumericsMatrix4x4.Identity;
                    objCb.WorldTransformParams = new NumericsVector4(0f, 0f, 0f, isMirrored ? -1f : 1f);
                    objCb.BaseColor = new NumericsVector4(
                        (encodedId & 0xFFu) / 255f,
                        ((encodedId >> 8) & 0xFFu) / 255f,
                        ((encodedId >> 16) & 0xFFu) / 255f,
                        1f);
                    objCb.EmissionColor = NumericsVector4.Zero;
                    objCb.SurfaceFlags = (uint)FallbackSurfaceFlags.Unlit;

                    _device.UpdateBuffer<FallbackObjectCb>(_fallbackObjectCb, [objCb]);
                    if (rebindPerDrawCb)
                    {
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb);
                    }

                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    anyDrawn = true;
                }

                if (!anyDrawn)
                {
                    return null;
                }

                _device.ClearBindings();
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _pickPackedTarget,
                    DepthTarget: default,
                    Pipeline: _pickResolvePipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: 2,
                    ViewportHeight: 1));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _pickColorTarget);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _pickDepthTarget);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _pickPointSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();

                byte[] packed = _device.ReadPixels(_pickPackedTarget, 2, 1, PreviewTextureFormat.Rgba8Unorm);
                if (packed.Length < 8)
                {
                    return null;
                }

                uint hitId = packed[0] | ((uint)packed[1] << 8) | ((uint)packed[2] << 16);
                if (hitId == 0 || hitId > (uint)candidateCount)
                {
                    return null;
                }

                int hitCandidateIndex = (int)hitId - 1;
                float revZ = BinaryPrimitives.ReadSingleLittleEndian(packed.AsSpan(4, 4));

                NumericsVector3 worldHitRh = rayOriginRh;
                float distance = 0f;
                if (revZ > 0f && float.IsFinite(revZ) && NumericsMatrix4x4.Invert(fullViewProjUnity, out var invFullVpUnity))
                {
                    var clip = new NumericsVector4(ndcX, ndcY, revZ, 1f);
                    var worldUnity4 = NumericsVector4.Transform(clip, invFullVpUnity);
                    if (MathF.Abs(worldUnity4.W) > 1e-7f)
                    {
                        var worldUnity = new NumericsVector3(worldUnity4.X, worldUnity4.Y, worldUnity4.Z) / worldUnity4.W;
                        worldHitRh = new NumericsVector3(-worldUnity.X, worldUnity.Y, worldUnity.Z);
                        float d = NumericsVector3.Dot(worldHitRh - rayOriginRh, rayDirRh);
                        if (float.IsFinite(d) && d >= 0f)
                        {
                            distance = d;
                        }
                    }
                }

                return new Scene3DGpuPickResult(candidates[hitCandidateIndex].ItemIndex, revZ, worldHitRh, distance);
            }
        }

        private bool ResolvePickDoubleSided(in Scene3DGpuPickCandidate candidate)
        {
            if (!candidate.IsFallbackPbr && TryGetMaterial(candidate.MaterialKey, out var realMat))
            {
                return realMat.PrimaryTwoSided;
            }
            if (candidate.IsFallbackPbr && TryGetFallbackMaterial(candidate.MaterialKey, out var fbMat))
            {
                return fbMat.DoubleSided;
            }
            return candidate.FallbackDoubleSided;
        }

        private void EnsurePickTargets()
        {
            if (_pickTargetsAllocated)
            {
                return;
            }

            _pickColorTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: 1,
                Height: 1,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            _pickDepthTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: 1,
                Height: 1,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource));
            _pickPackedTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: 2,
                Height: 1,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            if (!_pickPointSampler.IsValid)
            {
                _pickPointSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            }
            if (!_pickResolvePipeline.IsValid)
            {
                _pickResolvePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(BuildPickResolvePsDxbc()),
                    State: new ShaderPreviewState
                    {
                        Cull = ShaderPreviewCull.Off,
                        ZTest = ShaderPreviewDepth.Always,
                        ZWrite = false,
                        Blend = false
                    },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0,
                    ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm]));
            }
            _pickTargetsAllocated = true;
        }

        private static byte[] BuildPickResolvePsDxbc()
        {
            // Pixel 0 receives the 1x1 RGBA8 object ID; pixel 1 packs the 32-bit IEEE-754 depth bits into RGBA8.
            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15, 0), ("TEXCOORD", 0, 0, 3, 1, 3, 3)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15, 0)]);
            uint halfF = BitConverter.SingleToUInt32Bits(0.5f);
            uint inv255F = BitConverter.SingleToUInt32Bits(1f / 255f);

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                // dcl_sampler s0, mode_default
                (3u << 24) | 90u, (1u << 20) | (6u << 12), 0u,
                // dcl_resource_texture2d (float,float,float,float) t0, t1
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 0u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 1u, 0x5555u,
                // dcl_input_ps linear v1.xy
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                // dcl_output o0.xyzw
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                // dcl_temps 4
                (2u << 24) | 104u, 4u,
                // sample r0.xyzw, v1.xyxx, t0.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 0u, (1u << 20) | (6u << 12), 0u,
                // sample r1.xyzw, v1.xyxx, t1.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 1u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 1u, (1u << 20) | (6u << 12), 0u,
                // ushr r2.{x,y,z,w}, r1.x, l({0,8,16,24}u)
                (7u << 24) | 85u, EncodeDst(0, 0x1), 2u, EncodeSelect1(0, 0), 1u, (1u << 0) | (4u << 12), 0u,
                (7u << 24) | 85u, EncodeDst(0, 0x2), 2u, EncodeSelect1(0, 0), 1u, (1u << 0) | (4u << 12), 8u,
                (7u << 24) | 85u, EncodeDst(0, 0x4), 2u, EncodeSelect1(0, 0), 1u, (1u << 0) | (4u << 12), 16u,
                (7u << 24) | 85u, EncodeDst(0, 0x8), 2u, EncodeSelect1(0, 0), 1u, (1u << 0) | (4u << 12), 24u,
                // and r2.{x,y,z,w}, r2.{x,y,z,w}, l(255u)
                (7u << 24) | 1u, EncodeDst(0, 0x1), 2u, EncodeSelect1(0, 0), 2u, (1u << 0) | (4u << 12), 255u,
                (7u << 24) | 1u, EncodeDst(0, 0x2), 2u, EncodeSelect1(0, 1), 2u, (1u << 0) | (4u << 12), 255u,
                (7u << 24) | 1u, EncodeDst(0, 0x4), 2u, EncodeSelect1(0, 2), 2u, (1u << 0) | (4u << 12), 255u,
                (7u << 24) | 1u, EncodeDst(0, 0x8), 2u, EncodeSelect1(0, 3), 2u, (1u << 0) | (4u << 12), 255u,
                // utof r2.{x,y,z,w}, r2.{x,y,z,w}
                (5u << 24) | 86u, EncodeDst(0, 0x1), 2u, EncodeSelect1(0, 0), 2u,
                (5u << 24) | 86u, EncodeDst(0, 0x2), 2u, EncodeSelect1(0, 1), 2u,
                (5u << 24) | 86u, EncodeDst(0, 0x4), 2u, EncodeSelect1(0, 2), 2u,
                (5u << 24) | 86u, EncodeDst(0, 0x8), 2u, EncodeSelect1(0, 3), 2u,
                // mul r2.{x,y,z,w}, r2.{x,y,z,w}, l(1/255)
                (7u << 24) | 56u, EncodeDst(0, 0x1), 2u, EncodeSelect1(0, 0), 2u, (1u << 0) | (4u << 12), inv255F,
                (7u << 24) | 56u, EncodeDst(0, 0x2), 2u, EncodeSelect1(0, 1), 2u, (1u << 0) | (4u << 12), inv255F,
                (7u << 24) | 56u, EncodeDst(0, 0x4), 2u, EncodeSelect1(0, 2), 2u, (1u << 0) | (4u << 12), inv255F,
                (7u << 24) | 56u, EncodeDst(0, 0x8), 2u, EncodeSelect1(0, 3), 2u, (1u << 0) | (4u << 12), inv255F,
                // lt r3.x, v1.x, l(0.5)
                (7u << 24) | 49u, EncodeDst(0, 0x1), 3u, EncodeSelect1(1, 0), 1u, (1u << 0) | (4u << 12), halfF,
                // movc o0.xyzw, r3.xxxx, r0.xyzw, r2.xyzw
                (9u << 24) | 55u, EncodeDst(2, 0xF), 0u, EncodeSrc(0, 0x00), 3u, EncodeSrc(0, 0xE4), 0u, EncodeSrc(0, 0xE4), 2u,
                // ret
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            var shdr = new byte[psWords.Length * 4];
            for (int i = 0; i < psWords.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(i * 4), psWords[i]);
            }
            return PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", shdr)]);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static uint EncodeSelect1(uint regType, uint comp) =>
                (1u << 20) | (regType << 12) | (comp << 4) | (2u << 2) | 2u;
        }

        private GpuGraphicsPipelineHandle GetPickPipeline(
            bool doubleSided,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var key = (doubleSided, frontCounterClockwise, vertexLayout);
            if (_pickPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = new ShaderPreviewState
            {
                Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = true,
                ZClip = true,
                Blend = false
            };

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrPs),
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCounterClockwise,
                ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm],
                VertexLayout: vertexLayout));
            _pickPipelines.Add(key, pipeline);
            return pipeline;
        }

        private void ReleasePickTargets()
        {
            ReleaseTexture(_pickColorTarget);
            _pickColorTarget = default;
            ReleaseTexture(_pickDepthTarget);
            _pickDepthTarget = default;
            ReleaseTexture(_pickPackedTarget);
            _pickPackedTarget = default;
            _pickTargetsAllocated = false;
        }

        private void DisposePickResources()
        {
            foreach (var pipeline in _pickPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _pickPipelines.Clear();
            ReleaseGraphicsPipeline(_pickResolvePipeline);
            _pickResolvePipeline = default;
            ReleaseSampler(_pickPointSampler);
            _pickPointSampler = default;
            ReleasePickTargets();
        }
    }
}
