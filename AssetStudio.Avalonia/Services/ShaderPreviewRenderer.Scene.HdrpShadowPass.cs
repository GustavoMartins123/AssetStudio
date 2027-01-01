using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Avalonia.Services.Pipelines;
using BitOperations = System.Numerics.BitOperations;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void ExecuteHdrpShadowPass(
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token)
        {
            frameCtx.HdrpDirectionalShadowActive = false;
            frameCtx.HdrpPunctualShadowActive = false;
            frameCtx.HdrpCascadeShadowCount = 0;
            frameCtx.HdrpDirectionalShadowIndex = -1;
            frameCtx.HdrpCascadeShadowAtlasSize = Vec4.One;
            frameCtx.HdrpShadowAtlasSize = Vec4.One;
            frameCtx.HdrpDirectionalShadowTintLinear = default;
            frameCtx.HdrpDirectionalShadowDimmer = 0f;
            frameCtx.HdrpDirectionalShadowPenumbraTint = 0f;
            LastFrameHdrpShadowCascadeRedraws = 0;
            LastFrameHdrpShadowCascadeCacheHits = 0;
            LastFrameHdrpShadowDrawCount = 0;
            LastFrameHdrpPunctualTileCacheHits = 0;
            LastFrameHdrpPunctualStaticRedraws = 0;
            LastFrameHdrpShadowBufferUploadMask = HdrpShadowBufferVariants.None;
            LastFrameHdrpShadowBufferUploadCount = 0;

            bool hasWalkCaster = HasActiveWalkAvatarShadowCaster;
            if (!frameCtx.Options.EnableShadows || (_hdrpShadowCastersScratch.Count == 0 && !hasWalkCaster))
            {
                PrepareHdrpDirectionalLights(frameCtx);
                return;
            }

            EnsureHdrpShadowBaseResources();

            int casterCount = _hdrpShadowCastersScratch.Count;
            if (_hdrpShadowCasterCache.Length < casterCount)
            {
                int cap = Math.Max(64, checked((int)BitOperations.RoundUpToPowerOf2((uint)casterCount)));
                _hdrpCasterBoundsScratch = new HdrpCasterBounds[cap];
                _hdrpShadowMinsScratch = new Vec3[cap];
                _hdrpShadowMaxsScratch = new Vec3[cap];
                Array.Resize(ref _hdrpShadowCasterCache, cap);
                _hdrpShadowDirtyIndicesScratch = new int[cap];
                _hdrpShadowDirtyMinsScratch = new Vec3[cap];
                _hdrpShadowDirtyMaxsScratch = new Vec3[cap];
            }

            const ulong fnvPrime = 1099511628211UL;
            ulong allCastersHash = 14695981039346656037UL;
            ulong allStaticCastersHash = 14695981039346656037UL;
            ulong allDynamicCastersHash = 14695981039346656037UL;
            int allStaticCasterCount = 0;
            int allDynamicCasterCount = 0;
            bool allDynamicHasTimeAnimated = false;
            bool structuralChange = _hdrpShadowLbvhCount != casterCount;
            int dirtyBoundsCount = 0;
            var casterDraws = CollectionsMarshal.AsSpan(_hdrpShadowCastersScratch);
            for (int i = 0; i < casterCount; i++)
            {
                ref readonly var item = ref casterDraws[i];
                if (item.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                {
                    rendered.Add(item.ItemIndex);
                }

                ulong matRev;
                bool animatedMat = false;
                if (item.IsFallbackPbr)
                {
                    matRev = GetFallbackMaterialByKey(item.MaterialKey).ShadowRevision;
                }
                else if (TryGetMaterial(item.MaterialKey, out var mat))
                {
                    matRev = mat.ShadowRevision;
                    animatedMat = mat.HasTimeAnimatedShadowCaster;
                }
                else
                {
                    matRev = 0UL;
                }
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                ulong meshRev = mesh.ShadowRevision;

                Vec3 minW;
                Vec3 maxW;
                ulong itemHash;
                bool isDynamic;
                if (!structuralChange)
                {
                    ref var prev = ref _hdrpShadowCasterCache[i];
                    if (prev.ItemIndex == item.ItemIndex
                        && prev.MaterialKey == item.MaterialKey
                        && prev.MeshKey == item.MeshKey
                        && prev.IsFallbackPbr == item.IsFallbackPbr
                        && prev.MaterialRevision == matRev
                        && prev.MeshRevision == meshRev
                        && prev.CastShadows == item.CastShadows
                        && prev.StaticShadowCaster == item.StaticShadowCaster
                        && prev.Layer == item.Layer
                        && prev.RenderingLayerMask == item.RenderingLayerMask
                        && prev.WorldUnity == item.WorldUnity
                        && prev.WorldCenterUnity == item.WorldCenterUnity
                        && prev.WorldBoundsExtentUnity == item.WorldBoundsExtentUnity)
                    {
                        minW = prev.MinW;
                        maxW = prev.MaxW;
                        itemHash = prev.Hash;
                        isDynamic = prev.IsAnimated;
                    }
                    else
                    {
                        if (prev.ItemIndex != item.ItemIndex)
                        {
                            structuralChange = true;
                        }
                        isDynamic = ClassifyShadowCasterDynamic(
                            _hdrpShadowMotionState,
                            in item,
                            mesh.IsMutableVertexStreams,
                            animatedMat,
                            meshRev);
                        ComputeDrawWorldAabb(in item, out minW, out maxW);
                        itemHash = HashShadowCaster(14695981039346656037UL, in item);
                        if (minW != prev.MinW || maxW != prev.MaxW)
                        {
                            _hdrpShadowDirtyIndicesScratch[dirtyBoundsCount] = i;
                            _hdrpShadowDirtyMinsScratch[dirtyBoundsCount] = minW;
                            _hdrpShadowDirtyMaxsScratch[dirtyBoundsCount] = maxW;
                            dirtyBoundsCount++;
                        }
                        prev = new CachedShadowCasterState(
                            item.ItemIndex, matRev, meshRev, item.CastShadows, item.StaticShadowCaster,
                            item.Layer, item.RenderingLayerMask, isDynamic, item.IsFallbackPbr, item.MaterialKey, item.MeshKey,
                            item.WorldUnity, item.WorldCenterUnity, item.WorldBoundsExtentUnity, minW, maxW, itemHash);
                    }
                }
                else
                {
                    isDynamic = ClassifyShadowCasterDynamic(
                        _hdrpShadowMotionState,
                        in item,
                        mesh.IsMutableVertexStreams,
                        animatedMat,
                        meshRev);
                    ComputeDrawWorldAabb(in item, out minW, out maxW);
                    itemHash = HashShadowCaster(14695981039346656037UL, in item);
                    _hdrpShadowCasterCache[i] = new CachedShadowCasterState(
                        item.ItemIndex, matRev, meshRev, item.CastShadows, item.StaticShadowCaster,
                        item.Layer, item.RenderingLayerMask, isDynamic, item.IsFallbackPbr, item.MaterialKey, item.MeshKey,
                        item.WorldUnity, item.WorldCenterUnity, item.WorldBoundsExtentUnity, minW, maxW, itemHash);
                }

                var center = 0.5f * (minW + maxW);
                var extent = 0.5f * (maxW - minW);
                _hdrpCasterBoundsScratch[i] = new HdrpCasterBounds(minW, maxW, center, extent, item.Layer, isDynamic, animatedMat);
                _hdrpShadowMinsScratch[i] = minW;
                _hdrpShadowMaxsScratch[i] = maxW;
                allCastersHash = (allCastersHash ^ itemHash) * fnvPrime;
                if (isDynamic)
                {
                    allDynamicCasterCount++;
                    allDynamicCastersHash = (allDynamicCastersHash ^ itemHash) * fnvPrime;
                    allDynamicHasTimeAnimated |= animatedMat;
                }
                else
                {
                    allStaticCasterCount++;
                    allStaticCastersHash = (allStaticCastersHash ^ itemHash) * fnvPrime;
                }
            }

            if (!ForceBruteForceShadowCulling && casterCount > 0)
            {
                bool needsRebuild = structuralChange || dirtyBoundsCount == casterCount;
                if (!needsRebuild && dirtyBoundsCount > 0)
                {
                    needsRebuild = !_hdrpShadowLbvh.RefitDirtySlots(
                        _hdrpShadowDirtyIndicesScratch.AsSpan(0, dirtyBoundsCount),
                        _hdrpShadowDirtyMinsScratch.AsSpan(0, dirtyBoundsCount),
                        _hdrpShadowDirtyMaxsScratch.AsSpan(0, dirtyBoundsCount));
                }
                if (needsRebuild)
                {
                    _hdrpShadowLbvh.Rebuild(_hdrpShadowMinsScratch.AsSpan(0, casterCount), _hdrpShadowMaxsScratch.AsSpan(0, casterCount));
                    _hdrpShadowLbvhCount = casterCount;
                }
                _hdrpShadowLbvhHash = allCastersHash;
            }
            else
            {
                _hdrpShadowLbvhCount = 0;
            }

            int totalShadowSlots = 0;
            bool hasDirShadow = false;
            var lighting = frameCtx.SceneLighting;
            bool useSceneLights = lighting is { UseSceneLights: true };
            int maxAtlasDim = GetMaxShadowAtlasDimension();

            Scene3DLightInfo? dirLight = null;
            if (useSceneLights && lighting!.MainLightInfo is { Kind: LightType.Directional, IsRealtimeContributor: true } mainDir)
            {
                bool casts = mainDir.Hdrp is { CastsShadows: true } hd
                    ? hd.ShadowDimmer > 0f
                    : (mainDir.Hdrp == null && mainDir.ShadowType != 0 && mainDir.ShadowStrength > 0f);
                if (casts)
                {
                    dirLight = mainDir;
                }
            }

            if (dirLight != null)
            {
                var hd = dirLight.Hdrp;
                var shadowSettings = frameCtx.HasHdrpVolumeState
                    ? frameCtx.HdrpVolumeState.Shadows
                    : new EvaluatedHdrpShadowSettings(
                        InterCascadeBorders: true,
                        MaxShadowDistance: 500f,
                        DirectionalTransmissionMultiplier: 1f,
                        CascadeShadowSplitCount: 4,
                        CascadeShadowSplit0: 0.05f,
                        CascadeShadowSplit1: 0.15f,
                        CascadeShadowSplit2: 0.30f,
                        CascadeShadowBorder0: 0.2f,
                        CascadeShadowBorder1: 0.2f,
                        CascadeShadowBorder2: 0.2f,
                        CascadeShadowBorder3: 0.2f);
                int cascadeCount = shadowSettings.CascadeShadowSplitCount;
                int atlasCols = cascadeCount >= 2 ? 2 : 1;
                int atlasRows = cascadeCount >= 3 ? 2 : 1;
                int maxTileDim = maxAtlasDim / Math.Max(atlasCols, atlasRows);
                int requestedTileSize;
                if (dirLight.ShadowCustomResolution > 0)
                {
                    requestedTileSize = dirLight.ShadowCustomResolution;
                }
                else if (hd is { ShadowResolution: > 0 } hdRes)
                {
                    requestedTileSize = hdRes.ShadowResolution;
                }
                else if (dirLight.ShadowResolution >= 0)
                {
                    requestedTileSize = frameCtx.ResolvedHdrpFrameSettings is { } fsDir
                        ? fsDir.ResolveDirectionalShadowResolution(dirLight.ShadowResolution)
                        : MapUnityShadowResolutionTier(dirLight.ShadowResolution, directional: true);
                }
                else if (frameCtx.ResolvedHdrpFrameSettings is { } fsDefaultDir)
                {
                    requestedTileSize = fsDefaultDir.ResolveDirectionalShadowResolution(2);
                }
                else
                {
                    requestedTileSize = 1024;
                }
                Span<float> splits = stackalloc float[5];
                bool valid = requestedTileSize > 0 && requestedTileSize <= maxTileDim;
                if (!valid)
                {
                    Logger.Warning($"Cannot render directional shadow for light {dirLight.LightPathId}: {atlasCols}x{atlasRows} tiles of {requestedTileSize}px exceed the device dimension of {maxAtlasDim}px.");
                }
                else
                {
                    try
                    {
                        ShadowCascadeMath.ComputeCascadeSplits(frameCtx.Near, MathF.Min(frameCtx.Far, shadowSettings.MaxShadowDistance),
                            cascadeCount, shadowSettings.CascadeShadowSplit0,
                            new Vec3(shadowSettings.CascadeShadowSplit0, shadowSettings.CascadeShadowSplit1, shadowSettings.CascadeShadowSplit2), splits);
                    }
                    catch (ArgumentOutOfRangeException ex)
                    {
                        Logger.Warning($"Cannot render directional shadow for light {dirLight.LightPathId}: {ex.Message}");
                        valid = false;
                    }
                }

                if (valid)
                {
                    int tileSize = requestedTileSize;
                    int atlasW = atlasCols * tileSize;
                    int atlasH = atlasRows * tileSize;
                    float slopeBias = hd?.SlopeBias ?? 0.5f;
                    float normalBias = hd?.NormalBias ?? 0.75f;
                    float dimmer = hd is { } hdDim ? Math.Clamp(hdDim.ShadowDimmer, 0f, 1f) : Math.Clamp(dirLight.ShadowStrength, 0f, 1f);
                    var tintLinear = hd is { } hdTint ? hdTint.ShadowTintLinear : default;
                    float penumbraTint = hd is { PenumbraTint: true } ? 1f : 0f;
                    float angularDiameterDeg = hd?.AngularDiameter ?? Scene3DHdrpLight.DefaultAngularDiameter;
                    uint dirCullingMask = dirLight.CullingMask;
                    uint? dirRenderingLayers = (frameCtx.ResolvedHdrpFrameSettings ?? lighting?.Environment?.HdrpSettings) is { LightLayers: true }
                        ? dirLight.RenderingLayerMask : null;

                    var lightForwardLH = dirLight.EffectiveDirectionRH;
                    lightForwardLH.X = -lightForwardLH.X;
                    lightForwardLH = NormalizeDirectionOrDefault(lightForwardLH, new Vec3(0f, -1f, 0f));

                    EnsureHdrpCascadeShadowAtlas(atlasW, atlasH);
                    EnsureHdrpShadowDataCapacity(cascadeCount);

                    ulong walkDirKey = 0UL;
                    if (hasWalkCaster && _activeWalkAvatar is { } walkPayload)
                    {
                        const ulong prime = 1099511628211UL;
                        walkDirKey = 14695981039346656037UL;
                        walkDirKey = (walkDirKey ^ unchecked((uint)walkPayload.GeometryVersion)) * prime;
                        walkDirKey = (walkDirKey ^ unchecked((uint)walkPayload.SkinPoseHash)) * prime;
                        var world = walkPayload.WorldUnity;
                        var words = MemoryMarshal.Cast<Mat4, uint>(MemoryMarshal.CreateReadOnlySpan(in world, 1));
                        for (int w = 0; w < words.Length; w++)
                        {
                            walkDirKey = (walkDirKey ^ words[w]) * prime;
                        }
                    }

                    var dirCacheKey = new HdrpDirectionalShadowCacheKey(
                        frameCtx.View,
                        frameCtx.RenderProjection,
                        frameCtx.Eye,
                        lightForwardLH,
                        tileSize,
                        normalBias,
                        slopeBias,
                        angularDiameterDeg,
                        dirCullingMask,
                        dirRenderingLayers,
                        shadowSettings,
                        allStaticCastersHash,
                        allStaticCasterCount);

                    bool dirCacheHit = !ForceDisableShadowCache
                        && _hdrpDirShadowCached
                        && _hdrpDirShadowCacheKey == dirCacheKey
                        && _hdrpDirShadowCachedHasWalkAvatar == hasWalkCaster
                        && (!hasWalkCaster || _hdrpDirShadowCachedWalkAvatarKey == walkDirKey)
                        && ((allDynamicCasterCount == 0 && _hdrpDirShadowDynamicCount == 0)
                            || (_hdrpDirShadowDynamicCount == allDynamicCasterCount
                                && _hdrpDirShadowDynamicHash == allDynamicCastersHash
                                && ((!allDynamicHasTimeAnimated && !_hdrpDirShadowDynamicHasTimeAnimated)
                                    || _hdrpDirShadowLastTime == frameCtx.Time)));

                    if (dirCacheHit)
                    {
                        LastFrameHdrpShadowCascadeCacheHits = cascadeCount;
                    }
                    else
                    {
                        ComputeHdrpDirectionalCascades(
                            frameCtx,
                            lightForwardLH,
                            shadowSettings,
                            cascadeCount,
                            splits,
                            atlasCols,
                            tileSize,
                            atlasW,
                            atlasH,
                            normalBias,
                            slopeBias,
                            angularDiameterDeg,
                            dirCullingMask,
                            dirRenderingLayers,
                            casterCount,
                            hasWalkCaster,
                            token);
                        _hdrpDirShadowCacheKey = dirCacheKey;
                        _hdrpDirShadowCached = !ForceDisableShadowCache;
                        _hdrpDirShadowLastTime = frameCtx.Time;
                        _hdrpDirShadowDynamicHash = allDynamicCastersHash;
                        _hdrpDirShadowDynamicCount = allDynamicCasterCount;
                        _hdrpDirShadowDynamicHasTimeAnimated = allDynamicHasTimeAnimated;
                        _hdrpDirShadowCachedHasWalkAvatar = hasWalkCaster;
                        _hdrpDirShadowCachedWalkAvatarKey = walkDirKey;
                    }

                    totalShadowSlots = cascadeCount;
                    hasDirShadow = true;
                    frameCtx.HdrpDirectionalShadowActive = true;
                    frameCtx.HdrpCascadeShadowCount = (uint)cascadeCount;
                    frameCtx.HdrpDirectionalShadowIndex = 0;
                    frameCtx.HdrpCascadeShadowAtlasSize = new Vec4(atlasW, atlasH, 1f / atlasW, 1f / atlasH);
                    frameCtx.HdrpDirectionalShadowTintLinear = tintLinear;
                    frameCtx.HdrpDirectionalShadowDimmer = dimmer;
                    frameCtx.HdrpDirectionalShadowPenumbraTint = penumbraTint;
                }
            }
            if (!hasDirShadow)
            {
                // Punctual lights can reuse the directional slots in the shared shadow data buffer.
                _hdrpDirShadowCached = false;
            }

            if (useSceneLights && lighting!.AdditionalLights is { Count: > 0 } addLights)
            {
                PrepareHdrpLightTilesCore(frameCtx, deferUploadForShadows: true);
                int visCount = _hdrpVisibleLightCount;
                if (visCount > 0)
                {
                    _hdrpPunctualCandidatesScratch.Clear();
                    var eye = frameCtx.Eye;
                    for (int visIdx = 0; visIdx < visCount; visIdx++)
                    {
                        int srcIdx = _hdrpVisibleLightSourceIndices[visIdx];
                        var l = addLights[srcIdx];
                        int gpuType = unchecked((int)_hdrpLights[visIdx].GpuLightType);
                        bool isPoint = gpuType == HdrpRenderPipelineProvider.HdrpLightTypePoint;
                        bool isArea = gpuType is HdrpRenderPipelineProvider.HdrpLightTypeRectangle or HdrpRenderPipelineProvider.HdrpLightTypeDisc;
                        if (gpuType is not (HdrpRenderPipelineProvider.HdrpLightTypePoint
                            or HdrpRenderPipelineProvider.HdrpLightTypeSpot
                            or HdrpRenderPipelineProvider.HdrpLightTypePyramidSpot
                            or HdrpRenderPipelineProvider.HdrpLightTypeRectangle
                            or HdrpRenderPipelineProvider.HdrpLightTypeDisc)
                            || !float.IsFinite(l.Range) || l.Range <= 0f)
                        {
                            continue;
                        }
                        bool casts = l.Hdrp is { CastsShadows: true } hd
                            ? hd.ShadowDimmer > 0f
                            : (l.Hdrp == null && l.ShadowType != 0 && l.ShadowStrength > 0f);
                        if (!casts)
                        {
                            continue;
                        }

                        var posWS = l.DirectionOrPositionRH;
                        posWS.X = -posWS.X;
                        float distSq = Vec3.DistanceSquared(posWS, eye);
                        if (l.Hdrp is { ShadowFadeDistance: > 0f } hdFade
                            && distSq >= hdFade.ShadowFadeDistance * hdFade.ShadowFadeDistance)
                        {
                            continue;
                        }

                        var fwdLH = l.EffectiveDirectionRH;
                        fwdLH.X = -fwdLH.X;
                        fwdLH = NormalizeDirectionOrDefault(fwdLH, new Vec3(0f, -1f, 0f));

                        var hdL = l.Hdrp;
                        float fovDeg = isPoint
                            ? 90f
                            : isArea
                                ? Math.Clamp(hdL is { UseCustomSpotShadowCone: true } hdAreaCone ? hdAreaCone.CustomSpotShadowCone : 135f, 1f, 176f)
                                : Math.Clamp(hdL is { UseCustomSpotShadowCone: true } hdCone ? hdCone.CustomSpotShadowCone : l.SpotAngle, 1f, 176f);
                        float near = hdL is { ShadowNearPlane: > 0f } hdNear ? hdNear.ShadowNearPlane : l.ShadowNearPlane;
                        float far = l.Range;
                        if (!(near > 0f && far > near))
                        {
                            Logger.Warning($"Cannot project HDRP shadow for light {l.LightPathId}: invalid depth range.");
                            continue;
                        }
                        float normalBias = hdL?.NormalBias ?? 0.75f;
                        float slopeBias = hdL?.SlopeBias ?? 0.5f;
                        float lightRadiusWS;
                        if (gpuType == HdrpRenderPipelineProvider.HdrpLightTypeRectangle)
                        {
                            float w = hdL is { ShapeWidth: > 0f } hdW ? hdW.ShapeWidth : (l.AreaSize.X > 0f ? l.AreaSize.X : 0.5f);
                            float h = hdL is { ShapeHeight: > 0f } hdH ? hdH.ShapeHeight : (l.AreaSize.Y > 0f ? l.AreaSize.Y : 0.5f);
                            lightRadiusWS = MathF.Max(0.05f, 0.25f * (w + h));
                        }
                        else if (gpuType == HdrpRenderPipelineProvider.HdrpLightTypeDisc)
                        {
                            float w = hdL is { ShapeWidth: > 0f } hdW ? hdW.ShapeWidth : (l.AreaSize.X > 0f ? l.AreaSize.X : 0.5f);
                            lightRadiusWS = MathF.Max(0.05f, 0.5f * w);
                        }
                        else
                        {
                            lightRadiusWS = hdL is { Radius: > 0f } hdR ? hdR.Radius : (l.ShapeRadius > 0f ? l.ShapeRadius : 0.05f);
                        }

                        var col = _hdrpLights[visIdx].ColorLinearIntensity;
                        float lum = col.X * 0.2126f + col.Y * 0.7152f + col.Z * 0.0722f;
                        float score = lum * l.Range / MathF.Max(1f, MathF.Sqrt(distSq));
                        _hdrpPunctualCandidatesScratch.Add(new HdrpPunctualCandidate(
                            visIdx, srcIdx, l, gpuType, posWS, fwdLH, score, isPoint, isArea,
                            lightRadiusWS, isPoint ? 6 : 1, fovDeg, near, far, normalBias, slopeBias));
                    }

                    if (_hdrpPunctualCandidatesScratch.Count > 1)
                    {
                        _hdrpPunctualCandidatesScratch.Sort(HdrpPunctualCandidateComparison);
                    }

                    _hdrpAllocatedPunctualScratch.Clear();
                    int totalTilesNeeded = 0;
                    int requestedPunctualTileSize = 0;
                    for (int i = 0; i < _hdrpPunctualCandidatesScratch.Count; i++)
                    {
                        var cand = _hdrpPunctualCandidatesScratch[i];
                        var l = cand.Light;
                        int reqRes;
                        if (l.ShadowCustomResolution > 0)
                        {
                            reqRes = l.ShadowCustomResolution;
                        }
                        else if (l.Hdrp is { ShadowResolution: > 0 } hdRes)
                        {
                            reqRes = hdRes.ShadowResolution;
                        }
                        else if (l.ShadowResolution >= 0)
                        {
                            reqRes = frameCtx.ResolvedHdrpFrameSettings is { } fsP
                                ? fsP.ResolvePunctualShadowResolution(l.ShadowResolution)
                                : MapUnityShadowResolutionTier(l.ShadowResolution, directional: false);
                        }
                        else if (frameCtx.ResolvedHdrpFrameSettings is { } fsPDefault)
                        {
                            reqRes = fsPDefault.ResolvePunctualShadowResolution(1);
                        }
                        else
                        {
                            reqRes = 512;
                        }
                        int flatBase = totalTilesNeeded;
                        if (!TryReserveShadowTiles(maxAtlasDim, reqRes, cand.TileCount, ref requestedPunctualTileSize, ref totalTilesNeeded))
                        {
                            Logger.Warning($"Cannot add HDRP shadow for light {l.LightPathId}: {cand.TileCount} faces of {reqRes}px do not fit the {maxAtlasDim}px device atlas.");
                            continue;
                        }

                        int slotBase = totalShadowSlots + flatBase;
                        _hdrpAllocatedPunctualScratch.Add(new HdrpAllocatedPunctualShadow(
                            cand.VisibleIndex,
                            cand.SourceIndex,
                            flatBase,
                            slotBase,
                            cand.TileCount,
                            cand.GpuType,
                            l,
                            cand.PositionWS,
                            cand.ForwardLH,
                            cand.FovDeg,
                            cand.NearPlane,
                            cand.FarPlane,
                            cand.NormalBias,
                            cand.SlopeBias,
                            cand.LightRadiusWS));
                    }

                    if (_hdrpAllocatedPunctualScratch.Count > 0)
                    {
                        int neededGridDim = (int)Math.Ceiling(Math.Sqrt(totalTilesNeeded));
                        EnsureHdrpPunctualShadowAtlas(requestedPunctualTileSize, neededGridDim);
                        EnsureHdrpPunctualSlotCapacity(Math.Max(totalTilesNeeded, _hdrpPunctualGridDim * _hdrpPunctualGridDim));
                        EnsureHdrpShadowDataCapacity(totalShadowSlots + totalTilesNeeded);

                        RenderHdrpPunctualShadows(frameCtx, casterCount, hasWalkCaster, totalTilesNeeded, token);

                        for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
                        {
                            var alloc = _hdrpAllocatedPunctualScratch[i];
                            var hd = alloc.Light.Hdrp;
                            float dimmer = hd is { } hdDim ? Math.Clamp(hdDim.ShadowDimmer, 0f, 1f) : Math.Clamp(alloc.Light.ShadowStrength, 0f, 1f);
                            var tintLinear = hd is { } hdTint ? hdTint.ShadowTintLinear : default;
                            float penumbraTint = hd is { PenumbraTint: true } ? 1f : 0f;

                            var gpuLight = _hdrpLights[alloc.VisibleIndex];
                            _hdrpLights[alloc.VisibleIndex] = gpuLight with
                            {
                                ShadowTintDimmer = new Vec4(tintLinear, dimmer),
                                ShadowIndex = alloc.ShadowSlotBase,
                                PenumbraTint = penumbraTint
                            };
                        }

                        totalShadowSlots += totalTilesNeeded;
                        frameCtx.HdrpPunctualShadowActive = true;
                        frameCtx.HdrpShadowAtlasSize = new Vec4(
                            _hdrpPunctualAtlasSize, _hdrpPunctualAtlasSize,
                            1f / _hdrpPunctualAtlasSize, 1f / _hdrpPunctualAtlasSize);
                    }
                }

                UploadHdrpLightTileBuffers(_hdrpVisibleLightCount, (int)_hdrpTileWords, _hdrpVisibleTileCount);
                _hdrpTileCamera = (frameCtx.ViewProj, frameCtx.Eye, frameCtx.Width, frameCtx.Height, true, _hdrpCookieAtlasVersion);
            }

            var requiredShadowVariants = _unifiedCacheHdrpShadowVariants
                | CollectActiveHdrpCustomPassShadowVariants(frameCtx);
            if (_hdrpDeferredScratch.Count > 0)
            {
                requiredShadowVariants |= HdrpShadowBufferVariants.Directional104 | HdrpShadowBufferVariants.ShadowDatas208;
            }
            using (BeginTimingPhase(FrameTimingPhase.BufferUpload))
            {
                PreUploadHdrpShadowBuffers(hasDirShadow, totalShadowSlots, requiredShadowVariants);
            }

            PrepareHdrpDirectionalLights(frameCtx);
        }
    }
}
