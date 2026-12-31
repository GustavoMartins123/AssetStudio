#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        private const int SkyboxCubemapSize = 128;
        private const int SkyboxCubemapMips = 6; // 128, 64, 32, 16, 8, 4

        private sealed class CompiledSkyboxMaterial(
            ShaderPreviewScene scene,
            CompiledPass[] passes,
            Dictionary<string, NumericsVector4> frameValues,
            List<GpuBufferHandle> ownedConstantBuffers)
        {
            public ShaderPreviewScene Scene { get; } = scene;
            public CompiledPass[] Passes { get; } = passes;
            public Dictionary<string, NumericsVector4> FrameValues { get; } = frameValues;
            public List<GpuBufferHandle> OwnedConstantBuffers { get; } = ownedConstantBuffers;
        }

        private sealed class CompiledReflectionProbe(
            NumericsVector3 worldPositionUnity,
            NumericsVector3 boxMinUnity,
            NumericsVector3 boxMaxUnity,
            NumericsVector4 rotation,
            float intensity,
            float blendDistance,
            bool boxProjection,
            int importance,
            int faceSize,
            int mipCount,
            TextureFormat sourceFormat,
            ShaderPreviewRenderer.GpuTexture cubemap,
            NumericsVector4 hdrLinear,
            NumericsVector4 hdrGamma,
            NumericsVector4 hdrFallback)
        {
            public NumericsVector3 WorldPositionUnity { get; } = worldPositionUnity;
            public NumericsVector3 BoxMinUnity { get; } = boxMinUnity;
            public NumericsVector3 BoxMaxUnity { get; } = boxMaxUnity;
            public NumericsVector4 Rotation { get; } = rotation;
            public float Intensity { get; } = intensity;
            public float BlendDistance { get; } = blendDistance;
            public bool BoxProjection { get; } = boxProjection;
            public int Importance { get; } = importance;
            public int FaceSize { get; } = faceSize;
            public TextureFormat SourceFormat { get; } = sourceFormat;
            public GpuTextureHandle HdrpProjection;
            public HdrpProbeVolume Volume;
            public long HdrpVisibleRender = -1;
            public uint LightLayerMask = uint.MaxValue;
            public bool IsHdrpProbe;
            public bool IsSphereInfluence;
            public float SphereRadius;
            public float SphereBlendDistance;
            public NumericsVector3 BlendDistancePositive;
            public NumericsVector3 BlendDistanceNegative;
            public float ProbeWeight = 1f;
            public NumericsVector4 HdrpProjectionParams;
            public int MipCount { get; } = mipCount;
            public ShaderPreviewRenderer.GpuTexture Cubemap { get; } = cubemap;
            public NumericsVector4 HdrLinear { get; } = hdrLinear;
            public NumericsVector4 HdrGamma { get; } = hdrGamma;
            public NumericsVector4 HdrFallback { get; } = hdrFallback;
        }

        private sealed class CompiledLightmap(
            int index,
            ShaderPreviewRenderer.GpuTexture color,
            ShaderPreviewRenderer.GpuTexture dir,
            ShaderPreviewRenderer.GpuTexture shadowMask,
            NumericsVector4 hdrLinear,
            NumericsVector4 hdrGamma,
            float fallbackHdrScale)
        {
            public int Index { get; } = index;
            public ShaderPreviewRenderer.GpuTexture Color { get; } = color;
            public ShaderPreviewRenderer.GpuTexture Dir { get; } = dir;
            public ShaderPreviewRenderer.GpuTexture ShadowMask { get; } = shadowMask;
            public NumericsVector4 HdrLinear { get; } = hdrLinear;
            public NumericsVector4 HdrGamma { get; } = hdrGamma;
            public float FallbackHdrScale { get; } = fallbackHdrScale;
        }

        private readonly record struct LppvGameObjectKey(string? SourceFileName, long PathId)
        {
            public bool Equals(LppvGameObjectKey other) =>
                PathId == other.PathId && string.Equals(SourceFileName, other.SourceFileName, StringComparison.OrdinalIgnoreCase);

            public override int GetHashCode() =>
                HashCode.Combine(PathId, SourceFileName?.GetHashCode(StringComparison.OrdinalIgnoreCase) ?? 0);
        }

        private sealed class CompiledLppvVolume(
            long gameObjectPathId,
            NumericsVector3 minBoundsUnity,
            NumericsVector3 maxBoundsUnity,
            NumericsMatrix4x4 worldToObject,
            bool transformToLocal,
            NumericsVector4 probeVolumeParams,
            NumericsVector4 probeVolumeMin,
            NumericsVector4 probeVolumeSizeInv,
            GpuTextureHandle textureHandle,
            ShaderPreviewRenderer.GpuTexture gpuTexture,
            int resolutionX,
            int resolutionY,
            int resolutionZ,
            bool hasOcclusion)
        {
            public long GameObjectPathId { get; } = gameObjectPathId;
            public NumericsVector3 MinBoundsUnity { get; } = minBoundsUnity;
            public NumericsVector3 MaxBoundsUnity { get; } = maxBoundsUnity;
            public NumericsMatrix4x4 WorldToObject { get; } = worldToObject;
            public bool TransformToLocal { get; } = transformToLocal;
            public NumericsVector4 ProbeVolumeParams { get; } = probeVolumeParams;
            public NumericsVector4 ProbeVolumeMin { get; } = probeVolumeMin;
            public NumericsVector4 ProbeVolumeSizeInv { get; } = probeVolumeSizeInv;
            public GpuTextureHandle TextureHandle { get; } = textureHandle;
            public ShaderPreviewRenderer.GpuTexture GpuTexture { get; } = gpuTexture;
            public int ResolutionX { get; } = resolutionX;
            public int ResolutionY { get; } = resolutionY;
            public int ResolutionZ { get; } = resolutionZ;
            public bool HasOcclusion { get; } = hasOcclusion;
        }

        private readonly record struct CachedLightProbeEval(
            long FieldGeneration,
            NumericsVector3 AnchorPos,
            UnityShaderShVectors Sh,
            NumericsVector4 Occlusion,
            int TetraHint,
            bool Valid);

        private readonly record struct CustomEnvReflectionEntry(
            ShaderPreviewRenderer.GpuTexture Cubemap,
            TextureFormat Format,
            float Intensity,
            bool IsHdr);

        // Skybox cube + sphere meshes + compiled skybox material
        private GpuBufferHandle _skyboxCubeVertices;
        private GpuBufferHandle _skyboxCubeIndices;
        private GpuBufferHandle _skyboxSphereVertices;
        private GpuBufferHandle _skyboxSphereIndices;
        private int _skyboxSphereIndexCount;
        private bool _skyboxCubeInitialized;
        private CompiledSkyboxMaterial? _skyboxMaterial;
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, bool UseDepthTest), GpuGraphicsPipelineHandle> _skyboxPipelines = new();
        private long _skyboxMaterialGeneration;

        // Live Skybox-to-Cubemap IBL bake (128x128 6-mip Rgba16Float cubemap)
        private GpuTextureHandle _skyboxRawCubemap;
        private GpuTextureHandle _bakedSkyboxCubemap;
        private GpuSamplerHandle _cubemapLinearClampSampler;
        private GpuGraphicsPipelineHandle _cubemapPrefilterPipeline;
        private GpuBufferHandle _cubemapPrefilterCb;
        private bool _cubemapBakeResourcesInitialized;
        private bool _skyboxCubemapBaked;
        private long _bakedSkyboxGeneration = -1;
        private NumericsVector3 _bakedSunDir;
        private NumericsVector3 _bakedSunColor;

        // Environment reflection, ReflectionProbes, Planar Probes, APV, and Lightmaps
        private CustomEnvReflectionEntry? _customEnvReflection;
        private readonly List<CompiledReflectionProbe> _reflectionProbes = new();
        private ulong _environmentResourceRevision;
        private readonly List<Scene3DPlanarReflectionProbe> _planarReflectionProbes = new();
        private readonly List<Scene3DPlanarReflectionProbe> _autoPlanarReflectionProbes = new();
        private AdaptiveProbeVolumeData? _adaptiveProbeVolume;
        private long _adaptiveProbeVolumeGeneration;
        private Scene3DReflectionProbeInfo[] _hdrpProbeInfos = [];
        private readonly Dictionary<int, CompiledLightmap> _lightmaps = new();
        private bool _hasSceneShadowmask;
        private readonly Dictionary<int, CompiledLightmap> _dynamicLightmaps = new();
        private LightProbeField? _lightProbeField;
        private long _lightProbeFieldGeneration;
        private readonly Dictionary<int, CachedLightProbeEval> _lightProbeEvalCache = new();
        private readonly List<Scene3DLightProbeProxyVolumeInfo> _lppvInfos = new();
        private readonly Dictionary<LppvGameObjectKey, CompiledLppvVolume?> _lppvVolumesByGameObject = new();
        private readonly List<CompiledLppvVolume> _lppvVolumesList = new();
        private long _lppvVolumesGeneration;
        private long _lppvBuiltFieldGeneration = -1;
        private long _lppvBuiltVolumesGeneration = -1;
        private ShaderPreviewRenderer.GpuTexture _defaultEnvSpecCube;

        public bool HasSkyboxMaterial => _skyboxMaterial != null;
        public bool HasEnvironmentReflection => _customEnvReflection.HasValue || _skyboxCubemapBaked;
        public int LightmapCount => _lightmaps.Count;
        internal int DynamicLightmapCount => _dynamicLightmaps.Count;
        public int ReflectionProbeCount => _reflectionProbes.Count;
        internal int PlanarReflectionProbeCount => _planarReflectionProbes.Count + _autoPlanarReflectionProbes.Count;
        internal bool HasAdaptiveProbeVolume => _adaptiveProbeVolume is { IsValid: true };
        internal bool HasLightProbeField => _lightProbeField is { ProbeCount: > 0 };
        internal int LightProbeProxyVolumeCount => _lppvInfos.Count;

        internal void SetPlanarReflectionProbes(IReadOnlyList<Scene3DPlanarReflectionProbe>? probes)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _planarReflectionProbes.Clear();
            if (probes is not { Count: > 0 })
            {
                return;
            }
            for (int i = 0; i < probes.Count; i++)
            {
                if (probes[i] is { IsEnabled: true } p)
                {
                    _planarReflectionProbes.Add(p);
                }
            }
        }

        internal void SetAdaptiveProbeVolume(AdaptiveProbeVolumeData? apv)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var normalized = apv is { IsValid: true } ? apv : null;
            _adaptiveProbeVolume = normalized;
            _adaptiveProbeVolumeGeneration++;
            if (normalized == null && (_apvResL0L1RxTex.IsValid || _apvResL1GL1RyTex.IsValid || _apvResL1BL1RzTex.IsValid
                || _apvValidityTex.IsValid || _apvSkyOcclusionTex.IsValid
                || _apvFallbackIndex3DTex.IsValid || _apvFallbackCellIndices2DTex.IsValid
                || _apvFallbackColor3DTex.IsValid || _apvFallbackValidity3DTex.IsValid))
            {
                using (_device.EnterContextScope())
                {
                    ReleaseAdaptiveProbeVolumeExtraTextures();
                }
            }
        }

        internal void SetLightProbeField(LightProbeField? field)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lightProbeField = field is { ProbeCount: > 0 } ? field : null;
            _lightProbeFieldGeneration++;
            _lightProbeEvalCache.Clear();
        }

        internal void SetLightProbeProxyVolumes(IReadOnlyList<Scene3DLightProbeProxyVolumeInfo>? volumes)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lppvInfos.Clear();
            if (volumes is { Count: > 0 })
            {
                for (int i = 0; i < volumes.Count; i++)
                {
                    if (volumes[i] is { } vol)
                    {
                        _lppvInfos.Add(vol);
                    }
                }
            }
            _lppvVolumesGeneration++;
            if (_lppvInfos.Count == 0 && (_lppvVolumesList.Count > 0 || _lppvVolumesByGameObject.Count > 0))
            {
                using (_device.EnterContextScope())
                {
                    ReleaseLppvGpuTextures();
                }
            }
        }

        internal void AddDynamicLightmap(Scene3DLightmapGpuEntry entry)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (entry == null || entry.Index < 0 || entry.ColorLightmap == null) return;
            using (_device.EnterContextScope())
            {
                var colorGpu = GetOrUploadSharedTexture(entry.ColorLightmap, $"unity_DynamicLightmap_{entry.Index}");
                var dirGpu = entry.DirLightmap != null
                    ? GetOrUploadSharedTexture(entry.DirLightmap, $"unity_DynamicDirectionality_{entry.Index}") : default;
                var maskGpu = entry.ShadowMask != null
                    ? GetOrUploadSharedTexture(entry.ShadowMask, $"unity_DynamicShadowMask_{entry.Index}") : default;

                var hdrLinear = UrpRenderPipelineProvider.ComputeLightmapHdrParams(entry.ColorFormat, entry.LightmapFormat, linearColorSpace: true);
                var hdrGamma = UrpRenderPipelineProvider.ComputeLightmapHdrParams(entry.ColorFormat, entry.LightmapFormat, linearColorSpace: false);
                _dynamicLightmaps[entry.Index] = new CompiledLightmap(entry.Index, colorGpu, dirGpu, maskGpu, hdrLinear, hdrGamma, hdrLinear.X);
            }
        }

        internal void ClearDynamicLightmaps()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _dynamicLightmaps.Clear();
        }

        private void ReleaseLppvGpuTextures()
        {
            for (int i = 0; i < _lppvVolumesList.Count; i++)
            {
                ReleaseTexture(_lppvVolumesList[i].TextureHandle);
            }
            _lppvVolumesList.Clear();
            _lppvVolumesByGameObject.Clear();
            _lppvBuiltFieldGeneration = -1;
            _lppvBuiltVolumesGeneration = -1;
        }

        private void ResetEnvironmentGiState()
        {
            ReleaseLppvGpuTextures();
            ReleaseAdaptiveProbeVolumeExtraTextures();
            _lppvInfos.Clear();
            _lppvVolumesGeneration++;
            _lightProbeField = null;
            _lightProbeFieldGeneration++;
            _lightProbeEvalCache.Clear();
            _dynamicLightmaps.Clear();
        }

        private void EnsureLppvGpuVolumesBuilt()
        {
            if (_lppvInfos.Count == 0)
            {
                return;
            }
            if (_lppvBuiltFieldGeneration == _lightProbeFieldGeneration
                && _lppvBuiltVolumesGeneration == _lppvVolumesGeneration)
            {
                return;
            }

            ReleaseLppvGpuTextures();
            if (_lightProbeField == null)
            {
                _lppvBuiltFieldGeneration = _lightProbeFieldGeneration;
                _lppvBuiltVolumesGeneration = _lppvVolumesGeneration;
                Logger.Warning("Light probe proxy volumes cannot be built without source probes.");
                return;
            }
            var sampler = EnsureLinearClampSampler();
            for (int i = 0; i < _lppvInfos.Count; i++)
            {
                var info = _lppvInfos[i];
                var size = info.Size;
                var w2l = info.WorldToLocal;
                bool transformToLocal = info.BoundingBoxMode != 1 && w2l != NumericsMatrix4x4.Identity;
                var desc = new LppvVolumeDescriptor(
                    Origin: info.Origin,
                    Size: size,
                    WorldToLocal: transformToLocal ? info.WorldToLocal : NumericsMatrix4x4.Identity,
                    ResolutionX: info.ResolutionX,
                    ResolutionY: info.ResolutionY,
                    ResolutionZ: info.ResolutionZ,
                    TransformToLocal: transformToLocal,
                    HighPrecisionFloat: info.DataFormat == 1);

                CompiledLppvVolume? compiled = null;
                GpuTextureHandle handle = default;
                try
                {
                    if (transformToLocal && !HasFiniteMatrix(in w2l))
                        throw new InvalidDataException("Non-finite world-to-local matrix.");
                    var data = LightProbeField.BuildLppvVolumeTexture(in desc, _lightProbeField);
                    var texFormat = data.HighPrecisionFloat ? PreviewTextureFormat.Rgba32Float : PreviewTextureFormat.Rgba16Float;
                    int bytesPerTexel = data.HighPrecisionFloat ? 16 : 8;
                    int rowPitch = checked(data.TextureWidth * bytesPerTexel);
                    int slicePitch = checked(rowPitch * data.TextureHeight);
                    var sub = new PreviewTextureSubresource(Offset: 0, Length: data.Pixels.Length, RowPitch: rowPitch, SlicePitch: slicePitch);
                    handle = _device.CreateTexture(
                        new PreviewTextureDesc(
                            Width: data.TextureWidth,
                            Height: data.TextureHeight,
                            Format: texFormat,
                            Usage: PreviewTextureUsage.ShaderResource,
                            MipLevels: 1,
                            ArraySize: 1,
                            Dimension: ShaderPreviewTextureDimension.Texture3D,
                            Depth: data.TextureDepth),
                        data.Pixels,
                        [sub]);
                    if (!handle.IsValid)
                        throw new InvalidOperationException("The graphics device returned an invalid 3D texture.");

                    var minBounds = new NumericsVector3(data.ProbeVolumeMin.X, data.ProbeVolumeMin.Y, data.ProbeVolumeMin.Z);
                    var volume = new CompiledLppvVolume(
                        info.GameObjectPathId,
                        minBounds,
                        minBounds + size,
                        data.WorldToObject,
                        transformToLocal,
                        data.ProbeVolumeParams,
                        data.ProbeVolumeMin,
                        data.ProbeVolumeSizeInv,
                        handle,
                        new ShaderPreviewRenderer.GpuTexture(handle, sampler),
                        data.CellResolutionX,
                        data.CellResolutionY,
                        data.CellResolutionZ,
                        data.HasOcclusion);
                    _lppvVolumesList.Add(volume);
                    compiled = volume;
                    handle = default;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException and not COMException &&
                    SceneRenderFailure.FindDeviceError(ex) == null)
                {
                    Logger.Warning($"Light probe proxy volume '{info.SourceFileName}#{info.GameObjectPathId}' rejected: {ex.Message}");
                }
                finally
                {
                    ReleaseTexture(handle);
                }

                if (info.GameObjectPathId != 0)
                {
                    // Keep failed volumes in the identity index so a broken upload cannot
                    // make an ambiguous PathID point to an unrelated GameObject.
                    RegisterLppvVolume(new(null, info.GameObjectPathId), compiled);
                    if (!string.IsNullOrWhiteSpace(info.SourceFileName))
                        RegisterLppvVolume(new(info.SourceFileName, info.GameObjectPathId), compiled);
                }
            }

            _lppvBuiltFieldGeneration = _lightProbeFieldGeneration;
            _lppvBuiltVolumesGeneration = _lppvVolumesGeneration;
        }

        private void RegisterLppvVolume(LppvGameObjectKey key, CompiledLppvVolume? volume)
        {
            if (!_lppvVolumesByGameObject.TryAdd(key, volume))
                _lppvVolumesByGameObject[key] = null;
        }

        private CompiledLppvVolume? ResolveLppvVolumeForDraw(
            in Scene3DShaderDraw draw,
            NumericsVector3 anchorUnity)
        {
            if (draw.LightProbeUsage != 2 || _lppvInfos.Count == 0)
            {
                return null;
            }

            if (_lppvVolumesList.Count == 0)
            {
                return null;
            }

            if (draw.LightProbeVolumeOverridePathId != 0)
            {
                var source = draw.LightProbeVolumeOverrideSourceFileName;
                var key = new LppvGameObjectKey(string.IsNullOrWhiteSpace(source) ? null : source, draw.LightProbeVolumeOverridePathId);
                _lppvVolumesByGameObject.TryGetValue(key, out var overrideVol);
                return overrideVol;
            }

            CompiledLppvVolume? best = null;
            float bestVolume = float.PositiveInfinity;
            for (int i = 0; i < _lppvVolumesList.Count; i++)
            {
                var vol = _lppvVolumesList[i];
                var testPos = vol.TransformToLocal
                    ? NumericsVector3.Transform(anchorUnity, vol.WorldToObject)
                    : anchorUnity;
                if (testPos.X < vol.MinBoundsUnity.X || testPos.X > vol.MaxBoundsUnity.X
                    || testPos.Y < vol.MinBoundsUnity.Y || testPos.Y > vol.MaxBoundsUnity.Y
                    || testPos.Z < vol.MinBoundsUnity.Z || testPos.Z > vol.MaxBoundsUnity.Z)
                {
                    continue;
                }

                var ext = vol.MaxBoundsUnity - vol.MinBoundsUnity;
                float volSize = MathF.Abs(ext.X * ext.Y * ext.Z);
                if (volSize < bestVolume)
                {
                    bestVolume = volSize;
                    best = vol;
                }
            }

            return best;
        }

        private bool TryEvaluateLightProbeForDraw(
            in Scene3DShaderDraw draw,
            NumericsVector3 anchorUnity,
            out UnityShaderShVectors sh,
            out NumericsVector4 occlusion)
        {
            var field = _lightProbeField;
            if (field == null || field.ProbeCount <= 0)
            {
                sh = default;
                occlusion = NumericsVector4.One;
                return false;
            }

            int tetraHint = -1;
            if (_lightProbeEvalCache.TryGetValue(draw.ItemIndex, out var cached)
                && cached.FieldGeneration == _lightProbeFieldGeneration)
            {
                if (cached.AnchorPos == anchorUnity)
                {
                    sh = cached.Sh;
                    occlusion = cached.Occlusion;
                    return cached.Valid;
                }
                tetraHint = cached.TetraHint;
            }

            bool valid;
            try
            {
                var eval = field.Evaluate(anchorUnity, ref tetraHint);
                sh = eval.Sh;
                occlusion = eval.ProbesOcclusion;
                valid = true;
            }
            catch (InvalidDataException ex)
            {
                if (cached.FieldGeneration != _lightProbeFieldGeneration || cached.Valid)
                    Logger.Warning($"Light probe interpolation failed for scene item {draw.ItemIndex}: {ex.Message}");
                sh = default;
                occlusion = NumericsVector4.One;
                valid = false;
            }
            _lightProbeEvalCache[draw.ItemIndex] = new CachedLightProbeEval(
                _lightProbeFieldGeneration,
                anchorUnity,
                sh,
                occlusion,
                tetraHint,
                valid);
            return valid;
        }

        private bool TryGetCachedLightProbeForDraw(
            in Scene3DShaderDraw draw,
            NumericsVector3 anchorUnity,
            out UnityShaderShVectors sh,
            out NumericsVector4 occlusion)
        {
            if (_lightProbeEvalCache.TryGetValue(draw.ItemIndex, out var cached)
                && cached.FieldGeneration == _lightProbeFieldGeneration
                && cached.AnchorPos == anchorUnity && cached.Valid)
            {
                sh = cached.Sh;
                occlusion = cached.Occlusion;
                return true;
            }
            sh = default;
            occlusion = NumericsVector4.One;
            return false;
        }

        private static NumericsVector4 ResolveOcclusionMaskSelector(Scene3DLightInfo? mainInfo)
        {
            if (mainInfo == null)
            {
                return NumericsVector4.Zero;
            }

            return mainInfo.OcclusionMaskChannel switch
            {
                0 => NumericsVector4.UnitX,
                1 => NumericsVector4.UnitY,
                2 => NumericsVector4.UnitZ,
                3 => NumericsVector4.UnitW,
                _ => mainInfo.OcclusionProbeChannels.X >= 0f
                    && mainInfo.OcclusionProbeChannels.Y >= 0f
                    && mainInfo.OcclusionProbeChannels.Z >= 0f
                    && mainInfo.OcclusionProbeChannels.W >= 0f
                    && mainInfo.OcclusionProbeChannels.LengthSquared() > 1e-6f
                    ? mainInfo.OcclusionProbeChannels
                    : NumericsVector4.Zero
            };
        }

        private static bool HasFiniteMatrix(in NumericsMatrix4x4 m) =>
            float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14)
            && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24)
            && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34)
            && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

        private bool HasAnyPlanarReflectionProbe() =>
            _planarReflectionProbes.Count > 0 || _autoPlanarReflectionProbes.Count > 0;

        private bool TrySelectActivePlanarProbe(NumericsVector3 eyeUnity, uint lightLayerMask, out Scene3DPlanarReflectionProbe probe)
        {
            if (_planarReflectionProbes.Count > 0
                && Scene3DPlanarReflectionProbe.TrySelectBest(_planarReflectionProbes, eyeUnity, out probe, lightLayerMask))
            {
                return true;
            }
            if (_autoPlanarReflectionProbes.Count > 0
                && Scene3DPlanarReflectionProbe.TrySelectBest(_autoPlanarReflectionProbes, eyeUnity, out probe, lightLayerMask))
            {
                return true;
            }
            probe = null!;
            return false;
        }

        private void ApplyAdaptiveProbeVolumeToFrame(SceneFrameContext frameCtx)
        {
            if (_adaptiveProbeVolume is not { IsValid: true } apv)
            {
                frameCtx.ApvActive = false;
                frameCtx.ApvBaseSh = default;
                return;
            }

            EnsureAdaptiveProbeVolumeResources(apv);
            frameCtx.ApvActive = true;
            frameCtx.ApvBaseSh = apv.AverageShUnscaled;
            frameCtx.AmbientSh = apv.AverageSh;
            var avgL0 = new NumericsVector3(
                MathF.Max(0f, apv.AverageSh.ShAr.W),
                MathF.Max(0f, apv.AverageSh.ShAg.W),
                MathF.Max(0f, apv.AverageSh.ShAb.W));
            frameCtx.AmbientSkyLinear = avgL0;
            frameCtx.AmbientEquatorLinear = avgL0;
            frameCtx.AmbientGroundLinear = avgL0;
        }

        public void SetSkyboxMaterial(ShaderPreviewScene? skyboxScene)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using (_device.EnterContextScope())
            {
                if (_skyboxMaterial != null)
                {
                    foreach (var cb in _skyboxMaterial.OwnedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                    _skyboxMaterial = null;
                }

                _skyboxMaterialGeneration++;
                _skyboxCubemapBaked = false;

                if (skyboxScene == null)
                {
                    return;
                }

                var draws = skyboxScene.Operations.OfType<ShaderPreviewDraw>().ToArray();
                if (draws.Length == 0)
                {
                    return;
                }

                var frameValues = new Dictionary<string, NumericsVector4>(24, StringComparer.Ordinal);
                PopulateLegacyFrameValues(frameValues, skyboxScene, isLinear: true, ProbeTargetSize, ProbeTargetSize, 0.05f, 10f, sceneLighting: null);
                var ownedConstantBuffers = new List<GpuBufferHandle>();
                var compiledPasses = new CompiledPass[draws.Length];
                var materialTextures = new Dictionary<string, ShaderPreviewRenderer.GpuTexture>(StringComparer.Ordinal);

                bool isSrp = skyboxScene.UniversalPipeline || skyboxScene.PipelineKind != RenderPipelineKind.BuiltIn;
                try
                {
                    for (int drawIndex = 0; drawIndex < draws.Length; drawIndex++)
                    {
                        var draw = draws[drawIndex];
                        if (draw.Pass.Geometry != null || draw.Pass.Hull != null || draw.Pass.Domain != null)
                        {
                            throw new NotSupportedException($"Skybox pass '{draw.Pass.PassName}' uses unsupported geometry/tessellation stages.");
                        }

                        var gpu = GetPass(draw.Pass);
                        Dictionary<string, NumericsVector4>? ownValuesTarget = null;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveFrameValues = frameValues;
                        if (draw.Values is { Count: > 0 } ownValues)
                        {
                            ownValuesTarget = new Dictionary<string, NumericsVector4>(frameValues, StringComparer.Ordinal);
                            foreach (var (vName, vVal) in ownValues)
                            {
                                ownValuesTarget[vName] = vVal;
                            }
                            effectiveFrameValues = ownValuesTarget;
                        }

                        var frameDraw = draw with { Values = effectiveFrameValues };
                        var probeDraw = frameDraw with { Matrices = IdentityObjectMatrices };

                        var compiledVertex = CompileStage(
                            skyboxScene,
                            draw,
                            probeDraw,
                            draw.Pass.Vertex,
                            gpu.UnusedVertexParameter,
                            gpu.VertexStructuredDecls,
                            isSrp: isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase: false,
                            isLinear: true);
                        var compiledFragment = CompileStage(
                            skyboxScene,
                            draw,
                            probeDraw,
                            draw.Pass.Fragment,
                            unusedVertexParameter: null,
                            gpu.FragmentStructuredDecls,
                            isSrp: isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase: false,
                            isLinear: true);

                        compiledPasses[drawIndex] = new CompiledPass(
                            draw,
                            frameDraw,
                            ownValuesTarget,
                            gpu,
                            compiledVertex,
                            compiledFragment);
                    }
                }
                catch
                {
                    foreach (var cb in ownedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                    throw;
                }

                _skyboxMaterial = new CompiledSkyboxMaterial(StripUploadedTexturePixels(skyboxScene), compiledPasses, frameValues, ownedConstantBuffers);
            }
        }

        public void SetEnvironmentReflection(
            ShaderPreviewTexture? cubemap,
            TextureFormat format = TextureFormat.BC6H,
            float intensity = 1f,
            bool? isHdr = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (cubemap == null)
            {
                _customEnvReflection = null;
                _environmentResourceRevision++;
                return;
            }

            if (cubemap.Dimension != ShaderPreviewTextureDimension.Cube)
            {
                throw new ArgumentException("Environment reflection texture must be a Cubemap.", nameof(cubemap));
            }

            using (_device.EnterContextScope())
            {
                var gpuTex = GetOrUploadSharedTexture(cubemap, "unity_SpecCube0");
                float clampedIntensity = float.IsFinite(intensity) ? MathF.Max(0f, intensity) : 1f;
                bool resolvedIsHdr = isHdr ?? UrpRenderPipelineProvider.IsHdrTextureFormat(format);
                _customEnvReflection = new CustomEnvReflectionEntry(gpuTex, format, clampedIntensity, resolvedIsHdr);
                _environmentResourceRevision++;
            }
        }

        public void SetReflectionProbes(IReadOnlyList<Scene3DReflectionProbeGpuEntry>? probes)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using (_device.EnterContextScope())
            {
                InvalidateProbeAtlas();
                ClearHdrpPrefilteredProbes();
                _reflectionProbes.Clear();
                _autoPlanarReflectionProbes.Clear();
                _hdrpProbeInfos = [];
                _environmentResourceRevision++;
                if (probes is null or { Count: 0 })
                {
                    return;
                }

                var hdrpProbeList = new List<Scene3DReflectionProbeInfo>(probes.Count);
                for (int i = 0; i < probes.Count; i++)
                {
                    var probe = probes[i];
                    if (probe?.SourceProbeInfo is { IsEnabled: true, ProbeType: 1 } planarSource)
                    {
                        var planar = Scene3DPlanarReflectionProbe.FromReflectionProbeInfo(planarSource);
                        if (planar != null)
                        {
                            _autoPlanarReflectionProbes.Add(planar);
                        }
                    }
                    if (probe?.Cubemap == null || probe.Cubemap.Dimension != ShaderPreviewTextureDimension.Cube)
                    {
                        continue;
                    }

                    var gpuTex = GetOrUploadSharedTexture(probe.Cubemap, $"unity_SpecCube_Probe_{i}");
                    float intensity = float.IsFinite(probe.Intensity) ? MathF.Max(0f, probe.Intensity) : 1f;
                    var hdrLinear = UrpRenderPipelineProvider.ComputeSpecCubeHdrParams(probe.SourceFormat, intensity, probe.IsHdr, linearColorSpace: true);
                    var hdrGamma = UrpRenderPipelineProvider.ComputeSpecCubeHdrParams(probe.SourceFormat, intensity, probe.IsHdr, linearColorSpace: false);
                    bool useRgbM = probe.IsHdr && !UrpRenderPipelineProvider.IsHdrTextureFormat(probe.SourceFormat);
                    var hdrFallback = useRgbM
                        ? new NumericsVector4(hdrLinear.X, hdrLinear.Y, 0f, 0f)
                        : new NumericsVector4(intensity, 0f, 0f, 0f);
                    var rotation = probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f
                        ? probe.WorldToProbeRotationUnity
                        : NumericsVector4.UnitW;

                    var sourceInfo = probe.SourceProbeInfo;
                    _reflectionProbes.Add(new CompiledReflectionProbe(
                        probe.WorldPositionUnity,
                        probe.BoxMinUnity,
                        probe.BoxMaxUnity,
                        rotation,
                        intensity,
                        float.IsFinite(probe.BlendDistance) ? MathF.Max(0f, probe.BlendDistance) : 0f,
                        probe.BoxProjection,
                        probe.Importance,
                        probe.Cubemap.Width,
                        probe.Cubemap.MipCount,
                        probe.SourceFormat,
                        gpuTex,
                        hdrLinear,
                        hdrGamma,
                        hdrFallback)
                    {
                        LightLayerMask = probe.LightLayerMask,
                        IsHdrpProbe = sourceInfo?.IsHdrpProbe ?? probe.IsHdrpProbe,
                        IsSphereInfluence = sourceInfo?.IsSphereInfluence ?? probe.IsSphereInfluence,
                        SphereRadius = sourceInfo?.SphereRadius ?? probe.SphereRadius,
                        SphereBlendDistance = sourceInfo?.SphereBlendDistance ?? 0f,
                        BlendDistancePositive = sourceInfo?.BlendDistancePositive ?? default,
                        BlendDistanceNegative = sourceInfo?.BlendDistanceNegative ?? default,
                        ProbeWeight = sourceInfo?.ProbeWeight ?? probe.ProbeWeight
                    });

                    hdrpProbeList.Add(BuildHdrpProbeInfoForEntry(probe, i));
                }

                _hdrpProbeInfos = hdrpProbeList.ToArray();
            }
        }

        private static Scene3DReflectionProbeInfo BuildHdrpProbeInfoForEntry(Scene3DReflectionProbeGpuEntry probe, int index)
        {
            if (probe.SourceProbeInfo is { } source)
            {
                return source;
            }

            var boxCenterUnity = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
            var boxSize = NumericsVector3.Abs(probe.BoxMaxUnity - probe.BoxMinUnity);
            var boxOffsetUnity = boxCenterUnity - probe.WorldPositionUnity;
            var worldPosRh = new NumericsVector3(-probe.WorldPositionUnity.X, probe.WorldPositionUnity.Y, probe.WorldPositionUnity.Z);
            var boxOffsetRh = new NumericsVector3(-boxOffsetUnity.X, boxOffsetUnity.Y, boxOffsetUnity.Z);
            var rot = probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f
                ? new System.Numerics.Quaternion(
                    probe.WorldToProbeRotationUnity.X,
                    probe.WorldToProbeRotationUnity.Y,
                    probe.WorldToProbeRotationUnity.Z,
                    probe.WorldToProbeRotationUnity.W)
                : System.Numerics.Quaternion.Identity;
            var syntheticRef = new Scene3DAssetRef("gpu_probe", index + 1);
            return new Scene3DReflectionProbeInfo(
                Name: $"Probe_{index}",
                WorldPositionRH: worldPosRh,
                BoxSize: boxSize,
                BoxOffsetRH: boxOffsetRh,
                Intensity: probe.Intensity,
                BlendDistance: probe.BlendDistance,
                BoxProjection: probe.BoxProjection,
                Importance: probe.Importance,
                IsHdr: probe.IsHdr,
                Mode: 0,
                IsEnabled: true,
                BakedTexture: syntheticRef,
                CustomBakedTexture: Scene3DAssetRef.Empty)
            {
                WorldToProbeRotationUnity = rot,
                LightLayerMask = probe.LightLayerMask,
                ProbeWeight = probe.ProbeWeight,
                IsSphereInfluence = probe.IsSphereInfluence,
                SphereRadius = probe.SphereRadius,
                IsHdrpProbe = probe.IsHdrpProbe
            };
        }

        public void SetLightmaps(IReadOnlyList<Scene3DLightmapGpuEntry>? lightmaps)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lightmaps.Clear();
            _hasSceneShadowmask = false;
            _environmentResourceRevision++;
            if (lightmaps == null) return;
            foreach (var entry in lightmaps) AddLightmap(entry);
        }

        public void AddLightmap(Scene3DLightmapGpuEntry entry)
        {
            if (entry == null || entry.Index < 0 || entry.ColorLightmap == null) return;
            using (_device.EnterContextScope())
            {
                var colorGpu = GetOrUploadSharedTexture(entry.ColorLightmap, $"unity_Lightmap_{entry.Index}");
                var dirGpu = entry.DirLightmap != null
                    ? GetOrUploadSharedTexture(entry.DirLightmap, $"unity_LightmapInd_{entry.Index}") : default;
                var maskGpu = entry.ShadowMask != null
                    ? GetOrUploadSharedTexture(entry.ShadowMask, $"unity_ShadowMask_{entry.Index}") : default;
                if (maskGpu.Image.IsValid)
                {
                    _hasSceneShadowmask = true;
                }

                var hdrLinear = UrpRenderPipelineProvider.ComputeLightmapHdrParams(entry.ColorFormat, entry.LightmapFormat, linearColorSpace: true);
                var hdrGamma = UrpRenderPipelineProvider.ComputeLightmapHdrParams(entry.ColorFormat, entry.LightmapFormat, linearColorSpace: false);
                float fallbackScale = hdrLinear.X;
                _lightmaps[entry.Index] = new CompiledLightmap(entry.Index, colorGpu, dirGpu, maskGpu, hdrLinear, hdrGamma, fallbackScale);
                _environmentResourceRevision++;
            }
        }

        private void EnsureSkyboxCubeMesh()
        {
            if (_skyboxCubeInitialized)
            {
                return;
            }

            var (vertices, indices) = BuildSkyboxCubeGeometry();
            _skyboxCubeVertices = _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex);
            _skyboxCubeIndices = _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
            var (sphereVertices, sphereIndices) = BuildSkyboxSphereGeometry(slices: 24, stacks: 12);
            _skyboxSphereVertices = _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(sphereVertices, PreviewBufferKind.Vertex);
            _skyboxSphereIndices = _device.CreateBuffer<uint>(sphereIndices, PreviewBufferKind.Index);
            _skyboxSphereIndexCount = sphereIndices.Length;
            _skyboxCubeInitialized = true;
        }

        private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) BuildSkyboxSphereGeometry(int slices, int stacks)
        {
            int vertCount = (stacks + 1) * (slices + 1);
            var vertices = new ShaderPreviewRenderer.Vertex[vertCount];
            var indices = new uint[stacks * slices * 6];
            int vIdx = 0;
            for (int stack = 0; stack <= stacks; stack++)
            {
                float v = (float)stack / stacks;
                float phi = v * MathF.PI;
                float sinPhi = MathF.Sin(phi);
                float cosPhi = MathF.Cos(phi);
                for (int slice = 0; slice <= slices; slice++)
                {
                    float u = (float)slice / slices;
                    float theta = u * (2f * MathF.PI);
                    float sinTheta = MathF.Sin(theta);
                    float cosTheta = MathF.Cos(theta);
                    var pos = new NumericsVector3(sinPhi * cosTheta, cosPhi, sinPhi * sinTheta);
                    var tangent = new NumericsVector3(-sinTheta, 0f, cosTheta);
                    vertices[vIdx++] = new ShaderPreviewRenderer.Vertex(
                        new NumericsVector4(pos, 1f),
                        new NumericsVector4(-pos, 0f),
                        new NumericsVector4(tangent, 1f),
                        NumericsVector4.One,
                        new NumericsVector4(u, 1f - v, 0f, 0f),
                        BlendWeights: NumericsVector4.UnitX);
                }
            }

            int iIdx = 0;
            int ringStride = slices + 1;
            for (int stack = 0; stack < stacks; stack++)
            {
                for (int slice = 0; slice < slices; slice++)
                {
                    uint a = (uint)(stack * ringStride + slice);
                    uint b = (uint)((stack + 1) * ringStride + slice);
                    uint c = (uint)((stack + 1) * ringStride + slice + 1);
                    uint d = (uint)(stack * ringStride + slice + 1);
                    indices[iIdx++] = a;
                    indices[iIdx++] = b;
                    indices[iIdx++] = c;
                    indices[iIdx++] = a;
                    indices[iIdx++] = c;
                    indices[iIdx++] = d;
                }
            }

            return (vertices, indices);
        }

        private static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) BuildSkyboxCubeGeometry()
        {
            (NumericsVector3 Forward, NumericsVector3 Right, NumericsVector3 Up)[] faces =
            [
                (NumericsVector3.UnitZ, -NumericsVector3.UnitX, NumericsVector3.UnitY),
                (-NumericsVector3.UnitZ, NumericsVector3.UnitX, NumericsVector3.UnitY),
                (NumericsVector3.UnitX, NumericsVector3.UnitZ, NumericsVector3.UnitY),
                (-NumericsVector3.UnitX, -NumericsVector3.UnitZ, NumericsVector3.UnitY),
                (NumericsVector3.UnitY, -NumericsVector3.UnitX, -NumericsVector3.UnitZ),
                (-NumericsVector3.UnitY, -NumericsVector3.UnitX, NumericsVector3.UnitZ)
            ];

            (float X, float Y, float U, float V)[] corners =
            [
                (-1f, -1f, 0f, 0f),
                (1f, -1f, 1f, 0f),
                (1f, 1f, 1f, 1f),
                (-1f, 1f, 0f, 1f)
            ];
            uint[] quadIndices = [0, 1, 2, 0, 2, 3];

            var vertices = new ShaderPreviewRenderer.Vertex[24];
            var indices = new uint[36];
            for (int face = 0; face < faces.Length; face++)
            {
                var (forward, right, up) = faces[face];
                for (int i = 0; i < 4; i++)
                {
                    var c = corners[i];
                    var pos = forward + c.X * right + c.Y * up;
                    vertices[face * 4 + i] = new ShaderPreviewRenderer.Vertex(
                        new NumericsVector4(pos, 1f),
                        new NumericsVector4(-forward, 0f),
                        new NumericsVector4(right, 1f),
                        NumericsVector4.One,
                        new NumericsVector4(c.U, c.V, 0f, 0f),
                        BlendWeights: NumericsVector4.UnitX);
                }
                for (int i = 0; i < 6; i++)
                {
                    indices[face * 6 + i] = (uint)(face * 4) + quadIndices[i];
                }
            }

            return (vertices, indices);
        }

        private GpuGraphicsPipelineHandle GetSkyboxPipeline(LegacyShaderPreviewPass pass, SceneGpuPass gpu, bool useDepthTest)
        {
            var key = (pass, useDepthTest);
            if (_skyboxPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var srcState = pass.State;
            // GetOrCreateGraphicsPipeline adapts standard-Z depth states to Reversed-Z (LEqual -> GEqual).
            var zTest = !useDepthTest || srcState.ZTest == ShaderPreviewDepth.Always
                ? ShaderPreviewDepth.Always
                : ShaderPreviewDepth.LEqual;
            var state = srcState with
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = zTest,
                ZWrite = false,
                ZClip = true
            };
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                state,
                gpu.VertexAttributes,
                depthOnly: false,
                frontCounterClockwise: true);
            _skyboxPipelines.Add(key, pipeline);
            return pipeline;
        }

        private static NumericsMatrix4x4 BuildSkyboxViewMatrix(in NumericsMatrix4x4 cameraView)
        {
            var skyView = cameraView;
            skyView.M41 = 0f;
            skyView.M42 = 0f;
            skyView.M43 = 0f;
            skyView.M44 = 1f;
            return skyView;
        }

        private static NumericsMatrix4x4 BuildSkyboxProjectionMatrix(
            in NumericsMatrix4x4 cameraProjection,
            int width,
            int height,
            bool projectToReversedFarPlane)
        {
            const float skyNear = 0.05f;
            const float skyFar = 10f;
            float m11, m22;
            float m31 = 0f, m32 = 0f;
            if (MathF.Abs(cameraProjection.M34) > 0.5f
                && float.IsFinite(cameraProjection.M11) && MathF.Abs(cameraProjection.M11) > 1e-5f
                && float.IsFinite(cameraProjection.M22) && MathF.Abs(cameraProjection.M22) > 1e-5f)
            {
                m11 = cameraProjection.M11;
                m22 = cameraProjection.M22;
                if (float.IsFinite(cameraProjection.M31)) m31 = cameraProjection.M31;
                if (float.IsFinite(cameraProjection.M32)) m32 = cameraProjection.M32;
            }
            else
            {
                float aspect = Math.Max(1, width) / (float)Math.Max(1, height);
                m22 = 1f / MathF.Tan(MathF.PI / 6f); // 60 deg fallback
                m11 = m22 / MathF.Max(aspect, 1e-3f);
            }

            var skyProj = NumericsMatrix4x4.Identity;
            skyProj.M11 = m11;
            skyProj.M22 = m22;
            skyProj.M31 = m31;
            skyProj.M32 = m32;
            if (projectToReversedFarPlane)
            {
                // Project every skybox vertex onto the Reversed-Z far plane (z_ndc = 0.0) so
                // ZTest = GEqual passes only for background pixels untouched by opaque geometry.
                skyProj.M33 = 0f;
                skyProj.M34 = -1f;
                skyProj.M43 = 0f;
                skyProj.M44 = 0f;
            }
            else
            {
                skyProj.M33 = skyNear / (skyFar - skyNear);
                skyProj.M34 = -1f;
                skyProj.M43 = (skyNear * skyFar) / (skyFar - skyNear);
                skyProj.M44 = 0f;
            }
            return skyProj;
        }

        private GpuSamplerHandle EnsureLinearClampSampler()
        {
            if (!_cubemapLinearClampSampler.IsValid)
            {
                _cubemapLinearClampSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 1));
            }
            return _cubemapLinearClampSampler;
        }

        private void EnsureCubemapBakeResources()
        {
            if (_cubemapBakeResourcesInitialized)
            {
                return;
            }

            _skyboxRawCubemap = _device.CreateTexture(new PreviewTextureDesc(
                Width: SkyboxCubemapSize,
                Height: SkyboxCubemapSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: 1,
                ArraySize: 6));

            _bakedSkyboxCubemap = _device.CreateTexture(new PreviewTextureDesc(
                Width: SkyboxCubemapSize,
                Height: SkyboxCubemapSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: SkyboxCubemapMips,
                ArraySize: 6));

            _ = EnsureLinearClampSampler();
            _cubemapPrefilterPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.CubemapPrefilterVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.CubemapPrefilterPs),
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _cubemapPrefilterCb = _device.CreateBuffer<CubemapPrefilterCb>(
                [CubemapPrefilterCb.CreateDefault()],
                PreviewBufferKind.Constant,
                mutable: true);
            _cubemapBakeResourcesInitialized = true;
        }

        private void EnsureDefaultEnvironmentSpecCube()
        {
            if (_defaultEnvSpecCube.Image.IsValid)
            {
                return;
            }

            var studioCube = SoftUniformDefaults.CreateReflectionProbe(new NumericsVector3(0.18f, 0.20f, 0.24f), srgb: true);
            _defaultEnvSpecCube = GetOrUploadSharedTexture(studioCube, "__scene_default_speccube");
        }

        private void ResolveFrameEnvironmentAndBakeIbl(SceneFrameContext frameCtx, CancellationToken token)
        {
            var lighting = frameCtx.SceneLighting;
            var env = lighting?.Environment;
            bool useSceneEnv = lighting != null && (lighting.UseSceneLights || lighting.UsingSceneLights);

            // Real Fog uniforms (linear + gamma; (0,0,0,1) exact no-op when disabled)
            bool fogEnabled = frameCtx.Options.EnableFog && env is { FogEnabled: true, FogMode: > 0 };
            (frameCtx.FogParamsLinear, frameCtx.FogColorLinear) = UrpRenderPipelineProvider.ComputeUnityFogUniforms(env, fogEnabled, linearColorSpace: true);
            (frameCtx.FogParamsGamma, frameCtx.FogColorGamma) = UrpRenderPipelineProvider.ComputeUnityFogUniforms(env, fogEnabled, linearColorSpace: false);
            frameCtx.ActiveFogMode = fogEnabled && env != null ? env.FogMode : 0;

            // Real L2 / Trilight / Flat / Studio SH
            var fallbackAmbient = lighting != null
                ? SanitizeColor(lighting.AmbientColor)
                : new NumericsVector3(0.08f, 0.09f, 0.11f);
            var mainLightForSh = new ShaderPreviewLight(frameCtx.MainLightDirLH, frameCtx.MainLightColorLinear);
            frameCtx.AmbientSh = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(env, fallbackAmbient, mainLightForSh, useSceneEnv);

            if (useSceneEnv && env is { HasRenderSettings: true })
            {
                float ambIntensity = float.IsFinite(env.AmbientIntensity) ? MathF.Max(0f, env.AmbientIntensity) : 1f;
                frameCtx.AmbientSkyLinear = SrgbVectorToLinear(env.AmbientSkyColor) * ambIntensity;
                frameCtx.AmbientEquatorLinear = SrgbVectorToLinear(env.AmbientEquatorColor) * ambIntensity;
                frameCtx.AmbientGroundLinear = SrgbVectorToLinear(env.AmbientGroundColor) * ambIntensity;
            }
            else
            {
                frameCtx.AmbientSkyLinear = UrpRenderPipelineProvider.ComputeAmbientSky(fallbackAmbient);
                frameCtx.AmbientEquatorLinear = UrpRenderPipelineProvider.ComputeAmbientEquator(fallbackAmbient);
                frameCtx.AmbientGroundLinear = UrpRenderPipelineProvider.ComputeAmbientGround(fallbackAmbient);
            }

            float envReflIntensity = useSceneEnv && env is { HasRenderSettings: true } && float.IsFinite(env.ReflectionIntensity)
                ? MathF.Max(0f, env.ReflectionIntensity)
                : 1f;
            frameCtx.ReflectionIntensity = envReflIntensity;

            if (frameCtx.IsHdrpScene)
            {
                ResolveHdrpFrameEnvironment(frameCtx, token);
                return;
            }

            ApplyAdaptiveProbeVolumeToFrame(frameCtx);
            EnsureLppvGpuVolumesBuilt();
            UpdateTemporalAndEffectsFrameState(frameCtx, ResolveActiveCameraId(frameCtx));

            // Environment Reflection Priority:
            // 1. Custom / Generated baked cubemap set via SetEnvironmentReflection
            // 2. Live Skybox-to-Cubemap IBL bake when a real skybox material is set
            // 3. Procedural studio reflection cubemap
            if (_customEnvReflection is { } customEnv)
            {
                float effIntensity = customEnv.Intensity * envReflIntensity;
                frameCtx.DefaultSpecCube = customEnv.Cubemap;
                frameCtx.DefaultSpecCubeHdrLinear = UrpRenderPipelineProvider.ComputeSpecCubeHdrParams(customEnv.Format, effIntensity, customEnv.IsHdr, linearColorSpace: true);
                frameCtx.DefaultSpecCubeHdrGamma = UrpRenderPipelineProvider.ComputeSpecCubeHdrParams(customEnv.Format, effIntensity, customEnv.IsHdr, linearColorSpace: false);
                bool useRgbM = customEnv.IsHdr && !UrpRenderPipelineProvider.IsHdrTextureFormat(customEnv.Format);
                frameCtx.DefaultSpecCubeHdrFallback = useRgbM
                    ? new NumericsVector4(frameCtx.DefaultSpecCubeHdrLinear.X, frameCtx.DefaultSpecCubeHdrLinear.Y, 0f, 0f)
                    : new NumericsVector4(effIntensity, 0f, 0f, 0f);
                return;
            }

            if (_skyboxMaterial != null && frameCtx.Options.UnifiedMode)
            {
                EnsureSkyboxCubemapBaked(frameCtx, token);
                if (_skyboxCubemapBaked)
                {
                    frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(_bakedSkyboxCubemap, _cubemapLinearClampSampler);
                    frameCtx.DefaultSpecCubeHdrLinear = new NumericsVector4(envReflIntensity, 1f, 0f, 0f);
                    frameCtx.DefaultSpecCubeHdrGamma = new NumericsVector4(envReflIntensity, 1f, 0f, 0f);
                    frameCtx.DefaultSpecCubeHdrFallback = new NumericsVector4(envReflIntensity, 0f, 0f, 0f);
                    return;
                }
            }

            if (frameCtx.Options.UnifiedMode)
            {
                EnsureDefaultEnvironmentSpecCube();
                frameCtx.DefaultSpecCube = _defaultEnvSpecCube;
                frameCtx.DefaultSpecCubeHdrLinear = new NumericsVector4(envReflIntensity, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrGamma = new NumericsVector4(envReflIntensity, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrFallback = new NumericsVector4(envReflIntensity, 0f, 0f, 0f);
            }
        }

        private void EnsureSkyboxCubemapBaked(SceneFrameContext frameCtx, CancellationToken token)
        {
            if (_skyboxMaterial == null)
            {
                return;
            }

            bool sunChanged = !_skyboxCubemapBaked
                || _bakedSkyboxGeneration != _skyboxMaterialGeneration
                || NumericsVector3.Dot(_bakedSunDir, frameCtx.MainLightDirLH) < 0.9995f
                || NumericsVector3.DistanceSquared(_bakedSunColor, frameCtx.MainLightColorLinear) > 0.0004f;
            if (!sunChanged)
            {
                return;
            }

            EnsureCubemapBakeResources();
            EnsureSkyboxCubeMesh();

            // 90-degree square Reversed-Z projection for all 6 cubemap faces.
            const float faceNear = 0.05f;
            const float faceFar = 10f;
            var faceProj = NumericsMatrix4x4.Identity;
            faceProj.M11 = 1f;
            faceProj.M22 = 1f;
            faceProj.M33 = faceNear / (faceFar - faceNear);
            faceProj.M34 = -1f;
            faceProj.M43 = (faceNear * faceFar) / (faceFar - faceNear);
            faceProj.M44 = 0f;

            // Exact D3D11 cubemap face bases matching CubemapUvToDir(face, uv) in SceneRendererBuiltinShaders.
            (NumericsVector3 Forward, NumericsVector3 Right, NumericsVector3 Up)[] cubeFaceBases =
            [
                (new(1f, 0f, 0f),  new(0f, 0f, -1f), new(0f, 1f, 0f)),  // 0: +X
                (new(-1f, 0f, 0f), new(0f, 0f, 1f),  new(0f, 1f, 0f)),  // 1: -X
                (new(0f, 1f, 0f),  new(1f, 0f, 0f),  new(0f, 0f, -1f)), // 2: +Y
                (new(0f, -1f, 0f), new(1f, 0f, 0f),  new(0f, 0f, 1f)),  // 3: -Y
                (new(0f, 0f, 1f),  new(1f, 0f, 0f),  new(0f, 1f, 0f)),  // 4: +Z
                (new(0f, 0f, -1f), new(-1f, 0f, 0f), new(0f, 1f, 0f))   // 5: -Z
            ];

            // Step 1: Render skybox shader into all 6 faces of _skyboxRawCubemap (mip 0).
            bool anyFaceRendered = false;
            for (int face = 0; face < 6; face++)
            {
                token.ThrowIfCancellationRequested();
                var (f, r, u) = cubeFaceBases[face];
                var faceView = new NumericsMatrix4x4(
                    r.X, u.X, -f.X, 0f,
                    r.Y, u.Y, -f.Y, 0f,
                    r.Z, u.Z, -f.Z, 0f,
                    0f, 0f, 0f, 1f);

                _device.ClearColor(_skyboxRawCubemap, new NumericsVector4(0.08f, 0.10f, 0.14f, 1f), arraySlice: face, mipLevel: 0);
                if (DrawSkyboxPasses(
                    _skyboxRawCubemap,
                    default,
                    faceView,
                    faceView,
                    faceProj,
                    NumericsVector3.Zero,
                    SkyboxCubemapSize,
                    SkyboxCubemapSize,
                    frameCtx,
                    arraySlice: face,
                    mipSlice: 0,
                    token))
                {
                    anyFaceRendered = true;
                }
            }

            _device.ClearBindings();
            if (!anyFaceRendered)
            {
                _skyboxCubemapBaked = false;
                return;
            }

            // Step 2: Prefilter all 6 faces across 6 roughness mips (0 = crisp pass-through, 1..5 = GGX importance-sampled).
            for (int mip = 0; mip < SkyboxCubemapMips; mip++)
            {
                int mipSize = Math.Max(1, SkyboxCubemapSize >> mip);
                float roughness = mip == 0 ? 0f : mip / (float)(SkyboxCubemapMips - 1);
                uint sampleCount = mip == 0 ? 1u : 32u;

                for (int face = 0; face < 6; face++)
                {
                    token.ThrowIfCancellationRequested();
                    var cb = CubemapPrefilterCb.CreateDefault((uint)face, roughness, SkyboxCubemapSize, sampleCount);
                    _device.UpdateBuffer(_cubemapPrefilterCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));

                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: _bakedSkyboxCubemap,
                        DepthTarget: default,
                        Pipeline: _cubemapPrefilterPipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: mipSize,
                        ViewportHeight: mipSize,
                        RenderTargetArraySlice: face,
                        RenderTargetMipSlice: mip));
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, CubemapPrefilterCb.Slot, _cubemapPrefilterCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.CubemapPrefilterSourceSlot, _skyboxRawCubemap);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.CubemapPrefilterSamplerSlot, _cubemapLinearClampSampler);
                    _device.DrawVertices(3);
                }
            }

            _device.ClearBindings();
            _skyboxCubemapBaked = true;
            _bakedSkyboxGeneration = _skyboxMaterialGeneration;
            _bakedSunDir = frameCtx.MainLightDirLH;
            _bakedSunColor = frameCtx.MainLightColorLinear;
        }

        private bool DrawRealSkybox(
            GpuTextureHandle colorTarget,
            GpuTextureHandle depthTarget,
            SceneFrameContext frameCtx,
            CancellationToken token)
        {
            if (_skyboxMaterial == null)
            {
                return false;
            }

            EnsureSkyboxCubeMesh();
            var skyView = BuildSkyboxViewMatrix(in frameCtx.View);
            var skyProj = BuildSkyboxProjectionMatrix(
                in frameCtx.RenderProjection,
                frameCtx.Width,
                frameCtx.Height,
                projectToReversedFarPlane: depthTarget.IsValid);
            return DrawSkyboxPasses(
                colorTarget,
                depthTarget,
                frameCtx.View,
                skyView,
                skyProj,
                frameCtx.Eye,
                frameCtx.Width,
                frameCtx.Height,
                frameCtx,
                arraySlice: -1,
                mipSlice: 0,
                token);
        }

        private bool DrawSkyboxPasses(
            GpuTextureHandle colorTarget,
            GpuTextureHandle depthTarget,
            NumericsMatrix4x4 worldView,
            NumericsMatrix4x4 skyView,
            NumericsMatrix4x4 skyProj,
            NumericsVector3 skyEye,
            int width,
            int height,
            SceneFrameContext frameCtx,
            int arraySlice,
            int mipSlice,
            CancellationToken token)
        {
            var skyMat = _skyboxMaterial;
            if (skyMat == null)
            {
                return false;
            }

            int vpX = 0;
            int vpY = 0;
            int vpW = width;
            int vpH = height;
            if (arraySlice < 0)
            {
                (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, width, height);
            }

            UpdateSkyboxFrameValues(skyMat, vpW, vpH, frameCtx);
            bool anyDrawn = false;
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;
            bool useDepthTest = depthTarget.IsValid;

            // Force unique per-draw CB refresh id for each cubemap face pass.
            long skyFrameId = ++_frameId;

            for (int i = 0; i < skyMat.Passes.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var compiledPass = skyMat.Passes[i];
                try
                {
                    var pipe = GetSkyboxPipeline(compiledPass.Operation.Pass, compiledPass.Gpu, useDepthTest);
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: colorTarget,
                        DepthTarget: depthTarget,
                        Pipeline: pipe,
                        ViewportX: vpX,
                        ViewportY: vpY,
                        ViewportWidth: vpW,
                        ViewportHeight: vpH,
                        RenderTargetArraySlice: arraySlice,
                        RenderTargetMipSlice: mipSlice));

                    int skyboxSide = compiledPass.Operation.SkyboxSide;
                    if (skyboxSide is >= 0 and < 6)
                    {
                        _device.SetGeometry(_skyboxCubeVertices, _skyboxCubeIndices, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                    }
                    else
                    {
                        _device.SetGeometry(_skyboxSphereVertices, _skyboxSphereIndices, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                    }

                    var dummyDrawCtx = default(DrawContext);
                    BindCompiledStageResourcesRaw(
                        skyMat.Scene,
                        compiledPass,
                        compiledPass.Vertex,
                        ShaderPreviewProgramKind.Vertex,
                        compiledPass.Gpu.UnusedVertexParameter,
                        worldView,
                        skyProj,
                        skyEye,
                        vpW,
                        vpH,
                        frameCtx.Time,
                        frameCtx.DeltaTime,
                        skyFrameId,
                        frameCtx,
                        in dummyDrawCtx);
                    BindCompiledStageResourcesRaw(
                        skyMat.Scene,
                        compiledPass,
                        compiledPass.Fragment,
                        ShaderPreviewProgramKind.Pixel,
                        unusedVertexParameter: null,
                        worldView,
                        skyProj,
                        skyEye,
                        vpW,
                        vpH,
                        frameCtx.Time,
                        frameCtx.DeltaTime,
                        skyFrameId,
                        frameCtx,
                        in dummyDrawCtx);

                    var matrixCache = new DrawMatrixCache
                    {
                        World = NumericsMatrix4x4.CreateTranslation(skyEye),
                        InverseWorld = NumericsMatrix4x4.CreateTranslation(-skyEye),
                        ModelView = skyView,
                        ModelViewProjection = skyView * skyProj,
                        HasInverseWorld = true,
                        HasModelView = true,
                        HasModelViewProjection = true,
                        IsMirrored = false
                    };
                    if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            ref matrixCache, worldView, skyProj, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, isLinear: true);
                    }
                    if (compiledPass.Fragment.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            ref matrixCache, worldView, skyProj, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, isLinear: true);
                    }

                    if (skyboxSide is >= 0 and < 6)
                    {
                        _device.DrawIndexed(6, skyboxSide * 6);
                    }
                    else
                    {
                        _device.DrawIndexed(_skyboxSphereIndexCount, 0);
                    }

                    anyDrawn = true;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                {
                    if (_warnedPassErrors.Add((-999, compiledPass.Operation.Pass.PassName)))
                    {
                        Logger.Warning($"Scene skybox pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                    }
                }
            }

            return anyDrawn;
        }

        private static void UpdateSkyboxFrameValues(CompiledSkyboxMaterial skyMat, int width, int height, SceneFrameContext frameCtx)
        {
            var values = skyMat.FrameValues;
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, 0.05f, 10f, 0.1f);
            values["_ZBufferParams"] = ReversedDepthParameters(0.05f, 10f);
            values["_MainLightPosition"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_MainLightColor"] = new NumericsVector4(frameCtx.MainLightColorLinear, 1f);
            values["_WorldSpaceLightPos0"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_LightColor0"] = new NumericsVector4(frameCtx.MainLightColorLinear, 1f);
            values["unity_FogParams"] = new NumericsVector4(0f, 0f, 0f, 1f);
            values["unity_FogColor"] = frameCtx.FogColorLinear;

            for (int i = 0; i < skyMat.Passes.Length; i++)
            {
                var compiledPass = skyMat.Passes[i];
                if (compiledPass.OwnValuesTarget is { } ownTarget)
                {
                    foreach (var (k, v) in values)
                    {
                        ownTarget[k] = v;
                    }
                    if (compiledPass.Operation.Values is { Count: > 0 } ownValues)
                    {
                        foreach (var (vName, vVal) in ownValues)
                        {
                            ownTarget[vName] = vVal;
                        }
                    }
                }
            }
        }

        private void ResolvePerDrawEnvironment(in Scene3DShaderDraw draw, SceneFrameContext frameCtx, ref DrawContext drawCtx)
        {
            drawCtx.Draw = draw;
            drawCtx.HdrpFirstProbe = null;
            drawCtx.HdrpSecondProbe = null;
            drawCtx.WorldCenterLH = draw.WorldBoundsExtentUnity != default || draw.WorldCenterUnity != default
                ? draw.WorldCenterUnity
                : new NumericsVector3(draw.WorldUnity.M41, draw.WorldUnity.M42, draw.WorldUnity.M43);

            // Lightmap resolution
            if (draw.LightmapIndex >= 0 && _lightmaps.TryGetValue(draw.LightmapIndex, out var lightmap))
            {
                drawCtx.Lightmap = lightmap;
                var st = draw.LightmapScaleOffset;
                drawCtx.LightmapST = (st.X == 0f && st.Y == 0f)
                    ? new NumericsVector4(1f, 1f, 0f, 0f)
                    : st;
            }
            else
            {
                drawCtx.Lightmap = null;
                drawCtx.LightmapST = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            // Dynamic / realtime lightmap resolution
            if (draw.DynamicLightmapIndex >= 0 && _dynamicLightmaps.TryGetValue(draw.DynamicLightmapIndex, out var dynLightmap))
            {
                drawCtx.DynamicLightmap = dynLightmap;
                var dynSt = draw.DynamicLightmapScaleOffset;
                drawCtx.DynamicLightmapST = (dynSt.X == 0f && dynSt.Y == 0f)
                    ? new NumericsVector4(1f, 1f, 0f, 0f)
                    : dynSt;
            }
            else
            {
                drawCtx.DynamicLightmap = null;
                drawCtx.DynamicLightmapST = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            // Shadowmask channel selector applies only when the scene has baked shadowmasks or the main light carries a valid occlusion channel.
            var mainInfo = frameCtx.SceneLighting?.MainLightInfo;
            bool hasShadowmaskOrMainOcc = _hasSceneShadowmask
                || (mainInfo?.OcclusionMaskChannel is >= 0 and <= 3);
            drawCtx.OcclusionMaskSelector = hasShadowmaskOrMainOcc
                ? ResolveOcclusionMaskSelector(mainInfo)
                : NumericsVector4.Zero;

            // Per-draw Light Probe / LPPV evaluation for non-lightmapped dynamic objects
            var probeAnchorUnity = draw.HasProbeAnchor ? draw.ProbeAnchorWorldUnity : drawCtx.WorldCenterLH;
            if (draw.LightmapIndex < 0 && draw.LightProbeUsage == 2)
            {
                drawCtx.Lppv = ResolveLppvVolumeForDraw(in draw, probeAnchorUnity);
                drawCtx.HasProbeSh = false;
                drawCtx.ProbeSh = default;
                drawCtx.ProbesOcclusion = NumericsVector4.One;
            }
            else if (draw.LightmapIndex < 0 && draw.LightProbeUsage == 1 && _lightProbeField != null)
            {
                drawCtx.Lppv = null;
                drawCtx.HasProbeSh = TryEvaluateLightProbeForDraw(in draw, probeAnchorUnity, out drawCtx.ProbeSh, out drawCtx.ProbesOcclusion);
                if (!hasShadowmaskOrMainOcc)
                {
                    drawCtx.ProbesOcclusion = NumericsVector4.One;
                }
            }
            else
            {
                drawCtx.Lppv = null;
                drawCtx.HasProbeSh = false;
                drawCtx.ProbeSh = default;
                drawCtx.ProbesOcclusion = NumericsVector4.One;
            }

            bool hdrpLit = frameCtx.HasHdrpLitDraws && draw.IsFallbackPbr && GetFallbackMaterialByKey(draw.MaterialKey).IsLit;
            bool filterHdrpLayers = frameCtx.IsHdrpScene && (frameCtx.ResolvedHdrpFrameSettings ?? frameCtx.SceneLighting?.Environment?.HdrpSettings) is { LightLayers: true };
            uint drawLayerMask = filterHdrpLayers ? draw.RenderingLayerMask : uint.MaxValue;
            ResolveReflectionProbes(in draw, probeAnchorUnity, hdrpLit, out var probe0, out var probe1, out var blendWeight0, drawLayerMask);

            if (hdrpLit)
            {
                if (probe0 != null && probe0.HdrpVisibleRender == _renderCallSeq)
                {
                    if (!probe0.HdrpProjection.IsValid)
                        throw new InvalidOperationException("HDRP reflection probe was not prepared for this draw.");
                    drawCtx.SpecCube = new ShaderPreviewRenderer.GpuTexture(probe0.HdrpProjection, _cubemapLinearClampSampler);
                    drawCtx.SpecCubeHdrFallback = probe0.HdrpProjectionParams;
                    // A negative first padding selects spatial weights, including the edge of a single volume.
                    bool spatial = draw.ReflectionProbeIndex < 0 || draw.UseHdrpProbeVolumes;
                    drawCtx.HdrpFirstProbe = probe0;
                    if (spatial)
                    {
                        drawCtx.SpecCubeHdrFallback.Z *= -1f;
                    }
                    else
                    {
                        drawCtx.SpecCubeHdrFallback.X *= blendWeight0;
                    }
                    if (probe1 != null && probe1.HdrpVisibleRender == _renderCallSeq)
                    {
                        if (!probe1.HdrpProjection.IsValid)
                            throw new InvalidOperationException("Second HDRP reflection probe was not prepared for this draw.");
                        drawCtx.HdrpSecondProbe = probe1;
                        drawCtx.SpecCubeHdrFallback.Y = probe1.HdrpProjectionParams.X * (spatial ? 1f : 1f - blendWeight0);
                        drawCtx.SpecCubeHdrFallback.W = probe1.HdrpProjectionParams.Z;
                    }
                }
                else
                {
                    drawCtx.SpecCube = frameCtx.HdrpSceneReflection;
                    drawCtx.SpecCubeHdrFallback = frameCtx.HdrpSceneReflectionParams;
                }
                return;
            }

            if (probe0 != null)
            {
                bool hasSecond = probe1 != null;
                var q0 = new System.Numerics.Quaternion(probe0.Rotation.X, probe0.Rotation.Y, probe0.Rotation.Z, probe0.Rotation.W);
                var q1 = hasSecond
                    ? new System.Numerics.Quaternion(probe1!.Rotation.X, probe1.Rotation.Y, probe1.Rotation.Z, probe1.Rotation.W)
                    : q0;

                var packedLinear = UrpRenderPipelineProvider.PackDualReflectionProbeUniforms(
                    boxMin0LH: probe0.BoxMinUnity,
                    boxMax0LH: probe0.BoxMaxUnity,
                    probePos0LH: probe0.WorldPositionUnity,
                    rotation0: q0,
                    blendDistance0: probe0.BlendDistance,
                    boxProjection0: probe0.BoxProjection,
                    importance0: probe0.Importance,
                    hdr0: probe0.HdrLinear,
                    hasSecondProbe: hasSecond,
                    boxMin1LH: hasSecond ? probe1!.BoxMinUnity : probe0.BoxMinUnity,
                    boxMax1LH: hasSecond ? probe1!.BoxMaxUnity : probe0.BoxMaxUnity,
                    probePos1LH: hasSecond ? probe1!.WorldPositionUnity : probe0.WorldPositionUnity,
                    rotation1: q1,
                    blendDistance1: hasSecond ? probe1!.BlendDistance : probe0.BlendDistance,
                    boxProjection1: hasSecond ? probe1!.BoxProjection : probe0.BoxProjection,
                    importance1: hasSecond ? probe1!.Importance : probe0.Importance,
                    hdr1: hasSecond ? probe1!.HdrLinear : probe0.HdrLinear,
                    blendWeight0: blendWeight0);

                drawCtx.SpecCube = probe0.Cubemap;
                drawCtx.HdrpFirstProbe = probe0;
                drawCtx.HdrpSecondProbe = hasSecond ? probe1 : null;
                drawCtx.SpecCubeHdrLinear = packedLinear.SpecCube0Hdr;
                drawCtx.SpecCubeHdrGamma = probe0.HdrGamma;
                drawCtx.SpecCubeHdrFallback = probe0.HdrFallback;
                drawCtx.SpecCubeBoxMin = packedLinear.SpecCube0BoxMin;
                drawCtx.SpecCubeBoxMax = packedLinear.SpecCube0BoxMax;
                drawCtx.SpecCubeProbePos = packedLinear.SpecCube0ProbePosition;
                drawCtx.SpecCubeRotation = packedLinear.SpecCube0Rotation;

                drawCtx.SpecCube1 = hasSecond ? probe1!.Cubemap : probe0.Cubemap;
                drawCtx.SpecCube1HdrLinear = packedLinear.SpecCube1Hdr;
                drawCtx.SpecCube1HdrGamma = hasSecond ? probe1!.HdrGamma : probe0.HdrGamma;
                drawCtx.SpecCube1BoxMin = packedLinear.SpecCube1BoxMin;
                drawCtx.SpecCube1BoxMax = packedLinear.SpecCube1BoxMax;
                drawCtx.SpecCube1ProbePos = packedLinear.SpecCube1ProbePosition;
                drawCtx.SpecCube1Rotation = packedLinear.SpecCube1Rotation;
                if (!hasSecond && draw.ReflectionProbeUsage == 2 && frameCtx.DefaultSpecCube.Image.IsValid)
                {
                    drawCtx.SpecCubeBoxMin.W = blendWeight0;
                    drawCtx.SpecCube1 = frameCtx.DefaultSpecCube;
                    drawCtx.SpecCube1HdrLinear = frameCtx.DefaultSpecCubeHdrLinear;
                    drawCtx.SpecCube1HdrGamma = frameCtx.DefaultSpecCubeHdrGamma;
                    drawCtx.SpecCube1ProbePos = NumericsVector4.Zero;
                    drawCtx.SpecCube1Rotation = NumericsVector4.UnitW;
                }
            }
            else
            {
                drawCtx.SpecCube = frameCtx.DefaultSpecCube;
                drawCtx.SpecCubeHdrLinear = frameCtx.DefaultSpecCubeHdrLinear;
                drawCtx.SpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrGamma;
                drawCtx.SpecCubeHdrFallback = frameCtx.DefaultSpecCubeHdrFallback;
                drawCtx.SpecCubeBoxMin = new NumericsVector4(-1000f, -1000f, -1000f, 1f);
                drawCtx.SpecCubeBoxMax = new NumericsVector4(1000f, 1000f, 1000f, 1e-4f);
                drawCtx.SpecCubeProbePos = NumericsVector4.Zero;
                drawCtx.SpecCubeRotation = NumericsVector4.UnitW;

                drawCtx.SpecCube1 = frameCtx.DefaultSpecCube;
                drawCtx.SpecCube1HdrLinear = frameCtx.DefaultSpecCubeHdrLinear;
                drawCtx.SpecCube1HdrGamma = frameCtx.DefaultSpecCubeHdrGamma;
                drawCtx.SpecCube1BoxMin = new NumericsVector4(-1000f, -1000f, -1000f, 0f);
                drawCtx.SpecCube1BoxMax = new NumericsVector4(1000f, 1000f, 1000f, 1e-4f);
                drawCtx.SpecCube1ProbePos = NumericsVector4.Zero;
                drawCtx.SpecCube1Rotation = NumericsVector4.UnitW;
            }
        }

        private void ResolveReflectionProbes(in Scene3DShaderDraw draw, NumericsVector3 center, bool hdrpLit,
            out CompiledReflectionProbe? probe0, out CompiledReflectionProbe? probe1, out float blendWeight0,
            uint renderingLayerMask = uint.MaxValue)
        {
            probe0 = probe1 = null;
            blendWeight0 = 1f;
            if (draw.ReflectionProbeUsage == 0)
                return;
            if (draw.ReflectionProbeIndex >= 0 && draw.ReflectionProbeIndex < _reflectionProbes.Count)
            {
                var p0 = _reflectionProbes[draw.ReflectionProbeIndex];
                if ((p0.LightLayerMask & renderingLayerMask) != 0u)
                {
                    probe0 = p0;
                    if (draw.ReflectionProbeUsage == 2 && float.IsFinite(draw.ReflectionProbeBlendWeight))
                        blendWeight0 = Math.Clamp(draw.ReflectionProbeBlendWeight, 0f, 1f);
                }
                if (draw.SecondaryReflectionProbeIndex >= 0
                    && draw.SecondaryReflectionProbeIndex < _reflectionProbes.Count
                    && draw.SecondaryReflectionProbeIndex != draw.ReflectionProbeIndex)
                {
                    var p1 = _reflectionProbes[draw.SecondaryReflectionProbeIndex];
                    if ((p1.LightLayerMask & renderingLayerMask) != 0u)
                    {
                        if (probe0 == null)
                        {
                            probe0 = p1;
                            blendWeight0 = 1f;
                        }
                        else
                        {
                            probe1 = p1;
                            blendWeight0 = float.IsFinite(draw.ReflectionProbeBlendWeight)
                                ? Math.Clamp(draw.ReflectionProbeBlendWeight, 0f, 1f)
                                : 1f;
                        }
                    }
                }
            }
            if (probe0 == null && _reflectionProbes.Count > 0)
            {
                SelectDualReflectionProbesAtPoint(center, hdrpLit, out probe0, out probe1, out blendWeight0, renderingLayerMask);
            }
            if (draw.ReflectionProbeUsage == 3)
            {
                probe1 = null;
                blendWeight0 = 1f;
            }
            if (!hdrpLit || probe1 == null)
                return;

            bool spatial = draw.ReflectionProbeIndex < 0 || draw.UseHdrpProbeVolumes;
            if (probe1.HdrpVisibleRender != _renderCallSeq || (!spatial && blendWeight0 == 1f))
                probe1 = null;
            if (probe0 == null || probe0.HdrpVisibleRender != _renderCallSeq || (!spatial && blendWeight0 == 0f))
            {
                probe0 = probe1;
                probe1 = null;
                blendWeight0 = 1f - blendWeight0;
            }
        }

        private void SelectDualReflectionProbesAtPoint(
            NumericsVector3 center,
            bool hdrpLit,
            out CompiledReflectionProbe? primary,
            out CompiledReflectionProbe? secondary,
            out float primaryBlendWeight,
            uint renderingLayerMask = uint.MaxValue)
        {
            primary = null;
            secondary = null;
            primaryBlendWeight = 1f;

            int best0Importance = int.MinValue;
            float best0Shell = -1f;
            float best0Vol = float.PositiveInfinity;
            float best0DistSq = float.PositiveInfinity;

            int best1Importance = int.MinValue;
            float best1Shell = -1f;
            float best1Vol = float.PositiveInfinity;
            float best1DistSq = float.PositiveInfinity;

            for (int i = 0; i < _reflectionProbes.Count; i++)
            {
                var probe = _reflectionProbes[i];
                if (hdrpLit && probe.HdrpVisibleRender != _renderCallSeq)
                    continue;
                if (renderingLayerMask != uint.MaxValue && (probe.LightLayerMask & renderingLayerMask) == 0u)
                    continue;
                var boxCenter = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
                var halfExt = NumericsVector3.Abs(probe.BoxMaxUnity - probe.BoxMinUnity) * 0.5f;
                var r = probe.Rotation;
                var q = r.LengthSquared() > 1e-8f
                    ? new System.Numerics.Quaternion(r.X, r.Y, r.Z, r.W)
                    : System.Numerics.Quaternion.Identity;

                float shellWeight;
                float vol;
                if (probe.IsHdrpProbe && hdrpLit)
                {
                    shellWeight = AssetStudio.Avalonia.Services.Scene3D.SceneReflectionProbes.EvaluateHdrpProbeInfluenceWeight(
                        center,
                        boxCenter,
                        halfExt,
                        q,
                        probe.IsSphereInfluence,
                        probe.SphereRadius,
                        probe.IsHdrpProbe,
                        probe.BlendDistance,
                        probe.BlendDistancePositive,
                        probe.BlendDistanceNegative,
                        probe.SphereBlendDistance,
                        probe.ProbeWeight,
                        out bool inside);
                    if (!inside || shellWeight <= 1e-4f)
                    {
                        continue;
                    }
                    vol = probe.IsSphereInfluence
                        ? (4f / 3f) * MathF.PI * probe.SphereRadius * probe.SphereRadius * probe.SphereRadius
                        : 8f * halfExt.X * halfExt.Y * halfExt.Z;
                }
                else
                {
                    var point = center;
                    if (r.LengthSquared() > 1e-8f && r != NumericsVector4.UnitW)
                    {
                        point = NumericsVector3.Transform(center - boxCenter, q) + boxCenter;
                    }

                    float blendDist = float.IsFinite(probe.BlendDistance) && probe.BlendDistance > 1e-4f
                        ? probe.BlendDistance
                        : 0f;
                    var pad = new NumericsVector3(blendDist);
                    var expMin = probe.BoxMinUnity - pad;
                    var expMax = probe.BoxMaxUnity + pad;
                    if (point.X < expMin.X || point.X > expMax.X
                        || point.Y < expMin.Y || point.Y > expMax.Y
                        || point.Z < expMin.Z || point.Z > expMax.Z)
                    {
                        continue;
                    }

                    if (blendDist <= 1e-4f)
                    {
                        shellWeight = 1f;
                    }
                    else
                    {
                        var dLow = point - expMin;
                        var dHigh = expMax - point;
                        float minEdge = MathF.Min(
                            MathF.Min(dLow.X, dHigh.X),
                            MathF.Min(MathF.Min(dLow.Y, dHigh.Y), MathF.Min(dLow.Z, dHigh.Z)));
                        float t = Math.Clamp(minEdge / blendDist, 0f, 1f);
                        shellWeight = t * t * (3f - 2f * t);
                    }
                    vol = 8f * halfExt.X * halfExt.Y * halfExt.Z;
                }

                float distSq = NumericsVector3.DistanceSquared(center, boxCenter);

                bool betterThan0 = IsBetterProbeCandidate(
                    probe.Importance, shellWeight, vol, distSq,
                    best0Importance, best0Shell, best0Vol, best0DistSq);
                if (betterThan0)
                {
                    secondary = primary;
                    best1Importance = best0Importance;
                    best1Shell = best0Shell;
                    best1Vol = best0Vol;
                    best1DistSq = best0DistSq;

                    primary = probe;
                    best0Importance = probe.Importance;
                    best0Shell = shellWeight;
                    best0Vol = vol;
                    best0DistSq = distSq;
                }
                else if (IsBetterProbeCandidate(
                    probe.Importance, shellWeight, vol, distSq,
                    best1Importance, best1Shell, best1Vol, best1DistSq))
                {
                    secondary = probe;
                    best1Importance = probe.Importance;
                    best1Shell = shellWeight;
                    best1Vol = vol;
                    best1DistSq = distSq;
                }
            }

            if (primary != null && secondary != null)
            {
                if (best0Importance > best1Importance)
                {
                    primaryBlendWeight = Math.Clamp(best0Shell, 0f, 1f);
                }
                else
                {
                    float s0 = MathF.Max(best0Shell, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best0DistSq)) + 0.05f);
                    float s1 = MathF.Max(best1Shell, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best1DistSq)) + 0.05f);
                    primaryBlendWeight = Math.Clamp(s0 / MathF.Max(s0 + s1, 1e-5f), 0f, 1f);
                }
            }
        }

        private static bool IsBetterProbeCandidate(
            int importance, float shell, float vol, float distSq,
            int otherImportance, float otherShell, float otherVol, float otherDistSq)
        {
            if (importance != otherImportance) return importance > otherImportance;
            if (MathF.Abs(shell - otherShell) > 1e-4f) return shell > otherShell;
            if (MathF.Abs(vol - otherVol) > 1e-3f) return vol < otherVol;
            return distSq < otherDistSq;
        }

        private static NumericsVector3 SrgbVectorToLinear(NumericsVector3 srgb) => new(
            SrgbToLinearChannel(float.IsFinite(srgb.X) ? srgb.X : 0f),
            SrgbToLinearChannel(float.IsFinite(srgb.Y) ? srgb.Y : 0f),
            SrgbToLinearChannel(float.IsFinite(srgb.Z) ? srgb.Z : 0f));

        private void DisposeEnvironmentResources()
        {
            if (_skyboxMaterial != null)
            {
                foreach (var cb in _skyboxMaterial.OwnedConstantBuffers)
                {
                    ReleaseBuffer(cb);
                }
                _skyboxMaterial = null;
            }

            InvalidateProbeAtlas();
            ReleaseSampler(_probeAtlasSampler);
            ReleaseBuffer(_probeBlitConstants);
            ReleaseBuffer(_skyboxCubeVertices);
            ReleaseBuffer(_skyboxCubeIndices);
            ReleaseBuffer(_skyboxSphereVertices);
            ReleaseBuffer(_skyboxSphereIndices);
            ReleaseTexture(_skyboxRawCubemap);
            ReleaseTexture(_bakedSkyboxCubemap);
            ReleaseSampler(_cubemapLinearClampSampler);
            ReleaseBuffer(_cubemapPrefilterCb);

            ReleaseGraphicsPipeline(_probeAtlasPipeline);
            _probeAtlasPipeline = default;
            ReleaseGraphicsPipeline(_cubemapPrefilterPipeline);
            _cubemapPrefilterPipeline = default;
            _probeAtlasSampler = default;
            _probeBlitConstants = default;
            _skyboxCubeVertices = default;
            _skyboxCubeIndices = default;
            _skyboxSphereVertices = default;
            _skyboxSphereIndices = default;
            _skyboxSphereIndexCount = 0;
            _skyboxCubeInitialized = false;
            _skyboxRawCubemap = default;
            _bakedSkyboxCubemap = default;
            _cubemapLinearClampSampler = default;
            _cubemapPrefilterCb = default;
            _cubemapBakeResourcesInitialized = false;
            _skyboxCubemapBaked = false;
            _bakedSkyboxGeneration = -1;
            _customEnvReflection = null;
            _defaultEnvSpecCube = default;
            foreach (var pipeline in _skyboxPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _skyboxPipelines.Clear();
            _reflectionProbes.Clear();
            _planarReflectionProbes.Clear();
            _autoPlanarReflectionProbes.Clear();
            _adaptiveProbeVolume = null;
            _adaptiveProbeVolumeGeneration++;
            _hdrpProbeInfos = [];
            _lightmaps.Clear();
            _hasSceneShadowmask = false;
            ResetEnvironmentGiState();
            DisposeApvStencilResources();
        }
    }
}
