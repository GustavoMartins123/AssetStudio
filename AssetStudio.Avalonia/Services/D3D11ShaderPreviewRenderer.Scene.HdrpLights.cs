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

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct HdrpGpuLight(
            Vec4 PositionRange,
            Vec4 ColorLayers,
            Vec4 ForwardAngle,
            Vec4 Attenuation,
            Vec4 ShadowTintDimmer,
            Vec4 ShadowMeta,
            Vec4 RightIesCut,
            Vec4 UpCookieMode,
            Vec4 Size,
            Vec4 CookieScaleOffset);
        private readonly record struct PreparedHdrpLight(
            int SourceIndex,
            int GpuLightType,
            Vec3 PositionOrNegForward,
            Vec3 BoundCenterLH,
            float BoundRadius,
            Vec3 LinearColorIntensity,
            Vec4 ForwardAngleScale,
            Vec4 Attenuation,
            Vec4 RightIesCut,
            Vec4 UpCookieMode,
            Vec4 Size,
            Vec4 CookieScaleOffset,
            float Range,
            float Scale,
            float FadeDistance,
            float FadeDistanceSq,
            float InnerFadeSq,
            float InvFadeBand,
            float LayersBits,
            bool IsDirectional,
            bool HasFade);
        private HdrpGpuLight[] _hdrpLights = [];
        private int[] _hdrpVisibleLightSourceIndices = [];
        private int _hdrpVisibleLightCount;
        private int _hdrpVisibleTileCount;
        private long _hdrpTilesPreparedFrameId;
        private long _hdrpTileCookieVersion = -1;
        private long _hdrpLightTileVersion;
        private PreparedHdrpLight[] _hdrpPreparedLights = [];
        private int _hdrpPreparedLightCount;
        private uint[] _hdrpTileMasks = [];
        private GpuBufferHandle _hdrpLightBuffer, _hdrpTileBuffer;
        private int _hdrpLightBufferBytes, _hdrpTileBufferBytes;
        private (Mat4 ViewProjection, Vec3 Eye, int Width, int Height, bool ShadowsActive, long CookieVersion) _hdrpTileCamera;
        private Scene3DLightInfo[]? _hdrpTileLights;
        private uint _hdrpTileWords;
        private GpuBufferHandle _hdrpDirectionalLightsBuffer;
        private int _hdrpDirectionalLightsBufferBytes;
        private GpuBufferHandle _hdrpDirectionalLightsBuffer176;
        private int _hdrpDirectionalLightsBuffer176Bytes;
        private byte[] _hdrpDirectionalLightsScratch = [];
        private byte[] _hdrpDirectionalLightsScratch176 = [];
        private long _hdrpDirectionalLightsVersion;
        private long _hdrpDirectionalLights176Version = -1;
        private uint _hdrpDirectionalLightCount;
        private bool _hdrpDirectionalLightsInitialized;
        private bool _hdrpDirectionalCachedUseSceneLights;
        private Scene3DLightInfo? _hdrpDirectionalCachedMainLight;
        private Scene3DLightInfo[]? _hdrpDirectionalCachedAdditionalLights;
        private Vec3 _hdrpDirectionalCachedFallbackDirLH;
        private Vec3 _hdrpDirectionalCachedFallbackColorLinear;
        private bool _hdrpDirectionalCachedShadowActive;
        private int _hdrpDirectionalCachedShadowIndex;
        private float _hdrpDirectionalCachedShadowDimmer;
        private Vec3 _hdrpDirectionalCachedShadowTintLinear;
        private float _hdrpDirectionalCachedShadowPenumbraTint;

        private GpuBufferHandle _hdrpForwardLightDatasBuffer;
        private int _hdrpForwardLightDatasBufferBytes;
        private byte[] _hdrpForwardLightDatasScratch = [];
        private long _hdrpForwardLightDatasVersion = -1;

        private GpuBufferHandle GetOrUpdateHdrpDirectionalLightsBuffer(int declaredStride)
        {
            if (declaredStride != HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17)
            {
                return _hdrpDirectionalLightsBuffer;
            }

            if (_hdrpDirectionalLightsBuffer176.IsValid && _hdrpDirectionalLights176Version == _hdrpDirectionalLightsVersion)
            {
                return _hdrpDirectionalLightsBuffer176;
            }

            const int stride176 = HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17;
            int count = (int)_hdrpDirectionalLightCount;
            int uploadBytes = Math.Max(1, count) * stride176;
            if (_hdrpDirectionalLightsScratch176.Length < uploadBytes)
            {
                _hdrpDirectionalLightsScratch176 = new byte[uploadBytes];
            }

            if (count == 0)
            {
                _hdrpDirectionalLightsScratch176.AsSpan(0, stride176).Clear();
            }
            else if (_hdrpDirectionalCachedUseSceneLights)
            {
                int slot = 0;
                if (_hdrpDirectionalCachedMainLight is { Kind: LightType.Directional, IsRealtimeContributor: true } mainLight)
                {
                    WriteSceneDirectionalLightWithStride(
                        _hdrpDirectionalLightsScratch176.AsSpan(slot++ * stride176, stride176),
                        mainLight,
                        shadowIndex: _hdrpDirectionalCachedShadowIndex,
                        shadowTintLinear: _hdrpDirectionalCachedShadowTintLinear,
                        shadowDimmer: _hdrpDirectionalCachedShadowDimmer,
                        penumbraTint: _hdrpDirectionalCachedShadowPenumbraTint);
                }
                var addLights = _hdrpDirectionalCachedAdditionalLights;
                if (addLights != null)
                {
                    for (int i = 0; i < addLights.Length && slot < count; i++)
                    {
                        var l = addLights[i];
                        if (l.Kind == LightType.Directional && l.IsRealtimeContributor)
                        {
                            WriteSceneDirectionalLightWithStride(
                                _hdrpDirectionalLightsScratch176.AsSpan(slot++ * stride176, stride176),
                                l,
                                shadowIndex: -1,
                                shadowTintLinear: default,
                                shadowDimmer: 0f,
                                penumbraTint: 0f);
                        }
                    }
                }
            }
            else
            {
                HdrpRenderPipelineProvider.WriteDirectionalLightDataHdrp17(
                    _hdrpDirectionalLightsScratch176.AsSpan(0, stride176),
                    forwardLH: -_hdrpDirectionalCachedFallbackDirLH,
                    linearColorIntensity: _hdrpDirectionalCachedFallbackColorLinear,
                    lightLayers: uint.MaxValue,
                    affectDiffuse: true,
                    affectSpecular: true,
                    shadowIndex: _hdrpDirectionalCachedShadowIndex,
                    shadowTintLinear: _hdrpDirectionalCachedShadowTintLinear,
                    shadowDimmer: _hdrpDirectionalCachedShadowDimmer,
                    penumbraTint: _hdrpDirectionalCachedShadowPenumbraTint);
            }

            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpDirectionalLightsBuffer176,
                ref _hdrpDirectionalLightsBuffer176Bytes,
                _hdrpDirectionalLightsScratch176.AsSpan(0, uploadBytes),
                stride176);
            _hdrpDirectionalLights176Version = _hdrpDirectionalLightsVersion;
            return _hdrpDirectionalLightsBuffer176;
        }

        private GpuBufferHandle GetOrUpdateHdrpForwardLightDatasBuffer(SceneFrameContext frameCtx)
        {
            if (_hdrpTilesPreparedFrameId != frameCtx.FrameId)
            {
                PrepareHdrpLightTiles(frameCtx);
            }
            if (_hdrpForwardLightDatasBuffer.IsValid && _hdrpForwardLightDatasVersion == _hdrpLightTileVersion)
            {
                return _hdrpForwardLightDatasBuffer;
            }

            const int stride = HdrpRenderPipelineProvider.PunctualLightDataStride;
            int count = _hdrpVisibleLightCount;
            int uploadBytes = Math.Max(1, count) * stride;
            if (_hdrpForwardLightDatasScratch.Length < uploadBytes)
            {
                _hdrpForwardLightDatasScratch = new byte[uploadBytes];
            }

            if (count == 0)
            {
                _hdrpForwardLightDatasScratch.AsSpan(0, stride).Clear();
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    ref readonly var gl = ref _hdrpLights[i];
                    int lightType = unchecked((int)BitConverter.SingleToUInt32Bits(gl.ShadowMeta.Y));
                    int shadowIdx = unchecked((int)BitConverter.SingleToUInt32Bits(gl.ShadowMeta.X));
                    uint layers = BitConverter.SingleToUInt32Bits(gl.ColorLayers.W);
                    uint lobes = BitConverter.SingleToUInt32Bits(gl.Attenuation.W);
                    int cookieMode = unchecked((int)BitConverter.SingleToUInt32Bits(gl.UpCookieMode.W));
                    bool isArea = lightType is HdrpRenderPipelineProvider.HdrpLightTypeTube
                        or HdrpRenderPipelineProvider.HdrpLightTypeRectangle
                        or HdrpRenderPipelineProvider.HdrpLightTypeDisc;

                    HdrpRenderPipelineProvider.WritePunctualLightData(
                        _hdrpForwardLightDatasScratch.AsSpan(i * stride, stride),
                        lightType: lightType,
                        positionRWS: new Vec3(gl.PositionRange.X, gl.PositionRange.Y, gl.PositionRange.Z),
                        forwardLH: new Vec3(gl.ForwardAngle.X, gl.ForwardAngle.Y, gl.ForwardAngle.Z),
                        linearColorIntensity: new Vec3(gl.ColorLayers.X, gl.ColorLayers.Y, gl.ColorLayers.Z),
                        range: gl.ShadowMeta.W,
                        lightLayers: layers,
                        angleScale: gl.ForwardAngle.W,
                        angleOffset: gl.Attenuation.X,
                        rangeAttenuationScale: MathF.Max(0f, gl.PositionRange.W),
                        rangeAttenuationBias: gl.Attenuation.Y,
                        radiusSq: gl.Attenuation.Z,
                        affectDiffuse: (lobes & 1u) != 0u,
                        affectSpecular: (lobes & 2u) != 0u,
                        shadowIndex: shadowIdx,
                        shadowTintLinear: new Vec3(gl.ShadowTintDimmer.X, gl.ShadowTintDimmer.Y, gl.ShadowTintDimmer.Z),
                        shadowDimmer: gl.ShadowTintDimmer.W,
                        penumbraTint: gl.ShadowMeta.Z,
                        rightLH: new Vec3(gl.RightIesCut.X, gl.RightIesCut.Y, gl.RightIesCut.Z),
                        upLH: new Vec3(gl.UpCookieMode.X, gl.UpCookieMode.Y, gl.UpCookieMode.Z),
                        size: isArea ? gl.Size : null,
                        cookieMode: cookieMode,
                        cookieScaleOffset: gl.CookieScaleOffset,
                        iesCut: gl.RightIesCut.W);
                }
            }

            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpForwardLightDatasBuffer,
                ref _hdrpForwardLightDatasBufferBytes,
                _hdrpForwardLightDatasScratch.AsSpan(0, uploadBytes),
                stride);
            _hdrpForwardLightDatasVersion = _hdrpLightTileVersion;
            return _hdrpForwardLightDatasBuffer;
        }

        private void WriteSceneDirectionalLightWithStride(
            Span<byte> dest,
            Scene3DLightInfo light,
            int shadowIndex,
            Vec3 shadowTintLinear,
            float shadowDimmer,
            float penumbraTint)
        {
            var forward = light.EffectiveDirectionRH;
            forward.X = -forward.X;
            var linearColor = SrgbVectorToLinear(light.EffectiveColorRgb) * light.Intensity;
            int cookieMode = 0;
            Vec4 cookieRect = default;
            if (TryResolveHdrpCookieRect(light.Hdrp?.CookieTextureRef, out var resolvedRect))
            {
                cookieRect = resolvedRect;
                cookieMode = light.Hdrp is { CookieMode: > 0 } hd ? hd.CookieMode : 2;
            }
            HdrpRenderPipelineProvider.WriteDirectionalLightData(
                dest,
                forwardLH: forward,
                linearColorIntensity: linearColor,
                lightLayers: light.RenderingLayerMask,
                affectDiffuse: light.Hdrp?.AffectDiffuse ?? true,
                affectSpecular: light.Hdrp?.AffectSpecular ?? true,
                shadowIndex: shadowIndex,
                shadowTintLinear: shadowTintLinear,
                shadowDimmer: shadowDimmer,
                penumbraTint: penumbraTint,
                shadowMaskChannel: light.Hdrp?.ShadowMaskChannel ?? light.OcclusionMaskChannel,
                cookieMode: cookieMode,
                cookieScaleOffset: cookieRect);
        }

        private void PrepareHdrpDirectionalLights(SceneFrameContext frame)
        {
            var lighting = frame.SceneLighting;
            bool useSceneLights = lighting is { UseSceneLights: true };
            var mainLight = useSceneLights ? lighting!.MainLightInfo : null;
            var additionalLights = useSceneLights ? lighting!.AdditionalLights : null;
            int additionalCount = additionalLights?.Count ?? 0;
            var fallbackDirLH = useSceneLights ? default : frame.MainLightDirLH;
            var fallbackColor = useSceneLights ? default : frame.MainLightColorLinear;
            bool dirShadowActive = frame.HdrpDirectionalShadowActive;
            int dirShadowIndex = dirShadowActive ? frame.HdrpDirectionalShadowIndex : -1;
            float dirShadowDimmer = dirShadowActive ? frame.HdrpDirectionalShadowDimmer : 0f;
            var dirShadowTint = dirShadowActive ? frame.HdrpDirectionalShadowTintLinear : default;
            float dirShadowPenumbra = dirShadowActive ? frame.HdrpDirectionalShadowPenumbraTint : 0f;

            if (_hdrpDirectionalLightsInitialized
                && _hdrpDirectionalLightsBuffer.IsValid
                && _hdrpDirectionalCachedUseSceneLights == useSceneLights
                && Equals(_hdrpDirectionalCachedMainLight, mainLight)
                && AdditionalLightsEqual(_hdrpDirectionalCachedAdditionalLights, additionalLights, additionalCount)
                && _hdrpDirectionalCachedFallbackDirLH == fallbackDirLH
                && _hdrpDirectionalCachedFallbackColorLinear == fallbackColor
                && _hdrpDirectionalCachedShadowActive == dirShadowActive
                && _hdrpDirectionalCachedShadowIndex == dirShadowIndex
                && _hdrpDirectionalCachedShadowDimmer == dirShadowDimmer
                && _hdrpDirectionalCachedShadowTintLinear == dirShadowTint
                && _hdrpDirectionalCachedShadowPenumbraTint == dirShadowPenumbra)
            {
                frame.HdrpDirectionalLightCount = _hdrpDirectionalLightCount;
                return;
            }

            const int stride = HdrpRenderPipelineProvider.DirectionalLightDataStride;
            int count = 0;
            if (useSceneLights)
            {
                if (mainLight is { Kind: LightType.Directional, IsRealtimeContributor: true })
                {
                    count++;
                }
                for (int i = 0; i < additionalCount; i++)
                {
                    var l = additionalLights![i];
                    if (l.Kind == LightType.Directional && l.IsRealtimeContributor)
                    {
                        count++;
                    }
                }
            }
            else if (fallbackColor.LengthSquared() > 1e-8f)
            {
                count = 1;
            }

            int uploadBytes = Math.Max(1, count) * stride;
            if (_hdrpDirectionalLightsScratch.Length < uploadBytes)
            {
                _hdrpDirectionalLightsScratch = new byte[uploadBytes];
            }

            if (count == 0)
            {
                _hdrpDirectionalLightsScratch.AsSpan(0, stride).Clear();
            }
            else if (useSceneLights)
            {
                int slot = 0;
                if (mainLight is { Kind: LightType.Directional, IsRealtimeContributor: true })
                {
                    WriteSceneDirectionalLight(
                        _hdrpDirectionalLightsScratch.AsSpan(slot++ * stride, stride),
                        mainLight,
                        shadowIndex: dirShadowIndex,
                        shadowTintLinear: dirShadowTint,
                        shadowDimmer: dirShadowDimmer,
                        penumbraTint: dirShadowPenumbra);
                }
                for (int i = 0; i < additionalCount; i++)
                {
                    var l = additionalLights![i];
                    if (l.Kind == LightType.Directional && l.IsRealtimeContributor)
                    {
                        WriteSceneDirectionalLight(
                            _hdrpDirectionalLightsScratch.AsSpan(slot++ * stride, stride),
                            l,
                            shadowIndex: -1,
                            shadowTintLinear: default,
                            shadowDimmer: 0f,
                            penumbraTint: 0f);
                    }
                }
            }
            else
            {
                HdrpRenderPipelineProvider.WriteDirectionalLightData(
                    _hdrpDirectionalLightsScratch.AsSpan(0, stride),
                    forwardLH: -fallbackDirLH,
                    linearColorIntensity: fallbackColor,
                    lightLayers: uint.MaxValue,
                    affectDiffuse: true,
                    affectSpecular: true,
                    shadowIndex: dirShadowIndex,
                    shadowTintLinear: dirShadowTint,
                    shadowDimmer: dirShadowDimmer,
                    penumbraTint: dirShadowPenumbra);
            }

            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpDirectionalLightsBuffer,
                ref _hdrpDirectionalLightsBufferBytes,
                _hdrpDirectionalLightsScratch.AsSpan(0, uploadBytes),
                stride);

            _hdrpDirectionalCachedUseSceneLights = useSceneLights;
            _hdrpDirectionalCachedMainLight = mainLight;
            if (additionalCount == 0)
            {
                _hdrpDirectionalCachedAdditionalLights = Array.Empty<Scene3DLightInfo>();
            }
            else
            {
                var snapshot = new Scene3DLightInfo[additionalCount];
                for (int i = 0; i < additionalCount; i++)
                {
                    snapshot[i] = additionalLights![i];
                }
                _hdrpDirectionalCachedAdditionalLights = snapshot;
            }
            _hdrpDirectionalCachedFallbackDirLH = fallbackDirLH;
            _hdrpDirectionalCachedFallbackColorLinear = fallbackColor;
            _hdrpDirectionalCachedShadowActive = dirShadowActive;
            _hdrpDirectionalCachedShadowIndex = dirShadowIndex;
            _hdrpDirectionalCachedShadowDimmer = dirShadowDimmer;
            _hdrpDirectionalCachedShadowTintLinear = dirShadowTint;
            _hdrpDirectionalCachedShadowPenumbraTint = dirShadowPenumbra;
            _hdrpDirectionalLightCount = (uint)count;
            _hdrpDirectionalLightsVersion++;
            _hdrpDirectionalLightsInitialized = true;
            frame.HdrpDirectionalLightCount = _hdrpDirectionalLightCount;

            void WriteSceneDirectionalLight(
                Span<byte> dest,
                Scene3DLightInfo light,
                int shadowIndex,
                Vec3 shadowTintLinear,
                float shadowDimmer,
                float penumbraTint) =>
                WriteSceneDirectionalLightWithStride(dest, light, shadowIndex, shadowTintLinear, shadowDimmer, penumbraTint);
        }

        private void ReleaseHdrpDirectionalLights()
        {
            ReleaseBuffer(_hdrpDirectionalLightsBuffer);
            ReleaseBuffer(_hdrpDirectionalLightsBuffer176);
            ReleaseBuffer(_hdrpForwardLightDatasBuffer);
            ReleaseTexture(_hdrpCookieAtlas);
            ReleaseTexture(_hdrpCookieScratchA);
            ReleaseTexture(_hdrpCookieScratchB);
            ReleaseBuffer(_hdrpCookieCb);
            _hdrpDirectionalLightsBuffer = default;
            _hdrpDirectionalLightsBufferBytes = 0;
            _hdrpDirectionalLightsBuffer176 = default;
            _hdrpDirectionalLightsBuffer176Bytes = 0;
            _hdrpDirectionalLights176Version = -1;
            _hdrpForwardLightDatasBuffer = default;
            _hdrpForwardLightDatasBufferBytes = 0;
            _hdrpForwardLightDatasVersion = -1;
            _hdrpCookieAtlas = default;
            _hdrpCookieScratchA = default;
            _hdrpCookieScratchB = default;
            _hdrpWhite2D = default;
            if (_hdrpCookieBlit2DPipeline.IsValid) _device.DestroyGraphicsPipeline(_hdrpCookieBlit2DPipeline);
            if (_hdrpCookieBlitCubeOctPipeline.IsValid) _device.DestroyGraphicsPipeline(_hdrpCookieBlitCubeOctPipeline);
            if (_hdrpCookieDownsamplePipeline.IsValid) _device.DestroyGraphicsPipeline(_hdrpCookieDownsamplePipeline);
            _hdrpCookieBlit2DPipeline = default;
            _hdrpCookieBlitCubeOctPipeline = default;
            _hdrpCookieDownsamplePipeline = default;
            _hdrpCookieCb = default;
            _hdrpCookieResourcesInitialized = false;
            _hdrpCookieTiles.Clear();
            _hdrpCookieNextSlot = 0;
            _hdrpDirectionalLightCount = 0;
            _hdrpDirectionalLightsInitialized = false;
            _hdrpDirectionalCachedMainLight = null;
            _hdrpDirectionalCachedAdditionalLights = null;
        }

        private void RebuildPreparedHdrpLights(IReadOnlyList<Scene3DLightInfo> source)
        {
            if (_hdrpTileLights?.Length != source.Count) _hdrpTileLights = new Scene3DLightInfo[source.Count];
            if (_hdrpPreparedLights.Length < source.Count)
                _hdrpPreparedLights = new PreparedHdrpLight[checked((int)BitOperations.RoundUpToPowerOf2((uint)source.Count))];

            int preparedCount = 0;
            for (int i = 0; i < source.Count; i++)
            {
                var light = source[i];
                _hdrpTileLights[i] = light;
                if (!light.IsRealtimeContributor) continue;

                var forward = light.EffectiveDirectionRH;
                forward.X = -forward.X;
                forward = NormalizeDirectionOrDefault(forward, new Vec3(0f, -1f, 0f));
                var linearColorIntensity = SrgbVectorToLinear(light.EffectiveColorRgb) * light.Intensity;
                float layersBits = Bits(light.RenderingLayerMask & 0xFFFFu);
                float lobesBits = Bits(HdrpLobes(light.Hdrp));
                float radius = light.Hdrp?.Radius ?? 0f;
                float radiusSq = radius * radius;
                int gpuLightType = light.Hdrp is { } hdType
                    ? hdType.ResolveGpuLightType(light.Kind)
                    : (int)light.Kind switch
                    {
                        1 => HdrpRenderPipelineProvider.HdrpLightTypeDirectional,
                        0 => HdrpRenderPipelineProvider.HdrpLightTypeSpot,
                        2 => HdrpRenderPipelineProvider.HdrpLightTypePoint,
                        3 => HdrpRenderPipelineProvider.HdrpLightTypeRectangle,
                        4 => HdrpRenderPipelineProvider.HdrpLightTypeDisc,
                        5 => HdrpRenderPipelineProvider.HdrpLightTypePyramidSpot,
                        6 => HdrpRenderPipelineProvider.HdrpLightTypeBoxSpot,
                        7 => HdrpRenderPipelineProvider.HdrpLightTypeTube,
                        _ => HdrpRenderPipelineProvider.HdrpLightTypePoint
                    };

                if (gpuLightType == HdrpRenderPipelineProvider.HdrpLightTypeDirectional)
                {
                    _hdrpPreparedLights[preparedCount++] = new(
                        SourceIndex: i,
                        GpuLightType: gpuLightType,
                        PositionOrNegForward: -forward,
                        BoundCenterLH: default,
                        BoundRadius: 0f,
                        LinearColorIntensity: linearColorIntensity,
                        ForwardAngleScale: new(forward, 0f),
                        Attenuation: new(1f, 1f, radiusSq, lobesBits),
                        RightIesCut: new(Vec3.UnitX, 1f),
                        UpCookieMode: new(Vec3.UnitY, 0f),
                        Size: default,
                        CookieScaleOffset: default,
                        Range: 0f,
                        Scale: -1f,
                        FadeDistance: 0f,
                        FadeDistanceSq: 0f,
                        InnerFadeSq: 0f,
                        InvFadeBand: 0f,
                        LayersBits: layersBits,
                        IsDirectional: true,
                        HasFade: false);
                    continue;
                }

                if (!(light.Range > 0f)) continue;
                var position = light.DirectionOrPositionRH;
                position.X = -position.X;
                float bias = 1f;
                bool hasFade = false;
                float fadeDist = 0f, fadeDistSq = 0f, innerFadeSq = 0f, invFadeBand = 0f;
                if (light.Hdrp is { } hd)
                {
                    fadeDist = hd.FadeDistance;
                    if (fadeDist > 0f && float.IsFinite(fadeDist))
                    {
                        hasFade = true;
                        if (fadeDist < 1e18f)
                        {
                            fadeDistSq = fadeDist * fadeDist;
                            float inner = 0.9f * fadeDist;
                            innerFadeSq = inner * inner;
                        }
                        else
                        {
                            fadeDistSq = float.PositiveInfinity;
                            innerFadeSq = 0f;
                        }
                        invFadeBand = 1f / (0.1f * fadeDist);
                    }
                    if (!hd.ApplyRangeAttenuation) bias = 16777216f;
                }

                // Resolve orthonormal light basis (RightLH, UpLH) in Unity LH coordinates with cross(right, up) == +forward.
                Vec3 right = light.Hdrp is { RightLH: var rRaw } && rRaw.LengthSquared() > 1e-8f ? Vec3.Normalize(rRaw) : default;
                Vec3 up = light.Hdrp is { UpLH: var uRaw } && uRaw.LengthSquared() > 1e-8f ? Vec3.Normalize(uRaw) : default;
                if (right.LengthSquared() < 1e-6f || up.LengthSquared() < 1e-6f)
                {
                    var refUp = MathF.Abs(forward.Y) < 0.99f ? Vec3.UnitY : Vec3.UnitZ;
                    right = Vec3.Normalize(Vec3.Cross(refUp, forward));
                    up = Vec3.Normalize(Vec3.Cross(forward, right));
                }
                else if (Vec3.Dot(Vec3.Cross(right, up), forward) < 0f)
                {
                    right = -right;
                }

                float shapeWidth = light.Hdrp is { } hdW && float.IsFinite(hdW.ShapeWidth) && hdW.ShapeWidth > 1e-4f ? hdW.ShapeWidth : 0.5f;
                float shapeHeight = light.Hdrp is { } hdH && float.IsFinite(hdH.ShapeHeight) && hdH.ShapeHeight > 1e-4f ? hdH.ShapeHeight : 0.5f;
                float aspectRatio = light.Hdrp is { } hdA && float.IsFinite(hdA.AspectRatio) && hdA.AspectRatio > 1e-4f ? hdA.AspectRatio : 1f;
                float barnDoorAngle = light.Hdrp is { } hdBda && float.IsFinite(hdBda.BarnDoorAngle) ? Math.Clamp(hdBda.BarnDoorAngle, 0f, 90f) : 90f;
                float barnDoorLen = light.Hdrp is { } hdBdl && float.IsFinite(hdBdl.BarnDoorLength) ? MathF.Max(hdBdl.BarnDoorLength, 0f) : 0.05f;
                float cosBarnDoor = MathF.Cos(barnDoorAngle * (MathF.PI / 180f));
                float iesCut = light.Hdrp is { SpotIesCutoffPercent: > 0f } hdIes && float.IsFinite(hdIes.SpotIesCutoffPercent)
                    ? Math.Clamp(hdIes.SpotIesCutoffPercent * 0.01f, 0.01f, 1f)
                    : 1f;

                bool isRectOrDisc = gpuLightType is HdrpRenderPipelineProvider.HdrpLightTypeRectangle or HdrpRenderPipelineProvider.HdrpLightTypeDisc;
                float scale = isRectOrDisc
                    ? (bias > 1.5f ? 4096f : 1f)
                    : MathF.Sqrt(bias) / (light.Range * light.Range);

                float angleScale = 0f, angleOffset = 1f;
                Vec3 scaledRight = right;
                Vec3 scaledUp = up;
                if (gpuLightType == HdrpRenderPipelineProvider.HdrpLightTypeSpot)
                {
                    float spotDeg = Math.Clamp(light.SpotAngle, 1f, 179f);
                    float outer = MathF.Cos(spotDeg * (MathF.PI / 360f));
                    float inner = MathF.Cos(Math.Clamp(light.InnerSpotAngle, 0f, spotDeg) * (MathF.PI / 360f));
                    angleScale = 1f / MathF.Max(0.0001f, inner - outer);
                    angleOffset = -outer * angleScale;
                    float cotHalf = 1f / MathF.Tan(spotDeg * (MathF.PI / 360f));
                    scaledRight = right * cotHalf;
                    scaledUp = up * cotHalf;
                }
                else if (gpuLightType == HdrpRenderPipelineProvider.HdrpLightTypePyramidSpot)
                {
                    float spotDeg = Math.Clamp(light.SpotAngle, 1f, 179f);
                    float cotHalf = 1f / MathF.Tan(spotDeg * (MathF.PI / 360f));
                    if (aspectRatio >= 1f)
                    {
                        scaledRight = right * (cotHalf / aspectRatio);
                        scaledUp = up * cotHalf;
                    }
                    else
                    {
                        scaledRight = right * cotHalf;
                        scaledUp = up * (cotHalf * aspectRatio);
                    }
                }
                else if (gpuLightType == HdrpRenderPipelineProvider.HdrpLightTypeBoxSpot)
                {
                    scaledRight = right * (2f / shapeWidth);
                    scaledUp = up * (2f / shapeHeight);
                }

                uint cookieMode = 0u;
                Vec4 cookieScaleOffset = default;
                if (TryResolveHdrpCookieRect(light.Hdrp?.CookieTextureRef, out var resolvedCookieRect))
                {
                    cookieScaleOffset = resolvedCookieRect;
                    int reqMode = light.Hdrp?.CookieMode ?? 0;
                    cookieMode = reqMode > 0 ? (uint)reqMode : 1u;
                }

                HdrpLightTiles.ComputeLightBoundingSphere(
                    gpuLightType, position, forward, light.Range, shapeWidth, shapeHeight,
                    out var boundCenter, out float boundRadius);

                _hdrpPreparedLights[preparedCount++] = new(
                    SourceIndex: i,
                    GpuLightType: gpuLightType,
                    PositionOrNegForward: position,
                    BoundCenterLH: boundCenter,
                    BoundRadius: boundRadius,
                    LinearColorIntensity: linearColorIntensity,
                    ForwardAngleScale: new(forward, angleScale),
                    Attenuation: new(angleOffset, bias, radiusSq, lobesBits),
                    RightIesCut: new(scaledRight, iesCut),
                    UpCookieMode: new(scaledUp, Bits(cookieMode)),
                    Size: new(shapeWidth, shapeHeight, cosBarnDoor, barnDoorLen),
                    CookieScaleOffset: cookieScaleOffset,
                    Range: light.Range,
                    Scale: scale,
                    FadeDistance: fadeDist,
                    FadeDistanceSq: fadeDistSq,
                    InnerFadeSq: innerFadeSq,
                    InvFadeBand: invFadeBand,
                    LayersBits: layersBits,
                    IsDirectional: false,
                    HasFade: hasFade);
            }
            _hdrpPreparedLightCount = preparedCount;
            _hdrpTileCookieVersion = _hdrpCookieAtlasVersion;
        }

        private uint PrepareHdrpLightTiles(SceneFrameContext frame)
        {
            if (_hdrpTilesPreparedFrameId == frame.FrameId)
            {
                return _hdrpTileWords;
            }
            return PrepareHdrpLightTilesCore(frame, deferUploadForShadows: false);
        }

        private uint PrepareHdrpLightTilesCore(SceneFrameContext frame, bool deferUploadForShadows)
        {
            if (frame.SceneLighting is not { UseSceneLights: true, AdditionalLights.Count: > 0 } lighting)
            {
                _hdrpTileCamera = default;
                if (_hdrpVisibleLightCount != 0)
                {
                    _hdrpLightTileVersion++;
                }
                _hdrpVisibleLightCount = 0;
                _hdrpVisibleTileCount = 0;
                _hdrpTileWords = 0;
                _hdrpTilesPreparedFrameId = frame.FrameId;
                return 0;
            }

            var source = lighting.AdditionalLights;
            bool shadowsActive = deferUploadForShadows;
            var camera = (frame.ViewProj, frame.Eye, frame.Width, frame.Height, shadowsActive, _hdrpCookieAtlasVersion);
            bool lightsSame = AdditionalLightsEqual(_hdrpTileLights, source, source.Count) && _hdrpTileCookieVersion == _hdrpCookieAtlasVersion;
            if (!deferUploadForShadows && _hdrpTileCamera == camera && lightsSame)
            {
                _hdrpTilesPreparedFrameId = frame.FrameId;
                return _hdrpTileWords;
            }

            _hdrpTileCamera = default;
            if (!lightsSame)
            {
                RebuildPreparedHdrpLights(source);
            }

            var grid = new HdrpLightTiles(frame.Width, frame.Height, in frame.ViewProj);
            int tileCount = grid.Count;
            int count = 0;
            var prepared = _hdrpPreparedLights;
            int preparedCount = _hdrpPreparedLightCount;
            var eye = frame.Eye;
            float noShadowBits = Bits(unchecked((uint)-1));

            for (int i = 0; i < preparedCount; i++)
            {
                ref readonly var light = ref prepared[i];
                var bounds = grid.FullScreen;
                var position = light.PositionOrNegForward;
                float fade = 1f;
                if (!light.IsDirectional)
                {
                    var relative = position - eye;
                    if (light.HasFade)
                    {
                        float distSq = relative.LengthSquared();
                        if (distSq >= light.FadeDistanceSq) continue;
                        if (distSq > light.InnerFadeSq)
                        {
                            fade = Math.Clamp((light.FadeDistance - MathF.Sqrt(distSq)) * light.InvFadeBand, 0f, 1f);
                            if (fade == 0f) continue;
                        }
                    }
                    if (!grid.TryProject(light.BoundCenterLH, light.BoundRadius, out bounds)) continue;
                    position = relative;
                }
                int wordOffset = checked((count >> 5) * tileCount);
                if ((count & 31) == 0)
                {
                    EnsureCapacity(ref _hdrpTileMasks, checked(wordOffset + tileCount));
                    Array.Clear(_hdrpTileMasks, wordOffset, tileCount);
                }
                grid.Include(_hdrpTileMasks.AsSpan(wordOffset, tileCount), bounds, 1u << (count & 31));
                EnsureCapacity(ref _hdrpLights, count + 1);
                EnsureCapacity(ref _hdrpVisibleLightSourceIndices, count + 1);
                _hdrpVisibleLightSourceIndices[count] = light.SourceIndex;
                _hdrpLights[count++] = new(
                    PositionRange: new(position, light.Scale),
                    ColorLayers: new(fade == 1f ? light.LinearColorIntensity : light.LinearColorIntensity * fade, light.LayersBits),
                    ForwardAngle: light.ForwardAngleScale,
                    Attenuation: light.Attenuation,
                    ShadowTintDimmer: default,
                    ShadowMeta: new(noShadowBits, Bits((uint)light.GpuLightType), 0f, light.Range),
                    RightIesCut: light.RightIesCut,
                    UpCookieMode: light.UpCookieMode,
                    Size: light.Size,
                    CookieScaleOffset: light.CookieScaleOffset);
            }

            int wordCount = (count + 31) / 32;
            _hdrpVisibleLightCount = count;
            _hdrpVisibleTileCount = tileCount;
            _hdrpTileWords = (uint)wordCount;
            _hdrpTilesPreparedFrameId = frame.FrameId;
            if (!deferUploadForShadows)
            {
                UploadHdrpLightTileBuffers(count, wordCount, tileCount);
                _hdrpTileCamera = camera;
            }
            return _hdrpTileWords;

            static void EnsureCapacity<T>(ref T[] storage, int length)
            {
                if (length > storage.Length)
                    Array.Resize(ref storage, checked((int)BitOperations.RoundUpToPowerOf2((uint)length)));
            }
        }

        private void UploadHdrpLightTileBuffers(int lightCount, int wordCount, int tileCount)
        {
            if (lightCount != 0)
            {
                UploadOrResizeMutableStructuredBuffer(ref _hdrpLightBuffer, ref _hdrpLightBufferBytes,
                    MemoryMarshal.AsBytes(_hdrpLights.AsSpan(0, lightCount)), Marshal.SizeOf<HdrpGpuLight>());
                UploadOrResizeMutableStructuredBuffer(ref _hdrpTileBuffer, ref _hdrpTileBufferBytes,
                    MemoryMarshal.AsBytes(_hdrpTileMasks.AsSpan(0, checked(wordCount * tileCount))), sizeof(uint));
            }
            _hdrpLightTileVersion++;
        }
    }
}
