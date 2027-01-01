#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

// Worker-side draw construction and dense lookup caches. The coordinator schedules
// frames and commits outcomes on the UI thread.
internal sealed class SceneFrameBuilder(Scene3DShaderViewSessionState _state)
{
    private Tuple<IReadOnlyList<Scene3DSortingLayerEntry>?, SceneSortingLayerRegistry>? _sortingLayerCache;
    private long _drawListRevision;
    private int _lastDrawListSignature;

    private SceneSortingLayerRegistry ResolveSortingLayerRegistry(IReadOnlyList<Scene3DSortingLayerEntry>? entries)
    {
        if (entries == null || entries.Count == 0)
        {
            return SceneSortingLayerRegistry.Empty;
        }

        var cached = Volatile.Read(ref _sortingLayerCache);
        if (cached != null && ReferenceEquals(cached.Item1, entries))
        {
            return cached.Item2;
        }

        var converted = new SceneSortingLayerEntry[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            converted[i] = new SceneSortingLayerEntry(e.UniqueId, e.Name, e.Order, e.Locked);
        }
        var registry = SceneSortingLayerRegistry.FromEntries(converted);
        Volatile.Write(ref _sortingLayerCache, Tuple.Create<IReadOnlyList<Scene3DSortingLayerEntry>?, SceneSortingLayerRegistry>(entries, registry));
        return registry;
    }
    public static int ComputeRenderSignature(
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode displayMode,
        IReadOnlyList<Scene3DShaderDraw> draws) =>
        ComputeRenderSignature(request, displayMode, draws, Scene3DShaderRenderOptions.LegacyDefault);

    public static int ComputeRenderSignature(
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode displayMode,
        IReadOnlyList<Scene3DShaderDraw> draws,
        Scene3DShaderRenderOptions renderOptions) =>
        ComputeRenderSignature(request, displayMode, draws, renderOptions, hasUnconvergedTemporalState: false);

    public static int ComputeRenderSignature(
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode displayMode,
        IReadOnlyList<Scene3DShaderDraw> draws,
        Scene3DShaderRenderOptions renderOptions,
        bool hasUnconvergedTemporalState)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(draws);

        var hash = new HashCode();
        hash.Add(request.ViewRightHanded);
        hash.Add(request.ProjectionOpenGl);
        hash.Add(request.PixelWidth);
        hash.Add(request.PixelHeight);
        hash.Add(request.OverrideVersion);
        hash.Add(request.IsInteractiveQuality);
        hash.Add(displayMode);
        hash.Add(request.NearPlane);
        hash.Add(request.FarPlane);
        hash.Add(renderOptions.EnableShadows);
        hash.Add(renderOptions.EnableSkybox);
        hash.Add(renderOptions.EnableFog);
        hash.Add(renderOptions.UseSharedPresent);
        hash.Add(renderOptions.UnifiedMode);
        hash.Add(renderOptions.EnableGpuOcclusionCulling);
        hash.Add(request.PreviewAllEffects);
        hash.Add(request.EffectiveLighting?.Camera?.GameObjectLayer);
        hash.Add((int)renderOptions.DiagnosticMode);
        hash.Add((int)request.DiagnosticBufferMode);
        hash.Add(hasUnconvergedTemporalState);

