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

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly Dictionary<(GpuTextureHandle Source, bool Rgbm, bool Octahedral), GpuTextureHandle> _hdrpPrefilteredProbes = new();
        private readonly Dictionary<int, int> _hdrpFilteredCubeMips = new();

        private const int HdrpProbeFaceSize = SkyboxCubemapSize;
        private const int HdrpProbeMipCount = 7;
        private const int HdrpProbePadding = 16; // One texel on either side at mip 3.
        private static ReadOnlySpan<int> HdrpProbeSamples => [1, 21, 34, 55, 89, 89, 89];

        [StructLayout(LayoutKind.Sequential)]
        private struct HdrpGpuReflectionProbe
        {
            public Vec4 CapturePosRWS_Multiplier;
            public Vec4 InfPosRWS_Weight;
            public Vec4 Right_InfExtX;
            public Vec4 Up_InfExtY;
            public Vec4 Forward_InfExtZ;
            public Vec4 BlendPos_SliceIdx;
            public Vec4 BlendNeg_Flags;
            public Vec4 ProxyExt_MinProjDist;
            public uint Layers;
            public float MaxMip;
            public uint Pad0;
            public uint Pad1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HdrpProbeFilterCb
        {
            public uint FaceIndex;
            public uint SampleCount;
            public float DecodeScale;
            public float DecodeExponent;
            public float ProjectionScale;
            public float DecodeAlphaScale;
            public Vec2 Padding;
        }

        private readonly record struct HdrpProbeCandidate(
            int ProbeIndex,
            Scene3DReflectionProbeInfo Info,
            CompiledReflectionProbe Compiled,
            Vec3 InfCenterLH,
            Vec3 RightLH,
            Vec3 UpLH,
            Vec3 ForwardLH,
            Vec3 InfExtents,
            bool ContainsEye,
            float Volume,
            float DistSq);

        private static readonly Comparison<HdrpProbeCandidate> HdrpProbeRankComparison = static (a, b) =>
        {
            int c = b.ContainsEye.CompareTo(a.ContainsEye);
            if (c != 0) return c;
            c = b.Info.Importance.CompareTo(a.Info.Importance);
            if (c != 0) return c;
            c = a.Volume.CompareTo(b.Volume);
            if (c != 0) return c;
            c = a.DistSq.CompareTo(b.DistSq);
            return c != 0 ? c : a.ProbeIndex.CompareTo(b.ProbeIndex);
        };

        private static readonly Comparison<HdrpProbeCandidate> HdrpProbeEvalOrderComparison = static (a, b) =>
        {
            int c = b.Info.Importance.CompareTo(a.Info.Importance);
            if (c != 0) return c;
            c = a.Volume.CompareTo(b.Volume);
            if (c != 0) return c;
            c = a.DistSq.CompareTo(b.DistSq);
            return c != 0 ? c : a.ProbeIndex.CompareTo(b.ProbeIndex);
        };
        private static readonly IComparer<HdrpProbeCandidate> HdrpProbeEvalOrderComparer =
            Comparer<HdrpProbeCandidate>.Create(HdrpProbeEvalOrderComparison);

        private GpuTextureHandle _hdrpActiveProbeCubeArray;
        private GpuTextureHandle _hdrpBlackCubeArray;
        private GpuBufferHandle _hdrpActiveProbesBuffer;
        private int _hdrpActiveProbesBufferBytes;
        private int _hdrpProbeSlotCapacity;
        private GpuTextureHandle[] _hdrpProbeSlotSource = [];
        private long[] _hdrpProbeSlotLastFrame = [];
        private GpuTextureHandle[] _hdrpProbeSelectedCube = [];
        private int[] _hdrpProbeSelectedSlot = [];
        private HdrpGpuReflectionProbe[] _hdrpActiveProbesScratch = [];
        private readonly List<HdrpProbeCandidate> _hdrpProbeCandidatesScratch = new();
        private GpuGraphicsPipelineHandle _hdrpProbeFilterPipeline;
        private GpuBufferHandle _hdrpProbeFilterCb;
        private readonly GpuBufferHandle[] _hdrpProbeKernels = new GpuBufferHandle[HdrpProbeMipCount];
        private bool _hdrpMultiProbeInitialized;

        private void EnsureHdrpMultiProbeResources()
        {
            EnsureLinearClampSampler();
            if (_hdrpMultiProbeInitialized)
            {
                return;
            }

            var fsState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false };
            _hdrpProbeFilterPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: HdrpDeferredLighting.ProbeFilterFragment.Value,
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpProbeFilterCb = _device.CreateBuffer<HdrpProbeFilterCb>([default], PreviewBufferKind.Constant, mutable: true);
            Span<Vec4> kernel = stackalloc Vec4[HdrpProbeSamples[^1]];
            for (int mip = 0; mip < HdrpProbeMipCount; mip++)
            {
                BuildHdrpProbeKernel(mip, kernel);
                _hdrpProbeKernels[mip] = _device.CreateBuffer<Vec4>(kernel, PreviewBufferKind.Constant, mutable: false);
            }
            _hdrpMultiProbeInitialized = true;
        }

        private GpuTextureHandle EnsureHdrpBlackCubeArray()
        {
            if (_hdrpBlackCubeArray.IsValid)
            {
                return _hdrpBlackCubeArray;
            }

            var blackArr = SoftUniformDefaults.CreateSolidCubeArray([0, 0, 0, 255], 1);
            _hdrpBlackCubeArray = GetOrUploadSharedTexture(blackArr, "__hdrp_black_cube_array").Image;
            return _hdrpBlackCubeArray;
        }

        private void UpdateHdrpActiveReflectionProbes(
            SceneFrameContext frameCtx,
            float reflectionMult,
            float probeMult,
            uint probeLayerMask,
            CancellationToken token)
        {
            if (_hdrpProbeInfos.Length == 0 || _reflectionProbes.Count == 0 || reflectionMult <= 1e-5f || probeMult <= 1e-5f)
            {
                frameCtx.HdrpActiveProbeCount = 0;
                return;
            }

            Span<Vec4> frustumPlanes = stackalloc Vec4[6];
            SceneVisibility.ExtractFrustumPlanes6(in frameCtx.ViewProj, IsReversedZProjection(in frameCtx.RenderProjection), frustumPlanes);

            _hdrpProbeCandidatesScratch.Clear();
            var eye = frameCtx.Eye;
            int probeCount = Math.Min(_hdrpProbeInfos.Length, _reflectionProbes.Count);

            for (int i = 0; i < probeCount; i++)
            {
                var info = _hdrpProbeInfos[i];
                if (!info.IsEnabled || info.ProbeType != 0 || (info.LightLayerMask & probeLayerMask) == 0u)
                {
                    continue;
                }

                if (!float.IsFinite(info.Intensity) || !float.IsFinite(info.ProbeWeight))
                    throw new InvalidDataException($"Invalid intensity or weight for HDRP probe {info.Name}.");
                if (info.Intensity <= 0f || info.ProbeWeight <= 0f)
                {
                    continue;
                }

                var compiled = _reflectionProbes[i];
                if (!compiled.Cubemap.Image.IsValid)
                {
                    continue;
                }

                var centerRh = info.WorldPositionRH + info.BoxOffsetRH;
                var infCenterLH = new Vec3(-centerRh.X, centerRh.Y, centerRh.Z);
                if (!float.IsFinite(infCenterLH.X) || !float.IsFinite(infCenterLH.Y) || !float.IsFinite(infCenterLH.Z))
                {
                    continue;
                }

                var qWorldToLocal = info.WorldToProbeRotationUnity.LengthSquared() > 1e-8f
                    ? System.Numerics.Quaternion.Normalize(info.WorldToProbeRotationUnity)
                    : System.Numerics.Quaternion.Identity;
                var qLocalToWorld = System.Numerics.Quaternion.Conjugate(qWorldToLocal);
                var right = Vec3.Transform(Vec3.UnitX, qLocalToWorld);
                var up = Vec3.Transform(Vec3.UnitY, qLocalToWorld);
                var fwd = Vec3.Transform(Vec3.UnitZ, qLocalToWorld);

                Vec3 infExt;
                float boundRadius;
                float volume;
                if (info.IsSphereInfluence)
                {
                    float r = float.IsFinite(info.SphereRadius) ? MathF.Max(info.SphereRadius, 0f) : 0f;
                    if (r <= 1e-4f) continue;
                    infExt = new Vec3(r, r, r);
                    boundRadius = r;
                    volume = (4f / 3f) * MathF.PI * r * r * r;
                }
                else
                {
                    var half = Vec3.Abs(info.BoxSize) * 0.5f;
                    if (!float.IsFinite(half.X) || !float.IsFinite(half.Y) || !float.IsFinite(half.Z)
                        || half.X <= 1e-4f || half.Y <= 1e-4f || half.Z <= 1e-4f)
                    {
                        continue;
                    }
                    if (!info.IsHdrpProbe)
                    {
                        float pad = float.IsFinite(info.BlendDistance) ? MathF.Max(info.BlendDistance, 0f) : 0f;
                        half += new Vec3(pad);
                    }
                    infExt = half;
                    boundRadius = half.Length();
                    volume = 8f * half.X * half.Y * half.Z;
                }

                // Frustum cull influence bounding sphere against the 6 camera planes.
                bool visible = true;
                for (int p = 0; p < 6; p++)
                {
                    var pl = frustumPlanes[p];
                    float len = MathF.Sqrt(pl.X * pl.X + pl.Y * pl.Y + pl.Z * pl.Z);
                    if (pl.X * infCenterLH.X + pl.Y * infCenterLH.Y + pl.Z * infCenterLH.Z + pl.W < -boundRadius * len)
                    {
                        visible = false;
                        break;
                    }
                }
                if (!visible)
                {
                    continue;
                }

                var dEye = eye - infCenterLH;
                float distSq = dEye.LengthSquared();
                bool containsEye;
                if (info.IsSphereInfluence)
                {
                    containsEye = distSq <= infExt.X * infExt.X;
                }
                else
                {
                    float lx = MathF.Abs(Vec3.Dot(dEye, right));
                    float ly = MathF.Abs(Vec3.Dot(dEye, up));
                    float lz = MathF.Abs(Vec3.Dot(dEye, fwd));
                    containsEye = lx <= infExt.X && ly <= infExt.Y && lz <= infExt.Z;
                }

                _hdrpProbeCandidatesScratch.Add(new HdrpProbeCandidate(
                    i, info, compiled, infCenterLH, right, up, fwd, infExt, containsEye, volume, distSq));
            }

            if (_hdrpProbeCandidatesScratch.Count == 0)
            {
                frameCtx.HdrpActiveProbeCount = 0;
                return;
            }

            if (frameCtx.HasHdrpLitDraws)
                PrepareHdrpLitProbes(reflectionMult * probeMult,
                    frameCtx.HdrpSceneReflectionParams.X * ResolveFallbackHdrpExposureScale(frameCtx),
                    ResolveSpecCubeMaxMip(frameCtx.HdrpSceneReflection.Image), token);
            if (!frameCtx.HasHdrpMaterials && !frameCtx.HasHdrpLitDraws)
                return;

            if (_hdrpProbeCandidatesScratch.Count > 1)
            {
                _hdrpProbeCandidatesScratch.Sort(HdrpProbeRankComparison);
            }

            int activeCount = _hdrpProbeCandidatesScratch.Count;

            // Bind the highest-ranked visible probe to DefaultSpecCube for ForwardOnly shaders even outside eye volume.
            if (_hdrpProbeCandidatesScratch.Count > 0)
            {
                var best = _hdrpProbeCandidatesScratch[0];
                var bestCube128 = FilterHdrpProbe(best.Compiled, octahedral: false, token);
                float bestInt = reflectionMult * probeMult * MathF.Max(0f, best.Info.Intensity);
                frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(bestCube128, _cubemapLinearClampSampler);
                frameCtx.DefaultSpecCubeHdrLinear = new Vec4(bestInt, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrLinear;
                frameCtx.DefaultSpecCubeHdrFallback = new Vec4(bestInt, 0f, 0f, 0f);
            }

            if (_hdrpDeferredScratch.Count == 0 && !frameCtx.HasHdrpMaterials && !frameCtx.HasHdrpLitDraws)
                return;

            // Sort selected probes into HDRP evaluation order (Importance desc, volume asc, dist asc).
            if (activeCount > 1)
            {
                _hdrpProbeCandidatesScratch.Sort(0, activeCount, HdrpProbeEvalOrderComparer);
            }

            EnsureHdrpMultiProbeResources();
            activeCount = EnsureHdrpActiveProbeArrayCapacity(activeCount);
            if (activeCount <= 0)
            {
                frameCtx.HdrpActiveProbeCount = 0;
                return;
            }

            // Two-pass LRU allocation so active probes this frame never evict one another.
            long frameId = frameCtx.FrameId;
            for (int i = 0; i < activeCount; i++)
            {
                var cand = _hdrpProbeCandidatesScratch[i];
                var cube128 = FilterHdrpProbe(cand.Compiled, octahedral: false, token);
                _hdrpProbeSelectedCube[i] = cube128;
                int hitSlot = -1;
                for (int s = 0; s < _hdrpProbeSlotCapacity; s++)
                {
                    if (_hdrpProbeSlotSource[s] == cube128)
                    {
                        hitSlot = s;
                        _hdrpProbeSlotLastFrame[s] = frameId;
                        break;
                    }
                }
                _hdrpProbeSelectedSlot[i] = hitSlot;
            }

            for (int i = 0; i < activeCount; i++)
            {
                if (_hdrpProbeSelectedSlot[i] >= 0) continue;

                int evictSlot = 0;
                long oldestFrame = long.MaxValue;
                for (int s = 0; s < _hdrpProbeSlotCapacity; s++)
                {
                    if (_hdrpProbeSlotLastFrame[s] == frameId) continue;
                    if (!_hdrpProbeSlotSource[s].IsValid)
                    {
                        evictSlot = s;
                        break;
                    }
                    if (_hdrpProbeSlotLastFrame[s] < oldestFrame)
                    {
                        oldestFrame = _hdrpProbeSlotLastFrame[s];
                        evictSlot = s;
                    }
                }

                var srcCube = _hdrpProbeSelectedCube[i];
                for (int face = 0; face < 6; face++)
                {
                    int dstSlice = evictSlot * 6 + face;
                    for (int mip = 0; mip < HdrpProbeMipCount; mip++)
                    {
                        _device.CopySubresource(srcCube, mip, face, _hdrpActiveProbeCubeArray, mip, dstSlice);
                    }
                }

                _hdrpProbeSlotSource[evictSlot] = srcCube;
                _hdrpProbeSlotLastFrame[evictSlot] = frameId;
                _hdrpProbeSelectedSlot[i] = evictSlot;
            }

            for (int i = 0; i < activeCount; i++)
            {
                var cand = _hdrpProbeCandidatesScratch[i];
                var info = cand.Info;
                uint slotIdx = (uint)_hdrpProbeSelectedSlot[i];

                uint infShape = info.IsSphereInfluence ? 1u : 0u;
                uint proxyShape = info.IsHdrpProbe
                    ? (!info.BoxProjection && !info.IsSphereInfluence && info.ProxyShape == 0
                        ? 2u
                        : (info.UseInfluenceVolumeAsProxyVolume ? infShape : (uint)Math.Clamp(info.ProxyShape, 0, 2)))
                    : (info.BoxProjection ? 0u : 2u);
                uint flags = infShape | (proxyShape << 2) | (proxyShape != 2u ? 16u : 0u);

                GetHdrpBlendDistances(info, out var blendPos, out var blendNeg);

                Vec3 proxyExt;
                if (proxyShape == 0u)
                {
                    var pBox = info.IsHdrpProbe && !info.UseInfluenceVolumeAsProxyVolume && info.ProxyBoxSize.LengthSquared() > 1e-6f
                        ? info.ProxyBoxSize
                        : info.BoxSize;
                    proxyExt = Vec3.Max(Vec3.Abs(pBox) * 0.5f, new Vec3(1e-3f));
                }
                else if (proxyShape == 1u)
                {
                    float pr = info.IsHdrpProbe && !info.UseInfluenceVolumeAsProxyVolume && info.ProxySphereRadius > 1e-4f
                        ? info.ProxySphereRadius
                        : cand.InfExtents.X;
                    proxyExt = new Vec3(MathF.Max(pr, 1e-3f));
                }
                else
                {
                    proxyExt = Vec3.One;
                }

                var capOff = info.CapturePositionProxySpace;
                var capturePosLH = cand.InfCenterLH
                    + cand.RightLH * (float.IsFinite(capOff.X) ? capOff.X : 0f)
                    + cand.UpLH * (float.IsFinite(capOff.Y) ? capOff.Y : 0f)
                    + cand.ForwardLH * (float.IsFinite(capOff.Z) ? capOff.Z : 0f);
                float minProjDist = float.IsFinite(info.MinProjectionDistance) ? MathF.Max(info.MinProjectionDistance, 0f) : 0f;
                float weight = Math.Clamp(float.IsFinite(info.ProbeWeight) ? info.ProbeWeight : 1f, 0f, 1f);
                float mult = reflectionMult * probeMult * MathF.Max(0f, float.IsFinite(info.Intensity) ? info.Intensity : 1f);

                _hdrpActiveProbesScratch[i] = new HdrpGpuReflectionProbe
                {
                    InfPosRWS_Weight = new Vec4(cand.InfCenterLH - eye, weight),
                    Right_InfExtX = new Vec4(cand.RightLH, cand.InfExtents.X),
                    Up_InfExtY = new Vec4(cand.UpLH, cand.InfExtents.Y),
                    Forward_InfExtZ = new Vec4(cand.ForwardLH, cand.InfExtents.Z),
                    BlendPos_SliceIdx = new Vec4(blendPos, Bits(slotIdx)),
                    BlendNeg_Flags = new Vec4(blendNeg, Bits(flags)),
                    ProxyExt_MinProjDist = new Vec4(proxyExt, minProjDist),
                    CapturePosRWS_Multiplier = new Vec4(capturePosLH - eye, mult),
                    Layers = info.LightLayerMask,
                    MaxMip = HdrpProbeMipCount - 1,
                    Pad0 = 0u,
                    Pad1 = 0u
                };
            }

            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpActiveProbesBuffer,
                ref _hdrpActiveProbesBufferBytes,
                MemoryMarshal.AsBytes(_hdrpActiveProbesScratch.AsSpan(0, activeCount)),
                Marshal.SizeOf<HdrpGpuReflectionProbe>());
            frameCtx.HdrpActiveProbeCount = (uint)activeCount;
        }

        private int EnsureHdrpActiveProbeArrayCapacity(int requestedCount)
        {
            if (requestedCount <= 0)
            {
                return 0;
            }
            if (_hdrpActiveProbeCubeArray.IsValid && _hdrpProbeSlotCapacity >= requestedCount)
            {
                return requestedCount;
            }

            int targetCapacity = requestedCount;
            GpuTextureHandle newArray = default;
            while (targetCapacity > 0)
            {
                if (_hdrpActiveProbeCubeArray.IsValid && targetCapacity <= _hdrpProbeSlotCapacity)
                {
                    return _hdrpProbeSlotCapacity;
                }
                try
                {
                    newArray = _device.CreateTexture(new PreviewTextureDesc(
                        Width: HdrpProbeFaceSize,
                        Height: HdrpProbeFaceSize,
                        Format: PreviewTextureFormat.Rgba16Float,
                        Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                        Dimension: ShaderPreviewTextureDimension.TextureCubeArray,
                        MipLevels: HdrpProbeMipCount,
                        ArraySize: checked(targetCapacity * 6)));
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not COMException &&
                    SceneRenderFailure.FindDeviceError(ex) == null)
                {
                    Logger.Warning($"HDRP probe cube array resize to {targetCapacity} probes failed on {_device.BackendKind}: {ex.Message}");
                    if (targetCapacity <= 1)
                    {
                        return _hdrpActiveProbeCubeArray.IsValid ? _hdrpProbeSlotCapacity : 0;
                    }
                    targetCapacity = Math.Max(1, targetCapacity / 2);
                }
            }

            if (!newArray.IsValid)
            {
                return _hdrpActiveProbeCubeArray.IsValid ? _hdrpProbeSlotCapacity : 0;
            }

            if (_hdrpActiveProbeCubeArray.IsValid)
            {
                ReleaseTexture(_hdrpActiveProbeCubeArray);
            }
            _hdrpActiveProbeCubeArray = newArray;
            _hdrpProbeSlotCapacity = targetCapacity;
            _hdrpProbeSlotSource = new GpuTextureHandle[targetCapacity];
            _hdrpProbeSlotLastFrame = new long[targetCapacity];
            _hdrpProbeSelectedCube = new GpuTextureHandle[targetCapacity];
            _hdrpProbeSelectedSlot = new int[targetCapacity];
            _hdrpActiveProbesScratch = new HdrpGpuReflectionProbe[targetCapacity];
            return Math.Min(requestedCount, targetCapacity);
        }

        private static void GetHdrpBlendDistances(Scene3DReflectionProbeInfo info, out Vec3 blendPos, out Vec3 blendNeg) =>
            AssetStudio.Avalonia.Services.Scene3D.SceneReflectionProbes.GetHdrpInwardBlendDistances(
                info.IsSphereInfluence, info.SphereBlendDistance, info.IsHdrpProbe,
                info.BlendDistance, info.BlendDistancePositive, info.BlendDistanceNegative,
                out blendPos, out blendNeg);

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct HdrpProbeVolume(
            Vec4 CenterAndShape,
            Vec4 Right,
            Vec4 Up,
            Vec4 Forward,
            Vec4 InversePositiveBlend,
            Vec4 InverseNegativeBlend,
            Vec4 CapturePosAndProxy,
            Vec4 ProxyExtAndMinDist,
            Vec4 ProbeMipsAndFlags)
        {
            public static HdrpProbeVolume FromCandidate(in HdrpProbeCandidate candidate, float skyIntensity, float skyMaxMip)
            {
                var info = candidate.Info;
                GetHdrpBlendDistances(info, out var positive, out var negative);

                uint infShape = info.IsSphereInfluence ? 1u : 0u;
                uint proxyShape = info.IsHdrpProbe
                    ? (!info.BoxProjection && !info.IsSphereInfluence && info.ProxyShape == 0
                        ? 2u
                        : (info.UseInfluenceVolumeAsProxyVolume ? infShape : (uint)Math.Clamp(info.ProxyShape, 0, 2)))
                    : (info.BoxProjection ? 0u : 2u);

                Vec3 proxyExt;
                if (proxyShape == 0u)
                {
                    var pBox = info.IsHdrpProbe && !info.UseInfluenceVolumeAsProxyVolume && info.ProxyBoxSize.LengthSquared() > 1e-6f
                        ? info.ProxyBoxSize
                        : info.BoxSize;
                    proxyExt = Vec3.Max(Vec3.Abs(pBox) * 0.5f, new Vec3(1e-3f));
                }
                else if (proxyShape == 1u)
                {
                    float pr = info.IsHdrpProbe && !info.UseInfluenceVolumeAsProxyVolume && info.ProxySphereRadius > 1e-4f
                        ? info.ProxySphereRadius
                        : candidate.InfExtents.X;
                    proxyExt = new Vec3(MathF.Max(pr, 1e-3f));
                }
                else
                {
                    proxyExt = Vec3.One;
                }

                var capOff = info.CapturePositionProxySpace;
                var capturePosLH = candidate.InfCenterLH
                    + candidate.RightLH * (float.IsFinite(capOff.X) ? capOff.X : 0f)
                    + candidate.UpLH * (float.IsFinite(capOff.Y) ? capOff.Y : 0f)
                    + candidate.ForwardLH * (float.IsFinite(capOff.Z) ? capOff.Z : 0f);
                float minProjDist = float.IsFinite(info.MinProjectionDistance) ? MathF.Max(info.MinProjectionDistance, 0f) : 0f;
                float weight = Math.Clamp(float.IsFinite(info.ProbeWeight) ? info.ProbeWeight : 1f, 0f, 1f);
                float useDbr = proxyShape != 2u ? 1f : 0f;

                return new(
                    new Vec4(candidate.InfCenterLH, info.IsSphereInfluence ? 1f : 0f),
                    new Vec4(candidate.RightLH, candidate.InfExtents.X),
                    new Vec4(candidate.UpLH, candidate.InfExtents.Y),
                    new Vec4(candidate.ForwardLH, candidate.InfExtents.Z),
                    new Vec4(Vec3.One / positive, info.Importance),
                    new Vec4(Vec3.One / negative, skyIntensity),
                    new Vec4(capturePosLH, proxyShape),
                    new Vec4(proxyExt, minProjDist),
                    new Vec4(HdrpProbeMipCount - 1, MathF.Max(0f, skyMaxMip), useDbr, weight));
            }
        }

        private void PrepareHdrpLitProbes(float multiplier, float skyIntensity, float skyMaxMip, CancellationToken token)
        {
            int remaining = 0;
            foreach (var candidate in _hdrpProbeCandidatesScratch)
            {
                var probe = candidate.Compiled;
                probe.HdrpVisibleRender = _renderCallSeq;
                probe.LightLayerMask = candidate.Info.LightLayerMask;
                probe.Volume = HdrpProbeVolume.FromCandidate(in candidate, skyIntensity, skyMaxMip);
                float intensity = multiplier * candidate.Info.Intensity * Math.Clamp(candidate.Info.ProbeWeight, 0f, 1f);
                probe.HdrpProjectionParams = new Vec4(intensity, 0f, (float)HdrpProbePadding / HdrpProjectionSize(probe.FaceSize), 0f);
                if (!probe.HdrpProjection.IsValid)
                    remaining++;
            }
            if (remaining == 0)
                return;

            PrepareDraws(_opaqueLinearScratch);
            if (remaining != 0) PrepareDraws(_transparentScratch);

            void PrepareDraws(List<Scene3DShaderDraw> draws)
            {
                foreach (ref readonly var draw in CollectionsMarshal.AsSpan(draws))
                {
                    if (!draw.IsFallbackPbr || !GetFallbackMaterialByKey(draw.MaterialKey).IsLit)
                        continue;

                    var center = draw.HasProbeAnchor
                        ? draw.ProbeAnchorWorldUnity
                        : (draw.WorldBoundsExtentUnity != default || draw.WorldCenterUnity != default
                            ? draw.WorldCenterUnity : draw.WorldUnity.Translation);
                    ResolveReflectionProbes(in draw, center, true, out var first, out var second, out _);
                    Prepare(first);
                    Prepare(second);
                    if (remaining == 0) break;
                }
            }

            void Prepare(CompiledReflectionProbe? probe)
            {
                if (probe == null || probe.HdrpVisibleRender != _renderCallSeq || probe.HdrpProjection.IsValid)
                    return;
                probe.HdrpProjection = FilterHdrpProbe(probe, octahedral: true, token);
                remaining--;
            }
        }

        private static int HdrpProjectionSize(int faceSize) => checked(Math.Max(faceSize, 32) * (faceSize < 512 ? 4 : 2));

        private GpuTextureHandle FilterHdrpProbe(CompiledReflectionProbe probe, bool octahedral, CancellationToken token)
        {
            var key = (probe.Cubemap.Image, probe.HdrLinear.W != 0f, octahedral);
            if (_hdrpPrefilteredProbes.TryGetValue(key, out var cached))
            {
                return cached;
            }

            EnsureHdrpMultiProbeResources();
            int size = octahedral ? HdrpProjectionSize(probe.FaceSize) : HdrpProbeFaceSize;
            int faces = octahedral ? 1 : 6;
            // The HDRP reflection atlas stores positive RGB radiance without alpha.
            // Keep the full range of floating-point sources and the deferred cube array.
            var format = octahedral && !UrpRenderPipelineProvider.IsHdrTextureFormat(probe.SourceFormat)
                ? PreviewTextureFormat.R11G11B10Float : PreviewTextureFormat.Rgba16Float;
            var target = _device.CreateTexture(new PreviewTextureDesc(
                Width: size,
                Height: size,
                Format: format,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                Dimension: octahedral ? ShaderPreviewTextureDimension.Texture2D : ShaderPreviewTextureDimension.Cube,
                MipLevels: HdrpProbeMipCount,
                ArraySize: faces));

            try
            {
                // Unity reconstructs the specular mip chain from the original radiance.
                var cb = new HdrpProbeFilterCb();
                if (probe.HdrLinear.W != 0f)
                {
                    var decode = UrpRenderPipelineProvider.ComputeSpecCubeHdrParams(probe.SourceFormat, isHdrProbe: true);
                    cb.DecodeScale = decode.X;
                    cb.DecodeExponent = decode.Y;
                    cb.DecodeAlphaScale = decode.W;
                }
                for (int mip = 0; mip < HdrpProbeMipCount; mip++)
                {
                    int mipSize = size >> mip;
                    cb.SampleCount = (uint)HdrpProbeSamples[mip];
                    if (octahedral)
                    {
                        int padding = Math.Max(HdrpProbePadding, 2 << mip);
                        cb.ProjectionScale = 1f + (float)padding / (size - HdrpProbePadding);
                    }
                    for (int face = 0; face < faces; face++)
                    {
                        token.ThrowIfCancellationRequested();
                        cb.FaceIndex = (uint)face;
                        _device.UpdateBuffer<HdrpProbeFilterCb>(_hdrpProbeFilterCb, [cb]);
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: target,
                            DepthTarget: default,
                            Pipeline: _hdrpProbeFilterPipeline,
                            ViewportX: 0,
                            ViewportY: 0,
                            ViewportWidth: mipSize,
                            ViewportHeight: mipSize,
                            RenderTargetArraySlice: face,
                            RenderTargetMipSlice: mip));
                        _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpProbeFilterCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, _hdrpProbeKernels[mip]);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, probe.Cubemap.Image);
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                        _device.DrawVertices(3);
                    }
                }
                _device.ClearBindings();
                _hdrpPrefilteredProbes.Add(key, target);
                if (!octahedral)
                {
                    _hdrpFilteredCubeMips[target.Id] = HdrpProbeMipCount;
                }
                return target;
            }
            catch
            {
                _device.ClearBindings();
                ReleaseTexture(target);
                throw;
            }
        }

        internal static void BuildHdrpProbeKernel(int mip, Span<Vec4> samples)
        {
            samples.Clear();
            if (mip == 0)
            {
                samples[0] = new Vec4(0f, 0f, 1f, 1f);
                return;
            }

            // Invert the HDRP roughness-to-LOD curve, then integrate the visible GGX lobe.
            float lod = mip / (float)(HdrpProbeMipCount - 1);
            float p = (1.7f - MathF.Sqrt(2.89f - 2.8f * lod)) / 1.4f;
            float a2 = p * p * p * p;
            int count = HdrpProbeSamples[mip];
            int sequenceLength = (int)MathF.Floor((count - 0.5f) * (1f + a2)) + 1;
            float weightSum = 0f;
            for (int i = 0; i < count; i++)
            {
                float u = (i + 0.5f) / sequenceLength;
                float nh2 = (1f - u) / (1f + (a2 - 1f) * u);
                float nl = 2f * nh2 - 1f;
                float radius = MathF.Sqrt(MathF.Max(0f, 1f - nl * nl));
                var (sin, cos) = MathF.SinCos(MathF.Tau * (i * 0.61803398875f % 1f));
                float weight = nl / (nl + MathF.Sqrt(nl * nl * (1f - a2) + a2));
                samples[i] = new Vec4(radius * cos, radius * sin, nl, weight);
                weightSum += weight;
            }
            for (int i = 0; i < count; i++)
                samples[i].W /= weightSum;
        }

        private void ClearHdrpPrefilteredProbes()
        {
            foreach (var tex in _hdrpPrefilteredProbes.Values)
            {
                ReleaseTexture(tex);
            }
            _hdrpPrefilteredProbes.Clear();
            _hdrpFilteredCubeMips.Clear();
            Array.Clear(_hdrpProbeSlotSource);
            Array.Clear(_hdrpProbeSlotLastFrame);
        }
    }
}
