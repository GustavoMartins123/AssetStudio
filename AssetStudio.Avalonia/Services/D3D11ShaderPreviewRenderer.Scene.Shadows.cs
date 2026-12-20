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
        internal const int ShadowMapSize = 2048;

        private static readonly NumericsMatrix4x4 ShadowNdcToTextureMatrix = new(
            0.5f, 0f, 0f, 0f,
            0f, -0.5f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0.5f, 0.5f, 0f, 1f);

        private readonly record struct DirectionalShadowCacheKey(
            NumericsMatrix4x4 LightView,
            NumericsMatrix4x4 LightOrthoRev,
            NumericsVector4 ShadowBiasUrp,
            NumericsVector4 ShadowBiasBuiltIn,
            NumericsVector3 MainLightDirLH,
            ulong CulledCasterHash,
            int CulledCasterCount);

        private readonly List<Scene3DShaderDraw> _shadowCastersScratch = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _realShadowCasterPipelines = new();
        private readonly Dictionary<(bool AlphaClip, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout, bool CameraDepth), GpuGraphicsPipelineHandle> _fallbackShadowCasterPipelines = new();
        private readonly Dictionary<(bool AlphaClip, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _fallbackShadowCasterInstancedPipelines = new();
        private readonly Scene3DFlatLbvh _dirShadowLbvh = new();
        private NumericsVector3[] _dirShadowMinsScratch = Array.Empty<NumericsVector3>();
        private NumericsVector3[] _dirShadowMaxsScratch = Array.Empty<NumericsVector3>();
        private readonly List<int> _dirShadowCulledIndices = new();
        private ulong _dirShadowLbvhHash;
        private int _dirShadowLbvhCount;
        private DirectionalShadowCacheKey _dirShadowCacheKey;
        private bool _dirShadowCached;
        private float _dirShadowLastTime;
        internal int LastFrameDirShadowDrawCount { get; private set; }
        internal bool LastFrameDirShadowCacheHit { get; private set; }

        private GpuTextureHandle _shadowMap;
        private GpuTextureHandle _staticShadowMap;
        private bool _staticShadowMapValid;
        private bool _shadowMapContainsWalkAvatar;
        private ulong _lastWalkAvatarShadowKey;
        private GpuSamplerHandle _shadowComparisonSampler;
        private GpuSamplerHandle _shadowLinearWrapSampler;
        private GpuBufferHandle _fallbackShadowCasterCb;
        private GpuBufferHandle _fallbackShadowInstanceCb;
        private NumericsMatrix4x4[]? _fallbackShadowInstancePackScratch;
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
            NumericsVector3? receiversMaxLH = null) =>
            ComputeDirectionalShadowMatricesCore(
                in cameraView,
                in cameraReversedProjection,
                cameraEyeLH,
                cameraNear,
                cameraFar,
                mainLightDirLH,
                castersMinLH,
                castersMaxLH,
                shadowMapSize,
                out lightView,
                out lightOrthoRev,
                out worldToShadow0,
                out splitSphereCenterLH,
                out splitSphereRadiusSq,
                out texelWorldSize,
                out shadowFadeScale,
                out shadowFadeBias,
                out _, out _, out _, out _, out _, out _, out _, out _, out _,
                receiversMinLH,
                receiversMaxLH);

        private static void ComputeDirectionalShadowMatricesCore(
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
            out NumericsVector3 orthoXAxis,
            out NumericsVector3 orthoYAxis,
            out NumericsVector3 orthoZAxis,
            out float orthoMinX,
            out float orthoMaxX,
            out float orthoMinY,
            out float orthoMaxY,
            out float orthoFarWorldZ,
            out float orthoNearWorldZ,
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
            orthoXAxis = xAxis;
            orthoYAxis = yAxis;
            orthoZAxis = dirToLight;
            orthoMinX = centerX - halfExtent;
            orthoMaxX = centerX + halfExtent;
            orthoMinY = centerY - halfExtent;
            orthoMaxY = centerY + halfExtent;
            orthoFarWorldZ = farWorldZ;
            orthoNearWorldZ = nearWorldZ;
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

        private GpuGraphicsPipelineHandle GetFallbackShadowCasterPipeline(
            bool alphaClip,
            ShaderPreviewCull cull,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            bool cameraDepth = false)
        {
            var key = (alphaClip, cull, frontCounterClockwise, vertexLayout, cameraDepth);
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
                OffsetFactor = cameraDepth ? 0f : -1.5f,
                OffsetUnits = cameraDepth ? 0 : -2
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
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _fallbackShadowCasterPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetFallbackShadowCasterInstancedPipeline(
            bool alphaClip,
            ShaderPreviewCull cull,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var key = (alphaClip, cull, frontCounterClockwise, vertexLayout);
            if (_fallbackShadowCasterInstancedPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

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
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterInstancedVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(alphaClip
                    ? SceneRendererBuiltinShaders.ShadowCasterAlphaClipPs
                    : SceneRendererBuiltinShaders.ShadowCasterOpaquePs),
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.ShadowCasterVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: true,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _fallbackShadowCasterInstancedPipelines.Add(key, pipeline);
            return pipeline;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int MeasureFallbackShadowInstancesCbRingBytes(int instanceCount) =>
            AlignCbRingSize(instanceCount * ShadowCasterInstanceCb.ElementSizeInBytes);

        private unsafe CbRingSlice PackFallbackShadowInstancesToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            ReadOnlySpan<Scene3DShaderDraw> castersSpan,
            ReadOnlySpan<int> indexMap,
            int startCursor,
            int instanceCount)
        {
            int byteLen = instanceCount * ShadowCasterInstanceCb.ElementSizeInBytes;
            int alignedLen = AlignCbRingSize(byteLen);
            int offset = ringWriteOffset;
            ringWriteOffset += alignedLen;

            var destPtr = (NumericsMatrix4x4*)(mappedBase + offset);
            for (int i = 0; i < instanceCount; i++)
            {
                destPtr[i] = castersSpan[indexMap[startCursor + i]].WorldUnity;
            }

            if (alignedLen > byteLen)
            {
                new Span<byte>((byte*)(mappedBase + offset + byteLen), alignedLen - byteLen).Clear();
            }

            LastFrameCbRingSliceCount++;
            return new CbRingSlice(offset, alignedLen);
        }

        private GpuGraphicsPipelineHandle GetRealShadowCasterPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            ShaderPreviewCull cullOverride,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var key = (pass, cullOverride, frontCounterClockwise, vertexLayout);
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
                domain: pass.Domain,
                vertexLayout: vertexLayout);
            _realShadowCasterPipelines.Add(key, pipeline);
            return pipeline;
        }

        private void ExecuteDirectionalShadowPass(
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token)
        {
            LastFrameDirShadowDrawCount = 0;
            LastFrameDirShadowCacheHit = false;

            bool hasWalkCaster = HasActiveWalkAvatarShadowCaster;
            if (!frameCtx.Options.EnableShadows
                || frameCtx.MainLightShadowStrength <= 1e-4f
                || (_shadowCastersScratch.Count == 0 && !hasWalkCaster))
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

            int casterCount = _shadowCastersScratch.Count;
            if (_dirShadowMinsScratch.Length < casterCount)
            {
                int cap = Math.Max(64, (int)BitOperations.RoundUpToPowerOf2((uint)casterCount));
                _dirShadowMinsScratch = new NumericsVector3[cap];
                _dirShadowMaxsScratch = new NumericsVector3[cap];
            }

            // Compute per-caster world AABBs, union bounds, and deterministic caster-set hash.
            var castersSpan = CollectionsMarshal.AsSpan(_shadowCastersScratch);
            var castersMin = new NumericsVector3(float.PositiveInfinity);
            var castersMax = new NumericsVector3(float.NegativeInfinity);
            ulong allCastersHash = 14695981039346656037UL;
            for (int i = 0; i < casterCount; i++)
            {
                ref readonly var item = ref castersSpan[i];
                if (item.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                {
                    rendered.Add(item.ItemIndex);
                }
                ComputeDrawWorldAabb(in item, out var minW, out var maxW);
                _dirShadowMinsScratch[i] = minW;
                _dirShadowMaxsScratch[i] = maxW;
                castersMin = NumericsVector3.Min(castersMin, minW);
                castersMax = NumericsVector3.Max(castersMax, maxW);
                allCastersHash = HashShadowCaster(allCastersHash, in item);
            }

            if (casterCount == 0 && hasWalkCaster)
            {
                ComputeWalkAvatarShadowBounds(out castersMin, out castersMax);
            }

            var receiversSpan = CollectionsMarshal.AsSpan(_visibleScratch);
            var receiversMin = new NumericsVector3(float.PositiveInfinity);
            var receiversMax = new NumericsVector3(float.NegativeInfinity);
            for (int i = 0; i < receiversSpan.Length; i++)
            {
                ref readonly var item = ref receiversSpan[i];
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

            ComputeDirectionalShadowMatricesCore(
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
                out var orthoXAxis,
                out var orthoYAxis,
                out var orthoZAxis,
                out float orthoMinX,
                out float orthoMaxX,
                out float orthoMinY,
                out float orthoMaxY,
                out float orthoFarWorldZ,
                out _,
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

            // Cull casters intersecting the directional orthographic frustum via flat LBVH (rebuild only on caster-set change).
            _dirShadowCulledIndices.Clear();
            if (ForceBruteForceShadowCulling)
            {
                for (int i = 0; i < casterCount; i++)
                {
                    _dirShadowCulledIndices.Add(i);
                }
            }
            else
            {
                if (_dirShadowLbvhCount != casterCount || _dirShadowLbvhHash != allCastersHash)
                {
                    _dirShadowLbvh.Rebuild(
                        _dirShadowMinsScratch.AsSpan(0, casterCount),
                        _dirShadowMaxsScratch.AsSpan(0, casterCount));
                    _dirShadowLbvhCount = casterCount;
                    _dirShadowLbvhHash = allCastersHash;
                }

                // Pad XY conservatively for normal-bias vertex offsets so zero border casters are ever missed.
                float xyPad = MathF.Max(texelWorldSize * 4f, 0.25f);
                _dirShadowLbvh.QueryOrthoBox(
                    orthoXAxis,
                    orthoYAxis,
                    orthoZAxis,
                    orthoMinX - xyPad,
                    orthoMaxX + xyPad,
                    orthoMinY - xyPad,
                    orthoMaxY + xyPad,
                    orthoFarWorldZ - 1e-3f,
                    float.PositiveInfinity,
                    _dirShadowCulledIndices,
                    out _);
                if (_dirShadowCulledIndices.Count > 1)
                {
                    _dirShadowCulledIndices.Sort();
                }
            }

            int culledCount = _dirShadowCulledIndices.Count;
            ulong culledHash = 14695981039346656037UL;
            bool anyAnimatedCulled = false;
            var culledSpan = CollectionsMarshal.AsSpan(_dirShadowCulledIndices);
            for (int i = 0; i < culledCount; i++)
            {
                ref readonly var item = ref castersSpan[culledSpan[i]];
                culledHash = HashShadowCaster(culledHash, in item);
                if (!item.IsFallbackPbr && TryGetMaterial(item.MaterialKey, out var mat) && mat.Scene.IsAnimated)
                {
                    anyAnimatedCulled = true;
                }
            }

            var cacheKey = new DirectionalShadowCacheKey(
                lightView,
                lightOrthoRev,
                urpBiasVec,
                builtInBiasVec,
                frameCtx.MainLightDirLH,
                culledHash,
                culledCount);
            if (!ForceDisableShadowCache
                && _dirShadowCached
                && _dirShadowCacheKey == cacheKey
                && (!anyAnimatedCulled || _dirShadowLastTime == frameCtx.Time))
            {
                LastFrameDirShadowCacheHit = true;
                if (hasWalkCaster)
                {
                    ulong walkKey = ComputeWalkAvatarShadowKey(frameCtx, urpBiasVec);
                    if (!_staticShadowMapValid && !_shadowMapContainsWalkAvatar)
                    {
                        EnsureStaticShadowMap();
                        _device.CopySubresource(_shadowMap, 0, 0, _staticShadowMap, 0, 0);
                        _staticShadowMapValid = true;
                    }

                    if (_staticShadowMapValid && (!_shadowMapContainsWalkAvatar || walkKey != _lastWalkAvatarShadowKey))
                    {
                        _device.CopySubresource(_staticShadowMap, 0, 0, _shadowMap, 0, 0);
                        DrawWalkAvatarShadowPass(frameCtx, urpBiasVec);
                        _shadowMapContainsWalkAvatar = true;
                        _lastWalkAvatarShadowKey = walkKey;
                    }
                }
                else if (_shadowMapContainsWalkAvatar && _staticShadowMapValid)
                {
                    _device.CopySubresource(_staticShadowMap, 0, 0, _shadowMap, 0, 0);
                    _shadowMapContainsWalkAvatar = false;
                    _lastWalkAvatarShadowKey = 0;
                }
                return;
            }

            _device.ClearBindings();
            _device.ClearDepth(_shadowMap, 0f, clearStencil: false);

            if (culledCount > 0)
            {
                if (EnsureCbRingBuffer())
                {
                    DrawDirectionalShadowCastersRingBuffered(frameCtx, lightView, lightOrthoRev, urpBiasVec, token);
                }
                else
                {
                    DrawDirectionalShadowCastersLegacy(frameCtx, lightView, lightOrthoRev, urpBiasVec, token);
                }
            }

            if (hasWalkCaster)
            {
                EnsureStaticShadowMap();
                _device.CopySubresource(_shadowMap, 0, 0, _staticShadowMap, 0, 0);
                _staticShadowMapValid = true;
                DrawWalkAvatarShadowPass(frameCtx, urpBiasVec);
                _shadowMapContainsWalkAvatar = true;
                _lastWalkAvatarShadowKey = ComputeWalkAvatarShadowKey(frameCtx, urpBiasVec);
            }
            else
            {
                _staticShadowMapValid = false;
                _shadowMapContainsWalkAvatar = false;
                _lastWalkAvatarShadowKey = 0;
            }

            _device.ClearBindings();
            _dirShadowCacheKey = cacheKey;
            _dirShadowCached = true;
            _dirShadowLastTime = frameCtx.Time;
        }

        private void EnsureStaticShadowMap()
        {
            if (_staticShadowMap.IsValid)
            {
                return;
            }

            _staticShadowMap = _device.CreateTexture(new PreviewTextureDesc(
                Width: ShadowMapSize,
                Height: ShadowMapSize,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
        }

        private void DrawDirectionalShadowCastersLegacy(
            SceneFrameContext frameCtx,
            NumericsMatrix4x4 lightView,
            NumericsMatrix4x4 lightOrthoRev,
            NumericsVector4 urpBiasVec,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            GpuTextureHandle lastFallbackAlphaTex = default;
            var castersSpan = CollectionsMarshal.AsSpan(_shadowCastersScratch);
            var culledSpan = CollectionsMarshal.AsSpan(_dirShadowCulledIndices);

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
                    if (allowInstancing && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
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
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            GpuTextureHandle lastFallbackAlphaTex = default;
            int shadowCbAlignedBytes = AlignCbRingSize(Unsafe.SizeOf<ShadowCasterCb>());
            var castersSpan = CollectionsMarshal.AsSpan(_shadowCastersScratch);
            var culledSpan = CollectionsMarshal.AsSpan(_dirShadowCulledIndices);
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
                        if (allowInstancing && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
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
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
                if (alphaClip)
                {
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _cbRingBuffer, ringSlice.ByteOffset, ringSlice.ByteSize);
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
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
                if (alphaClip)
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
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
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _cbRingBuffer, cbSlice.ByteOffset, cbSlice.ByteSize);
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, ShadowCasterInstanceCb.Slot, _cbRingBuffer, instSlice.ByteOffset, instSlice.ByteSize);
                if (alphaClip)
                {
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _cbRingBuffer, cbSlice.ByteOffset, cbSlice.ByteSize);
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
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
                if (alphaClip)
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _fallbackShadowCasterCb);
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
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterInstanceCb.Slot, _fallbackShadowInstanceCb);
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
            _device.UpdateBuffer(_screenSpaceShadowCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));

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

        private ulong HashShadowCaster(ulong h, in Scene3DShaderDraw item)
        {
            const ulong prime = 1099511628211UL;
            ulong materialRevision = item.IsFallbackPbr
                ? GetFallbackMaterialByKey(item.MaterialKey).ShadowRevision
                : GetMaterialByKey(item.MaterialKey).ShadowRevision;
            h = (h ^ unchecked((uint)item.ItemIndex)) * prime;
            h = (h ^ materialRevision) * prime;
            h = (h ^ GetMeshByKey(item.MeshKey).ShadowRevision) * prime;
            h = (h ^ item.CastShadows) * prime;
            var world = item.WorldUnity;
            var floats = MemoryMarshal.Cast<NumericsMatrix4x4, uint>(MemoryMarshal.CreateReadOnlySpan(in world, 1));
            for (int f = 0; f < floats.Length; f++)
            {
                h = (h ^ floats[f]) * prime;
            }
            return h;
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

            ref readonly var mesh = ref GetMeshByKey(draw.MeshKey);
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

        private void ResetShadowSceneState()
        {
            _staticShadowMapValid = false;
            _shadowMapContainsWalkAvatar = false;
            _lastWalkAvatarShadowKey = 0;
            _shadowCastersScratch.Clear();
            _dirShadowCulledIndices.Clear();
            _dirShadowMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowLbvhCount = 0;
            _dirShadowLbvhHash = 0;
            _dirShadowCached = false;
            _realShadowCasterPipelines.Clear();
        }

        private void DisposeShadowResources()
        {
            ReleaseTexture(_shadowMap);
            ReleaseTexture(_staticShadowMap);
            ReleaseSampler(_shadowComparisonSampler);
            ReleaseSampler(_shadowLinearWrapSampler);
            ReleaseBuffer(_fallbackShadowCasterCb);
            ReleaseBuffer(_fallbackShadowInstanceCb);
            _fallbackShadowInstanceCb = default;
            _fallbackShadowInstancePackScratch = null;
            ReleaseTexture(_shadowFallbackWhiteTex.Image);
            ReleaseSampler(_shadowFallbackWhiteTex.Sampler);
            ReleaseBuffer(_screenSpaceShadowCb);
            ReleaseTexture(_screenSpaceShadowTarget);
            ReleaseSampler(_screenSpaceShadowSampler);

            _shadowMap = default;
            _staticShadowMap = default;
            _staticShadowMapValid = false;
            _shadowMapContainsWalkAvatar = false;
            _lastWalkAvatarShadowKey = 0;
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
            _dirShadowCulledIndices.Clear();
            _dirShadowMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowLbvhCount = 0;
            _dirShadowLbvhHash = 0;
            _dirShadowCached = false;
            _realShadowCasterPipelines.Clear();
            _fallbackShadowCasterPipelines.Clear();
            _fallbackShadowCasterInstancedPipelines.Clear();
        }
    }
}
