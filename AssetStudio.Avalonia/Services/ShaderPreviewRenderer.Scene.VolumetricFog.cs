#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private (int Width, int Height, int Depth) _fogGrid;
        private int VolumetricFogGridW => _fogGrid.Width;
        private int VolumetricFogGridH => _fogGrid.Height;
        private int VolumetricFogGridD => _fogGrid.Depth;

        private GpuTextureHandle _fogDensityA;
        private GpuTextureHandle _fogDensityB;
        private GpuBufferHandle _fogDensityCb;
        private GpuComputePipelineHandle _fogDensityPipeline;
        private readonly List<(int Index, Scene3DLocalVolumetricFogInfo Volume, GpuTextureHandle Mask, GpuSamplerHandle Sampler)> _fogContributors = new();
        private bool _fogNeedsDensityPass;

        [StructLayout(LayoutKind.Sequential)]
        private struct VolumetricFogPassCb
        {
            public const int Slot = 0;
            public Mat4 InvViewProj;
            public Mat4 ShadowMatrix;
            public Mat4 PrevViewProj;
            public Vec4 CameraPosAndNear;
            public Vec4 Params0;
            public Vec4 Params1;
            public Vec4 AlbedoAndMaxDist;
            public Vec4 MainLightDirAndShadow;
            public Vec4 MainLightColorAndExposure;
            public Vec4 AmbientColor;
            public Vec4 GridDims;
            public Vec4 ScreenAndOrtho;
            public Vec4 CountsAndFlags;
            public Vec4 PrevCameraPosAndFar;
            public Vec4 PrevMediumAndDistrib;
            public Vec4 ScreenExtra;
            public Vec4 PrevCamForward;
            public Vec4 AnalyticFogColorAndMode;
            public Vec4 AnalyticFogMipAndMaxMip;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VolumetricLightGpu
        {
            public Vec4 PositionAndRange;
            public Vec4 ColorAndShadow;
            public Vec4 SpotDirAndType;
            public Vec4 SpotParams;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VolumetricVolumeGpu
        {
            public Vec4 Row0;
            public Vec4 Row1;
            public Vec4 Row2;
            public Vec4 HalfExtentsAndExtinction;
            public Vec4 AlbedoAndAnisotropy;
            public Vec4 PositiveFadeAndInvert;
            public Vec4 NegativeFadeAndBlend;
            public Vec4 DistanceFadeAndFlags;
        }

        private GpuTextureHandle _volumetricFogFroxel3D;
        private GpuTextureHandle _volumetricFogFroxelHistory3D;
        private GpuTextureHandle _volumetricFogBlack3D;
        private GpuComputePipelineHandle _volumetricFogInjectPipeline;
        private GpuComputePipelineHandle _hdrpFogInjectPipeline;
        private GpuBufferHandle _hdrpFogCascades;
        private GpuGraphicsPipelineHandle _volumetricFogApplyPipeline;
        private GpuGraphicsPipelineHandle _volumetricFogRaymarchPipeline;
        private GpuBufferHandle _volumetricFogCb;
        private GpuBufferHandle _volumetricLocalLightsBuffer;
        private int _volumetricLocalLightsCapacity;
        private GpuBufferHandle _volumetricLocalLightsFallback;
        private GpuBufferHandle _volumetricLocalVolumesBuffer;
        private int _volumetricLocalVolumesCapacity;
        private GpuBufferHandle _volumetricLocalVolumesFallback;
        private readonly List<VolumetricLightGpu> _volumetricLightGpuScratch = new();
        private readonly List<VolumetricVolumeGpu> _volumetricVolumeGpuScratch = new();
        private IReadOnlyList<Scene3DLocalVolumetricFogInfo>? _localVolumetricFogsOverride;
        private VolumetricFogPassCb _lastVolumetricFogCb;
        private GpuBufferHandle _lastVolumetricLocalLightsBuf;
        private GpuBufferHandle _lastVolumetricLocalVolumesBuf;
        private GpuTextureHandle _lastVolumetricShadowTex;
        private bool _volumetricFogHasWrittenCurrent;
        private bool _volumetricFogHasPrevMedium;
        private Vec3 _volumetricFogPrevEye;
        private Vec3 _volumetricFogPrevForward = Vec3.UnitZ;
        private Mat4 _volumetricFogPrevViewProj = Mat4.Identity;
        private float _volumetricFogPrevNear;
        private float _volumetricFogPrevDepthExtent;
        private float _volumetricFogPrevSliceUniformity;
        private bool _volumetricFogPrevIsHdrp;
        private float _volumetricFogPrevBaseExt;
        private float _volumetricFogPrevBaseHeight;
        private float _volumetricFogPrevHeightFalloff;
        private float _volumetricFogPrevAnisotropy;
        private Vec3 _volumetricFogPrevAlbedo;
        private float _volumetricFogPrevMaxFogDist;
        private Vec3 _volumetricFogPrevLightDir;
        private Vec3 _volumetricFogPrevLightColor;
        private Vec3 _volumetricFogPrevAmbient;
        private float _volumetricFogPrevExposureScale = 1f;
        private int _volumetricFogPrevLocalLightCount;
        private int _volumetricFogPrevLocalVolumeCount;
        private ulong _volumetricFogPrevLocalVolumeHash;
        private bool _volumetricFogComputeInitialized;
        private bool _volumetricFogRaymarchInitialized;

        internal GpuTextureHandle VolumetricFogFroxelTexture => _volumetricFogFroxel3D;
        internal int LastVolumetricLocalVolumeCount { get; private set; }

        internal void SetLocalVolumetricFogs(IReadOnlyList<Scene3DLocalVolumetricFogInfo>? volumes)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _localVolumetricFogsOverride = volumes;
        }

        private void EnsureVolumetricFogBlack3D()
        {
            if (_volumetricFogBlack3D.IsValid)
            {
                return;
            }
            ReadOnlySpan<byte> zero = [0, 0, 0, 0, 0, 0, 0, 0];
            var sub = new PreviewTextureSubresource(Offset: 0, Length: 8, RowPitch: 8, SlicePitch: 8);
            _volumetricFogBlack3D = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: 1),
                zero,
                [sub]);
            _device.TagTextureCategory(_volumetricFogBlack3D, GpuMemoryCategory.ComputeResources);
        }

        private GpuTextureHandle CreateVolumetricFroxelTexture()
        {
            var tex = _device.CreateTexture(new PreviewTextureDesc(
                Width: VolumetricFogGridW,
                Height: VolumetricFogGridH,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.CopyDestination,
                MipLevels: 1,
                ArraySize: 1,
                Dimension: ShaderPreviewTextureDimension.Texture3D,
                Depth: VolumetricFogGridD));
            _device.TagTextureCategory(tex, GpuMemoryCategory.ComputeResources);
            return tex;
        }

        private void EnsureVolumetricFogResources(bool useCompute, bool hdrp)
        {
            EnsureFullscreenPostPipelines();
            if (!_volumetricFogCb.IsValid)
            {
                _volumetricFogCb = _device.CreateBuffer<VolumetricFogPassCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_volumetricFogCb, GpuMemoryCategory.ConstantBuffers);
            }

            if (useCompute)
            {
                if (hdrp && !_hdrpFogInjectPipeline.IsValid)
                    _hdrpFogInjectPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(HdrpDeferredLighting.VolumetricFog.Value));
                if (!hdrp && !_volumetricFogInjectPipeline.IsValid)
                    _volumetricFogInjectPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                        SceneRendererBuiltinShaders.CreateComputeKernel("SceneVolumetricFogInject",
                            ReadSceneShaderBytecode("SceneVolumetricFogInject.dxbc"), 8, 8, 1)));
                if (!_volumetricFogFroxel3D.IsValid)
                {
                    _volumetricFogFroxel3D = CreateVolumetricFroxelTexture();
                    _volumetricFogHasWrittenCurrent = false;
                    _volumetricFogHasPrevMedium = false;
                    _volumetricFroxelHistoryValid = false;
                }
                if (!_volumetricFogFroxelHistory3D.IsValid)
                {
                    _volumetricFogFroxelHistory3D = CreateVolumetricFroxelTexture();
                    _volumetricFogHasWrittenCurrent = false;
                    _volumetricFogHasPrevMedium = false;
                    _volumetricFroxelHistoryValid = false;
                }
                EnsureVolumetricFogBlack3D();
                if (_volumetricFogComputeInitialized)
                {
                    return;
                }
                _volumetricFogApplyPipeline = CreateFullscreenEffectPipeline(ReadSceneShaderBytecode("SceneVolumetricFogApply.dxbc"));
                _volumetricFogComputeInitialized = true;
            }
            else
            {
                if (_volumetricFogRaymarchInitialized)
                {
                    return;
                }
                _volumetricFogRaymarchPipeline = CreateFullscreenEffectPipeline(ReadSceneShaderBytecode("SceneVolumetricFogRaymarch.dxbc"));
                _volumetricFogRaymarchInitialized = true;
            }
        }

        private GpuBufferHandle UploadVolumetricLocalLights(ReadOnlySpan<VolumetricLocalLightSample> localLights)
        {
            if (localLights.Length == 0)
            {
                if (!_volumetricLocalLightsFallback.IsValid)
                {
                    _volumetricLocalLightsFallback = _device.CreateBuffer<VolumetricLightGpu>(
                        [default], PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
                    _device.TagBufferCategory(_volumetricLocalLightsFallback, GpuMemoryCategory.StorageBuffers);
                }
                return _volumetricLocalLightsFallback;
            }

            _volumetricLightGpuScratch.Clear();
            for (int i = 0; i < localLights.Length; i++)
            {
                ref readonly var light = ref localLights[i];
                _volumetricLightGpuScratch.Add(new VolumetricLightGpu
                {
                    PositionAndRange = new Vec4(light.PositionWorld, MathF.Max(0f, light.Range)),
                    ColorAndShadow = new Vec4(Vec3.Max(light.ColorLinear, Vec3.Zero), Math.Clamp(light.ShadowAttenuation, 0f, 1f)),
                    SpotDirAndType = new Vec4(light.SpotDirection, light.SpotOuterCos),
                    SpotParams = new Vec4(light.SpotInnerCos, light.IsSpot ? 1f : 0f, 1f, 0f)
                });
            }

            var span = CollectionsMarshal.AsSpan(_volumetricLightGpuScratch);
            if (!_volumetricLocalLightsBuffer.IsValid || _volumetricLocalLightsCapacity < span.Length)
            {
                ReleaseBuffer(_volumetricLocalLightsBuffer);
                _volumetricLocalLightsCapacity = span.Length;
                _volumetricLocalLightsBuffer = _device.CreateBuffer<VolumetricLightGpu>(
                    span, PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
                _device.TagBufferCategory(_volumetricLocalLightsBuffer, GpuMemoryCategory.StorageBuffers);
            }
            else
            {
                _device.UpdateBuffer<VolumetricLightGpu>(_volumetricLocalLightsBuffer, span);
            }
            return _volumetricLocalLightsBuffer;
        }

        private GpuBufferHandle UploadVolumetricLocalVolumes(SceneFrameContext frameCtx, out int volumeCount)
        {
            var volumes = _localVolumetricFogsOverride ?? frameCtx.SceneLighting?.Environment?.LocalVolumetricFogs;
            _volumetricVolumeGpuScratch.Clear();
            _fogContributors.Clear();
            _fogNeedsDensityPass = false;
            if (volumes is { Count: > 0 })
            {
                for (int i = 0; i < volumes.Count; i++)
                {
                    var vol = volumes[i];
                    if (vol == null || !vol.IsEnabled)
                    {
                        continue;
                    }
                    if (!float.IsFinite(vol.MeanFreePath) || vol.MeanFreePath <= 0f)
                    {
                        continue;
                    }
                    var size = Vec3.Abs(vol.Size);
                    if (size.X <= 0f || size.Y <= 0f || size.Z <= 0f)
                    {
                        continue;
                    }

                    GpuTextureHandle mask = default;
                    GpuSamplerHandle sampler = default;
                    if (vol.TextureMask.IsValid)
                    {
                        if (!TryGetPostFxTexture(vol.TextureMask, false, "local volumetric fog", out var entry, volumeMask: true))
                            continue;
                        mask = entry.Gpu.Image;
                        sampler = entry.Gpu.Sampler;
                    }
                    _fogNeedsDensityPass |= frameCtx.IsHdrpScene && (mask.IsValid || vol.BlendingMode != 1);
                    _fogContributors.Add((i, vol, mask, sampler));
                }
                _fogContributors.Sort(static (a, b) =>
                {
                    int order = a.Volume.Priority.CompareTo(b.Volume.Priority);
                    return order != 0 ? order : a.Index.CompareTo(b.Index);
                });
                foreach (var (_, vol, _, _) in _fogContributors)
                {
                    var size = Vec3.Abs(vol.Size);
                    var q = vol.WorldRotationUnity.LengthSquared() > 1e-8f
                        ? Quat.Normalize(vol.WorldRotationUnity)
                        : Quat.Identity;
                    var invRot = Mat4.CreateFromQuaternion(Quat.Inverse(q));
                    var axis0 = new Vec3(invRot.M11, invRot.M21, invRot.M31);
                    var axis1 = new Vec3(invRot.M12, invRot.M22, invRot.M32);
                    var axis2 = new Vec3(invRot.M13, invRot.M23, invRot.M33);
                    var pos = vol.WorldPositionUnity;

                    _volumetricVolumeGpuScratch.Add(new VolumetricVolumeGpu
                    {
                        Row0 = new Vec4(axis0, -Vec3.Dot(pos, axis0)),
                        Row1 = new Vec4(axis1, -Vec3.Dot(pos, axis1)),
                        Row2 = new Vec4(axis2, -Vec3.Dot(pos, axis2)),
                        HalfExtentsAndExtinction = new Vec4(size * 0.5f, 1f / vol.MeanFreePath),
                        AlbedoAndAnisotropy = new Vec4(
                            Vec3.Max(vol.AlbedoLinear, Vec3.Zero),
                            float.IsFinite(vol.Anisotropy) ? Math.Clamp(vol.Anisotropy, -0.98f, 0.98f) : 0f),
                        PositiveFadeAndInvert = new Vec4(
                            Vec3.Clamp(vol.PositiveFade, Vec3.Zero, Vec3.One),
                            vol.InvertFade ? 1f : 0f),
                        NegativeFadeAndBlend = new Vec4(
                            Vec3.Clamp(vol.NegativeFade, Vec3.Zero, Vec3.One),
                            float.IsFinite(vol.BlendDistance) ? MathF.Max(0f, vol.BlendDistance) : 0f),
                        DistanceFadeAndFlags = new Vec4(
                            float.IsFinite(vol.DistanceFadeStart) ? vol.DistanceFadeStart : 10000f,
                            float.IsFinite(vol.DistanceFadeEnd) ? vol.DistanceFadeEnd : 10000f,
                            vol.FalloffMode == 1 ? 2f : 1f,
                            vol.BlendingMode)
                    });
                }
            }

            volumeCount = _volumetricVolumeGpuScratch.Count;
            LastVolumetricLocalVolumeCount = volumeCount;
            if (volumeCount == 0)
            {
                if (!_volumetricLocalVolumesFallback.IsValid)
                {
                    _volumetricLocalVolumesFallback = _device.CreateBuffer<VolumetricVolumeGpu>(
                        [default], PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
                    _device.TagBufferCategory(_volumetricLocalVolumesFallback, GpuMemoryCategory.StorageBuffers);
                }
                return _volumetricLocalVolumesFallback;
            }

            var span = CollectionsMarshal.AsSpan(_volumetricVolumeGpuScratch);
            if (!_volumetricLocalVolumesBuffer.IsValid || _volumetricLocalVolumesCapacity < span.Length)
            {
                ReleaseBuffer(_volumetricLocalVolumesBuffer);
                _volumetricLocalVolumesCapacity = span.Length;
                _volumetricLocalVolumesBuffer = _device.CreateBuffer<VolumetricVolumeGpu>(
                    span, PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
                _device.TagBufferCategory(_volumetricLocalVolumesBuffer, GpuMemoryCategory.StorageBuffers);
            }
            else
            {
                _device.UpdateBuffer<VolumetricVolumeGpu>(_volumetricLocalVolumesBuffer, span);
            }
            return _volumetricLocalVolumesBuffer;
        }

        private void ReleaseFogDensityTargets()
        {
            ReleaseTexture(_fogDensityA);
            ReleaseTexture(_fogDensityB);
            _fogDensityA = _fogDensityB = default;
        }

        private void SetVolumetricFogGrid(SceneFrameContext frame)
        {
            var grid = frame.HasHdrpVolumeState
                ? frame.HdrpVolumeState.Fog.GridSize(frame.Width, frame.Height)
                : (Width: Math.Max(1, (int)MathF.Round(frame.Width / 8f)),
                    Height: Math.Max(1, (int)MathF.Round(frame.Height / 8f)), Depth: 64);
            if (_fogGrid == grid)
                return;

            ReleaseTexture(_volumetricFogFroxel3D);
            ReleaseTexture(_volumetricFogFroxelHistory3D);
            _volumetricFogFroxel3D = _volumetricFogFroxelHistory3D = default;
            ReleaseFogDensityTargets();
            _volumetricFogHasWrittenCurrent = _volumetricFogHasPrevMedium = _volumetricFroxelHistoryValid = false;
            _fogGrid = grid;
        }

        private GpuTextureHandle RenderLocalFogDensity(float time, GpuBufferHandle localVolumes)
        {
            if (!_fogNeedsDensityPass)
                return _volumetricFogBlack3D;

            if (!_fogDensityPipeline.IsValid)
                _fogDensityPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                    SceneRendererBuiltinShaders.CreateComputeKernel("SceneVolumetricFogDensity",
                        ReadSceneShaderBytecode("SceneVolumetricFogDensity.dxbc"), 8, 8, 1)));
            if (!_fogDensityCb.IsValid)
            {
                _fogDensityCb = _device.CreateBuffer<Vec4>([default, default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_fogDensityCb, GpuMemoryCategory.ConstantBuffers);
            }
            if (!_fogDensityA.IsValid)
                _fogDensityA = CreateVolumetricFroxelTexture();
            if (_fogContributors.Count > 1 && !_fogDensityB.IsValid)
                _fogDensityB = CreateVolumetricFroxelTexture();

            // One mask per dispatch keeps the authored dimensions and ordering without a fixed texture array.
            Span<Vec4> data = stackalloc Vec4[2];
            var previous = _volumetricFogBlack3D;
            for (int i = 0; i < _fogContributors.Count; i++)
            {
                var (_, volume, mask, sampler) = _fogContributors[i];
                data[0] = new Vec4(volume.TextureTiling, i);
                data[1] = new Vec4(-volume.TextureScrollingSpeed * time, mask.IsValid ? 1f : 0f);
                var output = (i & 1) == 0 ? _fogDensityA : _fogDensityB;
                _device.UpdateBuffer<Vec4>(_fogDensityCb, data);
                _device.BindComputePipeline(_fogDensityPipeline);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, _volumetricFogCb);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 1, _fogDensityCb);
                _device.SetTexture(ShaderPreviewProgramKind.Compute, 0, previous);
                _device.SetTexture(ShaderPreviewProgramKind.Compute, 1, mask.IsValid ? mask : _volumetricFogBlack3D);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 3, localVolumes);
                _device.SetSampler(ShaderPreviewProgramKind.Compute, 0, mask.IsValid ? sampler : _fallbackLinearClampSampler);
                _device.SetComputeOutput(0, output);
                _device.Dispatch((uint)((VolumetricFogGridW + 7) >> 3), (uint)((VolumetricFogGridH + 7) >> 3), 1u);
                _device.SetComputeOutput(0, default(GpuTextureHandle));
                _device.ClearBindings();
                previous = output;
            }
            return previous;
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

        internal static Vec3 VolumetricDirectionalRadiance(Scene3DEffectiveLighting? lighting)
        {
            if (lighting is not { UsingSceneLights: true, MainLightInfo: { Kind: LightType.Directional, IsRealtimeContributor: true } sun })
                return Vec3.Zero;
            if (!float.IsFinite(sun.ColorRgb.X) || !float.IsFinite(sun.ColorRgb.Y) || !float.IsFinite(sun.ColorRgb.Z))
                return Vec3.Zero;

            return sun.EffectiveColorLinear * sun.Intensity;
        }

        private void RenderVolumetricFogPass(SceneFrameContext frameCtx, bool skipApply = false)
        {
            var vf = frameCtx.AdvancedPostFx.VolumetricFog;
            if (!vf.IsActive || !frameCtx.Options.EnableVolumetricFog)
            {
                _volumetricFroxelHistoryValid = false;
                _volumetricFogHasWrittenCurrent = false;
                _volumetricFogHasPrevMedium = false;
                return;
            }

            bool useCompute = _device.Capabilities.SupportsCompute;
            if (frameCtx.IsHdrpScene && !useCompute)
                throw new NotSupportedException("HDRP volumetric fog requires compute shaders.");
            SetVolumetricFogGrid(frameCtx);
            EnsureVolumetricFogResources(useCompute, frameCtx.IsHdrpScene);

            if (useCompute && _volumetricFogHasWrittenCurrent)
            {
                (_volumetricFogFroxel3D, _volumetricFogFroxelHistory3D) =
                    (_volumetricFogFroxelHistory3D, _volumetricFogFroxel3D);
            }

            var camState = _motionTracker.ActiveCamera;
            bool historyValid = useCompute
                && _volumetricFogHasWrittenCurrent
                && _volumetricFogHasPrevMedium
                && _volumetricFroxelHistoryValid
                && !camState.WasCutThisFrame
                && _volumetricFogFroxelHistory3D.IsValid;
            LastVolumetricUsedTemporalHistory = historyValid;

            ReadOnlySpan<VolumetricLocalLightSample> localLights =
                frameCtx.HasHdrpVolumeState && frameCtx.HdrpVolumeState.Fog.DirectionalLightsOnly
                    ? [] : CollectVolumetricLocalLights(frameCtx);
            LastVolumetricLocalLightCount = localLights.Length;
            var localLightsBuf = UploadVolumetricLocalLights(localLights);
            var localVolumesBuf = UploadVolumetricLocalVolumes(frameCtx, out int localVolumeCount);
            _lastVolumetricLocalLightsBuf = localLightsBuf;
            _lastVolumetricLocalVolumesBuf = localVolumesBuf;

            bool reversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float baseExt = 1f / vf.MeanFreePath;
            float heightSpan = MathF.Max(vf.MaximumHeight - vf.BaseHeight, 0.01f);
            float heightFalloffExp = (frameCtx.IsHdrpScene ? MathF.Log(1000f) : 4.0f) / heightSpan;
            float nearD = MathF.Max(frameCtx.Near, 1e-4f);
            float depthExtent = MathF.Max(nearD, vf.DepthExtent + (frameCtx.IsHdrpScene ? nearD : 0f));
            float anisotropy = float.IsFinite(vf.Anisotropy) ? Math.Clamp(vf.Anisotropy, -0.98f, 0.98f) : 0f;
            float sliceUniformity = float.IsFinite(vf.SliceDistributionUniformity) ? Math.Clamp(vf.SliceDistributionUniformity, 0f, 1f) : 0.75f;
            float probeDimmer = float.IsFinite(vf.GlobalLightProbeDimmer) ? MathF.Max(0f, vf.GlobalLightProbeDimmer) : 1f;
            float maxFogDist = float.IsFinite(vf.MaxFogDistance) ? MathF.Max(0f, vf.MaxFogDistance) : 0f;
            float exposureScale = frameCtx.IsHdrpScene
                ? (frameCtx.HdrpAutoExposureActive ? -1f : frameCtx.HdrpExposureMultiplier)
                : 1f;
            bool hasUrpShadow = !frameCtx.IsHdrpScene && frameCtx.ShadowActive && _shadowMap.IsValid;
            bool hasHdrpShadow = frameCtx.IsHdrpScene && frameCtx.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid;
            bool hasShadow = hasUrpShadow || hasHdrpShadow;

            // Directional scattering uses unit-mean phase in HLSL; local candela lights apply 1 / (4*PI) in HLSL.
            var light = VolumetricDirectionalRadiance(frameCtx.SceneLighting);
            var ambient = frameCtx.IsHdrpScene && !frameCtx.HasHdrpSky ? Vec3.Zero : frameCtx.AmbientEquatorLinear;
            bool hdrpFarFog = frameCtx.IsHdrpScene && frameCtx.HdrpFog.Enabled;
            var hdrpFog = frameCtx.HdrpFog;
            var clampedAlbedo = Vec3.Max(vf.AlbedoLinear, Vec3.Zero);
            var clampedLight = Vec3.Max(light, Vec3.Zero);
            var clampedAmbient = Vec3.Max(ambient, Vec3.Zero);
            ulong localVolumeHash = ComputeVolumetricVolumeSignature(localVolumeCount);
            float currEffectiveExposure = frameCtx.IsHdrpScene ? frameCtx.HdrpExposureMultiplier : 1f;
            bool mediumOrLightingChanged = !_volumetricFogHasPrevMedium
                || _volumetricFogPrevIsHdrp != frameCtx.IsHdrpScene
                || MathF.Abs(_volumetricFogPrevBaseExt - baseExt) > 1e-5f * MathF.Max(1f, baseExt)
                || MathF.Abs(_volumetricFogPrevBaseHeight - vf.BaseHeight) > 1e-4f * MathF.Max(1f, MathF.Abs(vf.BaseHeight))
                || MathF.Abs(_volumetricFogPrevHeightFalloff - heightFalloffExp) > 1e-5f * MathF.Max(1f, heightFalloffExp)
                || MathF.Abs(_volumetricFogPrevAnisotropy - anisotropy) > 1e-4f
                || Vec3.DistanceSquared(_volumetricFogPrevAlbedo, clampedAlbedo) > 1e-6f
                || MathF.Abs(_volumetricFogPrevMaxFogDist - maxFogDist) > 1e-4f * MathF.Max(1f, maxFogDist)
                || Vec3.DistanceSquared(_volumetricFogPrevLightDir, frameCtx.MainLightDirLH) > 1e-6f
                || Vec3.DistanceSquared(_volumetricFogPrevLightColor, clampedLight) > 1e-5f * MathF.Max(1f, clampedLight.LengthSquared())
                || Vec3.DistanceSquared(_volumetricFogPrevAmbient, clampedAmbient) > 1e-5f * MathF.Max(1f, clampedAmbient.LengthSquared())
                || _volumetricFogPrevLocalLightCount != localLights.Length
                || _volumetricFogPrevLocalVolumeCount != localVolumeCount
                || _volumetricFogPrevLocalVolumeHash != localVolumeHash;
            if (mediumOrLightingChanged)
            {
                historyValid = false;
                LastVolumetricUsedTemporalHistory = false;
            }

            float prevToCurrExposureRatio = historyValid
                && float.IsFinite(_volumetricFogPrevExposureScale) && _volumetricFogPrevExposureScale > 0f
                && float.IsFinite(currEffectiveExposure) && currEffectiveExposure > 0f
                ? (currEffectiveExposure / _volumetricFogPrevExposureScale)
                : 1f;
            float fogMotion = historyValid ? ComputeFogCameraMotionFraction(frameCtx) : 0f;
            float historyBlendWeight = historyValid
                ? Math.Clamp(MathF.Max(0f, 1f - MathF.Max(frameCtx.DeltaTime, 0f)) * MathF.Exp(-fogMotion), 0f, 1f)
                : 0f;

            var cb = new VolumetricFogPassCb
            {
                InvViewProj = frameCtx.InvViewProj,
                ShadowMatrix = hasUrpShadow ? frameCtx.WorldToShadow0 : Mat4.Identity,
                PrevViewProj = historyValid ? _volumetricFogPrevViewProj : frameCtx.UnjitteredViewProj,
                CameraPosAndNear = new Vec4(frameCtx.Eye, nearD),
                Params0 = new Vec4(baseExt, vf.BaseHeight, heightFalloffExp, depthExtent),
                Params1 = new Vec4(
                    anisotropy,
                    sliceUniformity,
                    probeDimmer,
                    hasHdrpShadow ? frameCtx.HdrpCascadeShadowCount : hasShadow ? 1f : 0f),
                AlbedoAndMaxDist = new Vec4(clampedAlbedo, maxFogDist),
                MainLightDirAndShadow = new Vec4(frameCtx.MainLightDirLH, frameCtx.MainLightShadowStrength),
                MainLightColorAndExposure = new Vec4(clampedLight, exposureScale),
                AmbientColor = new Vec4(clampedAmbient, historyBlendWeight),
                GridDims = new Vec4(VolumetricFogGridW, VolumetricFogGridH, VolumetricFogGridD, 1f / VolumetricFogGridD),
                ScreenAndOrtho = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, isOrtho ? 1f : 0f),
                CountsAndFlags = new Vec4(localLights.Length, localVolumeCount, reversedZ ? 1f : 0f, historyValid ? 1f : 0f),
                PrevCameraPosAndFar = new Vec4(historyValid ? _volumetricFogPrevEye : frameCtx.Eye, frameCtx.Far),
                PrevMediumAndDistrib = new Vec4(
                    historyValid ? _volumetricFogPrevNear : nearD,
                    historyValid ? _volumetricFogPrevDepthExtent : depthExtent,
                    historyValid ? _volumetricFogPrevSliceUniformity : sliceUniformity,
                    0f),
                ScreenExtra = new Vec4(1f / Math.Max(1, frameCtx.Height), hasShadow ? 1f : 0f, VolumetricFogGridD, _fogNeedsDensityPass ? 1f : 0f),
                PrevCamForward = new Vec4(historyValid ? _volumetricFogPrevForward : Vec3.UnitZ, prevToCurrExposureRatio),
                AnalyticFogColorAndMode = hdrpFarFog
                    ? new Vec4(
                        hdrpFog.FogColor.X * clampedAlbedo.X,
                        hdrpFog.FogColor.Y * clampedAlbedo.Y,
                        hdrpFog.FogColor.Z * clampedAlbedo.Z,
                        hdrpFog.ColorMode == 1 ? 2f : 1f)
                    : default,
                AnalyticFogMipAndMaxMip = hdrpFarFog
                    ? new Vec4(hdrpFog.MipFogParameters.X, hdrpFog.MipFogParameters.Y, hdrpFog.MipFogParameters.Z, SkyboxCubemapMips - 1)
                    : default
            };
            _lastVolumetricFogCb = cb;
            _device.UpdateBuffer<VolumetricFogPassCb>(_volumetricFogCb, [cb]);

            var nearCenter = Vec4.Transform(new Vec4(0f, 0f, reversedZ ? 1f : 0f, 1f), frameCtx.InvViewProj);
            var farCenter = Vec4.Transform(new Vec4(0f, 0f, reversedZ ? 0.0001f : 0.9999f, 1f), frameCtx.InvViewProj);
            var camFwd = Vec3.UnitZ;
            if (float.IsFinite(nearCenter.W) && MathF.Abs(nearCenter.W) > 1e-6f
                && float.IsFinite(farCenter.W) && MathF.Abs(farCenter.W) > 1e-6f)
            {
                var diff = (new Vec3(farCenter.X, farCenter.Y, farCenter.Z) / farCenter.W)
                    - (new Vec3(nearCenter.X, nearCenter.Y, nearCenter.Z) / nearCenter.W);
                float dLenSq = diff.LengthSquared();
                if (float.IsFinite(dLenSq) && dLenSq > 1e-10f)
                    camFwd = diff / MathF.Sqrt(dLenSq);
            }

            _device.ClearBindings();
            CopyTargetToOpaqueCopy();

            if (useCompute)
            {
                var shadowTex = hasUrpShadow
                    ? _shadowMap
                    : (hasHdrpShadow ? _hdrpCascadeShadowAtlas : EnsureHdrpBlack2D());
                var expTex = _hdrpExposureTexture.IsValid ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();
                var historyTex = historyValid ? _volumetricFogFroxelHistory3D : _volumetricFogBlack3D;

                var density = RenderLocalFogDensity(frameCtx.Time, localVolumesBuf);
                _device.BindComputePipeline(frameCtx.IsHdrpScene ? _hdrpFogInjectPipeline : _volumetricFogInjectPipeline);
                if (frameCtx.IsHdrpScene)
                    BindHdrpFogCascades(frameCtx, hasHdrpShadow);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, VolumetricFogPassCb.Slot, _volumetricFogCb);
                _device.SetTexture(ShaderPreviewProgramKind.Compute, 0, shadowTex);
                _device.SetTexture(ShaderPreviewProgramKind.Compute, 1, expTex);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, localLightsBuf);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 3, localVolumesBuf);
                _device.SetTexture(ShaderPreviewProgramKind.Compute, 4, historyTex);
                if (frameCtx.IsHdrpScene)
                    _device.SetTexture(ShaderPreviewProgramKind.Compute, 5, density);
                _device.SetSampler(ShaderPreviewProgramKind.Compute, 0, _depthCopy.Sampler);
                _device.SetSampler(ShaderPreviewProgramKind.Compute, 1, _fallbackLinearClampSampler);
                _device.SetComputeOutput(0, _volumetricFogFroxel3D);
                _device.Dispatch((uint)((VolumetricFogGridW + 7) >> 3), (uint)((VolumetricFogGridH + 7) >> 3), 1u);
                _device.SetComputeOutput(0, default(GpuTextureHandle));
                _device.ClearBindings();

                _volumetricFogHasWrittenCurrent = true;
                _volumetricFroxelHistoryValid = true;
                _volumetricFogHasPrevMedium = true;
                _volumetricFogPrevEye = frameCtx.Eye;
                _volumetricFogPrevForward = camFwd;
                _volumetricFogPrevViewProj = frameCtx.UnjitteredViewProj;
                _volumetricFogPrevNear = nearD;
                _volumetricFogPrevDepthExtent = depthExtent;
                _volumetricFogPrevSliceUniformity = sliceUniformity;
                _volumetricFogPrevIsHdrp = frameCtx.IsHdrpScene;
                _volumetricFogPrevBaseExt = baseExt;
                _volumetricFogPrevBaseHeight = vf.BaseHeight;
                _volumetricFogPrevHeightFalloff = heightFalloffExp;
                _volumetricFogPrevAnisotropy = anisotropy;
                _volumetricFogPrevAlbedo = clampedAlbedo;
                _volumetricFogPrevMaxFogDist = maxFogDist;
                _volumetricFogPrevLightDir = frameCtx.MainLightDirLH;
                _volumetricFogPrevLightColor = clampedLight;
                _volumetricFogPrevAmbient = clampedAmbient;
                _volumetricFogPrevExposureScale = currEffectiveExposure;
                _volumetricFogPrevLocalLightCount = localLights.Length;
                _volumetricFogPrevLocalVolumeCount = localVolumeCount;
                _volumetricFogPrevLocalVolumeHash = localVolumeHash;

                _lastVolumetricShadowTex = shadowTex;
                LastFrameVolumetricFogUsedCompute = true;
                LastFrameVolumetricFogActive = true;

                if (!skipApply)
                {
                    var applySkyCube = frameCtx.HdrpSkyCube.IsValid ? frameCtx.HdrpSkyCube : EnsureHdrpBlackCube();
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: _target,
                        DepthTarget: default,
                        Pipeline: _volumetricFogApplyPipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: frameCtx.Width,
                        ViewportHeight: frameCtx.Height));
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, VolumetricFogPassCb.Slot, _volumetricFogCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _volumetricFogFroxel3D);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, expTex);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, applySkyCube);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, EnsureLinearClampSampler());
                    _device.DrawVertices(3);
                    _device.ClearBindings();
                    LastFrameAdvancedPostFxPassCount++;
                }
            }
            else
            {
                var shadowTex = hasUrpShadow ? _shadowMap : EnsureHdrpBlack2D();
                _lastVolumetricShadowTex = shadowTex;
                LastFrameVolumetricFogUsedCompute = false;
                LastFrameVolumetricFogActive = true;

                if (!skipApply)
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
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, VolumetricFogPassCb.Slot, _volumetricFogCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
                    _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 2, localLightsBuf);
                    _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 3, localVolumesBuf);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, shadowTex);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
                    _device.DrawVertices(3);
                    _device.ClearBindings();
                    LastFrameAdvancedPostFxPassCount++;
                }
            }
        }

        private void CompositeVolumetricFogOnTransparents(SceneFrameContext frameCtx, GpuTextureHandle transparentColorTarget = default)
        {
            if (!LastFrameVolumetricFogActive || !_volumetricFogCb.IsValid)
            {
                return;
            }

            var target = transparentColorTarget.IsValid ? transparentColorTarget : _target;
            if (!target.IsValid || target != _target || !_opaqueCopy.Image.IsValid)
            {
                return;
            }

            bool useFroxel = LastFrameVolumetricFogUsedCompute && _volumetricFogFroxel3D.IsValid && _volumetricFogApplyPipeline.IsValid;
            bool useRaymarch = !useFroxel && _volumetricFogRaymarchPipeline.IsValid
                && _lastVolumetricLocalLightsBuf.IsValid && _lastVolumetricLocalVolumesBuf.IsValid;
            if (!useFroxel && !useRaymarch)
            {
                return;
            }

            var cb = _lastVolumetricFogCb;
            cb.PrevMediumAndDistrib.W = 1f;
            _device.UpdateBuffer<VolumetricFogPassCb>(_volumetricFogCb, [cb]);

            _device.ClearBindings();
            _device.CopyColor(target, _opaqueCopy.Image, resolveMultisample: false);
            var depthTex = _depthTexture.IsValid ? _depthTexture : _depthCopy.Image;
            if (useFroxel)
            {
                var expTex = _hdrpExposureTexture.IsValid ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();
                var applySkyCube = frameCtx.HdrpSkyCube.IsValid ? frameCtx.HdrpSkyCube : EnsureHdrpBlackCube();
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: target,
                    DepthTarget: default,
                    Pipeline: _volumetricFogApplyPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, VolumetricFogPassCb.Slot, _volumetricFogCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _volumetricFogFroxel3D);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, expTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, applySkyCube);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, EnsureLinearClampSampler());
                _device.DrawVertices(3);
            }
            else
            {
                var shadowTex = _lastVolumetricShadowTex.IsValid ? _lastVolumetricShadowTex : EnsureHdrpBlack2D();
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: target,
                    DepthTarget: default,
                    Pipeline: _volumetricFogRaymarchPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, VolumetricFogPassCb.Slot, _volumetricFogCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 2, _lastVolumetricLocalLightsBuf);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 3, _lastVolumetricLocalVolumesBuf);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
                _device.DrawVertices(3);
            }
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        private ulong ComputeVolumetricVolumeSignature(int localVolumeCount)
        {
            ulong h = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            int count = Math.Min(localVolumeCount, _volumetricVolumeGpuScratch.Count);
            for (int i = 0; i < count; i++)
            {
                var vol = _volumetricVolumeGpuScratch[i];
                var words = MemoryMarshal.Cast<VolumetricVolumeGpu, uint>(MemoryMarshal.CreateReadOnlySpan(in vol, 1));
                for (int w = 0; w < words.Length; w++)
                {
                    h = (h ^ words[w]) * prime;
                }
            }
            return h;
        }

        private float ComputeFogCameraMotionFraction(SceneFrameContext frameCtx)
        {
            float nearView = MathF.Max(frameCtx.Near, 1e-4f);
            float farView = MathF.Max(frameCtx.Far, nearView + 1e-3f);
            float midView = MathF.Sqrt(nearView * farView);
            var clipDepth = Vec4.Transform(new Vec4(0f, 0f, -midView, 1f), frameCtx.UnjitteredProjection);
            if (!float.IsFinite(clipDepth.W) || MathF.Abs(clipDepth.W) <= 1e-6f)
            {
                return 0f;
            }
            float ndcZ = clipDepth.Z / clipDepth.W;
            if (!float.IsFinite(ndcZ))
            {
                return 0f;
            }
            float maxMotionNdc = 0f;
            ReadOnlySpan<Vec2> samples = [new(-1f, -1f), new(1f, -1f), new(-1f, 1f), new(1f, 1f), Vec2.Zero];
            for (int i = 0; i < samples.Length; i++)
            {
                var s = samples[i];
                var worldH = Vec4.Transform(new Vec4(s.X, s.Y, ndcZ, 1f), frameCtx.InvUnjitteredViewProj);
                if (!float.IsFinite(worldH.W) || MathF.Abs(worldH.W) <= 1e-6f) continue;
                var prevH = Vec4.Transform(new Vec4(worldH.X / worldH.W, worldH.Y / worldH.W, worldH.Z / worldH.W, 1f), _volumetricFogPrevViewProj);
                if (!float.IsFinite(prevH.W) || MathF.Abs(prevH.W) <= 1e-6f) continue;
                float dx = prevH.X / prevH.W - s.X;
                float dy = prevH.Y / prevH.W - s.Y;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                if (float.IsFinite(d) && d > maxMotionNdc) maxMotionNdc = d;
            }
            return maxMotionNdc;
        }

        internal void DisposeVolumetricFogPassResources()
        {
            ReleaseFogDensityTargets();
            ReleaseBuffer(_fogDensityCb);
            ReleaseComputePipeline(_fogDensityPipeline);
            _fogDensityCb = default;
            _fogDensityPipeline = default;
            _fogContributors.Clear();
            ReleaseTexture(_volumetricFogFroxel3D);
            ReleaseTexture(_volumetricFogFroxelHistory3D);
            ReleaseTexture(_volumetricFogBlack3D);
            ReleaseBuffer(_volumetricFogCb);
            ReleaseBuffer(_hdrpFogCascades);
            ReleaseBuffer(_volumetricLocalLightsBuffer);
            ReleaseBuffer(_volumetricLocalLightsFallback);
            ReleaseBuffer(_volumetricLocalVolumesBuffer);
            ReleaseBuffer(_volumetricLocalVolumesFallback);
            ReleaseComputePipeline(_volumetricFogInjectPipeline);
            ReleaseComputePipeline(_hdrpFogInjectPipeline);
            ReleaseGraphicsPipeline(_volumetricFogApplyPipeline);
            ReleaseGraphicsPipeline(_volumetricFogRaymarchPipeline);
            _volumetricFogFroxel3D = default;
            _volumetricFogFroxelHistory3D = default;
            _volumetricFogBlack3D = default;
            _volumetricFogCb = default;
            _hdrpFogCascades = default;
            _volumetricLocalLightsBuffer = default;
            _volumetricLocalLightsCapacity = 0;
            _volumetricLocalLightsFallback = default;
            _volumetricLocalVolumesBuffer = default;
            _volumetricLocalVolumesCapacity = 0;
            _volumetricLocalVolumesFallback = default;
            _lastVolumetricLocalLightsBuf = default;
            _lastVolumetricLocalVolumesBuf = default;
            _lastVolumetricShadowTex = default;
            _volumetricFogPrevForward = Vec3.UnitZ;
            _volumetricFogInjectPipeline = default;
            _hdrpFogInjectPipeline = default;
            _volumetricFogApplyPipeline = default;
            _volumetricFogRaymarchPipeline = default;
            _volumetricFogComputeInitialized = false;
            _volumetricFogRaymarchInitialized = false;
            _volumetricFogHasWrittenCurrent = false;
            _volumetricFogHasPrevMedium = false;
            _volumetricFroxelHistoryValid = false;
            _volumetricLightGpuScratch.Clear();
            _volumetricVolumeGpuScratch.Clear();
            LastVolumetricLocalVolumeCount = 0;
        }
    }
}
