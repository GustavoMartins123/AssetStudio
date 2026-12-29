#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Lighting;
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
        private void ExecuteDirectionalShadowPass(
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token)
        {
            LastFrameDirShadowDrawCount = 0;
            LastFrameDirShadowCacheHit = false;
            frameCtx.HasMainShadowCascades = false;
            frameCtx.MainShadowCascades = default;
            frameCtx.HasAdditionalShadows = false;
            frameCtx.AdditionalShadowAtlas = default;
            frameCtx.AdditionalShadows = UrpRenderPipelineProvider.PackAdditionalLightShadowUniforms(
                0, default, default, default, default, 1, 1);

            bool hasWalkCaster = HasActiveWalkAvatarShadowCaster;
            bool hasPotentialAdditionalShadowLights = HasAnyShadowCastingAdditionalLight(frameCtx.ActiveAdditionalLights);

            var identity = NumericsMatrix4x4.Identity;
            frameCtx.ShadowActive = false;
            frameCtx.PackedShadows = UrpRenderPipelineProvider.PackMainLightShadowUniforms(
                in identity, NumericsVector3.Zero, 0f, 0f, softShadows: false, ShadowMapSize);
            if (!frameCtx.Options.EnableShadows
                || (_shadowCastersScratch.Count == 0 && !hasWalkCaster))
            {
                return;
            }

            TryRebindRestoredTextures();

            int casterCount = _shadowCastersScratch.Count;
            if (_dirShadowMinsScratch.Length < casterCount)
            {
                int cap = Math.Max(64, (int)BitOperations.RoundUpToPowerOf2((uint)casterCount));
                _dirShadowMinsScratch = new NumericsVector3[cap];
                _dirShadowMaxsScratch = new NumericsVector3[cap];
                Array.Resize(ref _dirShadowCasterCache, cap);
                _dirShadowDirtyIndicesScratch = new int[cap];
                _dirShadowDirtyMinsScratch = new NumericsVector3[cap];
                _dirShadowDirtyMaxsScratch = new NumericsVector3[cap];
            }

            const ulong fnvPrime = 1099511628211UL;
            var castersSpan = CollectionsMarshal.AsSpan(_shadowCastersScratch);
            var castersMin = new NumericsVector3(float.PositiveInfinity);
            var castersMax = new NumericsVector3(float.NegativeInfinity);
            ulong allCastersHash = 14695981039346656037UL;
            bool structuralChange = _dirShadowLbvhCount != casterCount;
            int dirtyBoundsCount = 0;

            for (int i = 0; i < casterCount; i++)
            {
                ref readonly var item = ref castersSpan[i];
                if (item.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                {
                    rendered.Add(item.ItemIndex);
                }

                ulong matRev;
                bool isAnimatedMat = false;
                if (item.IsFallbackPbr)
                {
                    matRev = GetFallbackMaterialByKey(item.MaterialKey).ShadowRevision;
                }
                else
                {
                    var mat = GetMaterialByKey(item.MaterialKey);
                    matRev = mat.ShadowRevision;
                    isAnimatedMat = mat.Scene.IsAnimated;
                }
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                ulong meshRev = mesh.ShadowRevision;

                NumericsVector3 minW;
                NumericsVector3 maxW;
                ulong itemHash;
                bool isDynamic;
                if (!structuralChange)
                {
                    ref var prev = ref _dirShadowCasterCache[i];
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
                            _dirShadowMotionState,
                            in item,
                            mesh.IsMutableVertexStreams,
                            isAnimatedMat,
                            meshRev);
                        ComputeDrawWorldAabb(in item, out minW, out maxW);
                        itemHash = HashShadowCaster(14695981039346656037UL, in item);
                        if (minW != prev.MinW || maxW != prev.MaxW)
                        {
                            _dirShadowDirtyIndicesScratch[dirtyBoundsCount] = i;
                            _dirShadowDirtyMinsScratch[dirtyBoundsCount] = minW;
                            _dirShadowDirtyMaxsScratch[dirtyBoundsCount] = maxW;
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
                        _dirShadowMotionState,
                        in item,
                        mesh.IsMutableVertexStreams,
                        isAnimatedMat,
                        meshRev);
                    ComputeDrawWorldAabb(in item, out minW, out maxW);
                    itemHash = HashShadowCaster(14695981039346656037UL, in item);
                    _dirShadowCasterCache[i] = new CachedShadowCasterState(
                        item.ItemIndex, matRev, meshRev, item.CastShadows, item.StaticShadowCaster,
                        item.Layer, item.RenderingLayerMask, isDynamic, item.IsFallbackPbr, item.MaterialKey, item.MeshKey,
                        item.WorldUnity, item.WorldCenterUnity, item.WorldBoundsExtentUnity, minW, maxW, itemHash);
                }

                _dirShadowMinsScratch[i] = minW;
                _dirShadowMaxsScratch[i] = maxW;
                castersMin = NumericsVector3.Min(castersMin, minW);
                castersMax = NumericsVector3.Max(castersMax, maxW);
                allCastersHash = (allCastersHash ^ itemHash) * fnvPrime;
            }

            if (hasWalkCaster)
            {
                ComputeWalkAvatarShadowBounds(out var walkMin, out var walkMax);
                castersMin = NumericsVector3.Min(castersMin, walkMin);
                castersMax = NumericsVector3.Max(castersMax, walkMax);
            }

            if (!ForceBruteForceShadowCulling && casterCount > 0)
            {
                bool needsRebuild = structuralChange || dirtyBoundsCount == casterCount;
                if (!needsRebuild && dirtyBoundsCount > 0)
                {
                    needsRebuild = !_dirShadowLbvh.RefitDirtySlots(
                        _dirShadowDirtyIndicesScratch.AsSpan(0, dirtyBoundsCount),
                        _dirShadowDirtyMinsScratch.AsSpan(0, dirtyBoundsCount),
                        _dirShadowDirtyMaxsScratch.AsSpan(0, dirtyBoundsCount));
                }
                if (needsRebuild)
                {
                    _dirShadowLbvh.Rebuild(
                        _dirShadowMinsScratch.AsSpan(0, casterCount),
                        _dirShadowMaxsScratch.AsSpan(0, casterCount));
                    _dirShadowLbvhCount = casterCount;
                }
                _dirShadowLbvhHash = allCastersHash;
            }
            else
            {
                _dirShadowLbvhCount = 0;
            }

            if (frameCtx.MainLightShadowStrength > 0f && float.IsFinite(castersMin.X) && float.IsFinite(castersMax.X))
            {
                ExecuteDirectionalMainShadowCascades(frameCtx, casterCount, castersMin, castersMax, hasWalkCaster, token);
            }

            if (hasPotentialAdditionalShadowLights)
            {
                ExecuteAdditionalLightShadowPass(frameCtx, casterCount, hasWalkCaster, token);
            }
        }

        private void ExecuteDirectionalMainShadowCascades(
            SceneFrameContext frameCtx,
            int casterCount,
            NumericsVector3 castersMin,
            NumericsVector3 castersMax,
            bool hasWalkCaster,
            CancellationToken token)
        {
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

            var activeEnv = frameCtx.SceneLighting?.Environment;
            var shadowSettings = activeEnv?.ShadowSettings;
            var mainInfo = frameCtx.SceneLighting?.MainLightInfo;
            uint mainCullingMask = mainInfo?.CullingMask ?? uint.MaxValue;
            uint? mainRenderingLayers = frameCtx.ResolvedUrpSettings is { LightLayers: true } ? mainInfo?.RenderingLayerMask : null;

            int cascadeCount = shadowSettings?.CascadeCount ?? 1;
            bool softShadows = shadowSettings != null
                ? (shadowSettings.SoftShadows && frameCtx.MainLightSoftShadows)
                : frameCtx.MainLightSoftShadows;
            int atlasCols, atlasWidth, atlasHeight, tileSize;
            ShadowCascadeResult cascadeResult;
            try
            {
                tileSize = ResolveDirectionalShadowTileSize(
                    mainInfo, shadowSettings, cascadeCount, out atlasCols, out _, out atlasWidth, out atlasHeight);
                bool isUrp = activeEnv?.ActiveRenderPipeline == PlayerRenderPipelineSettings.Universal;
                var cascadeSettings = new ShadowCascadeSettings(
                    ShadowDistance: shadowSettings?.ShadowDistance ?? (isUrp ? 50f : 150f),
                    CascadeCount: cascadeCount,
                    Cascade2Split: shadowSettings?.Cascade2Split ?? 0f,
                    Cascade4Split: shadowSettings?.Cascade4Split ?? default,
                    CascadeBorder: shadowSettings?.CascadeBorder ?? 0.1f,
                    ShadowMapSize: tileSize,
                    ReversedZ: true,
                    SoftShadows: softShadows,
                    ShadowStrength: frameCtx.MainLightShadowStrength);
                cascadeResult = ShadowCascadeMath.ComputeCascades(
                    in frameCtx.View,
                    in frameCtx.RenderProjection,
                    frameCtx.Near,
                    frameCtx.Far,
                    frameCtx.MainLightDirLH,
                    castersMin,
                    castersMax,
                    in cascadeSettings,
                    packIntoAtlas: cascadeCount > 1,
                    atlasGuardTexels: 4,
                    receiversMinWorldLH: hasReceivers ? receiversMin : null,
                    receiversMaxWorldLH: hasReceivers ? receiversMax : null);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                Logger.Warning($"Cannot render directional shadow for light {mainInfo?.LightPathId}: {ex.Message}");
                return;
            }
            EnsureShadowResources(atlasWidth, atlasHeight);

            float invAtlasW = 1f / atlasWidth;
            float invAtlasH = 1f / atlasHeight;
            float halfTexX = 0.5f * invAtlasW;
            float halfTexY = 0.5f * invAtlasH;
            var packedShadows = UrpRenderPipelineProvider.PackMainLightShadowUniforms(
                in cascadeResult,
                frameCtx.MainLightShadowStrength,
                softShadows,
                atlasWidth) with
            {
                ShadowmapSize = new NumericsVector4(invAtlasW, invAtlasH, atlasWidth, atlasHeight),
                ShadowOffset0 = new NumericsVector4(-halfTexX, -halfTexY, halfTexX, -halfTexY),
                ShadowOffset1 = new NumericsVector4(-halfTexX, halfTexY, halfTexX, halfTexY),
                ShadowOffset2 = new NumericsVector4(halfTexX, -halfTexY, 0f, 0f),
                ShadowOffset3 = new NumericsVector4(halfTexX, halfTexY, 0f, 0f)
            };

            ref readonly var slice0 = ref cascadeResult.Cascades[0];
            var slice0UrpBias = ComputeUrpBiasVec(frameCtx.MainLightShadowBias, frameCtx.MainLightShadowNormalBias, slice0.WorldTexelSize);
            var slice0BuiltInBias = ComputeBuiltInBiasVec(frameCtx.MainLightShadowBias, frameCtx.MainLightShadowNormalBias, slice0.WorldTexelSize);

            frameCtx.ShadowActive = true;
            frameCtx.MainShadowCascades = cascadeResult;
            frameCtx.HasMainShadowCascades = true;
            frameCtx.LightView = slice0.LightView;
            frameCtx.LightOrthoRev = slice0.LightOrtho;
            frameCtx.LightViewProj = slice0.LightView * slice0.LightOrtho;
            frameCtx.WorldToShadow0 = cascadeResult.WorldToShadow0;
            frameCtx.ShadowBiasUrp = slice0UrpBias;
            frameCtx.ShadowBiasBuiltIn = slice0BuiltInBias;
            frameCtx.PackedShadows = packedShadows;

            const ulong fnvPrime = 1099511628211UL;
            int staticDirtyCount = 0;
            bool anyDynamicOverlayNeeded = false;
            bool anyCascadeHasDynamic = false;
            bool anyCascadeWalkDirty = false;
            bool allFullCacheHit = true;

            for (int c = 0; c < cascadeCount; c++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var slice = ref cascadeResult.Cascades[c];
                var urpBiasVec = ComputeUrpBiasVec(frameCtx.MainLightShadowBias, frameCtx.MainLightShadowNormalBias, slice.WorldTexelSize);
                var builtInBiasVec = ComputeBuiltInBiasVec(frameCtx.MainLightShadowBias, frameCtx.MainLightShadowNormalBias, slice.WorldTexelSize);
                _dirCascadeUrpBiasScratch[c] = urpBiasVec;
                _dirCascadeBuiltInBiasScratch[c] = builtInBiasVec;

                var culled = _dirCascadeCulledIndices[c];
                var staticList = _dirCascadeStaticIndices[c];
                var dynamicList = _dirCascadeDynamicIndices[c];
                culled.Clear();
                staticList.Clear();
                dynamicList.Clear();

                if (ForceBruteForceShadowCulling)
                {
                    for (int i = 0; i < casterCount; i++)
                    {
                        if (ShadowCasterMatchesLight(mainCullingMask, mainRenderingLayers, in _dirShadowCasterCache[i]))
                        {
                            culled.Add(i);
                        }
                    }
                }
                else if (casterCount > 0)
                {
                    float xyPad = MathF.Max(slice.WorldTexelSize * 4f, 0.25f);
                    _dirShadowLbvh.QueryOrthoBox(
                        slice.LightBasisX,
                        slice.LightBasisY,
                        slice.LightBasisZ,
                        slice.OrthoMinX - xyPad,
                        slice.OrthoMaxX + xyPad,
                        slice.OrthoMinY - xyPad,
                        slice.OrthoMaxY + xyPad,
                        slice.FarWorldZ - 1e-3f,
                        float.PositiveInfinity,
                        culled,
                        out _);

                    if (mainCullingMask != uint.MaxValue || mainRenderingLayers.HasValue)
                    {
                        int writeIdx = 0;
                        var span = CollectionsMarshal.AsSpan(culled);
                        for (int k = 0; k < span.Length; k++)
                        {
                            int slot = span[k];
                            if (ShadowCasterMatchesLight(mainCullingMask, mainRenderingLayers, in _dirShadowCasterCache[slot]))
                            {
                                span[writeIdx++] = slot;
                            }
                        }
                        if (writeIdx < culled.Count)
                        {
                            culled.RemoveRange(writeIdx, culled.Count - writeIdx);
                        }
                    }

                    if (culled.Count > 1)
                    {
                        culled.Sort();
                    }
                }

                ulong staticHash = 14695981039346656037UL;
                ulong dynamicHash = 14695981039346656037UL;
                var culledSpan = CollectionsMarshal.AsSpan(culled);
                for (int k = 0; k < culledSpan.Length; k++)
                {
                    int slot = culledSpan[k];
                    ref readonly var cachedCaster = ref _dirShadowCasterCache[slot];
                    if (cachedCaster.IsAnimated)
                    {
                        dynamicList.Add(slot);
                        dynamicHash = (dynamicHash ^ cachedCaster.Hash) * fnvPrime;
                    }
                    else
                    {
                        staticList.Add(slot);
                        staticHash = (staticHash ^ cachedCaster.Hash) * fnvPrime;
                    }
                }

                _dirCascadeStaticHashScratch[c] = staticHash;
                _dirCascadeDynamicHashScratch[c] = dynamicHash;

                bool cascadeHasDynamic = dynamicList.Count > 0;
                if (cascadeHasDynamic || hasWalkCaster)
                {
                    anyCascadeHasDynamic = true;
                }

                var sliceLvp = slice.LightView * slice.LightOrtho;
                ulong walkKey = hasWalkCaster ? ComputeWalkAvatarShadowKeyForMatrix(in sliceLvp, urpBiasVec) : 0UL;
                _dirCascadeWalkKeyScratch[c] = walkKey;

                ref readonly var cached = ref _dirCascadeCache[c];
                bool staticHit = !ForceDisableShadowCache
                    && cached.Valid
                    && cached.LightView == slice.LightView
                    && cached.LightOrthoRev == slice.LightOrtho
                    && cached.ShadowBiasUrp == urpBiasVec
                    && cached.ShadowBiasBuiltIn == builtInBiasVec
                    && cached.MainLightDirLH == frameCtx.MainLightDirLH
                    && cached.MainCullingMask == mainCullingMask
                    && cached.RenderingLayers == mainRenderingLayers
                    && cached.TileSize == tileSize
                    && cached.StaticCulledHash == staticHash
                    && cached.StaticCasterCount == staticList.Count;

                bool dynamicUnchanged = (!cascadeHasDynamic && cached.DynamicCasterCount == 0)
                    || (cached.DynamicCasterCount == dynamicList.Count
                        && cached.DynamicCulledHash == dynamicHash
                        && cached.LastTime == frameCtx.Time);
                bool walkUnchanged = hasWalkCaster
                    ? (cached.ContainsWalkAvatar && cached.WalkAvatarKey == walkKey)
                    : !cached.ContainsWalkAvatar;

                if (staticHit && dynamicUnchanged && walkUnchanged)
                {
                    _dirCascadeCacheHitScratch[c] = true;
                    _dirCascadeDynamicOnlyScratch[c] = false;
                    continue;
                }

                allFullCacheHit = false;
                if (staticHit && _staticShadowMapValid && cached.HasStaticBackup)
                {
                    _dirCascadeCacheHitScratch[c] = false;
                    _dirCascadeDynamicOnlyScratch[c] = true;
                    anyDynamicOverlayNeeded = true;
                    if (!walkUnchanged) anyCascadeWalkDirty = true;
                    continue;
                }

                _dirCascadeCacheHitScratch[c] = false;
                _dirCascadeDynamicOnlyScratch[c] = false;
                staticDirtyCount++;
            }

            if (allFullCacheHit)
            {
                LastFrameDirShadowCacheHit = true;
                return;
            }

            // Ensure every cascade has a static-only backup before restoring active atlas from _staticShadowMap.
            bool needStaticBackup = anyCascadeHasDynamic || anyDynamicOverlayNeeded;
            if (needStaticBackup)
            {
                bool missingBackup = !_staticShadowMapValid || _staticShadowMapWidth != atlasWidth || _staticShadowMapHeight != atlasHeight;
                if (!missingBackup)
                {
                    for (int c = 0; c < cascadeCount; c++)
                    {
                        if (!_dirCascadeCache[c].HasStaticBackup && (_dirCascadeCacheHitScratch[c] || _dirCascadeDynamicOnlyScratch[c]))
                        {
                            missingBackup = true;
                            break;
                        }
                    }
                }

                if (missingBackup)
                {
                    if (_staticShadowMap.IsValid || CanAllocateStaticShadowBackup(atlasWidth, atlasHeight))
                    {
                        EnsureStaticShadowMap(atlasWidth, atlasHeight);
                    }
                    else
                    {
                        needStaticBackup = false;
                    }
                    staticDirtyCount = 0;
                    for (int c = 0; c < cascadeCount; c++)
                    {
                        _dirCascadeCacheHitScratch[c] = false;
                        _dirCascadeDynamicOnlyScratch[c] = false;
                        staticDirtyCount++;
                    }
                }
            }

            _device.ClearBindings();
            bool useStaticBackup = needStaticBackup && _staticShadowMap.IsValid;
            bool staticOnlyHit = staticDirtyCount == 0 && anyDynamicOverlayNeeded;

            // Invalidate only dirty or unused cascades so clean tiles remain valid in partial updates.
            for (int c = 0; c < cascadeCount; c++)
            {
                if (!_dirCascadeCacheHitScratch[c] && !_dirCascadeDynamicOnlyScratch[c])
                {
                    _dirCascadeCache[c] = default;
                }
            }
            for (int c = cascadeCount; c < _dirCascadeCache.Length; c++)
            {
                _dirCascadeCache[c] = default;
            }
            if (staticDirtyCount > 0)
            {
                var staticTarget = useStaticBackup ? _staticShadowMap : _shadowMap;
                bool clearWhole = staticDirtyCount == cascadeCount;
                if (clearWhole)
                {
                    _device.ClearDepth(staticTarget, 0f, clearStencil: false);
                }

                for (int c = 0; c < cascadeCount; c++)
                {
                    if (_dirCascadeCacheHitScratch[c] || _dirCascadeDynamicOnlyScratch[c])
                    {
                        continue;
                    }

                    ref readonly var slice = ref cascadeResult.Cascades[c];
                    int vpX = (c % atlasCols) * tileSize;
                    int vpY = (c / atlasCols) * tileSize;
                    if (!clearWhole)
                    {
                        ClearShadowAtlasTile(staticTarget, vpX, vpY, tileSize, tileSize);
                    }

                    var renderList = useStaticBackup ? _dirCascadeStaticIndices[c] : _dirCascadeCulledIndices[c];
                    var sliceLvp = slice.LightView * slice.LightOrtho;
                    DrawShadowCastersToTarget(
                        staticTarget,
                        vpX,
                        vpY,
                        tileSize,
                        tileSize,
                        frameCtx,
                        slice.LightView,
                        slice.LightOrtho,
                        sliceLvp,
                        frameCtx.MainLightDirLH,
                        _dirCascadeUrpBiasScratch[c],
                        _dirCascadeBuiltInBiasScratch[c],
                        passFrameId: -(++_dirShadowPassSeq),
                        countAsDirShadowDraw: true,
                        renderList,
                        token);
                    if (!useStaticBackup && hasWalkCaster)
                    {
                        DrawWalkAvatarShadowToTarget(
                            staticTarget,
                            vpX,
                            vpY,
                            tileSize,
                            tileSize,
                            in sliceLvp,
                            frameCtx.MainLightDirLH,
                            _dirCascadeUrpBiasScratch[c],
                            countAsDirShadowDraw: true);
                    }
                }

                if (useStaticBackup)
                {
                    _staticShadowMapValid = true;
                }
            }

            if (useStaticBackup)
            {
                _device.CopySubresource(_staticShadowMap, 0, 0, _shadowMap, 0, 0);
                for (int c = 0; c < cascadeCount; c++)
                {
                    bool drawDyn = _dirCascadeDynamicIndices[c].Count > 0;
                    if (!drawDyn && !hasWalkCaster)
                    {
                        continue;
                    }

                    ref readonly var slice = ref cascadeResult.Cascades[c];
                    int vpX = (c % atlasCols) * tileSize;
                    int vpY = (c / atlasCols) * tileSize;
                    var sliceLvp = slice.LightView * slice.LightOrtho;

                    if (drawDyn)
                    {
                        DrawShadowCastersToTarget(
                            _shadowMap,
                            vpX,
                            vpY,
                            tileSize,
                            tileSize,
                            frameCtx,
                            slice.LightView,
                            slice.LightOrtho,
                            sliceLvp,
                            frameCtx.MainLightDirLH,
                            _dirCascadeUrpBiasScratch[c],
                            _dirCascadeBuiltInBiasScratch[c],
                            passFrameId: -(++_dirShadowPassSeq),
                            countAsDirShadowDraw: true,
                            _dirCascadeDynamicIndices[c],
                            token);
                    }

                    if (hasWalkCaster)
                    {
                        DrawWalkAvatarShadowToTarget(
                            _shadowMap,
                            vpX,
                            vpY,
                            tileSize,
                            tileSize,
                            in sliceLvp,
                            frameCtx.MainLightDirLH,
                            _dirCascadeUrpBiasScratch[c],
                            countAsDirShadowDraw: true);
                    }
                }
                _shadowMapContainsDynamic = anyCascadeHasDynamic;
                _shadowMapContainsWalkAvatar = hasWalkCaster;
                _lastWalkAvatarShadowKey = _dirCascadeWalkKeyScratch[0];
            }
            else
            {
                _staticShadowMapValid = false;
                _shadowMapContainsDynamic = false;
                _shadowMapContainsWalkAvatar = false;
                _lastWalkAvatarShadowKey = 0;
            }

            for (int c = 0; c < cascadeCount; c++)
            {
                ref readonly var slice = ref cascadeResult.Cascades[c];
                _dirCascadeCache[c] = new DirCascadeCacheEntry
                    {
                        Valid = true,
                        LightView = slice.LightView,
                        LightOrthoRev = slice.LightOrtho,
                        ShadowBiasUrp = _dirCascadeUrpBiasScratch[c],
                        ShadowBiasBuiltIn = _dirCascadeBuiltInBiasScratch[c],
                        MainLightDirLH = frameCtx.MainLightDirLH,
                        MainCullingMask = mainCullingMask,
                        RenderingLayers = mainRenderingLayers,
                        TileSize = tileSize,
                        StaticCulledHash = _dirCascadeStaticHashScratch[c],
                        StaticCasterCount = _dirCascadeStaticIndices[c].Count,
                        DynamicCulledHash = _dirCascadeDynamicHashScratch[c],
                        DynamicCasterCount = _dirCascadeDynamicIndices[c].Count,
                        HasStaticBackup = useStaticBackup,
                        ContainsWalkAvatar = hasWalkCaster,
                        WalkAvatarKey = _dirCascadeWalkKeyScratch[c],
                        LastTime = frameCtx.Time
                    };
            }

            _device.ClearBindings();
            _dirShadowCacheKey = new DirectionalShadowCacheKey(
                slice0.LightView,
                slice0.LightOrtho,
                slice0UrpBias,
                slice0BuiltInBias,
                frameCtx.MainLightDirLH,
                mainCullingMask,
                mainRenderingLayers,
                cascadeCount,
                atlasWidth,
                atlasHeight,
                _dirCascadeStaticHashScratch[0],
                _dirCascadeStaticIndices[0].Count);
            _dirShadowDynamicHash = _dirCascadeDynamicHashScratch[0];
            _dirShadowLastTime = frameCtx.Time;
            LastFrameDirShadowCacheHit = staticOnlyHit && (anyDynamicOverlayNeeded || anyCascadeWalkDirty);
        }

        private static bool HasAnyShadowCastingAdditionalLight(IReadOnlyList<Scene3DLightInfo>? lights)
        {
            if (lights is not { Count: > 0 })
            {
                return false;
            }
            for (int i = 0; i < lights.Count; i++)
            {
                var l = lights[i];
                if (l != null
                    && l.IsEnabled
                    && l.IsRealtimeContributor
                    && l.Kind == LightType.Spot
                    && l.ShadowType != 0
                    && float.IsFinite(l.ShadowStrength)
                    && l.ShadowStrength > 0f
                    && float.IsFinite(l.Range)
                    && l.Range > 0f)
                {
                    return true;
                }
            }
            return false;
        }

        private void ExecuteAdditionalLightShadowPass(
            SceneFrameContext frameCtx,
            int casterCount,
            bool hasWalkCaster,
            CancellationToken token)
        {
            var source = frameCtx.ActiveAdditionalLights;
            if (source.Count == 0)
            {
                return;
            }

            // Match UrpRenderPipelineProvider.PackAdditionalLights ordering: Directional first, then Point/Spot.
            _additionalShadowOrderedLights.Clear();
            for (int i = 0; i < source.Count; i++)
            {
                var l = source[i];
                if (l.Kind == LightType.Directional)
                {
                    _additionalShadowOrderedLights.Add(l);
                }
            }
            for (int i = 0; i < source.Count; i++)
            {
                var l = source[i];
                if (l.Kind is LightType.Point or LightType.Spot)
                {
                    _additionalShadowOrderedLights.Add(l);
                }
            }

            int orderedCount = _additionalShadowOrderedLights.Count;
            if (orderedCount == 0)
            {
                return;
            }

            var shadowSettings = frameCtx.SceneLighting?.Environment?.ShadowSettings;
            float effShadowDist = shadowSettings?.ShadowDistance
                ?? (frameCtx.SceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.Universal ? 50f : 150f);
            float border = shadowSettings?.CascadeBorder ?? 0.1f;
            if (!float.IsFinite(effShadowDist) || effShadowDist <= 0f || !(border >= 0f && border <= 1f))
            {
                Logger.Warning("Cannot project additional light shadows with an invalid shadow distance or fade border.");
                return;
            }
            Span<NumericsVector4> camPlanes = stackalloc NumericsVector4[6];
            SceneVisibility.ExtractFrustumPlanes6(in frameCtx.ViewProj, IsReversedZProjection(in frameCtx.RenderProjection), camPlanes);
            _additionalShadowCandidates.Clear();
            int totalTilesNeeded = 0;
            for (int i = 0; i < orderedCount; i++)
            {
                var l = _additionalShadowOrderedLights[i];
                if (!l.IsRealtimeContributor
                    || l.Kind != LightType.Spot
                    || l.ShadowType == 0
                    || !float.IsFinite(l.ShadowStrength)
                    || l.ShadowStrength <= 0f
                    || !float.IsFinite(l.Range)
                    || l.Range <= 0f)
                {
                    continue;
                }

                var posWS = UrpRenderPipelineProvider.ConvertPointRhToLh(l.DirectionOrPositionRH);
                float maxDist = effShadowDist + l.Range;
                if (NumericsVector3.DistanceSquared(posWS, frameCtx.Eye) > maxDist * maxDist)
                {
                    continue;
                }
                var rangeExt = new NumericsVector3(l.Range);
                if (!SceneVisibility.AabbIntersectsFrustum(posWS - rangeExt, posWS + rangeExt, camPlanes))
                {
                    continue;
                }

                var fwdLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(l.EffectiveDirectionRH, new NumericsVector3(0f, -1f, 0f));
                float fovDeg = l.SpotAngle;
                float near = l.ShadowNearPlane;
                float far = l.Range;
                if (!(near > 0f && far > near && fovDeg > 0f && fovDeg < 180f)
                    || !float.IsFinite(l.ShadowBias) || !float.IsFinite(l.ShadowNormalBias))
                {
                    Logger.Warning($"Cannot project shadow for light {l.LightPathId}: invalid spot angle, depth range or bias.");
                    continue;
                }
                float strength = Math.Clamp(l.ShadowStrength, 0f, 1f);
                bool soft = l.ShadowType >= 2 && (shadowSettings?.SoftShadows ?? true);
                float slopeBias = l.ShadowBias;
                float normalBias = l.ShadowNormalBias;

                _additionalShadowCandidates.Add(new AdditionalShadowCandidate(
                    PackedLightIndex: i,
                    SourceIndex: i,
                    Light: l,
                    PositionWS: posWS,
                    ForwardLH: fwdLH,
                    IsPoint: false,
                    TileCount: 1,
                    FovDeg: fovDeg,
                    NearPlane: near,
                    FarPlane: far,
                    SlopeBias: slopeBias,
                    NormalBias: normalBias,
                    ShadowStrength: strength,
                    SoftShadows: soft,
                    RequestedTileSize: 0));
                totalTilesNeeded++;
            }

            if (totalTilesNeeded == 0)
            {
                return;
            }

            int initialGrid = (int)Math.Ceiling(Math.Sqrt(totalTilesNeeded));
            int maxAtlasDim = GetMaxShadowAtlasDimension();
            int tileSize = 0;
            int accepted = 0;
            totalTilesNeeded = 0;
            for (int i = 0; i < _additionalShadowCandidates.Count; i++)
            {
                var candidate = _additionalShadowCandidates[i];
                int req = ResolveAdditionalLightRequestedTileSize(candidate.Light, shadowSettings, initialGrid);
                if (!TryReserveShadowTiles(maxAtlasDim, req, candidate.TileCount, ref tileSize, ref totalTilesNeeded))
                {
                    Logger.Warning($"Cannot add shadow for light {candidate.Light.LightPathId}: {candidate.TileCount} faces of {req}px do not fit the {maxAtlasDim}px device atlas.");
                    continue;
                }
                _additionalShadowCandidates[accepted++] = candidate;
            }
            _additionalShadowCandidates.RemoveRange(accepted, _additionalShadowCandidates.Count - accepted);
            if (totalTilesNeeded == 0) return;
            int gridDim = (int)Math.Ceiling(Math.Sqrt(totalTilesNeeded));
            int atlasSize = tileSize * gridDim;

            EnsureAdditionalShadowAtlas(atlasSize, tileSize, gridDim);

            if (_additionalShadowWorldToShadowScratch.Length < orderedCount)
            {
                Array.Resize(ref _additionalShadowWorldToShadowScratch, orderedCount);
                Array.Resize(ref _additionalShadowSlicesScratch, orderedCount);
                Array.Resize(ref _additionalShadowStrengthsScratch, orderedCount);
                Array.Resize(ref _additionalShadowSoftScratch, orderedCount);
            }
            _additionalShadowWorldToShadowScratch.AsSpan(0, orderedCount).Clear();
            _additionalShadowSlicesScratch.AsSpan(0, orderedCount).Fill(-1);
            _additionalShadowStrengthsScratch.AsSpan(0, orderedCount).Clear();
            _additionalShadowSoftScratch.AsSpan(0, orderedCount).Clear();

            const ulong fnvPrime = 1099511628211UL;
            Span<NumericsVector4> planes = stackalloc NumericsVector4[6];
            NumericsVector3 walkMin = default, walkMax = default;
            if (hasWalkCaster)
            {
                ComputeWalkAvatarShadowBounds(out walkMin, out walkMax);
            }

            int flatTileCount = 0;
            bool anyStaticDirty = false;
            bool anyDynamicOverlayNeeded = false;
            bool anyTileHasDynamic = false;
            float invGrid = 1f / gridDim;

            for (int ci = 0; ci < _additionalShadowCandidates.Count; ci++)
            {
                token.ThrowIfCancellationRequested();
                var cand = _additionalShadowCandidates[ci];
                uint cullingMask = cand.Light.CullingMask;
                uint? renderingLayers = frameCtx.ResolvedUrpSettings is { LightLayers: true } ? cand.Light.RenderingLayerMask : null;

                _additionalShadowSphereQueryScratch.Clear();
                if (!ForceBruteForceShadowCulling && casterCount > 0)
                {
                    _dirShadowLbvh.QuerySphere(cand.PositionWS, cand.FarPlane, _additionalShadowSphereQueryScratch, shadowCastersOnly: false);
                    if (_additionalShadowSphereQueryScratch.Count > 1)
                    {
                        _additionalShadowSphereQueryScratch.Sort();
                    }
                }
                else
                {
                    float rangeSq = cand.FarPlane * cand.FarPlane;
                    for (int c = 0; c < casterCount; c++)
                    {
                        ref readonly var cachedCaster = ref _dirShadowCasterCache[c];
                        if (SceneVisibility.AabbIntersectsSphereSq(cachedCaster.MinW, cachedCaster.MaxW, cand.PositionWS, rangeSq))
                        {
                            _additionalShadowSphereQueryScratch.Add(c);
                        }
                    }
                }

                float fovRad = cand.IsPoint
                    ? 2f * MathF.Atan(1f + 4f / tileSize)
                    : cand.FovDeg * (MathF.PI / 180f);
                var perspForward = NumericsMatrix4x4.CreatePerspectiveFieldOfView(fovRad, 1f, cand.NearPlane, cand.FarPlane);
                var perspRev = ConvertProjectionToReversedZ(perspForward);

                for (int face = 0; face < cand.TileCount; face++)
                {
                    int flatIdx = flatTileCount++;
                    var faceFwd = cand.IsPoint ? ShadowPointFaceForwards[face] : cand.ForwardLH;
                    ShadowCascadeMath.BuildLightBasis(-faceFwd, out var xAxis, out var yAxis, out var zAxis);
                    var lightViewRot = new NumericsMatrix4x4(
                        xAxis.X, yAxis.X, zAxis.X, 0f,
                        xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                        xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                        0f, 0f, 0f, 1f);
                    var lightView = NumericsMatrix4x4.CreateTranslation(-cand.PositionWS) * lightViewRot;
                    var vpRot = lightViewRot * perspRev;
                    var lightViewProj = lightView * perspRev;
                    SceneVisibility.ExtractFrustumPlanes6(in vpRot, reversedZ: true, planes);

                    var staticList = _additionalShadowFaceStaticIndices[flatIdx];
                    var dynamicList = _additionalShadowFaceDynamicIndices[flatIdx];
                    staticList.Clear();
                    dynamicList.Clear();
                    ulong staticHash = 14695981039346656037UL;
                    ulong dynamicHash = 14695981039346656037UL;

                    var sphereSpan = CollectionsMarshal.AsSpan(_additionalShadowSphereQueryScratch);
                    for (int sIdx = 0; sIdx < sphereSpan.Length; sIdx++)
                    {
                        int slot = sphereSpan[sIdx];
                        ref readonly var cachedCaster = ref _dirShadowCasterCache[slot];
                        if (!ShadowCasterMatchesLight(cullingMask, renderingLayers, in cachedCaster))
                        {
                            continue;
                        }
                        if (!SceneVisibility.AabbIntersectsFrustum(cachedCaster.MinW - cand.PositionWS, cachedCaster.MaxW - cand.PositionWS, planes))
                        {
                            continue;
                        }
                        if (cachedCaster.IsAnimated)
                        {
                            dynamicList.Add(slot);
                            dynamicHash = (dynamicHash ^ cachedCaster.Hash) * fnvPrime;
                        }
                        else
                        {
                            staticList.Add(slot);
                            staticHash = (staticHash ^ cachedCaster.Hash) * fnvPrime;
                        }
                    }

                    bool faceWalk = hasWalkCaster
                        && SceneVisibility.AabbIntersectsFrustum(walkMin - cand.PositionWS, walkMax - cand.PositionWS, planes);
                    float localTexelSize = (2f / MathF.Max(1e-4f, MathF.Abs(perspRev.M11))) / tileSize;
                    var localBias = ComputeUrpBiasVec(cand.SlopeBias, cand.NormalBias, localTexelSize);
                    ulong walkKey = faceWalk ? ComputeWalkAvatarShadowKeyForMatrix(in lightViewProj, localBias) : 0UL;

                    _additionalShadowFaceStaticHashes[flatIdx] = staticHash;
                    _additionalShadowFaceDynamicHashes[flatIdx] = dynamicHash;
                    _additionalShadowFaceWalkKeys[flatIdx] = walkKey;
                    _additionalShadowFaceViews[flatIdx] = lightView;
                    _additionalShadowFaceProjs[flatIdx] = perspRev;
                    _additionalShadowFaceLightDirs[flatIdx] = zAxis;
                    _additionalShadowTileHasDynamic[flatIdx] = dynamicList.Count > 0 || faceWalk;
                    if (_additionalShadowTileHasDynamic[flatIdx])
                    {
                        anyTileHasDynamic = true;
                    }

                    // URP indexes consecutive faces by the packed light's first tile.
                    ref readonly var cacheSlot = ref _additionalShadowSlots[flatIdx];
                    if (!ForceDisableShadowCache
                        && cacheSlot.Valid
                        && cacheSlot.SourceLightIndex == cand.SourceIndex
                        && cacheSlot.FaceIndex == face
                        && cacheSlot.IsPoint == cand.IsPoint
                        && cacheSlot.TileSize == tileSize
                        && cacheSlot.CullingMask == cullingMask
                        && cacheSlot.RenderingLayers == renderingLayers
                        && cacheSlot.PositionWS == cand.PositionWS
                        && cacheSlot.ForwardLH == cand.ForwardLH
                        && cacheSlot.FovDeg == cand.FovDeg
                        && cacheSlot.NearPlane == cand.NearPlane
                        && cacheSlot.FarPlane == cand.FarPlane
                        && cacheSlot.SlopeBias == cand.SlopeBias
                        && cacheSlot.NormalBias == cand.NormalBias
                        && cacheSlot.StaticCasterHash == staticHash
                        && cacheSlot.StaticCasterCount == staticList.Count)
                    {
                        bool dynUnchanged = (dynamicList.Count == 0 && cacheSlot.DynamicCasterCount == 0)
                            || (cacheSlot.DynamicCasterCount == dynamicList.Count
                                && cacheSlot.DynamicCasterHash == dynamicHash
                                && cacheSlot.LastTime == frameCtx.Time);
                        bool walkUnchanged = faceWalk
                            ? (cacheSlot.ContainsWalkAvatar && cacheSlot.WalkAvatarKey == walkKey)
                            : !cacheSlot.ContainsWalkAvatar;
                        if (dynUnchanged && walkUnchanged)
                        {
                            _additionalShadowTileNeedsStatic[flatIdx] = false;
                        }
                        else if (_additionalShadowStaticMapValid && cacheSlot.HasStaticBackup)
                        {
                            _additionalShadowTileNeedsStatic[flatIdx] = false;
                            anyDynamicOverlayNeeded = true;
                        }
                        else
                        {
                            _additionalShadowTileNeedsStatic[flatIdx] = true;
                            anyStaticDirty = true;
                        }
                    }
                    else
                    {
                        _additionalShadowTileNeedsStatic[flatIdx] = true;
                        anyStaticDirty = true;
                    }
                }
            }

            for (int ci = 0, flatBase = 0; ci < _additionalShadowCandidates.Count; ci++)
            {
                var cand = _additionalShadowCandidates[ci];
                int col = flatBase % gridDim;
                int row = flatBase / gridDim;
                float offX = col * invGrid;
                float offY = row * invGrid;
                var atlasMat = new NumericsMatrix4x4(
                    invGrid, 0f, 0f, 0f,
                    0f, invGrid, 0f, 0f,
                    0f, 0f, 1f, 0f,
                    offX, offY, 0f, 1f);
                _additionalShadowWorldToShadowScratch[cand.PackedLightIndex] =
                    _additionalShadowFaceViews[flatBase] * _additionalShadowFaceProjs[flatBase] * ShadowNdcToTextureMatrix * atlasMat;
                _additionalShadowSlicesScratch[cand.PackedLightIndex] = flatBase;
                _additionalShadowStrengthsScratch[cand.PackedLightIndex] = cand.ShadowStrength;
                _additionalShadowSoftScratch[cand.PackedLightIndex] = cand.SoftShadows;

                flatBase += cand.TileCount;
            }

            bool useStaticBackup = anyTileHasDynamic || anyDynamicOverlayNeeded;
            if (useStaticBackup && (anyStaticDirty || anyDynamicOverlayNeeded))
            {
                bool missingBackup = !_staticAdditionalShadowAtlas.IsValid || !_additionalShadowStaticMapValid;
                if (!missingBackup)
                {
                    for (int flat = 0; flat < flatTileCount; flat++)
                    {
                        if (!_additionalShadowSlots[flat].HasStaticBackup && !_additionalShadowTileNeedsStatic[flat])
                        {
                            missingBackup = true;
                            break;
                        }
                    }
                }
                if (missingBackup)
                {
                    if (_staticAdditionalShadowAtlas.IsValid || CanAllocateStaticShadowBackup(atlasSize, atlasSize))
                    {
                        EnsureStaticAdditionalShadowAtlas(atlasSize);
                    }
                    else
                    {
                        useStaticBackup = false;
                    }
                    anyStaticDirty = true;
                    for (int flat = 0; flat < flatTileCount; flat++)
                    {
                        _additionalShadowTileNeedsStatic[flat] = true;
                    }
                }
            }

            if (anyStaticDirty || anyDynamicOverlayNeeded)
            {
                _device.ClearBindings();
                var staticTarget = useStaticBackup ? _staticAdditionalShadowAtlas : _additionalShadowAtlas;

                for (int ci = 0, flatBase = 0; ci < _additionalShadowCandidates.Count; ci++)
                {
                    var cand = _additionalShadowCandidates[ci];
                    for (int face = 0; face < cand.TileCount; face++)
                    {
                        int flatIdx = flatBase + face;
                        if (!_additionalShadowTileNeedsStatic[flatIdx])
                        {
                            continue;
                        }

                        int vpX = (flatIdx % gridDim) * tileSize;
                        int vpY = (flatIdx / gridDim) * tileSize;
                        ClearShadowAtlasTile(staticTarget, vpX, vpY, tileSize, tileSize);

                        float localTexelSize = (2f / MathF.Max(1e-4f, MathF.Abs(_additionalShadowFaceProjs[flatIdx].M11))) / tileSize;
                        var localUrpBias = ComputeUrpBiasVec(cand.SlopeBias, cand.NormalBias, localTexelSize);
                        var localBuiltInBias = ComputeBuiltInBiasVec(cand.SlopeBias, cand.NormalBias, localTexelSize);
                        var lightView = _additionalShadowFaceViews[flatIdx];
                        var lightProj = _additionalShadowFaceProjs[flatIdx];
                        var lvp = lightView * lightProj;

                        if (_additionalShadowFaceStaticIndices[flatIdx].Count > 0)
                        {
                            DrawShadowCastersToTarget(
                                staticTarget,
                                vpX,
                                vpY,
                                tileSize,
                                tileSize,
                                frameCtx,
                                lightView,
                                lightProj,
                                lvp,
                                _additionalShadowFaceLightDirs[flatIdx],
                                localUrpBias,
                                localBuiltInBias,
                                passFrameId: -(++_dirShadowPassSeq),
                                countAsDirShadowDraw: false,
                                _additionalShadowFaceStaticIndices[flatIdx],
                                token);
                        }
                        if (!useStaticBackup && _additionalShadowTileHasDynamic[flatIdx])
                        {
                            if (_additionalShadowFaceDynamicIndices[flatIdx].Count > 0)
                            {
                                DrawShadowCastersToTarget(
                                    staticTarget,
                                    vpX,
                                    vpY,
                                    tileSize,
                                    tileSize,
                                    frameCtx,
                                    lightView,
                                    lightProj,
                                    lvp,
                                    _additionalShadowFaceLightDirs[flatIdx],
                                    localUrpBias,
                                    localBuiltInBias,
                                    passFrameId: -(++_dirShadowPassSeq),
                                    countAsDirShadowDraw: false,
                                    _additionalShadowFaceDynamicIndices[flatIdx],
                                    token);
                            }
                            if (_additionalShadowFaceWalkKeys[flatIdx] != 0UL)
                            {
                                DrawWalkAvatarShadowToTarget(
                                    staticTarget,
                                    vpX,
                                    vpY,
                                    tileSize,
                                    tileSize,
                                    in lvp,
                                    _additionalShadowFaceLightDirs[flatIdx],
                                    localUrpBias,
                                    countAsDirShadowDraw: false);
                            }
                        }
                    }
                    flatBase += cand.TileCount;
                }

                if (useStaticBackup)
                {
                    _device.CopySubresource(_staticAdditionalShadowAtlas, 0, 0, _additionalShadowAtlas, 0, 0);
                    for (int ci = 0, flatBase = 0; ci < _additionalShadowCandidates.Count; ci++)
                    {
                        var cand = _additionalShadowCandidates[ci];
                        for (int face = 0; face < cand.TileCount; face++)
                        {
                            int flatIdx = flatBase + face;
                            if (!_additionalShadowTileHasDynamic[flatIdx])
                            {
                                continue;
                            }

                            int vpX = (flatIdx % gridDim) * tileSize;
                            int vpY = (flatIdx / gridDim) * tileSize;
                            float localTexelSize = (2f / MathF.Max(1e-4f, MathF.Abs(_additionalShadowFaceProjs[flatIdx].M11))) / tileSize;
                            var localUrpBias = ComputeUrpBiasVec(cand.SlopeBias, cand.NormalBias, localTexelSize);
                            var localBuiltInBias = ComputeBuiltInBiasVec(cand.SlopeBias, cand.NormalBias, localTexelSize);
                            var lightView = _additionalShadowFaceViews[flatIdx];
                            var lightProj = _additionalShadowFaceProjs[flatIdx];
                            var lvp = lightView * lightProj;

                            if (_additionalShadowFaceDynamicIndices[flatIdx].Count > 0)
                            {
                                DrawShadowCastersToTarget(
                                    _additionalShadowAtlas,
                                    vpX,
                                    vpY,
                                    tileSize,
                                    tileSize,
                                    frameCtx,
                                    lightView,
                                    lightProj,
                                    lvp,
                                    _additionalShadowFaceLightDirs[flatIdx],
                                    localUrpBias,
                                    localBuiltInBias,
                                    passFrameId: -(++_dirShadowPassSeq),
                                    countAsDirShadowDraw: false,
                                    _additionalShadowFaceDynamicIndices[flatIdx],
                                    token);
                            }
                            if (_additionalShadowFaceWalkKeys[flatIdx] != 0UL)
                            {
                                DrawWalkAvatarShadowToTarget(
                                    _additionalShadowAtlas,
                                    vpX,
                                    vpY,
                                    tileSize,
                                    tileSize,
                                    in lvp,
                                    _additionalShadowFaceLightDirs[flatIdx],
                                    localUrpBias,
                                    countAsDirShadowDraw: false);
                            }
                        }
                        flatBase += cand.TileCount;
                    }
                }

                for (int ci = 0, flatBase = 0; ci < _additionalShadowCandidates.Count; ci++)
                {
                    var cand = _additionalShadowCandidates[ci];
                    for (int face = 0; face < cand.TileCount; face++)
                    {
                        int flatIdx = flatBase + face;
                        _additionalShadowSlots[flatIdx] = ForceDisableShadowCache
                            ? default
                            : new AdditionalShadowTileSlot
                            {
                                Valid = true,
                                SourceLightIndex = cand.SourceIndex,
                                FaceIndex = face,
                                IsPoint = cand.IsPoint,
                                TileSize = tileSize,
                                CullingMask = cand.Light.CullingMask,
                                RenderingLayers = (frameCtx.ResolvedUrpSettings is { LightLayers: true } ? cand.Light.RenderingLayerMask : null),
                                PositionWS = cand.PositionWS,
                                ForwardLH = cand.ForwardLH,
                                FovDeg = cand.FovDeg,
                                NearPlane = cand.NearPlane,
                                FarPlane = cand.FarPlane,
                                SlopeBias = cand.SlopeBias,
                                NormalBias = cand.NormalBias,
                                StaticCasterHash = _additionalShadowFaceStaticHashes[flatIdx],
                                StaticCasterCount = _additionalShadowFaceStaticIndices[flatIdx].Count,
                                DynamicCasterHash = _additionalShadowFaceDynamicHashes[flatIdx],
                                DynamicCasterCount = _additionalShadowFaceDynamicIndices[flatIdx].Count,
                                HasStaticBackup = useStaticBackup,
                                ContainsWalkAvatar = _additionalShadowFaceWalkKeys[flatIdx] != 0UL,
                                WalkAvatarKey = _additionalShadowFaceWalkKeys[flatIdx],
                                LastTime = frameCtx.Time
                            };
                    }
                    flatBase += cand.TileCount;
                }
                _device.ClearBindings();
            }

            frameCtx.AdditionalShadows = UrpRenderPipelineProvider.PackAdditionalLightShadowUniforms(
                orderedCount,
                _additionalShadowWorldToShadowScratch.AsSpan(0, orderedCount),
                _additionalShadowSlicesScratch.AsSpan(0, orderedCount),
                _additionalShadowStrengthsScratch.AsSpan(0, orderedCount),
                _additionalShadowSoftScratch.AsSpan(0, orderedCount),
                atlasSize,
                atlasSize,
                effShadowDist,
                border);
            frameCtx.HasAdditionalShadows = true;
            frameCtx.AdditionalShadowAtlas = _additionalShadowAtlas;
        }

        private static NumericsVector4 ComputeUrpBiasVec(float depthBias, float normalBias, float texelWorldSize)
        {
            return new(
                -depthBias * texelWorldSize,
                -normalBias * texelWorldSize,
                0f,
                0f);
        }

        private static NumericsVector4 ComputeBuiltInBiasVec(float depthBias, float normalBias, float texelWorldSize)
        {
            return new(
                -depthBias * 0.04f,
                1f,
                normalBias * texelWorldSize,
                0f);
        }

        private void EnsureStaticShadowMap() =>
            EnsureStaticShadowMap(
                _shadowMapWidth > 0 ? _shadowMapWidth : ShadowMapSize,
                _shadowMapHeight > 0 ? _shadowMapHeight : ShadowMapSize);

        private void ExecuteScreenSpaceShadowCollector(SceneFrameContext frameCtx)
        {
            if (!frameCtx.ShadowActive)
            {
                frameCtx.ScreenSpaceShadowReady = false;
                return;
            }

            EnsureShadowResources(
                _shadowMapWidth > 0 ? _shadowMapWidth : ShadowMapSize,
                _shadowMapHeight > 0 ? _shadowMapHeight : ShadowMapSize);
            EnsureScreenSpaceShadowResources(frameCtx.Width, frameCtx.Height);

            _device.ClearBindings();
            _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);

            ScreenSpaceShadowCb cb;
            if (frameCtx.HasMainShadowCascades)
            {
                var c = frameCtx.MainShadowCascades;
                cb = new ScreenSpaceShadowCb
                {
                    InvViewProj = frameCtx.InvViewProj,
                    MainLightWorldToShadow = c.WorldToShadow0,
                    CascadeWorldToShadow1 = c.WorldToShadow1,
                    CascadeWorldToShadow2 = c.WorldToShadow2,
                    CascadeWorldToShadow3 = c.WorldToShadow3,
                    SplitSphere0 = c.SplitSphere0,
                    SplitSphere1 = c.SplitSphere1,
                    SplitSphere2 = c.SplitSphere2,
                    SplitSphere3 = c.SplitSphere3,
                    SplitSqRadii = c.SplitSqRadii,
                    CascadeBorders = c.CascadeBorders,
                    CameraPos = new NumericsVector4(frameCtx.Eye, 1f),
                    MainLightShadowParams = new NumericsVector4(
                        frameCtx.MainLightShadowStrength,
                        frameCtx.MainLightSoftShadows ? 1f : 0f,
                        c.ShadowFadeScale,
                        c.ShadowFadeBias),
                    MainLightShadowmapSize = frameCtx.PackedShadows.ShadowmapSize,
                    CascadeParams = new NumericsVector4(c.CascadeCount, 0f, 0f, 0f)
                };
            }
            else
            {
                cb = new ScreenSpaceShadowCb
                {
                    InvViewProj = frameCtx.InvViewProj,
                    MainLightWorldToShadow = frameCtx.WorldToShadow0,
                    CascadeWorldToShadow1 = NumericsMatrix4x4.Identity,
                    CascadeWorldToShadow2 = NumericsMatrix4x4.Identity,
                    CascadeWorldToShadow3 = NumericsMatrix4x4.Identity,
                    CameraPos = new NumericsVector4(frameCtx.Eye, 1f),
                    MainLightShadowParams = frameCtx.PackedShadows.ShadowParams,
                    MainLightShadowmapSize = frameCtx.PackedShadows.ShadowmapSize,
                    CascadeParams = new NumericsVector4(1f, 0f, 0f, 0f)
                };
            }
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

        private void EnsureShadowCasterFrameValues(
            SceneMaterial material,
            long passFrameId,
            int tileWidth,
            int tileHeight,
            in NumericsMatrix4x4 lightProj,
            NumericsVector3 lightDirLH,
            NumericsVector4 urpBiasVec,
            NumericsVector4 builtInBiasVec)
        {
            if (material.ShadowCasterFrameValues == null)
            {
                return;
            }

            if (material.LastShadowFrameValuesId == passFrameId)
            {
                return;
            }

            material.LastShadowFrameValuesId = passFrameId;
            var values = material.ShadowCasterFrameValues;
            var screen = new NumericsVector4(tileWidth, tileHeight, 1f + 1f / tileWidth, 1f + 1f / tileHeight);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(tileWidth, tileHeight, 1f / tileWidth, 1f / tileHeight);
            var (lightNear, lightFar) = ResolveProjectionNearFar(in lightProj);
            values["_ProjectionParams"] = new NumericsVector4(-1f, lightNear, lightFar, 1f / MathF.Max(lightFar, 1e-5f));
            values["_ShadowBias"] = urpBiasVec;
            values["_LightDirection"] = new NumericsVector4(lightDirLH, 0f);
            values["_LightPosition"] = new NumericsVector4(lightDirLH, 0f);
            values["_MainLightPosition"] = new NumericsVector4(lightDirLH, 0f);
            values["_WorldSpaceLightPos0"] = new NumericsVector4(lightDirLH, 0f);
            values["unity_LightShadowBias"] = builtInBiasVec;
        }

        private ulong HashShadowCaster(ulong h, in Scene3DShaderDraw item)
        {
            const ulong prime = 1099511628211UL;
            ulong materialRevision = item.IsFallbackPbr
                ? GetFallbackMaterialByKey(item.MaterialKey).ShadowRevision
                : GetMaterialByKey(item.MaterialKey).ShadowRevision;
            h = (h ^ unchecked((uint)item.ItemIndex)) * prime;
            h = (h ^ unchecked((uint)item.MaterialKey)) * prime;
            h = (h ^ unchecked((uint)item.MeshKey)) * prime;
            h = (h ^ (item.IsFallbackPbr ? 1UL : 0UL)) * prime;
            h = (h ^ item.RenderingLayerMask) * prime;
            h = (h ^ materialRevision) * prime;
            h = (h ^ GetMeshByKey(item.MeshKey).ShadowRevision) * prime;
            h = (h ^ item.CastShadows) * prime;
            h = (h ^ (item.StaticShadowCaster ? 1UL : 0UL)) * prime;
            h = (h ^ unchecked((uint)item.Layer)) * prime;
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
    }
}
