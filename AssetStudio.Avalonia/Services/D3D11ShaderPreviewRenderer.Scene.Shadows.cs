#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        internal const int ShadowMapSize = 2048;

        private static readonly NumericsMatrix4x4 ShadowNdcToTextureMatrix = new(
            0.5f, 0f, 0f, 0f,
            0f, -0.5f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0.5f, 0.5f, 0f, 1f);

        private readonly List<Scene3DShaderDraw> _shadowCastersScratch = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ShaderPreviewCull Cull, bool FrontCcw), GpuGraphicsPipelineHandle> _realShadowCasterPipelines = new();
        private readonly Dictionary<(bool AlphaClip, ShaderPreviewCull Cull, bool FrontCcw), GpuGraphicsPipelineHandle> _fallbackShadowCasterPipelines = new();

        private GpuTextureHandle _shadowMap;
        private GpuSamplerHandle _shadowComparisonSampler;
        private GpuSamplerHandle _shadowLinearWrapSampler;
        private GpuBufferHandle _fallbackShadowCasterCb;
        private ShaderPreviewRenderer.GpuTexture _shadowFallbackWhiteTex;
        private bool _shadowResourcesInitialized;

        // Built-in screen-space shadow collector (R8Unorm)
        private GpuGraphicsPipelineHandle _screenSpaceShadowPipeline;
        private GpuBufferHandle _screenSpaceShadowCb;
        private bool _screenSpaceShadowPipelineInitialized;
        private GpuTextureHandle _screenSpaceShadowTarget;
        private GpuSamplerHandle _screenSpaceShadowSampler;
        private int _screenSpaceShadowWidth;
        private int _screenSpaceShadowHeight;

        private ShaderPreviewRenderer.GpuTexture ShadowMapTextureWithComparisonSampler =>
            new(_shadowMap, _shadowComparisonSampler);

        private ShaderPreviewRenderer.GpuTexture ScreenSpaceShadowTexture =>
            new(_screenSpaceShadowTarget, _screenSpaceShadowSampler);

        internal static void ComputeDirectionalShadowMatrices(
            in NumericsMatrix4x4 cameraView,
            in NumericsMatrix4x4 cameraReversedProjection,
            NumericsVector3 cameraEyeLH,
            float cameraNear,
            float cameraFar,
            NumericsVector3 mainLightDirLH,
            NumericsVector3 castersMinLH,
            NumericsVector3 castersMaxLH,
            int shadowMapSize,
            out NumericsMatrix4x4 lightView,
            out NumericsMatrix4x4 lightOrthoRev,
            out NumericsMatrix4x4 worldToShadow0,
            out NumericsVector3 splitSphereCenterLH,
            out float splitSphereRadiusSq,
            out float texelWorldSize,
            out float shadowFadeScale,
            out float shadowFadeBias,
            NumericsVector3? receiversMinLH = null,
            NumericsVector3? receiversMaxLH = null)
        {
            var dirToLight = NormalizeDirectionOrDefault(mainLightDirLH, NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f)));
            var upRef = MathF.Abs(dirToLight.Y) > 0.96f ? NumericsVector3.UnitZ : NumericsVector3.UnitY;

            // Left-handed light view basis (det = -1) matching main camera's X-mirror convention
            // so Unity LH front faces project CCW and FrontCounterClockwise = !isMirrored matches 1:1.
            var xAxisRh = NumericsVector3.Normalize(NumericsVector3.Cross(upRef, dirToLight));
            var yAxis = NumericsVector3.Cross(dirToLight, xAxisRh);
            var xAxis = -xAxisRh;

            bool hasReceivers = receiversMinLH.HasValue && receiversMaxLH.HasValue
                && float.IsFinite(receiversMinLH.Value.X) && float.IsFinite(receiversMaxLH.Value.X);
            var sceneMinLH = hasReceivers ? NumericsVector3.Min(castersMinLH, receiversMinLH!.Value) : castersMinLH;
            var sceneMaxLH = hasReceivers ? NumericsVector3.Max(castersMaxLH, receiversMaxLH!.Value) : castersMaxLH;

            float sceneRadius = 0.5f * NumericsVector3.Distance(sceneMinLH, sceneMaxLH);
            float shadowDist = Math.Clamp(MathF.Max(sceneRadius * 2.5f, 15f), 30f, 150f);
            float effShadowDist = MathF.Min(MathF.Max(cameraFar, cameraNear + 1f), shadowDist);

            // Compute camera sub-frustum [near..effShadowDist] world AABB in Unity LH space.
            NumericsVector3 fitMin = sceneMinLH;
            NumericsVector3 fitMax = sceneMaxLH;
            var viewProj = cameraView * cameraReversedProjection;
            if (NumericsMatrix4x4.Invert(viewProj, out var invViewProj))
            {
                var farClip = NumericsVector4.Transform(new NumericsVector4(0f, 0f, -effShadowDist, 1f), cameraReversedProjection);
                float zFarSub = MathF.Abs(farClip.W) > 1e-6f ? Math.Clamp(farClip.Z / farClip.W, 0f, 1f) : 0f;

                var frustumMin = new NumericsVector3(float.PositiveInfinity);
                var frustumMax = new NumericsVector3(float.NegativeInfinity);
                Span<float> ndcX = [-1f, 1f];
                Span<float> ndcY = [-1f, 1f];
                Span<float> ndcZ = [1f, zFarSub];
                for (int ix = 0; ix < 2; ix++)
                {
                    for (int iy = 0; iy < 2; iy++)
                    {
                        for (int iz = 0; iz < 2; iz++)
                        {
                            var worldH = NumericsVector4.Transform(new NumericsVector4(ndcX[ix], ndcY[iy], ndcZ[iz], 1f), invViewProj);
                            if (MathF.Abs(worldH.W) > 1e-6f)
                            {
                                var p = new NumericsVector3(worldH.X, worldH.Y, worldH.Z) / worldH.W;
                                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                                {
                                    frustumMin = NumericsVector3.Min(frustumMin, p);
                                    frustumMax = NumericsVector3.Max(frustumMax, p);
                                }
                            }
                        }
                    }
                }

                if (float.IsFinite(frustumMin.X) && float.IsFinite(frustumMax.X))
                {
                    var interMin = NumericsVector3.Max(frustumMin, sceneMinLH);
                    var interMax = NumericsVector3.Min(frustumMax, sceneMaxLH);
                    if (interMin.X <= interMax.X && interMin.Y <= interMax.Y && interMin.Z <= interMax.Z)
                    {
                        fitMin = interMin;
                        fitMax = interMax;
                    }
                    else
                    {
                        // Fall back to scene bounds clamped within shadowDist of the camera eye.
                        var clampRadius = new NumericsVector3(effShadowDist);
                        var eyeMin = cameraEyeLH - clampRadius;
                        var eyeMax = cameraEyeLH + clampRadius;
                        var clampedMin = NumericsVector3.Max(sceneMinLH, eyeMin);
                        var clampedMax = NumericsVector3.Min(sceneMaxLH, eyeMax);
                        if (clampedMin.X <= clampedMax.X && clampedMin.Y <= clampedMax.Y && clampedMin.Z <= clampedMax.Z)
                        {
                            fitMin = clampedMin;
                            fitMax = clampedMax;
                        }
                    }
                }
            }

            // Project fitted XY bounds into light basis, and keep FULL caster + receiver Z range so:
            // - behind-camera casters along the light ray are never clipped by the near plane, and
            // - shadow receivers below/behind casters (e.g. non-casting ground/terrain) stay strictly inside (0, 1).
            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            ProjectAabbOntoLightBasis(fitMin, fitMax, xAxis, yAxis, dirToLight, ref minX, ref maxX, ref minY, ref maxY, out float fitMinZ, out float fitMaxZ);

            float dummyMinX = float.PositiveInfinity, dummyMaxX = float.NegativeInfinity;
            float dummyMinY = float.PositiveInfinity, dummyMaxY = float.NegativeInfinity;
            ProjectAabbOntoLightBasis(castersMinLH, castersMaxLH, xAxis, yAxis, dirToLight,
                ref dummyMinX, ref dummyMaxX, ref dummyMinY, ref dummyMaxY, out float casterMinZ, out float casterMaxZ);

            float extentX = MathF.Max(maxX - minX, 0.5f);
            float extentY = MathF.Max(maxY - minY, 0.5f);
            float orthoExtent = MathF.Max(MathF.Max(extentX, extentY), 1f) * 1.08f;
            int safeMapSize = Math.Max(1, shadowMapSize);
            texelWorldSize = orthoExtent / safeMapSize;

            // Snap ortho XY center to exact world-space texel increments to prevent edge swimming.
            float centerX = MathF.Floor((0.5f * (minX + maxX)) / texelWorldSize) * texelWorldSize;
            float centerY = MathF.Floor((0.5f * (minY + maxY)) / texelWorldSize) * texelWorldSize;
            float halfExtent = 0.5f * orthoExtent;

            float zPad = MathF.Max(orthoExtent * 0.15f, 4f);
            float lightNearPlane = 0.5f;
            float nearWorldZ = MathF.Max(casterMaxZ, fitMaxZ) + zPad;
            float farWorldZ = MathF.Min(casterMinZ, fitMinZ) - zPad;
            float zSpan = MathF.Max(nearWorldZ - farWorldZ, 2f);
            float lightFarPlane = lightNearPlane + zSpan;
            float zShift = -(nearWorldZ + lightNearPlane);

            lightView = new NumericsMatrix4x4(
                xAxis.X, yAxis.X, dirToLight.X, 0f,
                xAxis.Y, yAxis.Y, dirToLight.Y, 0f,
                xAxis.Z, yAxis.Z, dirToLight.Z, 0f,
                0f, 0f, zShift, 1f);

            var orthoForward = NumericsMatrix4x4.CreateOrthographicOffCenter(
                centerX - halfExtent,
                centerX + halfExtent,
                centerY - halfExtent,
                centerY + halfExtent,
                lightNearPlane,
                lightFarPlane);
            lightOrthoRev = ConvertProjectionToReversedZ(orthoForward);
            worldToShadow0 = lightView * lightOrthoRev * ShadowNdcToTextureMatrix;

            splitSphereCenterLH = 0.5f * (fitMin + fitMax);
            float splitRadius = 0.5f * NumericsVector3.Distance(fitMin, fitMax) * 1.15f + 1f;
            splitSphereRadiusSq = splitRadius * splitRadius;

            float fadeEnd = effShadowDist;
            float fadeStart = fadeEnd * 0.85f;
            float fadeEndSq = fadeEnd * fadeEnd;
            float fadeStartSq = fadeStart * fadeStart;
            shadowFadeScale = 1f / MathF.Max(fadeEndSq - fadeStartSq, 1f);
            shadowFadeBias = -fadeStartSq * shadowFadeScale;
        }

        private static void ProjectAabbOntoLightBasis(
            NumericsVector3 min,
            NumericsVector3 max,
            NumericsVector3 xAxis,
            NumericsVector3 yAxis,
            NumericsVector3 zAxis,
            ref float minX,
            ref float maxX,
            ref float minY,
            ref float maxY,
            out float minZ,
            out float maxZ)
        {
            minZ = float.PositiveInfinity;
            maxZ = float.NegativeInfinity;
            for (int c = 0; c < 8; c++)
            {
                var corner = new NumericsVector3(
                    (c & 1) != 0 ? max.X : min.X,
                    (c & 2) != 0 ? max.Y : min.Y,
                    (c & 4) != 0 ? max.Z : min.Z);
                float lx = NumericsVector3.Dot(corner, xAxis);
                float ly = NumericsVector3.Dot(corner, yAxis);
                float lz = NumericsVector3.Dot(corner, zAxis);
                if (lx < minX) minX = lx;
                if (lx > maxX) maxX = lx;
                if (ly < minY) minY = ly;
                if (ly > maxY) maxY = ly;
                if (lz < minZ) minZ = lz;
                if (lz > maxZ) maxZ = lz;
            }
        }

        private void EnsureShadowResources()
        {
            if (_shadowResourcesInitialized)
            {
                return;
            }

            _shadowMap = _device.CreateTexture(new PreviewTextureDesc(
                Width: ShadowMapSize,
                Height: ShadowMapSize,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _shadowComparisonSampler = _device.CreateSampler(new PreviewSamplerDesc(
                FilterMode: 1,
                WrapMode: 1,
                Anisotropy: 1,
                MipBias: 0f,
                Comparison: true,
                ComparisonFunc: ShaderPreviewDepth.GEqual,
                BorderZero: true));
            _shadowLinearWrapSampler = _device.CreateSampler(new PreviewSamplerDesc(
                FilterMode: 1,
                WrapMode: 0));
            _fallbackShadowCasterCb = _device.CreateBuffer<ShadowCasterCb>(
                [ShadowCasterCb.CreateDefault()],
                PreviewBufferKind.Constant,
                mutable: true);
            _shadowFallbackWhiteTex = CreateSolidInternalTexture2D(255, 255, 255, 255, wrapMode: 0);
            _shadowResourcesInitialized = true;
        }

        private void EnsureScreenSpaceShadowResources(int width, int height)
        {
            if (!_screenSpaceShadowPipelineInitialized)
            {
                _screenSpaceShadowPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ScreenSpaceShadowCollectPs),
                    State: new ShaderPreviewState
                    {
                        Cull = ShaderPreviewCull.Off,
                        ZTest = ShaderPreviewDepth.Always,
                        ZWrite = false,
                        Blend = false
                    },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _screenSpaceShadowCb = _device.CreateBuffer<ScreenSpaceShadowCb>(
                    [ScreenSpaceShadowCb.CreateDefault()],
                    PreviewBufferKind.Constant,
                    mutable: true);
                _screenSpaceShadowPipelineInitialized = true;
            }

            if (_screenSpaceShadowTarget.IsValid && _screenSpaceShadowWidth == width && _screenSpaceShadowHeight == height)
            {
                return;
            }

            ReleaseTexture(_screenSpaceShadowTarget);
            ReleaseSampler(_screenSpaceShadowSampler);

            _screenSpaceShadowTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.R8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            _screenSpaceShadowSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
            _screenSpaceShadowWidth = width;
            _screenSpaceShadowHeight = height;
        }

        private GpuGraphicsPipelineHandle GetFallbackShadowCasterPipeline(bool alphaClip, ShaderPreviewCull cull, bool frontCounterClockwise)
        {
            var key = (alphaClip, cull, frontCounterClockwise);
            if (_fallbackShadowCasterPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            // Reversed-Z depth-only pipeline with negative slope/constant bias (direct creation, not passed through AdaptStateForReversedZ).
            var state = new ShaderPreviewState
            {
                Cull = cull,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = true,
                ZClip = true,
                Blend = false,
                OffsetFactor = -1.5f,
                OffsetUnits = -2
            };
            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaqueVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(alphaClip
                    ? SceneRendererBuiltinShaders.ShadowCasterAlphaClipPs
                    : SceneRendererBuiltinShaders.ShadowCasterOpaquePs),
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.ShadowCasterVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: true,
                FrontCounterClockwise: frontCounterClockwise));
            _fallbackShadowCasterPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetRealShadowCasterPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            ShaderPreviewCull cullOverride,
            bool frontCounterClockwise)
        {
            var key = (pass, cullOverride, frontCounterClockwise);
            if (_realShadowCasterPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            // Pass forward-Z bias (+2 / +1.5) because GetOrCreateGraphicsPipeline calls AdaptStateForReversedZ
            // which flips ZTest LEqual->GEqual and negates OffsetUnits/OffsetFactor once.
            var state = new ShaderPreviewState
            {
                Cull = cullOverride,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true,
                ZClip = pass.State.ZClip,
                Blend = false,
                OffsetFactor = pass.State.OffsetFactor != 0f ? pass.State.OffsetFactor : 1.5f,
                OffsetUnits = pass.State.OffsetUnits != 0 ? pass.State.OffsetUnits : 2
            };
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                state,
                gpu.VertexAttributes,
                depthOnly: true,
                frontCounterClockwise: frontCounterClockwise,
                keepFragmentForDepthOnly: true,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain);
            _realShadowCasterPipelines.Add(key, pipeline);
            return pipeline;
        }

        private void ExecuteDirectionalShadowPass(
            SceneFrameContext frameCtx,
            HashSet<int> rendered,
            CancellationToken token)
        {
            if (!frameCtx.Options.EnableShadows
                || frameCtx.MainLightShadowStrength <= 1e-4f
                || _shadowCastersScratch.Count == 0)
            {
                var identity = NumericsMatrix4x4.Identity;
                frameCtx.ShadowActive = false;
                frameCtx.PackedShadows = UrpRenderPipelineProvider.PackMainLightShadowUniforms(
                    in identity,
                    NumericsVector3.Zero,
                    0f,
                    0f,
                    softShadows: false,
                    ShadowMapSize);
                return;
            }

            // Compute union world AABB of all active shadow casters and visible shadow receivers.
            var castersMin = new NumericsVector3(float.PositiveInfinity);
            var castersMax = new NumericsVector3(float.NegativeInfinity);
            for (int i = 0; i < _shadowCastersScratch.Count; i++)
            {
                var item = _shadowCastersScratch[i];
                ComputeDrawWorldAabb(in item, out var minW, out var maxW);
                castersMin = NumericsVector3.Min(castersMin, minW);
                castersMax = NumericsVector3.Max(castersMax, maxW);
            }

            var receiversMin = new NumericsVector3(float.PositiveInfinity);
            var receiversMax = new NumericsVector3(float.NegativeInfinity);
            for (int i = 0; i < _visibleScratch.Count; i++)
            {
                var item = _visibleScratch[i];
                if (item.ReceiveShadows == 0)
                {
                    continue;
                }
                ComputeDrawWorldAabb(in item, out var minW, out var maxW);
                receiversMin = NumericsVector3.Min(receiversMin, minW);
                receiversMax = NumericsVector3.Max(receiversMax, maxW);
            }
            bool hasReceivers = float.IsFinite(receiversMin.X) && float.IsFinite(receiversMax.X);

            if (!float.IsFinite(castersMin.X) || !float.IsFinite(castersMax.X))
            {
                var identity = NumericsMatrix4x4.Identity;
                frameCtx.ShadowActive = false;
                frameCtx.PackedShadows = UrpRenderPipelineProvider.PackMainLightShadowUniforms(
                    in identity,
                    NumericsVector3.Zero,
                    0f,
                    0f,
                    softShadows: false,
                    ShadowMapSize);
                return;
            }

            EnsureShadowResources();

            ComputeDirectionalShadowMatrices(
                in frameCtx.View,
                in frameCtx.RenderProjection,
                frameCtx.Eye,
                frameCtx.Near,
                frameCtx.Far,
                frameCtx.MainLightDirLH,
                castersMin,
                castersMax,
                ShadowMapSize,
                out var lightView,
                out var lightOrthoRev,
                out var worldToShadow0,
                out var splitCenter,
                out float splitRadiusSq,
                out float texelWorldSize,
                out float fadeScale,
                out float fadeBias,
                hasReceivers ? receiversMin : null,
                hasReceivers ? receiversMax : null);

            float urpDepthBias = -Math.Clamp(frameCtx.MainLightShadowBias, 0f, 0.25f) * MathF.Max(texelWorldSize * 1.5f, 0.005f);
            float urpNormalBias = -Math.Clamp(frameCtx.MainLightShadowNormalBias, 0f, 2f) * texelWorldSize;
            var urpBiasVec = new NumericsVector4(urpDepthBias, urpNormalBias, 0f, 0f);
            var builtInBiasVec = new NumericsVector4(
                -Math.Clamp(frameCtx.MainLightShadowBias * 0.04f, 0.0005f, 0.01f),
                1f,
                Math.Clamp(frameCtx.MainLightShadowNormalBias, 0f, 2f) * texelWorldSize,
                0f);

            frameCtx.ShadowActive = true;
            frameCtx.LightView = lightView;
            frameCtx.LightOrthoRev = lightOrthoRev;
            frameCtx.LightViewProj = lightView * lightOrthoRev;
            frameCtx.WorldToShadow0 = worldToShadow0;
            frameCtx.ShadowBiasUrp = urpBiasVec;
            frameCtx.ShadowBiasBuiltIn = builtInBiasVec;
            frameCtx.PackedShadows = UrpRenderPipelineProvider.PackMainLightShadowUniforms(
                in worldToShadow0,
                splitCenter,
                splitRadiusSq,
                frameCtx.MainLightShadowStrength,
                frameCtx.MainLightSoftShadows,
                ShadowMapSize,
                fadeScale,
                fadeBias);

            _device.ClearBindings();
            _device.ClearDepth(_shadowMap, 0f, clearStencil: false);

            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;
            GpuTextureHandle lastFallbackAlphaTex = default;

            for (int i = 0; i < _shadowCastersScratch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = _shadowCastersScratch[i];
                var mesh = _meshes[item.MeshKey];
                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                bool frontCcw = !isMirrored;
                bool twoSidedCaster = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                bool drewRealShadowCaster = false;
                if (!item.IsFallbackPbr && _materials.TryGetValue(item.MaterialKey, out var realMat) && realMat.ShadowCasterPass is { } shadowPass)
                {
                    try
                    {
                        var cull = twoSidedCaster ? ShaderPreviewCull.Off : shadowPass.Operation.Pass.State.Cull;
                        var pipe = GetRealShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw);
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
                        if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices || bindState.LastTopology != topology)
                        {
                            _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
                            bindState.LastVertexBuffer = mesh.Vertices;
                            bindState.LastIndexBuffer = mesh.Indices;
                            bindState.LastTopology = topology;
                        }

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

                        _device.DrawIndexed(mesh.Count);
                        drewRealShadowCaster = true;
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
                    bool alphaClip = false;
                    ShaderPreviewRenderer.GpuTexture alphaTex = _shadowFallbackWhiteTex;
                    var uvSt = new NumericsVector4(1f, 1f, 0f, 0f);
                    float cutoff = 0.5f;
                    float alphaScale = 1f;
                    ShaderPreviewCull cull = twoSidedCaster ? ShaderPreviewCull.Off : ShaderPreviewCull.Back;

                    if (item.IsFallbackPbr && _fallbackMaterials.TryGetValue(item.MaterialKey, out var fbMat))
                    {
                        bool fbAlphaClip = fbMat.Data.AlphaMode == 1 || fbMat.Data.AutoAlphaClip;
                        if (fbMat.Data.IsDoubleSided || fbAlphaClip)
                        {
                            cull = ShaderPreviewCull.Off;
                        }
                        if (fbAlphaClip)
                        {
                            alphaClip = true;
                            alphaTex = fbMat.BaseMap.Image.IsValid ? fbMat.BaseMap : _shadowFallbackWhiteTex;
                            uvSt = fbMat.Data.UvScaleOffset;
                            cutoff = fbMat.Data.AlphaCutoff;
                            alphaScale = fbMat.Data.BaseColorLinear.W > 0f ? fbMat.Data.BaseColorLinear.W : 1f;
                        }
                    }
                    else if (!item.IsFallbackPbr && _materials.TryGetValue(item.MaterialKey, out var matFallback))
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

                    var pipe = GetFallbackShadowCasterPipeline(alphaClip, cull, frontCcw);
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

                    if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices || bindState.LastTopology != PreviewPrimitiveTopology.TriangleList)
                    {
                        _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                        bindState.LastVertexBuffer = mesh.Vertices;
                        bindState.LastIndexBuffer = mesh.Indices;
                        bindState.LastTopology = PreviewPrimitiveTopology.TriangleList;
                    }

                    var cb = new ShadowCasterCb
                    {
                        LightViewProj = frameCtx.LightViewProj,
                        ObjectToWorld = item.WorldUnity,
                        ShadowBias = urpBiasVec,
                        LightDir = new NumericsVector4(frameCtx.MainLightDirLH, 0f),
                        UvScaleOffset = uvSt,
                        Cutoff = new NumericsVector4(cutoff, alphaScale, 0f, 0f)
                    };
                    _device.UpdateBuffer<ShadowCasterCb>(_fallbackShadowCasterCb, [cb]);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
                    if (alphaClip)
                    {
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
                        if (lastFallbackAlphaTex != alphaTex.Image)
                        {
                            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterBaseMapSlot, alphaTex.Image);
                            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterLinearSamplerSlot,
                                alphaTex.Sampler.IsValid ? alphaTex.Sampler : _shadowLinearWrapSampler);
                            lastFallbackAlphaTex = alphaTex.Image;
                        }
                    }

                    _device.DrawIndexed(mesh.Count);
                }

                if (item.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                {
                    rendered.Add(item.ItemIndex);
                }
            }

            _device.ClearBindings();
        }

        private void ExecuteScreenSpaceShadowCollector(SceneFrameContext frameCtx)
        {
            if (!frameCtx.ShadowActive)
            {
                frameCtx.ScreenSpaceShadowReady = false;
                return;
            }

            EnsureShadowResources();
            EnsureScreenSpaceShadowResources(frameCtx.Width, frameCtx.Height);

            _device.ClearBindings();
            _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);

            var cb = new ScreenSpaceShadowCb
            {
                InvViewProj = frameCtx.InvViewProj,
                MainLightWorldToShadow = frameCtx.WorldToShadow0,
                CameraPos = new NumericsVector4(frameCtx.Eye, 1f),
                MainLightShadowParams = frameCtx.PackedShadows.ShadowParams,
                MainLightShadowmapSize = frameCtx.PackedShadows.ShadowmapSize
            };
            _device.UpdateBuffer<ScreenSpaceShadowCb>(_screenSpaceShadowCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _screenSpaceShadowTarget,
                DepthTarget: default,
                Pipeline: _screenSpaceShadowPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ScreenSpaceShadowCb.Slot, _screenSpaceShadowCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpaceDepthTexSlot, _depthCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpacePointSamplerSlot, _depthCopy.Sampler);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpaceShadowMapSlot, _shadowMap);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ScreenSpaceShadowCmpSamplerSlot, _shadowComparisonSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            frameCtx.ScreenSpaceShadowReady = true;
        }

        private void EnsureShadowCasterFrameValues(SceneMaterial material, SceneFrameContext frameCtx)
        {
            if (material.ShadowCasterFrameValues == null)
            {
                return;
            }

            if (material.LastShadowFrameValuesId == frameCtx.FrameId)
            {
                return;
            }

            material.LastShadowFrameValuesId = frameCtx.FrameId;
            var values = material.ShadowCasterFrameValues;
            var screen = new NumericsVector4(ShadowMapSize, ShadowMapSize, 1f + 1f / ShadowMapSize, 1f + 1f / ShadowMapSize);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(ShadowMapSize, ShadowMapSize, 1f / ShadowMapSize, 1f / ShadowMapSize);
            values["_ProjectionParams"] = new NumericsVector4(-1f, 0.5f, 1000f, 1f / 1000f);
            values["_ShadowBias"] = frameCtx.ShadowBiasUrp;
            values["_LightDirection"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_LightPosition"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_MainLightPosition"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_WorldSpaceLightPos0"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["unity_LightShadowBias"] = frameCtx.ShadowBiasBuiltIn;
        }

        private void ComputeDrawWorldAabb(in Scene3DShaderDraw draw, out NumericsVector3 minW, out NumericsVector3 maxW)
        {
            if (draw.WorldBoundsExtentUnity != default
                && float.IsFinite(draw.WorldBoundsExtentUnity.X)
                && float.IsFinite(draw.WorldBoundsExtentUnity.Y)
                && float.IsFinite(draw.WorldBoundsExtentUnity.Z))
            {
                var ext = new NumericsVector3(
                    MathF.Abs(draw.WorldBoundsExtentUnity.X),
                    MathF.Abs(draw.WorldBoundsExtentUnity.Y),
                    MathF.Abs(draw.WorldBoundsExtentUnity.Z));
                minW = draw.WorldCenterUnity - ext;
                maxW = draw.WorldCenterUnity + ext;
                return;
            }

            var mesh = _meshes[draw.MeshKey];
            minW = new NumericsVector3(float.PositiveInfinity);
            maxW = new NumericsVector3(float.NegativeInfinity);
            for (int c = 0; c < 8; c++)
            {
                var local = new NumericsVector3(
                    (c & 1) != 0 ? mesh.LocalMax.X : mesh.LocalMin.X,
                    (c & 2) != 0 ? mesh.LocalMax.Y : mesh.LocalMin.Y,
                    (c & 4) != 0 ? mesh.LocalMax.Z : mesh.LocalMin.Z);
                var world = NumericsVector3.Transform(local, draw.WorldUnity);
                minW = NumericsVector3.Min(minW, world);
                maxW = NumericsVector3.Max(maxW, world);
            }
        }

        private void DisposeShadowResources()
        {
            ReleaseTexture(_shadowMap);
            ReleaseSampler(_shadowComparisonSampler);
            ReleaseSampler(_shadowLinearWrapSampler);
            ReleaseBuffer(_fallbackShadowCasterCb);
            ReleaseTexture(_shadowFallbackWhiteTex.Image);
            ReleaseSampler(_shadowFallbackWhiteTex.Sampler);
            ReleaseBuffer(_screenSpaceShadowCb);
            ReleaseTexture(_screenSpaceShadowTarget);
            ReleaseSampler(_screenSpaceShadowSampler);

            _shadowMap = default;
            _shadowComparisonSampler = default;
            _shadowLinearWrapSampler = default;
            _fallbackShadowCasterCb = default;
            _shadowFallbackWhiteTex = default;
            _screenSpaceShadowCb = default;
            _screenSpaceShadowTarget = default;
            _screenSpaceShadowSampler = default;
            _screenSpaceShadowWidth = 0;
            _screenSpaceShadowHeight = 0;
            _shadowResourcesInitialized = false;
            _screenSpaceShadowPipelineInitialized = false;
            _shadowCastersScratch.Clear();
            _realShadowCasterPipelines.Clear();
            _fallbackShadowCasterPipelines.Clear();
        }
    }
}