        HashLighting(ref hash, request.EffectiveLighting);
        HashWalkAvatar(ref hash, request.WalkAvatar);
        HashDraws(ref hash, draws);
        return hash.ToHashCode();
    }

    private static void HashLighting(ref HashCode hash, Scene3DEffectiveLighting? lighting)
    {
        if (lighting == null)
        {
            hash.Add(0);
            return;
        }

        hash.Add(1);
        hash.Add(lighting.UsingSceneLights);
        hash.Add(lighting.UseSceneLights);
        hash.Add(lighting.KeyLightDirection);
        hash.Add(lighting.KeyLightColor);
        hash.Add(lighting.FillLightDirection);
        hash.Add(lighting.FillLightColor);
        hash.Add(lighting.AmbientColor);
        if (lighting.MainLightInfo is { IsEnabled: true } mainLight)
        {
            hash.Add(1);
            HashLightInfo(ref hash, mainLight);
        }
        else
        {
            hash.Add(0);
        }

        var additionalLights = lighting.AdditionalLights;
        int enabledAdditionalCount = 0;
        for (int i = 0; i < additionalLights.Count; i++)
        {
            var light = additionalLights[i];
            if (light == null || !light.IsEnabled)
            {
                continue;
            }
            hash.Add(i);
            HashLightInfo(ref hash, light);
            enabledAdditionalCount++;
        }
        hash.Add(enabledAdditionalCount);

        if (lighting.Camera is { } cam)
        {
            hash.Add(1);
            hash.Add(cam.Name);
            hash.Add(cam.RendererIndex);
            hash.Add((byte)cam.RenderingPath);
            hash.Add(cam.RenderPostProcessing);
            hash.Add(cam.RenderShadows);
            hash.Add(cam.AntialiasingMode);
            hash.Add(cam.AntialiasingQuality);
            hash.Add(cam.NearClip);
            hash.Add(cam.FarClip);
            hash.Add(cam.ClearFlags);
            hash.Add(cam.BackgroundColor);
            hash.Add(cam.ViewportRect);
            hash.Add(cam.CullingMask);
            hash.Add(cam.OrthographicSize.HasValue);
            hash.Add(cam.OrthographicSize.GetValueOrDefault());
            if (cam.Lens is { } lens)
            {
                hash.Add(1);
                hash.Add(lens.FocalLength);
                hash.Add(lens.SensorSize);
                hash.Add(lens.Shift);
                hash.Add(lens.GateFit);
                hash.Add(lens.Iso);
                hash.Add(lens.ShutterSpeed);
                hash.Add(lens.Aperture);
                hash.Add(lens.HasPhysicalExposure);
            }
            else
            {
                hash.Add(0);
            }
            if (cam.Hdrp is { } ch)
            {
                hash.Add(1);
                hash.Add((int)ch.ClearColorMode);
                hash.Add(ch.BackgroundColorHdr);
                hash.Add(ch.VolumeLayerMask);
                hash.Add(ch.VolumeAnchorOverrideUnity.HasValue);
                hash.Add(ch.VolumeAnchorOverrideUnity.GetValueOrDefault());
                hash.Add(ch.ProbeLayerMask);
                hash.Add(ch.SupportedLitShaderMode);
                hash.Add(ch.CameraLitShaderMode);
                hash.Add(ch.CustomRenderingSettings);
                hash.Add(ch.SubsurfaceSampleBudget);
                hash.Add(ch.StopNaNs);
                hash.Add(ch.AntialiasingMode);
                hash.Add(ch.Dithering);
                hash.Add(ch.ClearDepth);
                hash.Add(ch.FrameSettingsOverride.HasValue);
                if (ch.FrameSettingsOverride is { } fso)
                {
                    hash.Add(fso.LightLayers);
                    hash.Add(fso.Decals);
                    hash.Add(fso.DecalBufferCount);
                    hash.Add(fso.DecalSurfaceGradient);
                    hash.Add(fso.HighPrecisionDecalNormal);
                    hash.Add(fso.DecalLayers);
                    hash.Add(fso.DecalDrawDistance);
                    hash.Add(fso.SubsurfaceSampleBudget);
                    hash.Add(fso.SupportedLitShaderMode);
                    hash.Add(fso.HdrpGeneration);
                }
            }
            else
            {
                hash.Add(0);
            }
        }
        else
        {
            hash.Add(0);
        }
    }

    private static void HashLightInfo(ref HashCode hash, Scene3DLightInfo light)
    {
        hash.Add((int)light.Kind);
        hash.Add(light.IsEnabled);
        hash.Add(light.IsSun);
        hash.Add(light.IsBaked);
        hash.Add(light.DirectionOrPositionRH);
        hash.Add(light.DirectionRH);
        hash.Add(light.ColorRgb);
        hash.Add(light.UseColorTemperature);
        hash.Add(light.ColorTemperature);
        hash.Add(light.Intensity);
        hash.Add(light.BounceIntensity);
        hash.Add(light.Range);
        hash.Add(light.SpotAngle);
        hash.Add(light.InnerSpotAngle);
        hash.Add(light.ShadowType);
        hash.Add(light.ShadowStrength);
        hash.Add(light.ShadowBias);
        hash.Add(light.ShadowNormalBias);
        hash.Add(light.ShadowNearPlane);
        hash.Add(light.ShadowResolution);
        hash.Add(light.ShadowCustomResolution);
        hash.Add(light.LightUnit);
        hash.Add(light.LuxAtDistance);
        hash.Add(light.EnableSpotReflector);
        hash.Add(light.InteractsWithSky);
        hash.Add(light.CookieRef.SourceFileName);
        hash.Add(light.CookieRef.PathId);
        hash.Add(light.CookieRef.AssetUniqueId);
        hash.Add(light.CookieSize2D);
        hash.Add(light.CullingMask);
        hash.Add(light.AreaSize);
        hash.Add(light.Shape);
        hash.Add(light.ShapeRadius);
        hash.Add(light.Lightmapping);
        hash.Add(light.BakingOutputLightmapType);
        hash.Add(light.MixedLightingMode);
        hash.Add(light.OcclusionMaskChannel);
        hash.Add(light.ProbeOcclusionLightIndex);
        hash.Add(light.RenderingLayerMask);
        if (light.Hdrp is { } hd)
        {
            hash.Add(1);
            hash.Add(hd.Radius);
            hash.Add(hd.FadeDistance);
            hash.Add(hd.ApplyRangeAttenuation);
            hash.Add(hd.AffectDiffuse);
            hash.Add(hd.AffectSpecular);
            hash.Add(hd.SpotShape);
            hash.Add(hd.CastsShadows);
            hash.Add(hd.ShadowDimmer);
            hash.Add(hd.ShadowTintLinear);
            hash.Add(hd.PenumbraTint);
            hash.Add(hd.NormalBias);
            hash.Add(hd.SlopeBias);
            hash.Add(hd.ShadowNearPlane);
            hash.Add(hd.ShadowFadeDistance);
            hash.Add(hd.ShadowResolution);
            hash.Add(hd.ShadowMaskChannel);
            hash.Add(hd.UseCustomSpotShadowCone);
            hash.Add(hd.CustomSpotShadowCone);
            hash.Add(hd.GpuLightType);
            hash.Add(hd.RightLH);
            hash.Add(hd.UpLH);
            hash.Add(hd.ShapeWidth);
            hash.Add(hd.ShapeHeight);
            hash.Add(hd.AspectRatio);
            hash.Add(hd.BarnDoorAngle);
            hash.Add(hd.BarnDoorLength);
            hash.Add(hd.SpotIesCutoffPercent);
            hash.Add(hd.CookieMode);
            hash.Add(hd.AngularDiameter);
        }
        else
        {
            hash.Add(0);
        }
    }

    private static void HashWalkAvatar(ref HashCode hash, Scene3DWalkAvatarGpuPayload? walkAvatarSig)
    {
        if (walkAvatarSig is not { } avatar)
        {
            hash.Add(0);
            return;
        }

        hash.Add(1);
        hash.Add(avatar.GeometryVersion);
        hash.Add(avatar.WorldUnity);
        hash.Add((int)avatar.ShadingMode);
        hash.Add(avatar.OutlineWidthMeters);
        hash.Add(avatar.SkinPoseHash);
        hash.Add(avatar.HasExplicitLighting);
        if (avatar.HasExplicitLighting)
        {
            hash.Add(avatar.LightDirUnity);
            hash.Add(avatar.LightColor);
            hash.Add(avatar.AmbientSky);
            hash.Add(avatar.AmbientGround);
            hash.Add(avatar.LocalLightCount);
            if (avatar.LocalLights is { } localLightsSig)
            {
                int sigCount = Math.Min(Math.Min(avatar.LocalLightCount, localLightsSig.Length), 4);
                for (int li = 0; li < sigCount; li++)
                {
                    hash.Add(localLightsSig[li].PositionLH);
                    hash.Add(localLightsSig[li].Range);
                    hash.Add(localLightsSig[li].Color);
                }
            }
        }
        if (avatar.ContactShadow is { } contactShadowSig)
        {
            hash.Add(1);
            hash.Add(contactShadowSig.WorldUnity);
            hash.Add(contactShadowSig.Opacity);
            hash.Add(contactShadowSig.LeftFootLocalXZ);
            hash.Add(contactShadowSig.RightFootLocalXZ);
            hash.Add(contactShadowSig.LeftFootStrength);
            hash.Add(contactShadowSig.RightFootStrength);
        }
        else
        {
            hash.Add(0);
        }
    }

    private static void HashDraws(
        ref HashCode hash,
        IReadOnlyList<Scene3DShaderDraw> draws)
    {
        if (draws is List<Scene3DShaderDraw> drawList)
        {
            HashDrawsSpan(ref hash, CollectionsMarshal.AsSpan(drawList));
            return;
        }
        if (draws is Scene3DShaderDraw[] drawArray)
        {
            HashDrawsSpan(ref hash, drawArray);
            return;
        }

        for (int i = 0; i < draws.Count; i++)
        {
            var draw = draws[i];
            HashDraw(ref hash, in draw);
        }
    }

    private static void HashDrawsSpan(
        ref HashCode hash,
        ReadOnlySpan<Scene3DShaderDraw> draws)
    {
        for (int i = 0; i < draws.Length; i++)
        {
            HashDraw(ref hash, in draws[i]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashDraw(
        ref HashCode hash,
        in Scene3DShaderDraw draw)
    {
        hash.Add(draw.ItemIndex);
        hash.Add(draw.MaterialKey);
        hash.Add(draw.MeshKey);
        hash.Add(draw.IsFallbackPbr);
        hash.Add(draw.CastShadows);
        hash.Add(draw.ReceiveShadows);
        hash.Add(draw.LightmapIndex);
        hash.Add(draw.ReflectionProbeIndex);
        hash.Add(draw.SecondaryReflectionProbeIndex);
        hash.Add(draw.ReflectionProbeBlendWeight);
        hash.Add(draw.ShadowPassOnly);
        hash.Add(draw.PlanarPassOnly);
        hash.Add(draw.ReflectionProbeUsage);
        hash.Add(draw.Layer);
        hash.Add(draw.StaticShadowCaster);
        hash.Add(draw.HasProbeAnchor);
        if (draw.HasProbeAnchor)
        {
            hash.Add(draw.ProbeAnchorWorldUnity);
        }
        hash.Add(draw.LightProbeVolumeOverridePathId);
        if (draw.LightProbeVolumeOverridePathId != 0)
        {
            hash.Add(draw.LightProbeVolumeOverrideSourceFileName ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        }
        hash.Add(draw.LightProbeUsage);
        hash.Add(draw.DynamicLightmapIndex);
        hash.Add(draw.DynamicLightmapScaleOffset);
        hash.Add(draw.RenderingLayerMask);
        hash.Add(draw.SortingLayerOrder);
        hash.Add(draw.SortingOrder);
        hash.Add(draw.RendererPriority);
        hash.Add(draw.SortingFudge);
        hash.Add(draw.WorldUnity);
    }

    internal Scene3DShaderRenderOutcome BuildAndRenderFrame(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderViewRequest request,
        Scene3DShaderDrawStateSnapshot drawState,
        Scene3DDisplayMode displayMode,
        bool enableShadows,
        bool enableSkybox,
        bool enableFog,
        bool allowSharedPresent,
        bool forceRender,
        float time,
        CancellationToken renderToken,
        bool requireVulkanPresent = false)
    {
        renderToken.ThrowIfCancellationRequested();

        var items = request.Items;
        var draws = Interlocked.Exchange(ref _state.DrawsPool, null) ?? new List<Scene3DShaderDraw>(items.Count);
        draws.Clear();
        if (draws.Capacity < items.Count)
        {
            draws.Capacity = items.Count;
        }

        try
        {
            renderer.SetWalkAvatar(request.WalkAvatar);
            renderer.SetSortingLayerRegistry(ResolveSortingLayerRegistry(request.Snapshot.SortingLayers));
            bool shadowsSupported = Scene3DEnvironmentCoordinator.AreShadowsSupportedForEnvironment(request.Snapshot.Environment);
            var routes = _state.Routes;
            routes.Begin();
            var (hasAnimatedDraw, realDrawCount, fallbackDrawCount) = PopulateFrameDraws(
                renderer, request, drawState, enableFog, shadowsSupported, draws, routes, out var highlights);

            bool useSharedPresent = requireVulkanPresent || (allowSharedPresent && renderer.SupportsSharedPresent);
            var renderOptions = new Scene3DShaderRenderOptions(
                EnableShadows: enableShadows && shadowsSupported,
                EnableSkybox: enableSkybox,
                EnableFog: enableFog,
                UseSharedPresent: useSharedPresent,
                RequireCpuReadback: !useSharedPresent,
                UnifiedMode: true,
                ReuseReadbackBuffer: !useSharedPresent,
                EnableGpuOcclusionCulling: request.EnableGpuOcclusionCulling,
                DiagnosticMode: request.DiagnosticBufferMode)
            {
                PreviewAllEffects = request.PreviewAllEffects,
                RetainViewportPixels = !useSharedPresent,
                Highlights = highlights
            };

            bool hadUnconvergedTemporal = renderer.HasUnconvergedTemporalState || _state.HasUnconvergedTemporalState;
            int signature = ComputeRenderSignature(request, displayMode, draws, renderOptions, hadUnconvergedTemporal);
            if (draws.Count == 0 && !renderer.HasSkyboxMaterial && !_state.HasRenderedUnifiedFrame)
            {
                Volatile.Write(ref _state.LastRenderedSignature, signature);
                routes.Publish();
                return new Scene3DShaderRenderOutcome(false, null, false, signature, 0, 0, HasUnconvergedTemporalState: false);
            }

            if (!forceRender && !hadUnconvergedTemporal && signature == Volatile.Read(ref _state.LastRenderedSignature))
            {
                return new Scene3DShaderRenderOutcome(
                    true,
                    null,
                    hasAnimatedDraw,
                    signature,
                    realDrawCount,
                    fallbackDrawCount,
                    HasUnconvergedTemporalState: false);
            }

            renderToken.ThrowIfCancellationRequested();
            var (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
                request.ViewRightHanded,
                request.ProjectionOpenGl,
                request.EyeRightHanded);
            Scene3DShaderFrame frame;
            long renderStartTs = Stopwatch.GetTimestamp();
            long renderEndTs;
            try
            {
                if (_lastDrawListSignature != signature)
                {
                    _lastDrawListSignature = signature;
                    _drawListRevision++;
                }
                frame = renderer.Render(
                    draws, view, projection, eye,
                    request.PixelWidth, request.PixelHeight, time, renderToken, renderOptions,
                    sceneLighting: request.EffectiveLighting,
                    cameraNear: request.NearPlane,
                    cameraFar: request.FarPlane,
                    drawListRevision: _drawListRevision);
                renderEndTs = Stopwatch.GetTimestamp();
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                and not ObjectDisposedException
                and not OpenGl.OpenGlPreviewDevice.OpenGlPresentBusyException
                and not Vulkan.VulkanPresentBusyException
                and not D3D11SharedPresentBusyException
                && !Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
            {
                // Suppress redundant re-renders of the exact same inputs until camera, viewport, or materials change.
                Volatile.Write(ref _state.LastRenderedSignature, signature);
                throw;
            }
            routes.Publish();
            bool hasUnconvergedTemporal = renderer.HasUnconvergedTemporalState;
            Volatile.Write(ref _state.LastRenderedSignature, signature);
            var readback = renderer.FrameReadback;
            return new Scene3DShaderRenderOutcome(
                false,
                frame,
                hasAnimatedDraw,
                signature,
                realDrawCount,
                fallbackDrawCount,
                HasUnconvergedTemporalState: hasUnconvergedTemporal)
            {
                RenderStartTimestamp = renderStartTs,
                RenderEndTimestamp = renderEndTs,
                CopyComposeStartTimestamp = readback.LastComposeStartTimestamp,
                CopyComposeEndTimestamp = readback.LastComposeEndTimestamp,
                GpuFrameId = renderer.LastFrameId > 0 ? (ulong)renderer.LastFrameId : 0UL,
                GpuSubmission = readback.LastGpuSubmission
            };
        }
        finally
        {
            draws.Clear();
            Interlocked.Exchange(ref _state.DrawsPool, draws);
        }
    }

    private (bool HasAnimatedDraw, int RealDrawCount, int FallbackDrawCount) PopulateFrameDraws(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderViewRequest request,
        Scene3DShaderDrawStateSnapshot drawState,
        bool enableFog,
        bool shadowsSupported,
        List<Scene3DShaderDraw> draws,
        SceneShaderRoutes routes,
        out IReadOnlyDictionary<int, Scene3DHighlightEffectInfo>? highlights)
    {
        bool hasAnimatedDraw = false;
        int realDrawCount = 0;
        int fallbackDrawCount = 0;
        bool strict = GraphicsRouting.Current.Policy == ShaderTranslationPolicy.Require;
        var items = request.Items;
        var probes = drawState.ReflectionProbes;
        var environment = request.Snapshot.Environment;
        var activeCamera = request.EffectiveLighting?.Camera;
        var pipelineOptions = SceneMaterialVariants.ResolveEffectivePipelineOptions(request.Snapshot, activeCamera);
        var denseCache = GetOrCreateItemDenseCache(
            request.Snapshot, drawState.DeclaredLightmaps, request.Uses2DRenderer, probes, drawState.Variants, pipelineOptions.EffectivePipelineSignature);
        highlights = denseCache.HighlightBindings?.Resolve(request.PreviewAllEffects, activeCamera?.GameObjectLayer);
        var liveEdited = request.LiveEditedItemIndices;
        bool hasLiveEdited = liveEdited != null && liveEdited.Count > 0;
        bool hasProbes = probes.Length > 0;
        var (variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind) =
            SceneMaterialVariants.ResolveVariantKeyOptions(request.Snapshot, backendKind: _state.WorkerBackendKind);
        var sortingLayers = ResolveSortingLayerRegistry(request.Snapshot.SortingLayers);

        for (int i = 0; i < items.Count; i++)
        {
            var visible = items[i];
            var item = visible.Item;
            if (Scene3DEnvironmentCoordinator.ShouldSkipHeightFogItem(environment, item, enableFog, out var itemHeightFog))
            {
                continue;
            }
            if (!drawState.TryResolveMeshKey(item.Index, item.MeshIndex, out int meshKey))
            {
                continue;
            }

            bool isShadowOnly = item.IsShadowsOnly || visible.IsShadowOnlyCapture;
            if (!shadowsSupported && isShadowOnly)
            {
                continue;
            }

            if (!TryResolveDrawMaterial(
                item, isShadowOnly, hasLiveEdited, liveEdited, drawState, denseCache, request.Uses2DRenderer,
                variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind, pipelineOptions, meshKey,
                out int selectedMaterialKey, out bool isFallbackPbr, out byte matFlags))
            {
                if (!isShadowOnly && !visible.IsPlanarOnlyCapture)
                    routes.Add(item.Index, selectedMaterialKey, SceneShaderPath.NotDrawn);
                continue;
            }
            var program = isFallbackPbr ? null : renderer.GetMaterialRoute(selectedMaterialKey);
            if (strict && (isFallbackPbr || program is not { Translated: true, Rejected: false }))
            {
                routes.Add(item.Index, selectedMaterialKey, SceneShaderPath.Rejected, program);
                continue;
            }

            int lightmapIdx = drawState.IsValidLightmap(item.LightmapIndex) ? item.LightmapIndex : -1;
            if (item.LightmapIndex >= 0
                && lightmapIdx < 0
                && Scene3DShaderWavePlanner.ShouldDeferDrawForPendingLightmap(
                    isFallbackPbr, item.LightmapIndex, drawState.ValidLightmaps,
                    drawState.DeclaredLightmaps, drawState.FailedLightmaps, drawState.EnvironmentLoadCompleted))
            {
                continue;
            }

            var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(visible.WorldRightHanded);
            bool hasEffectiveBounds = (visible.EffectiveWorldMaxRH - visible.EffectiveWorldMinRH).LengthSquared() > 1e-10f;
            var minRh = hasEffectiveBounds ? visible.EffectiveWorldMinRH : item.WorldMin;
            var maxRh = hasEffectiveBounds ? visible.EffectiveWorldMaxRH : item.WorldMax;
            var centerRh = (minRh + maxRh) * 0.5f;
            var worldCenterUnity = new Vector3(-centerRh.X, centerRh.Y, centerRh.Z);
            var worldBoundsExtentUnity = Vector3.Abs(maxRh - minRh) * 0.5f;

            var probeAnchorWorldUnity = item.HasProbeAnchor
                ? new Vector3(-item.ProbeAnchorWorldPos.X, item.ProbeAnchorWorldPos.Y, item.ProbeAnchorWorldPos.Z)
                : default;
            var probeSel = ResolveDrawReflectionProbes(
                renderer, item, selectedMaterialKey, isFallbackPbr, hasProbes, hasEffectiveBounds,
                item.HasProbeAnchor ? probeAnchorWorldUnity : worldCenterUnity, probes, denseCache);

            var (sortingLayerOrder, sortingOrder, rendererPriority, sortingFudge) =
                ResolveDrawSorting(item, sortingLayers);

            draws.Add(new Scene3DShaderDraw(
                ItemIndex: item.Index,
                MaterialKey: selectedMaterialKey,
                MeshKey: meshKey,
                WorldUnity: worldUnity,
                ViewDepth: visible.ViewDepth,
                IsFallbackPbr: isFallbackPbr,
                CastShadows: item.CastShadows,
                ReceiveShadows: item.ReceiveShadows,
                LightmapIndex: lightmapIdx,
                LightmapScaleOffset: item.LightmapScaleOffset,
                ReflectionProbeIndex: probeSel.PrimaryIndex,
                WorldCenterUnity: worldCenterUnity,
                WorldBoundsExtentUnity: worldBoundsExtentUnity,
                ShadowPassOnly: visible.IsShadowOnlyCapture,
                RenderingLayerMask: item.RenderingLayerMask,
                HeightFog: itemHeightFog,
                SecondaryReflectionProbeIndex: probeSel.SecondaryIndex,
                ReflectionProbeBlendWeight: probeSel.BlendWeight,
                UseHdrpProbeVolumes: isFallbackPbr && environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition,
                Layer: item.Layer,
                StaticShadowCaster: item.StaticShadowCaster,
                HasProbeAnchor: item.HasProbeAnchor,
                ProbeAnchorWorldUnity: probeAnchorWorldUnity,
                LightProbeVolumeOverridePathId: item.LightProbeVolumeOverride.PathId,
                LightProbeUsage: item.LightProbeUsage,
                DynamicLightmapIndex: item.DynamicLightmapIndex,
                DynamicLightmapScaleOffset: item.DynamicLightmapScaleOffset,
                SortingLayerOrder: sortingLayerOrder,
                SortingOrder: sortingOrder,
                RendererPriority: rendererPriority,
                SortingFudge: sortingFudge)
            {
                PlanarPassOnly = visible.IsPlanarOnlyCapture,
                ReflectionProbeUsage = item.ReflectionProbeUsage,
                LightProbeVolumeOverrideSourceFileName = item.LightProbeVolumeOverride.SourceFileName,
                StableInstanceKey = Scene3DMotionHistoryTracker.ComputeStableInstanceKey(
                    item.SourceFileName,
                    item.GameObjectPathId,
                    item.Index)
            });

            if (!isShadowOnly && !visible.IsPlanarOnlyCapture)
            {
                if (isFallbackPbr)
                {
                    routes.Add(item.Index, selectedMaterialKey, SceneShaderPath.Approximate);
                    fallbackDrawCount++;
                }
                else
                {
                    routes.Add(item.Index, selectedMaterialKey, program == null ? SceneShaderPath.Unconfirmed :
                        program.Translated ? SceneShaderPath.Translated : SceneShaderPath.Direct, program);
                    realDrawCount++;
                    if ((matFlags & Scene3DShaderDrawStateSnapshot.MaterialFlagAnimated) != 0)
                    {
                        hasAnimatedDraw = true;
                    }
                }
            }
        }

        return (hasAnimatedDraw, realDrawCount, fallbackDrawCount);
    }

    private bool TryResolveDrawMaterial(
        Scene3DRenderItem item,
        bool isShadowOnly,
        bool hasLiveEdited,
        IReadOnlySet<int>? liveEdited,
        Scene3DShaderDrawStateSnapshot drawState,
        Scene3DShaderItemDenseCache denseCache,
        bool uses2DRenderer,
        int variantFogMode,
        bool variantEnableShadows,
        bool variantEnableAdditionalLights,
        ShaderPreviewBackendKind? variantBackendKind,
        SceneMaterialVariants.EffectiveVariantPipelineOptions pipelineOptions,
        int meshKey,
        out int selectedMaterialKey,
        out bool isFallbackPbr,
        out byte matFlags)
    {
        selectedMaterialKey = 0;
        isFallbackPbr = false;
        matFlags = 0;

        bool isLiveEdited = !isShadowOnly && hasLiveEdited && liveEdited!.Contains(item.Index);
        bool isSpriteFallback = !isShadowOnly && SceneMaterialVariants.IsSpriteFallbackRenderItem(item);
        if (isLiveEdited || isSpriteFallback)
        {
            int liveKey = Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(item.Index);
            if (!drawState.ReadyLiveOverrideMaterials.Contains(liveKey))
            {
                return false;
            }
            selectedMaterialKey = liveKey;
            isFallbackPbr = true;
            return true;
        }

        if (!TryGetCachedRealMaterialKey(
            item, drawState.DeclaredLightmaps, uses2DRenderer,
            variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind,
            pipelineOptions, drawState.Variants, denseCache, out int realMatKey))
        {
            return false;
        }

        matFlags = drawState.GetMaterialFlags(realMatKey);
        if ((matFlags & Scene3DShaderDrawStateSnapshot.MaterialFlagReady) == 0)
        {
            return false;
        }

        var meshTier = drawState.IsFastUploadedMesh(meshKey)
            ? Scene3DShaderMeshTier.FastUploaded
            : Scene3DShaderMeshTier.FullReady;
        if (Scene3DShaderWavePlanner.ShouldDeferDrawForFullMeshUpgrade(
                meshKey, item.MeshIndex, (matFlags & Scene3DShaderDrawStateSnapshot.MaterialFlagFullMesh) != 0, meshTier,
                allowTemporaryRender: false))
        {
            return false;
        }

        selectedMaterialKey = realMatKey;
        return true;
    }

    private static (int SortingLayerOrder, int SortingOrder, int RendererPriority, float SortingFudge) ResolveDrawSorting(
        Scene3DRenderItem item,
        SceneSortingLayerRegistry? sortingLayers)
    {
        int layerOrder = sortingLayers != null
            ? sortingLayers.ResolveLayerOrder(item.SortingLayerID, item.SortingLayer)
            : item.SortingLayer;
        return (layerOrder, item.SortingOrder, item.RendererPriority, item.SortingFudge);
    }

    private static bool TryGetCachedRealMaterialKey(
        Scene3DRenderItem item,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        int fogMode,
        bool enableShadows,
        bool enableAdditionalLights,
        ShaderPreviewBackendKind? backendKind,
        SceneMaterialVariants.EffectiveVariantPipelineOptions pipelineOptions,
        SceneMaterialVariants variants,
        Scene3DShaderItemDenseCache denseCache,
        out int realMatKey)
    {
        if (item.Index >= 0)
        {
            int cachedKey = denseCache.GetRealMaterialKey(item.Index);
            if (cachedKey > 0)
            {
                realMatKey = cachedKey;
                return true;
            }
            if (cachedKey < 0)
            {
                realMatKey = 0;
                return false;
            }

            bool resolved = variants.TryGetRealMaterialKey(
                item, declaredLightmaps, uses2DRenderer,
                fogMode, enableShadows, enableAdditionalLights, backendKind,
                pipelineOptions,
                out realMatKey, out _, out _, out _);
            denseCache.SetRealMaterialKey(item.Index, resolved ? realMatKey : -1);
            return resolved;
        }

        return variants.TryGetRealMaterialKey(
            item, declaredLightmaps, uses2DRenderer,
            fogMode, enableShadows, enableAdditionalLights, backendKind,
            pipelineOptions,
            out realMatKey, out _, out _, out _);
    }

    private static Scene3DDualReflectionProbeSelection ResolveDrawReflectionProbes(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DRenderItem item,
        int selectedMaterialKey,
        bool isFallbackPbr,
        bool hasProbes,
        bool hasEffectiveBounds,
        Vector3 worldCenterUnity,
        Scene3DReflectionProbeBounds[] probes,
        Scene3DShaderItemDenseCache denseCache)
    {
        if (item.ReflectionProbeUsage == 0 || !hasProbes)
        {
            return new Scene3DDualReflectionProbeSelection(-1, -1, 1f);
        }

        bool useProbeRotation = isFallbackPbr || renderer.UsesProbeRotation(selectedMaterialKey);
        if (!hasEffectiveBounds && item.Index >= 0)
        {
            var cachedProbe = denseCache.GetStaticDualProbe(item.Index, useProbeRotation);
            if (cachedProbe.PrimaryIndex != Scene3DShaderItemDenseCache.UncachedProbe)
            {
                return cachedProbe;
            }

            var computed = SceneReflectionProbes.SelectDualReflectionProbes(worldCenterUnity, probes, useProbeRotation);
            denseCache.SetStaticDualProbe(item.Index, useProbeRotation, computed);
            return computed;
        }

        return SceneReflectionProbes.SelectDualReflectionProbes(worldCenterUnity, probes, useProbeRotation);
    }

    private Scene3DShaderItemDenseCache GetOrCreateItemDenseCache(
        Scene3DPreviewSnapshot snapshot,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        Scene3DReflectionProbeBounds[] reflectionProbes,
        SceneMaterialVariants variants,
        string effectivePipelineSignature)
    {
        var existing = _state.ItemDenseCache;
        if (existing != null
            && ReferenceEquals(existing.Snapshot, snapshot)
            && ReferenceEquals(existing.DeclaredLightmaps, declaredLightmaps)
            && existing.Uses2DRenderer == uses2DRenderer
            && ReferenceEquals(existing.ReflectionProbes, reflectionProbes)
            && ReferenceEquals(existing.Variants, variants)
            && string.Equals(existing.EffectivePipelineSignature, effectivePipelineSignature, StringComparison.Ordinal))
        {
            return existing;
        }

        var created = new Scene3DShaderItemDenseCache(
            snapshot, declaredLightmaps, uses2DRenderer, reflectionProbes, variants, effectivePipelineSignature);
        if (ReferenceEquals(_state.Variants, variants))
        {
            _state.ItemDenseCache = created;
        }
        return created;
    }
}
