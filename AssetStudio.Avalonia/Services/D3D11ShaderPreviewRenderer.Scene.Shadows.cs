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

        private readonly record struct CachedShadowCasterState(
            int ItemIndex,
            ulong MaterialRevision,
            ulong MeshRevision,
            byte CastShadows,
            bool IsAnimated,
            bool IsFallbackPbr,
            int MaterialKey,
            int MeshKey,
            NumericsMatrix4x4 WorldUnity,
            NumericsVector3 WorldCenterUnity,
            NumericsVector3 WorldBoundsExtentUnity,
            NumericsVector3 MinW,
            NumericsVector3 MaxW,
            ulong Hash);

        private readonly List<Scene3DShaderDraw> _shadowCastersScratch = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _realShadowCasterPipelines = new();
        private readonly Dictionary<(bool AlphaClip, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout, bool CameraDepth), GpuGraphicsPipelineHandle> _fallbackShadowCasterPipelines = new();
        private readonly Dictionary<(bool AlphaClip, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _fallbackShadowCasterInstancedPipelines = new();
        private readonly Scene3DFlatLbvh _dirShadowLbvh = new();
        private NumericsVector3[] _dirShadowMinsScratch = Array.Empty<NumericsVector3>();
        private NumericsVector3[] _dirShadowMaxsScratch = Array.Empty<NumericsVector3>();
        private CachedShadowCasterState[] _dirShadowCasterCache = Array.Empty<CachedShadowCasterState>();
        private int[] _dirShadowDirtyIndicesScratch = Array.Empty<int>();
        private NumericsVector3[] _dirShadowDirtyMinsScratch = Array.Empty<NumericsVector3>();
        private NumericsVector3[] _dirShadowDirtyMaxsScratch = Array.Empty<NumericsVector3>();
        private readonly List<int> _dirShadowCulledIndices = new();
        private readonly List<int> _dirShadowStaticCulledIndices = new();
        private readonly List<int> _dirShadowDynamicCulledIndices = new();
        private ulong _dirShadowLbvhHash;
        private int _dirShadowLbvhCount;
        private DirectionalShadowCacheKey _dirShadowCacheKey;
        private ulong _dirShadowDynamicHash;
        private bool _dirShadowCached;
        private float _dirShadowLastTime;
        private bool _shadowMapContainsDynamic;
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
            _device.TagTextureCategory(_shadowMap, GpuMemoryCategory.ShadowMaps);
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
            _device.TagBufferCategory(_fallbackShadowCasterCb, GpuMemoryCategory.ConstantBuffers);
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
                _device.TagBufferCategory(_screenSpaceShadowCb, GpuMemoryCategory.ConstantBuffers);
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
            _device.TagTextureCategory(_screenSpaceShadowTarget, GpuMemoryCategory.ShadowMaps);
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
            bool useDefaultBias = pass.State.OffsetFactor == 0f && pass.State.OffsetUnits == 0;
            var state = new ShaderPreviewState
            {
                Cull = cullOverride,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true,
                ZClip = pass.State.ZClip,
                Blend = false,
                AlphaToMask = pass.State.AlphaToMask,
                OffsetFactor = useDefaultBias ? 1.5f : pass.State.OffsetFactor,
                OffsetUnits = useDefaultBias ? 2 : pass.State.OffsetUnits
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

        private void ResetShadowSceneState()
        {
            ReleaseTexture(_screenSpaceShadowTarget);
            _screenSpaceShadowTarget = default;
            _screenSpaceShadowWidth = 0;
            _screenSpaceShadowHeight = 0;
            _staticShadowMapValid = false;
            _shadowMapContainsDynamic = false;
            _shadowMapContainsWalkAvatar = false;
            _lastWalkAvatarShadowKey = 0;
            _shadowCastersScratch.Clear();
            _dirShadowCulledIndices.Clear();
            _dirShadowStaticCulledIndices.Clear();
            _dirShadowDynamicCulledIndices.Clear();
            _dirShadowMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowCasterCache = Array.Empty<CachedShadowCasterState>();
            _dirShadowDirtyIndicesScratch = Array.Empty<int>();
            _dirShadowDirtyMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowDirtyMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowLbvhCount = 0;
            _dirShadowLbvhHash = 0;
            _dirShadowDynamicHash = 0;
            _dirShadowCached = false;
            foreach (var pipeline in _realShadowCasterPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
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
            _shadowMapContainsDynamic = false;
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
            ReleaseGraphicsPipeline(_screenSpaceShadowPipeline);
            _screenSpaceShadowPipeline = default;
            _shadowCastersScratch.Clear();
            _dirShadowCulledIndices.Clear();
            _dirShadowStaticCulledIndices.Clear();
            _dirShadowDynamicCulledIndices.Clear();
            _dirShadowMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowCasterCache = Array.Empty<CachedShadowCasterState>();
            _dirShadowDirtyIndicesScratch = Array.Empty<int>();
            _dirShadowDirtyMinsScratch = Array.Empty<NumericsVector3>();
            _dirShadowDirtyMaxsScratch = Array.Empty<NumericsVector3>();
            _dirShadowLbvhCount = 0;
            _dirShadowLbvhHash = 0;
            _dirShadowDynamicHash = 0;
            _dirShadowCached = false;
            foreach (var pipeline in _realShadowCasterPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _realShadowCasterPipelines.Clear();
            foreach (var pipeline in _fallbackShadowCasterPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _fallbackShadowCasterPipelines.Clear();
            foreach (var pipeline in _fallbackShadowCasterInstancedPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _fallbackShadowCasterInstancedPipelines.Clear();
        }
    }
}
