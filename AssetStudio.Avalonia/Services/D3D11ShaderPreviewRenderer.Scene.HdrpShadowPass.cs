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

            if (!frameCtx.Options.EnableShadows || _hdrpShadowCastersScratch.Count == 0)
            {
                PrepareHdrpDirectionalLights(frameCtx);
                return;
            }

            EnsureHdrpShadowBaseResources();

            // Precompute world AABBs and cached deterministic hashes across all HDRP shadow casters once per frame.
            int casterCount = _hdrpShadowCastersScratch.Count;
            if (_hdrpCasterBoundsScratch.Length < casterCount)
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
            bool structuralChange = _hdrpShadowLbvhCount != casterCount;
            int dirtyBoundsCount = 0;
            for (int i = 0; i < casterCount; i++)
            {
                var item = _hdrpShadowCastersScratch[i];
                if (item.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                {
                    rendered.Add(item.ItemIndex);
                }

                ulong matRev = 0UL;
                bool animated = false;
                if (TryGetMaterial(item.MaterialKey, out var mat))
                {
                    matRev = mat.ShadowRevision;
                    animated = mat.Scene.IsAnimated;
                }
                ulong meshRev = GetMeshByKey(item.MeshKey).ShadowRevision;

                Vec3 minW;
                Vec3 maxW;
                ulong itemHash;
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
                        && prev.WorldUnity == item.WorldUnity
                        && prev.WorldCenterUnity == item.WorldCenterUnity
                        && prev.WorldBoundsExtentUnity == item.WorldBoundsExtentUnity)
                    {
                        minW = prev.MinW;
                        maxW = prev.MaxW;
                        itemHash = prev.Hash;
                        animated = prev.IsAnimated;
                    }
                    else
                    {
                        if (prev.ItemIndex != item.ItemIndex)
                        {
                            structuralChange = true;
                        }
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
                            item.ItemIndex, matRev, meshRev, item.CastShadows, animated,
                            item.IsFallbackPbr, item.MaterialKey, item.MeshKey, item.WorldUnity,
                            item.WorldCenterUnity, item.WorldBoundsExtentUnity, minW, maxW, itemHash);
                    }
                }
                else
                {
                    ComputeDrawWorldAabb(in item, out minW, out maxW);
                    itemHash = HashShadowCaster(14695981039346656037UL, in item);
                    _hdrpShadowCasterCache[i] = new CachedShadowCasterState(
                        item.ItemIndex, matRev, meshRev, item.CastShadows, animated,
                        item.IsFallbackPbr, item.MaterialKey, item.MeshKey, item.WorldUnity,
                        item.WorldCenterUnity, item.WorldBoundsExtentUnity, minW, maxW, itemHash);
                }

                var center = 0.5f * (minW + maxW);
                var extent = 0.5f * (maxW - minW);
                _hdrpCasterBoundsScratch[i] = new HdrpCasterBounds(minW, maxW, center, extent, animated);
                _hdrpShadowMinsScratch[i] = minW;
                _hdrpShadowMaxsScratch[i] = maxW;
                allCastersHash = (allCastersHash ^ itemHash) * fnvPrime;
                if (animated)
                {
                    allDynamicCasterCount++;
                    allDynamicCastersHash = (allDynamicCastersHash ^ itemHash) * fnvPrime;
                }
                else
                {
                    allStaticCasterCount++;
                    allStaticCastersHash = (allStaticCastersHash ^ itemHash) * fnvPrime;
                }
            }

            if (!ForceBruteForceShadowCulling)
            {
                bool needsRebuild = structuralChange || _hdrpShadowLbvhCount != casterCount || dirtyBoundsCount > casterCount / 2;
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

            int totalShadowSlots = 0;
            bool hasDirShadow = false;
            var lighting = frameCtx.SceneLighting;
            bool useSceneLights = lighting is { UseSceneLights: true };

            // 1. Directional CSM
            Scene3DLightInfo? dirLight = null;
            if (useSceneLights && lighting!.MainLightInfo is { Kind: LightType.Directional, IsRealtimeContributor: true } mainDir)
            {
                bool casts = mainDir.Hdrp is { CastsShadows: true } hd
                    ? hd.ShadowDimmer > 1e-4f
                    : (mainDir.Hdrp == null && mainDir.ShadowType != 0 && mainDir.ShadowStrength > 1e-4f);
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
                int cascadeCount = Math.Clamp(shadowSettings.CascadeShadowSplitCount, 1, 4);
                int maxTileDim = ShaderPreviewService.MaxDrawTargetSize;
                int requestedTileSize = hd is { ShadowResolution: > 0 } hdRes ? hdRes.ShadowResolution : 1024;
                int tileSize = Math.Clamp(requestedTileSize, 256, maxTileDim);
                if (tileSize > 1024)
                {
                    var memBudget = _device.QueryMemoryBudget();
                    if (memBudget.BudgetQuerySupported && memBudget.LocalBudgetBytes > 0)
                    {
                        long atlasDim = cascadeCount > 1 ? tileSize * 2L : tileSize;
                        long estimatedBytes = atlasDim * atlasDim * 4L;
                        if (estimatedBytes * 8L > memBudget.LocalBudgetBytes)
                        {
                            tileSize = 1024;
                        }
                    }
                }
                int atlasW = cascadeCount > 1 ? tileSize * 2 : tileSize;
                int atlasH = cascadeCount > 1 ? tileSize * 2 : tileSize;
                float slopeBias = hd is { } hdSlope ? Math.Clamp(hdSlope.SlopeBias, 0f, 4f) : 0.5f;
                float normalBias = hd is { } hdNormal ? Math.Clamp(hdNormal.NormalBias, 0f, 4f) : 0.75f;
                float dimmer = hd is { } hdDim ? Math.Clamp(hdDim.ShadowDimmer, 0f, 1f) : Math.Clamp(dirLight.ShadowStrength, 0f, 1f);
                var tintLinear = hd is { } hdTint ? hdTint.ShadowTintLinear : default;
                float penumbraTint = hd is { PenumbraTint: true } ? 1f : 0f;

                var lightForwardLH = dirLight.EffectiveDirectionRH;
                lightForwardLH.X = -lightForwardLH.X;
                lightForwardLH = NormalizeDirectionOrDefault(lightForwardLH, new Vec3(0f, -1f, 0f));

                EnsureHdrpCascadeShadowAtlas(atlasW, atlasH);

                var dirCacheKey = new HdrpDirectionalShadowCacheKey(
                    frameCtx.View,
                    frameCtx.RenderProjection,
                    frameCtx.Eye,
                    lightForwardLH,
                    tileSize,
                    normalBias,
                    slopeBias,
                    shadowSettings,
                    allStaticCastersHash,
                    allStaticCasterCount);

                bool dirCacheHit = !ForceDisableShadowCache
                    && _hdrpDirShadowCached
                    && _hdrpDirShadowCacheKey == dirCacheKey
                    && ((allDynamicCasterCount == 0 && _hdrpDirShadowDynamicCount == 0)
                        || (_hdrpDirShadowDynamicCount == allDynamicCasterCount
                            && _hdrpDirShadowDynamicHash == allDynamicCastersHash
                            && _hdrpDirShadowLastTime == frameCtx.Time));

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
                        tileSize,
                        atlasW,
                        atlasH,
                        normalBias,
                        slopeBias,
                        casterCount,
                        token);
                    _hdrpDirShadowCacheKey = dirCacheKey;
                    _hdrpDirShadowCached = !ForceDisableShadowCache;
                    _hdrpDirShadowLastTime = frameCtx.Time;
                    _hdrpDirShadowDynamicHash = allDynamicCastersHash;
                    _hdrpDirShadowDynamicCount = allDynamicCasterCount;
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

            // 2. Punctual Spot & Point Shadow Atlas (2048x2048, up to 16 512x512 tiles)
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
                        int gpuType = unchecked((int)BitConverter.SingleToUInt32Bits(_hdrpLights[visIdx].ShadowMeta.Y));
                        if (gpuType is not (HdrpRenderPipelineProvider.HdrpLightTypePoint
                            or HdrpRenderPipelineProvider.HdrpLightTypeSpot
                            or HdrpRenderPipelineProvider.HdrpLightTypePyramidSpot)
                            || !(l.Range > 0.05f))
                        {
                            continue;
                        }
                        bool casts = l.Hdrp is { CastsShadows: true } hd
                            ? hd.ShadowDimmer > 1e-4f
                            : (l.Hdrp == null && l.ShadowType != 0 && l.ShadowStrength > 1e-4f);
                        if (!casts)
                        {
                            continue;
                        }

                        var posWS = l.DirectionOrPositionRH;
                        posWS.X = -posWS.X;
                        float distSq = Vec3.DistanceSquared(posWS, eye);
                        float fadeDist = l.Hdrp is { ShadowFadeDistance: > 0f } hdFade ? hdFade.ShadowFadeDistance : 10000f;
                        if (float.IsFinite(fadeDist) && distSq >= fadeDist * fadeDist)
                        {
                            continue;
                        }

                        var fwdLH = l.EffectiveDirectionRH;
                        fwdLH.X = -fwdLH.X;
                        fwdLH = NormalizeDirectionOrDefault(fwdLH, new Vec3(0f, -1f, 0f));

                        var col = _hdrpLights[visIdx].ColorLayers;
                        float lum = col.X * 0.2126f + col.Y * 0.7152f + col.Z * 0.0722f;
                        float score = lum * MathF.Min(l.Range, 250f) / MathF.Max(1f, MathF.Sqrt(distSq));
                        _hdrpPunctualCandidatesScratch.Add(new HdrpPunctualCandidate(
                            visIdx, srcIdx, l, posWS, fwdLH, score, gpuType == HdrpRenderPipelineProvider.HdrpLightTypePoint));
                    }

                    if (_hdrpPunctualCandidatesScratch.Count > 1)
                    {
                        _hdrpPunctualCandidatesScratch.Sort(HdrpPunctualCandidateComparison);
                    }

                    _hdrpAllocatedPunctualScratch.Clear();
                    int tilesUsed = 0;
                    int pointCount = 0;
                    for (int i = 0; i < _hdrpPunctualCandidatesScratch.Count && tilesUsed < HdrpMaxPunctualTiles; i++)
                    {
                        var cand = _hdrpPunctualCandidatesScratch[i];
                        int needed = cand.IsPoint ? 6 : 1;
                        if (cand.IsPoint && pointCount >= HdrpMaxPointShadowLights)
                        {
                            continue;
                        }
                        if (tilesUsed + needed > HdrpMaxPunctualTiles)
                        {
                            continue;
                        }

                        var l = cand.Light;
                        var hd = l.Hdrp;
                        float fovDeg = cand.IsPoint
                            ? 90f
                            : Math.Clamp(hd is { UseCustomSpotShadowCone: true } hdCone ? hdCone.CustomSpotShadowCone : l.SpotAngle, 1f, 176f);
                        float near = Math.Clamp(hd is { ShadowNearPlane: > 0f } hdNear ? hdNear.ShadowNearPlane : 0.1f, 0.05f, MathF.Max(0.06f, l.Range * 0.5f));
                        float far = MathF.Max(near + 0.1f, l.Range);
                        float normalBias = hd is { } hdN ? Math.Clamp(hdN.NormalBias, 0f, 4f) : 0.75f;
                        float slopeBias = hd is { } hdS ? Math.Clamp(hdS.SlopeBias, 0f, 4f) : 0.5f;

                        // Query and hash casters intersecting this punctual light's range sphere via LBVH.
                        int allocIdx = _hdrpAllocatedPunctualScratch.Count;
                        var sphereList = _hdrpPunctualSphereIndices[allocIdx];
                        sphereList.Clear();
                        if (!ForceBruteForceShadowCulling)
                        {
                            _hdrpShadowLbvh.QuerySphere(cand.PositionWS, far, sphereList, shadowCastersOnly: false);
                            if (sphereList.Count > 1)
                            {
                                CollectionsMarshal.AsSpan(sphereList).Sort();
                            }
                        }
                        else
                        {
                            float rangeSq = far * far;
                            for (int c = 0; c < casterCount; c++)
                            {
                                ref readonly var cb = ref _hdrpCasterBoundsScratch[c];
                                if (SceneVisibility.AabbIntersectsSphereSq(cb.Min, cb.Max, cand.PositionWS, rangeSq))
                                {
                                    sphereList.Add(c);
                                }
                            }
                        }

                        ulong localHash = 14695981039346656037UL;
                        bool localAnimated = false;
                        for (int sIdx = 0; sIdx < sphereList.Count; sIdx++)
                        {
                            int c = sphereList[sIdx];
                            localHash = (localHash ^ _hdrpShadowCasterCache[c].Hash) * fnvPrime;
                            localAnimated |= _hdrpCasterBoundsScratch[c].IsAnimated;
                        }

                        int slotBase = totalShadowSlots + tilesUsed;
                        _hdrpAllocatedPunctualScratch.Add(new HdrpAllocatedPunctualShadow(
                            cand.VisibleIndex,
                            cand.SourceIndex,
                            tilesUsed,
                            slotBase,
                            needed,
                            l,
                            cand.PositionWS,
                            cand.ForwardLH,
                            fovDeg,
                            near,
                            far,
                            normalBias,
                            slopeBias,
                            localHash,
                            localAnimated));
                        tilesUsed += needed;
                        if (cand.IsPoint) pointCount++;
                    }

                    if (_hdrpAllocatedPunctualScratch.Count > 0)
                    {
                        EnsureHdrpPunctualShadowAtlas();

                        // Per-tile LRU cache lookup: punctual shadow depth maps are 100% camera-independent,
                        // so camera movement or light rank swaps keep existing tiles resident at zero GPU cost.
                        int flatTileCount = 0;
                        for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
                        {
                            var alloc = _hdrpAllocatedPunctualScratch[i];
                            bool isPoint = alloc.TileCount == 6;
                            for (int face = 0; face < alloc.TileCount; face++)
                            {
                                int hitSlot = -1;
                                for (int s = 0; s < HdrpMaxPunctualTiles; s++)
                                {
                                    ref var slot = ref _hdrpPunctualTileSlots[s];
                                    if (!ForceDisableShadowCache
                                        && slot.Valid
                                        && slot.LastUsedFrameId != frameCtx.FrameId
                                        && slot.SourceLightIndex == alloc.SourceIndex
                                        && slot.FaceIndex == face
                                        && slot.IsPoint == isPoint
                                        && slot.PositionWS == alloc.PositionWS
                                        && slot.ForwardLH == alloc.ForwardLH
                                        && slot.FovDeg == alloc.FovDeg
                                        && slot.NearPlane == alloc.NearPlane
                                        && slot.FarPlane == alloc.FarPlane
                                        && slot.SlopeBias == alloc.SlopeBias
                                        && slot.IntersectingCasterHash == alloc.IntersectingCasterHash
                                        && (!alloc.AnyAnimatedCaster || slot.LastTime == frameCtx.Time))
                                    {
                                        hitSlot = s;
                                        slot.LastUsedFrameId = frameCtx.FrameId;
                                        break;
                                    }
                                }
                                _hdrpPunctualAssignedTile[flatTileCount] = hitSlot;
                                _hdrpPunctualTileNeedsRender[flatTileCount] = hitSlot < 0;
                                flatTileCount++;
                            }
                        }

                        bool anyTileMiss = false;
                        for (int flat = 0; flat < flatTileCount; flat++)
                        {
                            if (_hdrpPunctualAssignedTile[flat] >= 0) continue;
                            anyTileMiss = true;
                            int bestSlot = -1;
                            long oldestFrame = long.MaxValue;
                            for (int s = 0; s < HdrpMaxPunctualTiles; s++)
                            {
                                ref readonly var slot = ref _hdrpPunctualTileSlots[s];
                                if (slot.LastUsedFrameId == frameCtx.FrameId) continue;
                                if (!slot.Valid)
                                {
                                    bestSlot = s;
                                    break;
                                }
                                if (slot.LastUsedFrameId < oldestFrame)
                                {
                                    oldestFrame = slot.LastUsedFrameId;
                                    bestSlot = s;
                                }
                            }
                            _hdrpPunctualAssignedTile[flat] = bestSlot;
                            _hdrpPunctualTileSlots[bestSlot].LastUsedFrameId = frameCtx.FrameId;
                        }

                        if (anyTileMiss)
                        {
                            _device.ClearBindings();
                        }

                        int flatCursor = 0;
                        for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
                        {
                            var alloc = _hdrpAllocatedPunctualScratch[i];
                            WriteAndRenderPunctualShadow(frameCtx, in alloc, flatCursor, _hdrpPunctualSphereIndices[i], token);
                            flatCursor += alloc.TileCount;

                            var hd = alloc.Light.Hdrp;
                            float dimmer = hd is { } hdDim ? Math.Clamp(hdDim.ShadowDimmer, 0f, 1f) : Math.Clamp(alloc.Light.ShadowStrength, 0f, 1f);
                            var tintLinear = hd is { } hdTint ? hdTint.ShadowTintLinear : default;
                            float penumbraTint = hd is { PenumbraTint: true } ? 1f : 0f;

                            var gpuLight = _hdrpLights[alloc.VisibleIndex];
                            _hdrpLights[alloc.VisibleIndex] = gpuLight with
                            {
                                ShadowTintDimmer = new Vec4(tintLinear, dimmer),
                                ShadowMeta = new Vec4(Bits(unchecked((uint)alloc.ShadowSlotBase)), gpuLight.ShadowMeta.Y, penumbraTint, gpuLight.ShadowMeta.W)
                            };
                        }

                        if (anyTileMiss)
                        {
                            _device.ClearBindings();
                        }

                        totalShadowSlots += tilesUsed;
                        frameCtx.HdrpPunctualShadowActive = true;
                        frameCtx.HdrpShadowAtlasSize = new Vec4(
                            HdrpPunctualAtlasSize, HdrpPunctualAtlasSize,
                            1f / HdrpPunctualAtlasSize, 1f / HdrpPunctualAtlasSize);
                    }
                }

                UploadHdrpLightTileBuffers(_hdrpVisibleLightCount, (int)_hdrpTileWords, _hdrpVisibleTileCount);
                _hdrpTileCamera = (frameCtx.ViewProj, frameCtx.Eye, frameCtx.Width, frameCtx.Height, true, _hdrpCookieAtlasVersion);
            }

            if (hasDirShadow)
            {
                UploadOrResizeMutableStructuredBuffer(
                    ref _hdrpDirectionalShadowDataBuffer,
                    ref _hdrpDirectionalShadowDataBufferBytes,
                    _hdrpDirectionalShadowDataScratch.AsSpan(0, HdrpRenderPipelineProvider.DirectionalShadowDataStride),
                    HdrpRenderPipelineProvider.DirectionalShadowDataStride);
                _hdrpDirShadowDataVersion++;
            }
            if (totalShadowSlots > 0)
            {
                UploadOrResizeMutableStructuredBuffer(
                    ref _hdrpShadowDatasBuffer,
                    ref _hdrpShadowDatasBufferBytes,
                    _hdrpShadowDatasScratch.AsSpan(0, totalShadowSlots * HdrpRenderPipelineProvider.HdShadowDataStride),
                    HdrpRenderPipelineProvider.HdShadowDataStride);
                _hdrpShadowDatasSlotCount = totalShadowSlots;
                _hdrpShadowDatasVersion++;
            }

            PrepareHdrpDirectionalLights(frameCtx);
        }
    }
}
