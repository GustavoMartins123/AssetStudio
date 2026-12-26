#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private GpuTextureHandle _initializedLegacyTarget;

        private Scene3DShaderFrame RenderLegacyOverlay(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options)
        {
            using (_device.EnterContextScope())
            {
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                _readback.UpdateReadbackStorage(width, height, options);
                EnsureTargets(width, height, unifiedMode: false);
                bool legacyTargetWasUninitialized = _initializedLegacyTarget != _target;
                _initializedLegacyTarget = _target;
                var (vpX, vpY, vpW, vpH, isSubRect) = ResolveCameraViewport(sceneLighting, width, height);
                var activeCam = sceneLighting?.Camera;
                uint clearFlags = activeCam?.ClearFlags ?? Scene3DCameraInfo.ClearFlagsSkybox;
                long frameId = ++_frameId;
                TryRebindRestoredTextures();

                var (near, far) = ResolveProjectionNearFar(in projection, cameraNear, cameraFar);
                var renderProjection = ConvertProjectionToReversedZ(projection, near, far);
                bool useHdrTarget = _linearTargets;

                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _builtinDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _hdrpDecals.Clear();
                _hdrpDistortionScratch.Clear();
                _hdrpDecalSettings = null;
                _hasHdrpForwardDepthEqual = false;
                _hasHdrpDeferredDepthEqual = false;
                _hasHdrpDeferredRequiresPrepass = false;
                _hdrpSinglePassGBufferActive = false;
                LastFrameSkippedHdrpDepthPrepass = false;
                _opaqueGammaScratch.Clear();
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();

                bool anyOpaqueSamplesCamera = false;
                bool anyTransparentSamplesCamera = false;
                bool anyBuiltinOpaque = false;
                bool anyHdrpMaterial = false;
                var depthViews = CameraDepthViews.None;

                for (int i = 0; i < draws.Count; i++)
                {
                    var d = draws[i];
                    if (!d.IsFallbackPbr && TryGetMaterial(d.MaterialKey, out var mat) && TryGetMeshSlot(d.MeshKey, out _))
                    {
                        if (d.HeightFog != null)
                        {
                            if (!options.EnableFog)
                            {
                                continue;
                            }
                            if (d.HeightFog.CameraRelativeBasis is { } fogBasis)
                            {
                                d = PlaceHeightFog(in d, fogBasis, eye, far);
                            }
                        }
                        _visibleScratch.Add(d);
                        anyHdrpMaterial |= mat.Scene.PipelineKind == RenderPipelineKind.Hdrp;
                        depthViews |= mat.DepthViews;
                        if (!mat.Transparent && mat.RequiresHdrpDepthPrepass)
                        {
                            if (mat.CanUseSinglePassHdrpGBuffer)
                                _hasHdrpDeferredDepthEqual = true;
                            else if (mat.IsDeferredGBuffer)
                                _hasHdrpDeferredRequiresPrepass = true;
                            else
                                _hasHdrpForwardDepthEqual = true;
                        }
                        _hdrpDecalSettings ??= mat.HdrpDBufferSettings;
                if (mat.IsHdrpDistortionOnly)
                {
                    _hdrpDistortionScratch.Add(d);
                }
                else
                {
                    if (mat.HdrpDistortionPass != null) _hdrpDistortionScratch.Add(d);
                    if (mat.IsHdrpMeshDecal)
                        _hdrpDecals.Add(d);
                    else if (mat.Transparent)
                    {
                        _transparentScratch.Add(d);
                        if (mat.HasCameraTextures) anyTransparentSamplesCamera = true;
                    }
                    else if (mat.IsDeferredGBuffer)
                    {
                        var deferredTargetList = mat.Scene.PipelineKind == RenderPipelineKind.Hdrp
                            ? _hdrpDeferredScratch
                            : mat.Scene.PipelineKind == RenderPipelineKind.BuiltIn
                                ? _builtinDeferredScratch
                                : _opaqueDeferredScratch;
                        deferredTargetList.Add(d);
                        if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                    }
                    else
                    {
                        _opaqueScratch.Add(d);
                        if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                        if (!mat.IsLinear) anyBuiltinOpaque = true;
                    }
                }
                    }
                }

                SortOpaqueDrawsRadix(_opaqueScratch);
                SortOpaqueDrawsRadix(_opaqueDeferredScratch);
                SortOpaqueDrawsRadix(_builtinDeferredScratch);
                SortOpaqueDrawsRadix(_hdrpDeferredScratch);
                if (_transparentScratch.Count > 1) _transparentScratch.Sort(_transparentSortComparison);

                float deltaTime = ComputeFrameDeltaTime(time);
                var frameCtx = _frameContext;
                frameCtx.FrameId = frameId;
                frameCtx.Width = width;
                frameCtx.Height = height;
                frameCtx.Near = near;
                frameCtx.Far = far;
                frameCtx.Time = time;
                frameCtx.DeltaTime = deltaTime;
                frameCtx.View = view;
                frameCtx.RenderProjection = renderProjection;
                frameCtx.ViewProj = view * renderProjection;
                frameCtx.InvViewProj = NumericsMatrix4x4.Invert(frameCtx.ViewProj, out var invVp) ? invVp : NumericsMatrix4x4.Identity;
                frameCtx.Eye = eye;
                frameCtx.SceneLighting = sceneLighting;
                frameCtx.HeightFog = options.EnableFog ? (sceneLighting?.Environment?.HeightFog?.SelectVolume(eye) ?? default) : default;
                frameCtx.Options = options;
                frameCtx.ShadowActive = false;
                frameCtx.ScreenSpaceShadowReady = false;
                frameCtx.MainLightShadowStrength = 0f;
                frameCtx.MainLightSoftShadows = false;
                frameCtx.MainLightShadowBias = 0.05f;
                frameCtx.MainLightShadowNormalBias = 0.4f;
                frameCtx.WorldToShadow0 = NumericsMatrix4x4.Identity;
                frameCtx.PackedShadows = default;
                frameCtx.HasDynamicAdditionalLights = false;
                frameCtx.ReflectionAtlas = null;
                frameCtx.PackedAdditionalLinear = SceneFrameContext.EmptyUrpLights;
                frameCtx.UrpSsaoReady = false;
                frameCtx.UrpSsaoDirectLightingStrength = 0f;
                var legacyEnv = sceneLighting?.Environment;
                var legacyCam = sceneLighting?.Camera;
                frameCtx.ResolvedUrpSettings = legacyEnv?.ResolveUrpSettingsForCamera(legacyCam);
                frameCtx.ResolvedUrpFeatures = legacyEnv?.GetRendererFeaturesForCamera(legacyCam)
                    ?? frameCtx.ResolvedUrpSettings?.RendererFeatures;
                frameCtx.ResolvedHdrpFrameSettings = legacyEnv?.ResolveHdrpFrameSettingsForCamera(legacyCam);
                frameCtx.ActiveFogMode = 0;
                frameCtx.FogColorLinear = NumericsVector4.Zero;
                frameCtx.FogParamsLinear = NumericsVector4.Zero;
                frameCtx.DefaultSpecCube = default;
                frameCtx.DefaultSpecCubeHdrLinear = NumericsVector4.Zero;
                frameCtx.AdvancedPostFx = EvaluatedAdvancedPostFxState.Disabled;
                frameCtx.HasAdvancedPostFx = false;
                frameCtx.PlanarReflectionReady = false;
                frameCtx.ActivePlanarProbe = null;
                frameCtx.PlanarReflViewProj = NumericsMatrix4x4.Identity;
                frameCtx.ApvActive = false;
                frameCtx.ApvBaseSh = default;
                frameCtx.MainLightDirLH = sceneLighting != null
                    ? NormalizeDirectionOrDefault(
                        new NumericsVector3(-sceneLighting.KeyLightDirection.X, sceneLighting.KeyLightDirection.Y, sceneLighting.KeyLightDirection.Z),
                        NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f)))
                    : NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f));
                frameCtx.MainLightColorLinear = sceneLighting != null
                    ? SanitizeColor(sceneLighting.KeyLightColor * (sceneLighting.UsingSceneLights ? 1f : 0.55f))
                    : new NumericsVector3(1.1f, 1.06f, 0.98f);
                frameCtx.MainLightColorGamma = ToSrgbVector(frameCtx.MainLightColorLinear);
                frameCtx.AmbientEquatorLinear = sceneLighting != null
                    ? SanitizeColor(sceneLighting.AmbientColor)
                    : new NumericsVector3(0.28f, 0.30f, 0.34f);
                frameCtx.AmbientSkyLinear = frameCtx.AmbientEquatorLinear;
                frameCtx.AmbientGroundLinear = frameCtx.AmbientEquatorLinear;

                bool isHdrp = anyHdrpMaterial || sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
                frameCtx.IsHdrpScene = isHdrp;
                frameCtx.HasHdrpMaterials = isHdrp;
                frameCtx.HasHdrpLitDraws = false;
                if (isHdrp)
                {
                    PrepareHdrpDirectionalLights(frameCtx);
                    ResolveHdrpFrameEnvironment(frameCtx, token);
                }
                else
                {
                    frameCtx.HdrpDirectionalLightCount = 0;
                    frameCtx.HasHdrpVolumeState = false;
                    frameCtx.HdrpExposureMultiplier = 1f;
                    frameCtx.HdrpInverseExposureMultiplier = 1f;
                    frameCtx.HasHdrpSky = false;
                    frameCtx.HasHdrpLightingIbl = false;
                    frameCtx.HdrpDeferredIblCube = default;
                    frameCtx.HdrpDeferredIblIntensity = 0f;
                }

                _device.ClearBindings();

                bool drawSkyBackdrop = (anyTransparentSamplesCamera || anyOpaqueSamplesCamera)
                    && sceneLighting?.Environment?.ActiveRenderPipeline != PlayerRenderPipelineSettings.HighDefinition;
                if (activeCam == null)
                {
                    _device.ClearDepth(_depthTexture, 0f, clearStencil: _depthTargetHasStencil);
                    if (drawSkyBackdrop)
                    {
                        DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, _linearTargets);
                    }
                    else
                    {
                        _device.ClearColor(_target, new NumericsVector4(0.20f, 0.22f, 0.26f, 0f));
                    }
                }
                else
                {
                    bool shouldClearDepth = clearFlags != Scene3DCameraInfo.ClearFlagsNothing || legacyTargetWasUninitialized;
                    if (shouldClearDepth)
                    {
                        _device.ClearDepth(_depthTexture, 0f, clearStencil: _depthTargetHasStencil);
                    }

                    if (clearFlags is Scene3DCameraInfo.ClearFlagsDepth or Scene3DCameraInfo.ClearFlagsNothing)
                    {
                        if (legacyTargetWasUninitialized)
                        {
                            _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                        }
                    }
                    else
                    {
                        var camClear = activeCam.ComputeClearColor(_linearTargets);
                        bool drawCamSky = clearFlags == Scene3DCameraInfo.ClearFlagsSkybox
                            && options.EnableSkybox
                            && drawSkyBackdrop;
                        if (isSubRect)
                        {
                            _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                            DrawSkyBackdrop(
                                view,
                                renderProjection,
                                width,
                                height,
                                sceneLighting,
                                _linearTargets,
                                depthTarget: default,
                                solidColorOverride: drawCamSky ? null : new NumericsVector4(camClear.X, camClear.Y, camClear.Z, 1f),
                                viewportX: vpX,
                                viewportY: vpY,
                                viewportWidth: vpW,
                                viewportHeight: vpH);
                        }
                        else if (drawCamSky)
                        {
                            DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, _linearTargets);
                        }
                        else
                        {
                            _device.ClearColor(_target, camClear);
                        }
                    }
                }
                if (anyOpaqueSamplesCamera)
                {
                    _device.ClearBindings();
                    CopyTargetToOpaqueCopy();
                    CopyCameraDepth(depthViews);
                }

                var rendered = AcquireRenderedSet();
                RenderHdrpPrepass(_opaqueScratch, frameCtx, rendered, token);
                byte[] opaqueColors;
                float[] opaqueDepth;

                if (useHdrTarget && anyBuiltinOpaque)
                {
                    for (int i = 0; i < _opaqueScratch.Count; i++)
                    {
                        var d = _opaqueScratch[i];
                        if (GetMaterialByKey(d.MaterialKey).IsLinear) _opaqueLinearScratch.Add(d);
                        else _opaqueGammaScratch.Add(d);
                    }

                    DrawLegacyList(_opaqueLinearScratch, transparentPass: false);
                    DrawDeferredOpaques(frameCtx, rendered, token);
                    _device.ClearBindings();

                    int pixelCount = checked(width * height);
                    var srpHdr = _readback.ReadRawHdrPixelsSecondaryView(_target, width, height);
                    var srpDepth = _readback.ReadDepthPixelsView(_depthTexture, width, height);
                    if (options.ReuseReadbackBuffer)
                    {
                        opaqueColors = _readback.AcquireReadbackBuffer(width, height);
                        ResolveHdrToRgba8(srpHdr, pixelCount, transparent: false, opaqueColors);
                    }
                    else
                    {
                        opaqueColors = ResolveHdrToRgba8(srpHdr, pixelCount, transparent: false);
                    }

                    _device.ClearColor(_target, NumericsVector4.Zero);
                    DrawLegacyList(_opaqueGammaScratch, transparentPass: false);
                    _device.ClearBindings();

                    var builtinHdr = _readback.ReadRawHdrPixelsView(_target, width, height);
                    opaqueDepth = _readback.ReadDepthPixels(_depthTexture, width, height);

                    // ReadDepthPixels un-reverses hardware Reversed-Z to [0 = near, 1 = far].
                    for (int i = 0; i < pixelCount; i++)
                    {
                        if (opaqueDepth[i] < srpDepth[i] - 1e-6f)
                        {
                            int o = i * 4;
                            float rawR = (float)builtinHdr[o];
                            float rawG = (float)builtinHdr[o + 1];
                            float rawB = (float)builtinHdr[o + 2];
                            float rawA = (float)builtinHdr[o + 3];
                            float r = float.IsFinite(rawR) ? MathF.Max(0f, rawR) : 0f;
                            float g = float.IsFinite(rawG) ? MathF.Max(0f, rawG) : 0f;
                            float b = float.IsFinite(rawB) ? MathF.Max(0f, rawB) : 0f;
                            float a = float.IsFinite(rawA) ? Math.Clamp(rawA, 0f, 1f) : 0f;
                            opaqueColors[o] = ToByte(r);
                            opaqueColors[o + 1] = ToByte(g);
                            opaqueColors[o + 2] = ToByte(b);
                            opaqueColors[o + 3] = ToByte(a);

                            if (anyTransparentSamplesCamera)
                            {
                                srpHdr[o] = (Half)MathF.Min(SrgbToLinearChannel(r), 65504f);
                                srpHdr[o + 1] = (Half)MathF.Min(SrgbToLinearChannel(g), 65504f);
                                srpHdr[o + 2] = (Half)MathF.Min(SrgbToLinearChannel(b), 65504f);
                                srpHdr[o + 3] = (Half)1f;
                            }
                        }
                    }

                    if (anyTransparentSamplesCamera)
                    {
                        _device.UpdateTexture2D(_opaqueCopy.Image, MemoryMarshal.AsBytes(srpHdr), checked(width * 8));
                        _opaqueCopyVersion++;
                        CopyCameraDepth(depthViews);
                    }

                    if (_transparentScratch.Count == 0)
                    {
                        return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered);
                    }
                }
                else
                {
                    DrawLegacyList(_opaqueScratch, transparentPass: false);
                    DrawDeferredOpaques(frameCtx, rendered, token);
                    _device.ClearBindings();

                    if (_transparentScratch.Count == 0)
                    {
                        var colors = useHdrTarget
                            ? _readback.ReadHdrColorPixels(_target, width, height, transparent: false, reuseBuffer: options.ReuseReadbackBuffer)
                            : _readback.ReadPresentPixels(_target, width, height, options.ReuseReadbackBuffer);
                        var depth = _readback.ReadDepthPixels(_depthTexture, width, height);
                        return new Scene3DShaderFrame(width, height, colors, depth, rendered);
                    }

                    if (anyTransparentSamplesCamera)
                    {
                        CopyTargetToOpaqueCopy();
                        CopyCameraDepth(depthViews);
                    }

                    opaqueColors = useHdrTarget
                        ? _readback.ReadHdrColorPixels(_target, width, height, transparent: false, reuseBuffer: options.ReuseReadbackBuffer)
                        : _readback.ReadPresentPixels(_target, width, height, options.ReuseReadbackBuffer);
                    opaqueDepth = _readback.ReadDepthPixels(_depthTexture, width, height);
                }

                _device.ClearBindings();
                _device.ClearColor(_target, NumericsVector4.Zero);

                bool anyLinearTransparentInList = false;
                bool anyGammaTransparentInList = false;
                for (int i = 0; i < _transparentScratch.Count; i++)
                {
                    if (GetMaterialByKey(_transparentScratch[i].MaterialKey).IsLinear)
                        anyLinearTransparentInList = true;
                    else
                        anyGammaTransparentInList = true;
                }

                bool mixedTransparentColorSpaces = useHdrTarget && anyLinearTransparentInList && anyGammaTransparentInList;
                if (mixedTransparentColorSpaces)
                {
                    // Render contiguous gamma and linear transparent runs in separate color spaces before merging
                    // into linear HDR _target so gamma transparents are never double-gamma-encoded or double-tonemapped.
                    var savedOpaqueCopy = _opaqueCopy;
                    int runStart = 0;
                    while (runStart < _transparentScratch.Count)
                    {
                        var firstMat = GetMaterialByKey(_transparentScratch[runStart].MaterialKey);
                        var runMode = ResolveGammaTransparentRunMode(firstMat, unifiedTransparentPass: true);
                        _legacyTransparentRunScratch.Clear();
                        bool runNeedsCameraCopy = false;
                        while (runStart < _transparentScratch.Count
                            && ResolveGammaTransparentRunMode(GetMaterialByKey(_transparentScratch[runStart].MaterialKey), unifiedTransparentPass: true) == runMode)
                        {
                            var runDraw = _transparentScratch[runStart++];
                            _legacyTransparentRunScratch.Add(runDraw);
                            if (runMode != GammaTransparentRunMode.None && GetMaterialByKey(runDraw.MaterialKey).HasCameraTextures)
                            {
                                runNeedsCameraCopy = true;
                            }
                        }

                        if (runMode == GammaTransparentRunMode.None)
                        {
                            DrawLegacyList(_legacyTransparentRunScratch, transparentPass: true);
                        }
                        else
                        {
                            EnsureBuiltinGammaTarget(width, height);
                            try
                            {
                                if (runNeedsCameraCopy && savedOpaqueCopy.Image.IsValid)
                                {
                                    _opaqueCopy = PrepareBuiltinGammaOpaqueCopy(width, height, out _);
                                }
                                _device.ClearBindings();
                                _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                                DrawLegacyListToTarget(
                                    _builtinGammaTarget,
                                    _legacyTransparentRunScratch,
                                    transparentPass: true,
                                    useOverlayTransparentBlendOverride: runMode == GammaTransparentRunMode.TransparentMerge);
                            }
                            finally
                            {
                                _opaqueCopy = savedOpaqueCopy;
                            }
                            FlushGammaTransparentRun(runMode, _target, width, height);
                            _device.ClearBindings();
                        }
                    }
                }
                else
                {
                    DrawLegacyList(_transparentScratch, transparentPass: true);
                }

                byte[]? transparentColors = null;
                float[]? transparentDepth = null;
                if (_drawnTransparentsScratch.Count > 0)
                {
                    bool anyLinearTransparent = false;
                    bool anyUnblendedSkipsDepth = false;
                    bool anyTransparentSkipsDepth = false;

                    for (int i = 0; i < _drawnTransparentsScratch.Count; i++)
                    {
                        var entry = _drawnTransparentsScratch[i];
                        var state = entry.Pass.Operation.Pass.State;
                        bool skipsDepth = state.ZTest is ShaderPreviewDepth.Always or ShaderPreviewDepth.Off;
                        anyLinearTransparent |= entry.Material.IsLinear;
                        anyTransparentSkipsDepth |= skipsDepth;

                        if (!HasAnyBlending(state))
                        {
                            _drawnUnblendedTransparentsScratch.Add(entry);
                            anyUnblendedSkipsDepth |= skipsDepth;
                        }
                        else
                        {
                            _drawnBlendedTransparentsScratch.Add(entry);
                        }
                    }

                    _device.ClearBindings();
                    _device.ClearDepth(_transparentDepthTexture, 0f);

                    float[]? unblendedDepth = null;
                    if (_drawnUnblendedTransparentsScratch.Count > 0)
                    {
                        DrawTransparentDepthOnly(_drawnUnblendedTransparentsScratch);
                        _device.ClearBindings();
                        unblendedDepth = _readback.ReadDepthPixels(_transparentDepthTexture, width, height);
                        if (!anyUnblendedSkipsDepth) CullOccludedTransparentDepth(unblendedDepth, opaqueDepth);

                        if (_drawnBlendedTransparentsScratch.Count > 0)
                        {
                            DrawTransparentDepthOnly(_drawnBlendedTransparentsScratch);
                            _device.ClearBindings();
                            transparentDepth = _readback.ReadDepthPixels(_transparentDepthTexture, width, height);
                            if (!anyTransparentSkipsDepth) CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                        }
                        else
                        {
                            transparentDepth = unblendedDepth;
                        }
                    }
                    else
                    {
                        DrawTransparentDepthOnly(_drawnBlendedTransparentsScratch);
                        _device.ClearBindings();
                        transparentDepth = _readback.ReadDepthPixels(_transparentDepthTexture, width, height);
                        if (!anyTransparentSkipsDepth) CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                    }

                    if (useHdrTarget)
                    {
                        if (anyLinearTransparent || mixedTransparentColorSpaces)
                        {
                            transparentColors = _readback.ReadHdrColorPixels(_target, width, height, transparent: true, unblendedDepth: unblendedDepth, reuseBuffer: options.ReuseReadbackBuffer);
                        }
                        else
                        {
                            var gammaHdr = _readback.ReadRawHdrPixelsView(_target, width, height);
                            int pixelCount = checked(width * height);
                            transparentColors = options.ReuseReadbackBuffer
                                ? _readback.AcquireReadbackBuffer(width, height)
                                : GC.AllocateUninitializedArray<byte>(checked(pixelCount * 4));
                            for (int i = 0; i < pixelCount; i++)
                            {
                                int o = i * 4;
                                transparentColors[o] = ToByte((float)gammaHdr[o]);
                                transparentColors[o + 1] = ToByte((float)gammaHdr[o + 1]);
                                transparentColors[o + 2] = ToByte((float)gammaHdr[o + 2]);
                                transparentColors[o + 3] = ToByte((float)gammaHdr[o + 3]);
                            }
                            if (unblendedDepth != null) PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                        }
                    }
                    else
                    {
                        transparentColors = _readback.ReadPresentPixels(_target, width, height, options.ReuseReadbackBuffer);
                        if (unblendedDepth != null) PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                    }
                }

                return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered, transparentColors, transparentDepth);

                void DrawLegacyList(List<Scene3DShaderDraw> list, bool transparentPass) =>
                    DrawLegacyListToTarget(_target, list, transparentPass);

                void DrawLegacyListToTarget(
                    GpuTextureHandle target,
                    List<Scene3DShaderDraw> list,
                    bool transparentPass,
                    bool? useOverlayTransparentBlendOverride = null)
                {
                    var bindState = default(PassBindState);
                    bindState.LastLightmapIndex = int.MinValue;
                    bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
                    bool useOverlayBlend = useOverlayTransparentBlendOverride ?? transparentPass;

                    for (int i = 0; i < list.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = list[i];
                        var material = GetMaterialByKey(item.MaterialKey);
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        bool drawn = false;
                        var matrixCache = new DrawMatrixCache
                        {
                            World = item.WorldUnity,
                            IsMirrored = IsMirroredTransform(item.WorldUnity)
                        };
                        var drawCtx = default(DrawContext);
                        drawCtx.Draw = item;
                        drawCtx.LightmapST = new NumericsVector4(1f, 1f, 0f, 0f);

                        long legacyDrawSeq = ++_drawSeq;
                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var compiledPass = material.Passes[passIdx];
                            try
                            {
                                DrawRealObject(
                                    target,
                                    material,
                                    compiledPass,
                                    in mesh,
                                    ref matrixCache,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    useOverlayTransparentBlend: useOverlayBlend,
                                    rebindPerDrawCbSlot,
                                    drawSeq: legacyDrawSeq);
                                drawn = true;
                                if (transparentPass)
                                {
                                    _drawnTransparentsScratch.Add((item, material, compiledPass));
                                }
                            }
                            catch (Exception ex) when (IsRecoverablePassException(ex))
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (drawn)
                        {
                            rendered.Add(item.ItemIndex);
                        }
                    }
                }

                void DrawTransparentDepthOnly(List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> drawnOperations)
                {
                    var bindState = default(PassBindState);
                    bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

                    for (int i = 0; i < drawnOperations.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var (item, material, compiledPass) = drawnOperations[i];
                        var pass = compiledPass.Operation.Pass;
                        bool isMirrored = IsMirroredTransform(item.WorldUnity);
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        var depthLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, compiledPass.Gpu.CanUseSplitDepth20);
                        var depthPipeline = GetDepthOnlyPipeline(pass, compiledPass.Gpu, frontCounterClockwise: !isMirrored, depthLayout);
                        byte stencilRef = pass.State.Stencil?.Reference ?? 0;

                        if (!bindState.HasPipeline || bindState.LastPipeline != depthPipeline || bindState.LastStencilRef != stencilRef)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: _transparentDepthTexture,
                                Pipeline: depthPipeline,
                                ViewportX: vpX,
                                ViewportY: vpY,
                                ViewportWidth: vpW,
                                ViewportHeight: vpH,
                                StencilReference: stencilRef));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = depthPipeline;
                            bindState.LastStencilRef = stencilRef;
                        }

                        var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, depthLayout, topology, ref bindState);

                        var drawCtx = default(DrawContext);
                        drawCtx.Draw = item;
                        if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                        {
                            EnsureMaterialFrameValues(material, frameCtx);
                            BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                compiledPass.Gpu.UnusedVertexParameter, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            if (compiledPass.Hull != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            if (compiledPass.Domain != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            if (compiledPass.Geometry != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            bindState.LastMaterialPass = compiledPass;
                        }

                        if (compiledPass.Vertex.PerDrawBuffers.Length > 0
                            || (compiledPass.Hull?.PerDrawBuffers.Length > 0)
                            || (compiledPass.Domain?.PerDrawBuffers.Length > 0)
                            || (compiledPass.Geometry?.PerDrawBuffers.Length > 0))
                        {
                            var matrixCache = new DrawMatrixCache
                            {
                                World = item.WorldUnity,
                                IsMirrored = isMirrored
                            };
                            long transDepthDrawSeq = ++_drawSeq;
                            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                            {
                                UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                            {
                                UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                            {
                                UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                        }

                        _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    }
                }
            }
        }
    }
}
