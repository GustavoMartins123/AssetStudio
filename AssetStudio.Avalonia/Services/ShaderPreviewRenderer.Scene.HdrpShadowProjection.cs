using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Lighting;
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
        private void ComputeHdrpDirectionalCascades(
            SceneFrameContext frameCtx,
            Vec3 lightForwardLH,
            in EvaluatedHdrpShadowSettings settings,
            int cascadeCount,
            ReadOnlySpan<float> splits,
            int atlasCols,
            int tileSize,
            int atlasW,
            int atlasH,
            float normalBias,
            float slopeBias,
            float angularDiameterDeg,
            uint dirCullingMask,
            uint? dirRenderingLayers,
            int casterCount,
            bool hasWalkCaster,
            CancellationToken token)
        {
            BuildHdrpLightBasis(lightForwardLH, out var xAxis, out var yAxis, out var zAxis);
            var lightViewPureRot = new Mat4(
                xAxis.X, yAxis.X, zAxis.X, 0f,
                xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                0f, 0f, 0f, 1f);

            float maxDist = splits[cascadeCount];

            Span<Vec4> sphereCascades = stackalloc Vec4[4];
            sphereCascades.Clear();

            var absX = Vec3.Abs(xAxis);
            var absY = Vec3.Abs(yAxis);
            var absZ = Vec3.Abs(zAxis);
            var dirToLight = zAxis;
            const float lightNear = 0.5f;
            Vec3 walkMin = default, walkMax = default;
            if (hasWalkCaster)
            {
                ComputeWalkAvatarShadowBounds(out walkMin, out walkMax);
            }

            const ulong fnvPrime = 1099511628211UL;
            int staticDirtyCount = 0;
            bool anyDynamicOverlayNeeded = false;
            bool anyCascadeHasDynamic = false;
            for (int c = 0; c < cascadeCount; c++)
            {
                token.ThrowIfCancellationRequested();
                ComputeHdrpCascadeSphere(frameCtx.View, frameCtx.RenderProjection, splits[c], splits[c + 1], out var centerRWS, out float radius);
                sphereCascades[c] = new Vec4(centerRWS, radius * radius);

                float halfExtent = radius * (tileSize / MathF.Max(1f, tileSize - 8f));
                float worldTexelSize = (2f * halfExtent) / tileSize;

                var centerWS = centerRWS + frameCtx.Eye;
                float cx = MathF.Round(Vec3.Dot(centerWS, xAxis) / worldTexelSize) * worldTexelSize;
                float cy = MathF.Round(Vec3.Dot(centerWS, yAxis) / worldTexelSize) * worldTexelSize;

                float sphereCenterZ = Vec3.Dot(centerWS, zAxis);
                float sphereMaxZ = sphereCenterZ + radius;
                float sphereMinZ = sphereCenterZ - radius;
                float zPad = MathF.Max(radius * 0.25f, 4f);

                _hdrpCascadeCxScratch[c] = cx;
                _hdrpCascadeCyScratch[c] = cy;
                _hdrpCascadeHalfExtentScratch[c] = halfExtent;
                _hdrpCascadeTexelSizeScratch[c] = worldTexelSize;

                float farWorldZ = sphereMinZ - zPad;
                var culledIndices = _hdrpCascadeCulledIndices[c];
                culledIndices.Clear();
                float casterMaxZ = sphereMaxZ;

                if (hasWalkCaster)
                {
                    var walkCenter = 0.5f * (walkMin + walkMax);
                    var walkExtent = 0.5f * (walkMax - walkMin);
                    float wpx = Vec3.Dot(walkCenter, xAxis);
                    float wex = Vec3.Dot(walkExtent, absX);
                    float wpy = Vec3.Dot(walkCenter, yAxis);
                    float wey = Vec3.Dot(walkExtent, absY);
                    if (wpx + wex >= cx - halfExtent && wpx - wex <= cx + halfExtent
                        && wpy + wey >= cy - halfExtent && wpy - wey <= cy + halfExtent)
                    {
                        float wpzMax = Vec3.Dot(walkCenter, zAxis) + Vec3.Dot(walkExtent, absZ);
                        if (wpzMax > casterMaxZ) casterMaxZ = wpzMax;
                    }
                }

                if (!ForceBruteForceShadowCulling && casterCount > 0)
                {
                    const float lbvhEps = 1e-3f;
                    _hdrpShadowLbvh.QueryOrthoBox(
                        xAxis, yAxis, zAxis,
                        cx - halfExtent - lbvhEps, cx + halfExtent + lbvhEps,
                        cy - halfExtent - lbvhEps, cy + halfExtent + lbvhEps,
                        farWorldZ - lbvhEps, float.PositiveInfinity,
                        culledIndices,
                        out _,
                        shadowCastersOnly: false);

                    int writeIdx = 0;
                    var span = CollectionsMarshal.AsSpan(culledIndices);
                    for (int k = 0; k < span.Length; k++)
                    {
                        int i = span[k];
                        ref readonly var b = ref _hdrpCasterBoundsScratch[i];
                        if (!ShadowCasterMatchesLight(dirCullingMask, dirRenderingLayers, in _hdrpShadowCasterCache[i])) continue;
                        float px = Vec3.Dot(b.Center, xAxis);
                        float ex = Vec3.Dot(b.Extent, absX);
                        if (px + ex < cx - halfExtent || px - ex > cx + halfExtent) continue;
                        float py = Vec3.Dot(b.Center, yAxis);
                        float ey = Vec3.Dot(b.Extent, absY);
                        if (py + ey < cy - halfExtent || py - ey > cy + halfExtent) continue;
                        float pzMax = Vec3.Dot(b.Center, zAxis) + Vec3.Dot(b.Extent, absZ);
                        if (pzMax > casterMaxZ) casterMaxZ = pzMax;
                        if (pzMax >= farWorldZ)
                        {
                            span[writeIdx++] = i;
                        }
                    }
                    if (writeIdx < culledIndices.Count)
                    {
                        culledIndices.RemoveRange(writeIdx, culledIndices.Count - writeIdx);
                    }
                    if (culledIndices.Count > 1)
                    {
                        CollectionsMarshal.AsSpan(culledIndices).Sort();
                    }
                }
                else
                {
                    for (int i = 0; i < casterCount; i++)
                    {
                        ref readonly var b = ref _hdrpCasterBoundsScratch[i];
                        if (!ShadowCasterMatchesLight(dirCullingMask, dirRenderingLayers, in _hdrpShadowCasterCache[i])) continue;
                        float px = Vec3.Dot(b.Center, xAxis);
                        float ex = Vec3.Dot(b.Extent, absX);
                        if (px + ex < cx - halfExtent || px - ex > cx + halfExtent) continue;
                        float py = Vec3.Dot(b.Center, yAxis);
                        float ey = Vec3.Dot(b.Extent, absY);
                        if (py + ey < cy - halfExtent || py - ey > cy + halfExtent) continue;
                        float pzMax = Vec3.Dot(b.Center, zAxis) + Vec3.Dot(b.Extent, absZ);
                        if (pzMax > casterMaxZ) casterMaxZ = pzMax;
                        if (pzMax >= farWorldZ)
                        {
                            culledIndices.Add(i);
                        }
                    }
                }

                var staticIndices = _hdrpCascadeStaticIndices[c];
                var dynamicIndices = _hdrpCascadeDynamicIndices[c];
                staticIndices.Clear();
                dynamicIndices.Clear();
                ulong staticHash = 14695981039346656037UL;
                ulong dynamicHash = 14695981039346656037UL;
                bool cascadeDynamicTimeAnimated = false;
                for (int k = 0; k < culledIndices.Count; k++)
                {
                    int idx = culledIndices[k];
                    ulong h = _hdrpShadowCasterCache[idx].Hash;
                    if (_hdrpCasterBoundsScratch[idx].IsAnimated)
                    {
                        dynamicIndices.Add(idx);
                        dynamicHash = (dynamicHash ^ h) * fnvPrime;
                        cascadeDynamicTimeAnimated |= _hdrpCasterBoundsScratch[idx].IsTimeAnimated;
                    }
                    else
                    {
                        staticIndices.Add(idx);
                        staticHash = (staticHash ^ h) * fnvPrime;
                    }
                }
                _hdrpCascadeStaticHashScratch[c] = staticHash;
                _hdrpCascadeDynamicHashScratch[c] = dynamicHash;
                _hdrpCascadeDynamicTimeAnimatedScratch[c] = cascadeDynamicTimeAnimated;
                if (dynamicIndices.Count > 0 || hasWalkCaster)
                {
                    anyCascadeHasDynamic = true;
                }

                // Derive near pullback from actual scene caster bounds without an arbitrary distance clamp.
                float nearWorldZ = casterMaxZ + zPad;
                float zSpan = MathF.Max(nearWorldZ - farWorldZ, 2f);
                float lightFar = lightNear + zSpan;
                var originWS = xAxis * cx + yAxis * cy + zAxis * (nearWorldZ + lightNear);
                var orthoForward = Mat4.CreateOrthographic(2f * halfExtent, 2f * halfExtent, lightNear, lightFar);
                var orthoRev = ConvertProjectionToReversedZ(orthoForward);

                ref readonly var cached = ref _hdrpCascadeCache[c];
                bool staticHit = !ForceDisableShadowCache
                    && cached.Valid
                    && cached.LightForwardLH == lightForwardLH
                    && cached.TileSize == tileSize
                    && cached.SlopeBias == slopeBias
                    && cached.CullingMask == dirCullingMask
                    && cached.RenderingLayers == dirRenderingLayers
                    && cached.HalfExtent == halfExtent
                    && cached.Cx == cx
                    && cached.Cy == cy
                    && cached.StaticCastersHash == staticHash
                    && cached.StaticCasterCount == staticIndices.Count
                    && sphereMinZ >= cached.FarWorldZ
                    && casterMaxZ <= cached.NearWorldZ;

                var evalOrigin = staticHit ? cached.OriginWS : originWS;
                var evalOrtho = staticHit ? cached.OrthoRev : orthoRev;
                var walkLvp = Mat4.CreateTranslation(-evalOrigin) * lightViewPureRot * evalOrtho;
                ulong walkKey = hasWalkCaster ? ComputeWalkAvatarShadowKeyForMatrix(in walkLvp, Vec4.Zero) : 0UL;
                _hdrpCascadeWalkKeyScratch[c] = walkKey;

                bool walkUnchanged = hasWalkCaster
                    ? (cached.ContainsWalkAvatar && cached.WalkAvatarKey == walkKey)
                    : !cached.ContainsWalkAvatar;
                bool dynUnchanged = (dynamicIndices.Count == 0 && cached.DynamicCasterCount == 0)
                    || (cached.DynamicCasterCount == dynamicIndices.Count
                        && cached.DynamicCastersHash == dynamicHash
                        && ((!cascadeDynamicTimeAnimated && !cached.DynamicHasTimeAnimated)
                            || cached.LastTime == frameCtx.Time));

                if (staticHit && dynUnchanged && walkUnchanged)
                {
                    _hdrpCascadeCacheHitScratch[c] = true;
                    _hdrpCascadeDynamicOnlyScratch[c] = false;
                    _hdrpCascadeOriginScratch[c] = cached.OriginWS;
                    _hdrpCascadeOrthoRevScratch[c] = cached.OrthoRev;
                    continue;
                }

                if (staticHit && _hdrpStaticCascadeShadowAtlas.IsValid && cached.HasStaticBackup)
                {
                    _hdrpCascadeCacheHitScratch[c] = false;
                    _hdrpCascadeDynamicOnlyScratch[c] = true;
                    _hdrpCascadeOriginScratch[c] = cached.OriginWS;
                    _hdrpCascadeOrthoRevScratch[c] = cached.OrthoRev;
                    _hdrpCascadeLightFarScratch[c] = cached.NearWorldZ - cached.FarWorldZ + lightNear;
                    anyDynamicOverlayNeeded = true;
                    continue;
                }

                _hdrpCascadeCacheHitScratch[c] = false;
                _hdrpCascadeDynamicOnlyScratch[c] = false;
                staticDirtyCount++;

                _hdrpCascadeNearZScratch[c] = nearWorldZ;
                _hdrpCascadeFarZScratch[c] = farWorldZ;
                _hdrpCascadeLightFarScratch[c] = lightFar;
                _hdrpCascadeOriginScratch[c] = originWS;
                _hdrpCascadeOrthoRevScratch[c] = orthoRev;
            }

            bool needStaticBackup = anyCascadeHasDynamic || anyDynamicOverlayNeeded;
            bool missingStaticBackup = false;
            if (needStaticBackup && _hdrpStaticCascadeShadowAtlas.IsValid)
            {
                for (int c = 0; c < cascadeCount; c++)
                {
                    if ((_hdrpCascadeCacheHitScratch[c] || _hdrpCascadeDynamicOnlyScratch[c]) && !_hdrpCascadeCache[c].HasStaticBackup)
                    {
                        missingStaticBackup = true;
                        break;
                    }
                }
            }
            if (needStaticBackup && (!_hdrpStaticCascadeShadowAtlas.IsValid || missingStaticBackup))
            {
                EnsureHdrpStaticCascadeShadowAtlas();
                staticDirtyCount = 0;
                for (int c = 0; c < cascadeCount; c++)
                {
                    if (_hdrpCascadeCacheHitScratch[c] || _hdrpCascadeDynamicOnlyScratch[c])
                    {
                        if (!missingStaticBackup || !_hdrpCascadeCache[c].HasStaticBackup)
                        {
                            _hdrpCascadeCacheHitScratch[c] = false;
                            _hdrpCascadeDynamicOnlyScratch[c] = false;
                            var sCenter = new Vec3(sphereCascades[c].X, sphereCascades[c].Y, sphereCascades[c].Z);
                            float sRadius = MathF.Sqrt(sphereCascades[c].W);
                            if (!_hdrpCascadeCache[c].Valid)
                            {
                                float sphereCenterZ = Vec3.Dot(sCenter + frameCtx.Eye, zAxis);
                                float zPad = MathF.Max(sRadius * 0.25f, 4f);
                                float nearWorldZ = sphereCenterZ + sRadius + zPad;
                                _hdrpCascadeFarZScratch[c] = sphereCenterZ - sRadius - zPad;
                                _hdrpCascadeNearZScratch[c] = nearWorldZ;
                                _hdrpCascadeLightFarScratch[c] = lightNear + MathF.Max(nearWorldZ - _hdrpCascadeFarZScratch[c], 2f);
                                _hdrpCascadeOriginScratch[c] = xAxis * _hdrpCascadeCxScratch[c] + yAxis * _hdrpCascadeCyScratch[c] + zAxis * (nearWorldZ + lightNear);
                                _hdrpCascadeOrthoRevScratch[c] = ConvertProjectionToReversedZ(Mat4.CreateOrthographic(2f * _hdrpCascadeHalfExtentScratch[c], 2f * _hdrpCascadeHalfExtentScratch[c], lightNear, _hdrpCascadeLightFarScratch[c]));
                            }
                            else
                            {
                                _hdrpCascadeNearZScratch[c] = _hdrpCascadeCache[c].NearWorldZ;
                                _hdrpCascadeFarZScratch[c] = _hdrpCascadeCache[c].FarWorldZ;
                                _hdrpCascadeLightFarScratch[c] = lightNear + MathF.Max(_hdrpCascadeNearZScratch[c] - _hdrpCascadeFarZScratch[c], 2f);
                            }
                            staticDirtyCount++;
                        }
                        continue;
                    }
                    staticDirtyCount++;
                }
            }

            if (staticDirtyCount > 0 || anyDynamicOverlayNeeded)
            {
                _device.ClearBindings();
                bool useStaticBackup = needStaticBackup && _hdrpStaticCascadeShadowAtlas.IsValid;
                if (staticDirtyCount > 0)
                {
                    var staticTarget = useStaticBackup ? _hdrpStaticCascadeShadowAtlas : _hdrpCascadeShadowAtlas;
                    bool clearWholeAtlas = staticDirtyCount == cascadeCount;
                    if (clearWholeAtlas)
                    {
                        _device.ClearDepth(staticTarget, 0f, clearStencil: false);
                    }

                    for (int c = 0; c < cascadeCount; c++)
                    {
                        if (_hdrpCascadeCacheHitScratch[c] || _hdrpCascadeDynamicOnlyScratch[c])
                        {
                            continue;
                        }

                        int col = c % atlasCols;
                        int row = c / atlasCols;
                        int vpX = col * tileSize;
                        int vpY = row * tileSize;

                        if (!clearWholeAtlas)
                        {
                            ClearHdrpShadowAtlasTile(staticTarget, vpX, vpY, tileSize);
                        }

                        var renderList = useStaticBackup ? _hdrpCascadeStaticIndices[c] : _hdrpCascadeCulledIndices[c];
                        RenderHdrpShadowTile(
                            staticTarget,
                            vpX,
                            vpY,
                            tileSize,
                            in lightViewPureRot,
                            in _hdrpCascadeOrthoRevScratch[c],
                            _hdrpCascadeOriginScratch[c],
                            lightNear,
                            _hdrpCascadeLightFarScratch[c],
                            dirToLight,
                            slopeBias,
                            frameCtx,
                            renderList,
                            token);
                    }
                }

                if (useStaticBackup)
                {
                    _device.CopySubresource(_hdrpStaticCascadeShadowAtlas, 0, 0, _hdrpCascadeShadowAtlas, 0, 0);
                    for (int c = 0; c < cascadeCount; c++)
                    {
                        bool drawDyn = _hdrpCascadeDynamicIndices[c].Count > 0;
                        if (!drawDyn && !hasWalkCaster)
                        {
                            continue;
                        }
                        int col = c % atlasCols;
                        int row = c / atlasCols;
                        int vpX = col * tileSize;
                        int vpY = row * tileSize;
                        if (drawDyn)
                        {
                            RenderHdrpShadowTile(
                                _hdrpCascadeShadowAtlas,
                                vpX,
                                vpY,
                                tileSize,
                                in lightViewPureRot,
                                in _hdrpCascadeOrthoRevScratch[c],
                                _hdrpCascadeOriginScratch[c],
                                lightNear,
                                _hdrpCascadeLightFarScratch[c],
                                dirToLight,
                                slopeBias,
                                frameCtx,
                                _hdrpCascadeDynamicIndices[c],
                                token);
                        }
                        if (hasWalkCaster)
                        {
                            var walkLvp = Mat4.CreateTranslation(-_hdrpCascadeOriginScratch[c]) * lightViewPureRot * _hdrpCascadeOrthoRevScratch[c];
                            DrawWalkAvatarShadowToTarget(
                                _hdrpCascadeShadowAtlas,
                                vpX,
                                vpY,
                                tileSize,
                                tileSize,
                                in walkLvp,
                                dirToLight,
                                Vec4.Zero,
                                countAsDirShadowDraw: false);
                        }
                    }
                }

                for (int c = 0; c < cascadeCount; c++)
                {
                    if (_hdrpCascadeCacheHitScratch[c])
                    {
                        continue;
                    }
                    bool wasDynamicOnly = _hdrpCascadeDynamicOnlyScratch[c];
                    _hdrpCascadeCache[c] = ForceDisableShadowCache
                        ? default
                        : new HdrpCascadeCacheEntry
                        {
                            Valid = true,
                            LightForwardLH = lightForwardLH,
                            TileSize = tileSize,
                            SlopeBias = slopeBias,
                            CullingMask = dirCullingMask,
                            RenderingLayers = dirRenderingLayers,
                            HalfExtent = _hdrpCascadeHalfExtentScratch[c],
                            Cx = _hdrpCascadeCxScratch[c],
                            Cy = _hdrpCascadeCyScratch[c],
                            NearWorldZ = wasDynamicOnly ? _hdrpCascadeCache[c].NearWorldZ : _hdrpCascadeNearZScratch[c],
                            FarWorldZ = wasDynamicOnly ? _hdrpCascadeCache[c].FarWorldZ : _hdrpCascadeFarZScratch[c],
                            OriginWS = _hdrpCascadeOriginScratch[c],
                            OrthoRev = _hdrpCascadeOrthoRevScratch[c],
                            StaticCastersHash = _hdrpCascadeStaticHashScratch[c],
                            StaticCasterCount = _hdrpCascadeStaticIndices[c].Count,
                            DynamicCastersHash = _hdrpCascadeDynamicHashScratch[c],
                            DynamicCasterCount = _hdrpCascadeDynamicIndices[c].Count,
                            DynamicHasTimeAnimated = _hdrpCascadeDynamicTimeAnimatedScratch[c],
                            HasStaticBackup = useStaticBackup,
                            ContainsWalkAvatar = hasWalkCaster,
                            WalkAvatarKey = _hdrpCascadeWalkKeyScratch[c],
                            LastTime = frameCtx.Time
                        };
                    LastFrameHdrpShadowCascadeRedraws++;
                }

                _device.ClearBindings();
            }

            float tanHalfAngle = MathF.Tan(angularDiameterDeg * (MathF.PI / 360f));
            for (int c = 0; c < cascadeCount; c++)
            {
                if (_hdrpCascadeCacheHitScratch[c])
                {
                    LastFrameHdrpShadowCascadeCacheHits++;
                }

                int col = c % atlasCols;
                int row = c / atlasCols;
                int vpX = col * tileSize;
                int vpY = row * tileSize;
                var originWS = _hdrpCascadeOriginScratch[c];
                var orthoRev = _hdrpCascadeOrthoRevScratch[c];
                var relEye = frameCtx.Eye - originWS;
                var orthoPos = new Vec3(Vec3.Dot(xAxis, relEye), Vec3.Dot(yAxis, relEye), Vec3.Dot(zAxis, relEye));
                var hdProj = new Vec4(orthoRev.M11, -orthoRev.M22, orthoRev.M33, orthoRev.M43);
                var atlasOffset = new Vec2(vpX / (float)atlasW, vpY / (float)atlasH);
                float worldTexelSize = _hdrpCascadeTexelSizeScratch[c];
                float invOrthoProjZ = 1f / MathF.Max(MathF.Abs(hdProj.Z), 1e-6f);
                float searchTexels = MathF.Max(1f, (tanHalfAngle * 0.5f * invOrthoProjZ) / MathF.Max(worldTexelSize, 1e-6f));

                HdrpRenderPipelineProvider.WriteHdShadowData(
                    _hdrpShadowDatasScratch.AsSpan(c * HdrpRenderPipelineProvider.HdShadowDataStride, HdrpRenderPipelineProvider.HdShadowDataStride),
                    rotRow0: xAxis,
                    rotRow1: yAxis,
                    rotRow2: zAxis,
                    pos: orthoPos,
                    proj: hdProj,
                    atlasOffset: atlasOffset,
                    worldTexelSize: worldTexelSize,
                    normalBias: normalBias,
                    shadowMapSize: new Vec2(tileSize, tileSize),
                    shadowFilterParams0: new Vec4(searchTexels, tanHalfAngle, 0f, 0f));
            }

            bool inter = settings.InterCascadeBorders;
            var borders = new Vec4(
                inter || cascadeCount == 1 ? Math.Clamp(settings.CascadeShadowBorder0, 0f, 1f) : 0f,
                inter || cascadeCount == 2 ? Math.Clamp(settings.CascadeShadowBorder1, 0f, 1f) : 0f,
                inter || cascadeCount == 3 ? Math.Clamp(settings.CascadeShadowBorder2, 0f, 1f) : 0f,
                Math.Clamp(settings.CascadeShadowBorder3, 0f, 1f));

            float lastBorder = cascadeCount switch
            {
                4 => borders.W,
                3 => borders.Z,
                2 => borders.Y,
                _ => borders.X
            };
            ShadowCascadeMath.ComputeBorderAndDistanceFade(maxDist, lastBorder, out float fadeScale, out float fadeBias, out _);

            HdrpRenderPipelineProvider.WriteDirectionalShadowData(
                _hdrpDirectionalShadowDataScratch,
                sphereCascades,
                lightForwardLH,
                cascadeCount,
                borders,
                fadeScale,
                fadeBias);
        }

        private void RenderHdrpPunctualShadows(
            SceneFrameContext frameCtx,
            int casterCount,
            bool hasWalkCaster,
            int flatTileCount,
            CancellationToken token)
        {
            const ulong fnvPrime = 1099511628211UL;
            int tileSize = _hdrpPunctualTileSize;
            int gridDim = _hdrpPunctualGridDim;
            int atlasSize = _hdrpPunctualAtlasSize;
            int slotCap = gridDim * gridDim;
            Span<Vec4> planes = stackalloc Vec4[6];
            Vec3 walkMin = default, walkMax = default;
            if (hasWalkCaster)
            {
                ComputeWalkAvatarShadowBounds(out walkMin, out walkMax);
            }

            float paddedPointFov = 2f * MathF.Atan(1f + 4f / tileSize);
            bool anyStaticDirty = false;
            bool anyDynamicOverlayNeeded = false;
            bool anyTileHasDynamic = false;

            bool useRenderingLayers = (frameCtx.ResolvedHdrpFrameSettings ?? frameCtx.SceneLighting?.Environment?.HdrpSettings) is { LightLayers: true };
            _hdrpPunctualTileLookup.Clear();
            if (!ForceDisableShadowCache)
            {
                for (int s = 0; s < slotCap; s++)
                {
                    ref readonly var cached = ref _hdrpPunctualTileSlots[s];
                    if (!cached.Valid) continue;
                    var key = (cached.SourceLightIndex, cached.FaceIndex);
                    if (!_hdrpPunctualTileLookup.TryGetValue(key, out int previous)
                        || cached.LastUsedFrameId > _hdrpPunctualTileSlots[previous].LastUsedFrameId)
                    {
                        _hdrpPunctualTileLookup[key] = s;
                    }
                }
            }

            bool hasUnassignedTiles = false;
            for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var alloc = _hdrpAllocatedPunctualScratch[i];
                bool isPoint = alloc.TileCount == 6;
                uint cullingMask = alloc.Light.CullingMask;
                uint? renderingLayers = useRenderingLayers ? alloc.Light.RenderingLayerMask : null;

                var sphereList = _hdrpPunctualSphereIndices[i];
                sphereList.Clear();
                if (!ForceBruteForceShadowCulling && casterCount > 0)
                {
                    _hdrpShadowLbvh.QuerySphere(alloc.PositionWS, alloc.FarPlane, sphereList, shadowCastersOnly: false);
                    if (sphereList.Count > 1)
                    {
                        CollectionsMarshal.AsSpan(sphereList).Sort();
                    }
                }
                else
                {
                    float rangeSq = alloc.FarPlane * alloc.FarPlane;
                    for (int c = 0; c < casterCount; c++)
                    {
                        ref readonly var cb = ref _hdrpCasterBoundsScratch[c];
                        if (SceneVisibility.AabbIntersectsSphereSq(cb.Min, cb.Max, alloc.PositionWS, rangeSq))
                        {
                            sphereList.Add(c);
                        }
                    }
                }

                float fovRad = isPoint ? paddedPointFov : alloc.FovDeg * (MathF.PI / 180f);
                var perspForward = Mat4.CreatePerspectiveFieldOfView(fovRad, 1f, alloc.NearPlane, alloc.FarPlane);
                var perspRev = ConvertProjectionToReversedZ(perspForward);

                for (int face = 0; face < alloc.TileCount; face++)
                {
                    int flatIdx = alloc.FlatBaseIndex + face;
                    var faceFwd = isPoint ? HdrpPointFaceForwards[face] : alloc.ForwardLH;
                    BuildHdrpLightBasis(faceFwd, out var xAxis, out var yAxis, out var zAxis);
                    var lightViewPureRot = new Mat4(
                        xAxis.X, yAxis.X, zAxis.X, 0f,
                        xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                        xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                        0f, 0f, 0f, 1f);
                    var vp = lightViewPureRot * perspRev;
                    SceneVisibility.ExtractFrustumPlanes6(in vp, reversedZ: true, planes);

                    var staticList = _hdrpPunctualFaceStaticIndices[flatIdx];
                    var dynamicList = _hdrpPunctualFaceDynamicIndices[flatIdx];
                    staticList.Clear();
                    dynamicList.Clear();
                    ulong staticHash = 14695981039346656037UL;
                    ulong dynamicHash = 14695981039346656037UL;
                    bool faceDynamicTimeAnimated = false;

                    var sphereSpan = CollectionsMarshal.AsSpan(sphereList);
                    for (int sIdx = 0; sIdx < sphereSpan.Length; sIdx++)
                    {
                        int c = sphereSpan[sIdx];
                        ref readonly var b = ref _hdrpCasterBoundsScratch[c];
                        if (!ShadowCasterMatchesLight(cullingMask, renderingLayers, in _hdrpShadowCasterCache[c]))
                        {
                            continue;
                        }
                        if (!SceneVisibility.AabbIntersectsFrustum(b.Min - alloc.PositionWS, b.Max - alloc.PositionWS, planes))
                        {
                            continue;
                        }
                        ulong itemHash = _hdrpShadowCasterCache[c].Hash;
                        if (b.IsAnimated)
                        {
                            dynamicList.Add(c);
                            dynamicHash = (dynamicHash ^ itemHash) * fnvPrime;
                            faceDynamicTimeAnimated |= b.IsTimeAnimated;
                        }
                        else
                        {
                            staticList.Add(c);
                            staticHash = (staticHash ^ itemHash) * fnvPrime;
                        }
                    }

                    bool faceWalk = hasWalkCaster
                        && SceneVisibility.AabbIntersectsFrustum(walkMin - alloc.PositionWS, walkMax - alloc.PositionWS, planes);
                    var walkLvp = Mat4.CreateTranslation(-alloc.PositionWS) * lightViewPureRot * perspRev;
                    ulong walkKey = faceWalk ? ComputeWalkAvatarShadowKeyForMatrix(in walkLvp, Vec4.Zero) : 0UL;

                    _hdrpPunctualFaceStaticHashes[flatIdx] = staticHash;
                    _hdrpPunctualFaceDynamicHashes[flatIdx] = dynamicHash;
                    _hdrpPunctualFaceWalkKeys[flatIdx] = walkKey;
                    _hdrpPunctualFaceViewRots[flatIdx] = lightViewPureRot;
                    _hdrpPunctualFaceProjs[flatIdx] = perspRev;
                    _hdrpPunctualFaceXAxes[flatIdx] = xAxis;
                    _hdrpPunctualFaceYAxes[flatIdx] = yAxis;
                    _hdrpPunctualFaceZAxes[flatIdx] = zAxis;
                    _hdrpPunctualTileHasDynamic[flatIdx] = dynamicList.Count > 0 || faceWalk;
                    _hdrpPunctualTileDynamicTimeAnimated[flatIdx] = faceDynamicTimeAnimated;
                    if (_hdrpPunctualTileHasDynamic[flatIdx])
                    {
                        anyTileHasDynamic = true;
                    }

                    int hitSlot = -1;
                    if (_hdrpPunctualTileLookup.TryGetValue((alloc.SourceIndex, face), out int s))
                    {
                        ref var slot = ref _hdrpPunctualTileSlots[s];
                        if (slot.LastUsedFrameId != frameCtx.FrameId
                            && slot.IsPoint == isPoint
                            && slot.TileSize == tileSize
                            && slot.CullingMask == cullingMask
                            && slot.PositionWS == alloc.PositionWS
                            && slot.ForwardLH == alloc.ForwardLH
                            && slot.FovDeg == alloc.FovDeg
                            && slot.NearPlane == alloc.NearPlane
                            && slot.FarPlane == alloc.FarPlane
                            && slot.SlopeBias == alloc.SlopeBias
                            && slot.StaticCasterHash == staticHash
                            && slot.StaticCasterCount == staticList.Count)
                        {
                            hitSlot = s;
                            slot.LastUsedFrameId = frameCtx.FrameId;
                        }
                    }

                    _hdrpPunctualAssignedTile[flatIdx] = hitSlot;
                    if (hitSlot >= 0)
                    {
                        ref readonly var slot = ref _hdrpPunctualTileSlots[hitSlot];
                        bool dynUnchanged = (dynamicList.Count == 0 && slot.DynamicCasterCount == 0)
                            || (slot.DynamicCasterCount == dynamicList.Count
                                && slot.DynamicCasterHash == dynamicHash
                                && ((!faceDynamicTimeAnimated && !slot.DynamicHasTimeAnimated)
                                    || slot.LastTime == frameCtx.Time));
                        bool walkUnchanged = faceWalk
                            ? (slot.ContainsWalkAvatar && slot.WalkAvatarKey == walkKey)
                            : !slot.ContainsWalkAvatar;
                        if (dynUnchanged && walkUnchanged)
                        {
                            _hdrpPunctualTileCacheHit[flatIdx] = true;
                            _hdrpPunctualTileNeedsStatic[flatIdx] = false;
                            LastFrameHdrpPunctualTileCacheHits++;
                        }
                        else if (_hdrpPunctualStaticMapValid && slot.HasStaticBackup)
                        {
                            _hdrpPunctualTileCacheHit[flatIdx] = false;
                            _hdrpPunctualTileNeedsStatic[flatIdx] = false;
                            anyDynamicOverlayNeeded = true;
                        }
                        else
                        {
                            _hdrpPunctualTileCacheHit[flatIdx] = false;
                            _hdrpPunctualTileNeedsStatic[flatIdx] = true;
                            anyStaticDirty = true;
                        }
                    }
                    else
                    {
                        hasUnassignedTiles = true;
                        _hdrpPunctualTileCacheHit[flatIdx] = false;
                        _hdrpPunctualTileNeedsStatic[flatIdx] = true;
                        anyStaticDirty = true;
                    }
                }
            }

            if (hasUnassignedTiles)
            {
                // Dequeue each free or least-recently-used tile once, even before its first draw.
                _hdrpAvailableShadowTiles.Clear();
                for (int s = 0; s < slotCap; s++)
                {
                    ref readonly var slot = ref _hdrpPunctualTileSlots[s];
                    if (slot.Valid && slot.LastUsedFrameId == frameCtx.FrameId) continue;
                    _hdrpAvailableShadowTiles.Enqueue(s, (slot.Valid ? slot.LastUsedFrameId : long.MinValue, s));
                }
                for (int flat = 0; flat < flatTileCount; flat++)
                {
                    if (_hdrpPunctualAssignedTile[flat] >= 0) continue;
                    int tile = _hdrpAvailableShadowTiles.Dequeue();
                    _hdrpPunctualAssignedTile[flat] = tile;
                    _hdrpPunctualTileSlots[tile].LastUsedFrameId = frameCtx.FrameId;
                }
            }

            bool useStaticBackup = anyTileHasDynamic || anyDynamicOverlayNeeded;
            if (useStaticBackup)
            {
                bool missingBackup = !_hdrpStaticPunctualShadowAtlas.IsValid || !_hdrpPunctualStaticMapValid;
                if (!missingBackup)
                {
                    for (int flat = 0; flat < flatTileCount; flat++)
                    {
                        int slotIdx = _hdrpPunctualAssignedTile[flat];
                        if (!_hdrpPunctualTileSlots[slotIdx].HasStaticBackup && !_hdrpPunctualTileNeedsStatic[flat])
                        {
                            missingBackup = true;
                            break;
                        }
                    }
                }
                if (missingBackup)
                {
                    EnsureHdrpStaticPunctualShadowAtlas();
                    anyStaticDirty = true;
                    for (int flat = 0; flat < flatTileCount; flat++)
                    {
                        _hdrpPunctualTileCacheHit[flat] = false;
                        _hdrpPunctualTileNeedsStatic[flat] = true;
                    }
                }
            }

            if (anyStaticDirty || anyDynamicOverlayNeeded)
            {
                _device.ClearBindings();
                var staticTarget = useStaticBackup ? _hdrpStaticPunctualShadowAtlas : _hdrpPunctualShadowAtlas;

                for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
                {
                    var alloc = _hdrpAllocatedPunctualScratch[i];
                    for (int face = 0; face < alloc.TileCount; face++)
                    {
                        int flatIdx = alloc.FlatBaseIndex + face;
                        if (!_hdrpPunctualTileNeedsStatic[flatIdx]) continue;
                        int tileIdx = _hdrpPunctualAssignedTile[flatIdx];
                        int vpX = (tileIdx % gridDim) * tileSize;
                        int vpY = (tileIdx / gridDim) * tileSize;
                        ClearHdrpShadowAtlasTile(staticTarget, vpX, vpY, tileSize);
                        LastFrameHdrpPunctualStaticRedraws++;

                        if (_hdrpPunctualFaceStaticIndices[flatIdx].Count > 0)
                        {
                            RenderHdrpShadowTile(
                                staticTarget,
                                vpX,
                                vpY,
                                tileSize,
                                in _hdrpPunctualFaceViewRots[flatIdx],
                                in _hdrpPunctualFaceProjs[flatIdx],
                                alloc.PositionWS,
                                alloc.NearPlane,
                                alloc.FarPlane,
                                _hdrpPunctualFaceZAxes[flatIdx],
                                alloc.SlopeBias,
                                frameCtx,
                                _hdrpPunctualFaceStaticIndices[flatIdx],
                                token);
                        }
                    }
                }

                if (useStaticBackup)
                {
                    // Restoring the full static backup overwrites active and off-screen tiles alike:
                    // invalidate off-screen slots lacking a static backup, but preserve valid off-screen
                    // static backups by clearing only their wiped dynamic overlay state.
                    for (int s = 0; s < slotCap; s++)
                    {
                        ref var slot = ref _hdrpPunctualTileSlots[s];
                        if (!slot.Valid || slot.LastUsedFrameId == frameCtx.FrameId)
                        {
                            continue;
                        }
                        if (!slot.HasStaticBackup)
                        {
                            slot.Valid = false;
                        }
                        else if (slot.DynamicCasterCount != 0 || slot.ContainsWalkAvatar)
                        {
                            slot.DynamicCasterCount = 0;
                            slot.DynamicCasterHash = 0UL;
                            slot.DynamicHasTimeAnimated = false;
                            slot.ContainsWalkAvatar = false;
                            slot.WalkAvatarKey = 0UL;
                        }
                    }
                    _device.CopySubresource(_hdrpStaticPunctualShadowAtlas, 0, 0, _hdrpPunctualShadowAtlas, 0, 0);
                    for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
                    {
                        var alloc = _hdrpAllocatedPunctualScratch[i];
                        for (int face = 0; face < alloc.TileCount; face++)
                        {
                            int flatIdx = alloc.FlatBaseIndex + face;
                            if (!_hdrpPunctualTileHasDynamic[flatIdx]) continue;
                            int tileIdx = _hdrpPunctualAssignedTile[flatIdx];
                            int vpX = (tileIdx % gridDim) * tileSize;
                            int vpY = (tileIdx / gridDim) * tileSize;

                            if (_hdrpPunctualFaceDynamicIndices[flatIdx].Count > 0)
                            {
                                RenderHdrpShadowTile(
                                    _hdrpPunctualShadowAtlas,
                                    vpX,
                                    vpY,
                                    tileSize,
                                    in _hdrpPunctualFaceViewRots[flatIdx],
                                    in _hdrpPunctualFaceProjs[flatIdx],
                                    alloc.PositionWS,
                                    alloc.NearPlane,
                                    alloc.FarPlane,
                                    _hdrpPunctualFaceZAxes[flatIdx],
                                    alloc.SlopeBias,
                                    frameCtx,
                                    _hdrpPunctualFaceDynamicIndices[flatIdx],
                                    token);
                            }
                            if (_hdrpPunctualFaceWalkKeys[flatIdx] != 0UL)
                            {
                                var walkLvp = Mat4.CreateTranslation(-alloc.PositionWS) * _hdrpPunctualFaceViewRots[flatIdx] * _hdrpPunctualFaceProjs[flatIdx];
                                DrawWalkAvatarShadowToTarget(
                                    _hdrpPunctualShadowAtlas,
                                    vpX,
                                    vpY,
                                    tileSize,
                                    tileSize,
                                    in walkLvp,
                                    _hdrpPunctualFaceZAxes[flatIdx],
                                    Vec4.Zero,
                                    countAsDirShadowDraw: false);
                            }
                        }
                    }
                }

                for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
                {
                    var alloc = _hdrpAllocatedPunctualScratch[i];
                    bool isPoint = alloc.TileCount == 6;
                    for (int face = 0; face < alloc.TileCount; face++)
                    {
                        int flatIdx = alloc.FlatBaseIndex + face;
                        if (_hdrpPunctualTileCacheHit[flatIdx]) continue;
                        int tileIdx = _hdrpPunctualAssignedTile[flatIdx];
                        _hdrpPunctualTileSlots[tileIdx] = ForceDisableShadowCache
                            ? default
                            : new HdrpPunctualTileSlot
                            {
                                Valid = true,
                                SourceLightIndex = alloc.SourceIndex,
                                FaceIndex = face,
                                IsPoint = isPoint,
                                TileSize = tileSize,
                                CullingMask = alloc.Light.CullingMask,
                                PositionWS = alloc.PositionWS,
                                ForwardLH = alloc.ForwardLH,
                                FovDeg = alloc.FovDeg,
                                NearPlane = alloc.NearPlane,
                                FarPlane = alloc.FarPlane,
                                SlopeBias = alloc.SlopeBias,
                                StaticCasterHash = _hdrpPunctualFaceStaticHashes[flatIdx],
                                StaticCasterCount = _hdrpPunctualFaceStaticIndices[flatIdx].Count,
                                DynamicCasterHash = _hdrpPunctualFaceDynamicHashes[flatIdx],
                                DynamicCasterCount = _hdrpPunctualFaceDynamicIndices[flatIdx].Count,
                                DynamicHasTimeAnimated = _hdrpPunctualTileDynamicTimeAnimated[flatIdx],
                                HasStaticBackup = useStaticBackup,
                                ContainsWalkAvatar = _hdrpPunctualFaceWalkKeys[flatIdx] != 0UL,
                                WalkAvatarKey = _hdrpPunctualFaceWalkKeys[flatIdx],
                                LastTime = frameCtx.Time,
                                LastUsedFrameId = frameCtx.FrameId
                            };
                    }
                }

                _device.ClearBindings();
            }

            // Write camera-relative HDShadowData for every punctual/area face including PCSS filterParams0.
            for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
            {
                var alloc = _hdrpAllocatedPunctualScratch[i];
                var posRWS = alloc.PositionWS - frameCtx.Eye;
                bool isPoint = alloc.TileCount == 6;
                float midDist = MathF.Max(alloc.NearPlane, alloc.FarPlane * 0.25f);
                for (int face = 0; face < alloc.TileCount; face++)
                {
                    int flatIdx = alloc.FlatBaseIndex + face;
                    int tileIdx = _hdrpPunctualAssignedTile[flatIdx];
                    int vpX = (tileIdx % gridDim) * tileSize;
                    int vpY = (tileIdx / gridDim) * tileSize;
                    var projRev = _hdrpPunctualFaceProjs[flatIdx];
                    float worldTexelSize = isPoint
                        ? (2f / MathF.Abs(projRev.M11)) / tileSize
                        : MathF.Min(2f / MathF.Max(1e-4f, MathF.Abs(projRev.M11)), 4f) / tileSize;
                    float searchTexels = MathF.Max(1f, alloc.LightRadiusWS / MathF.Max(worldTexelSize * midDist, 1e-4f));
                    var hdProj = new Vec4(projRev.M11, -projRev.M22, projRev.M33, projRev.M43);
                    var atlasOffset = new Vec2(vpX / (float)atlasSize, vpY / (float)atlasSize);

                    HdrpRenderPipelineProvider.WriteHdShadowData(
                        _hdrpShadowDatasScratch.AsSpan((alloc.ShadowSlotBase + face) * HdrpRenderPipelineProvider.HdShadowDataStride, HdrpRenderPipelineProvider.HdShadowDataStride),
                        rotRow0: _hdrpPunctualFaceXAxes[flatIdx],
                        rotRow1: _hdrpPunctualFaceYAxes[flatIdx],
                        rotRow2: _hdrpPunctualFaceZAxes[flatIdx],
                        pos: posRWS,
                        proj: hdProj,
                        atlasOffset: atlasOffset,
                        worldTexelSize: worldTexelSize,
                        normalBias: alloc.NormalBias,
                        shadowMapSize: new Vec2(tileSize, tileSize),
                        shadowFilterParams0: new Vec4(alloc.LightRadiusWS, searchTexels, 0f, 0f));
                }
            }
        }

        private static void BuildHdrpLightBasis(Vec3 lightForwardLH, out Vec3 xAxis, out Vec3 yAxis, out Vec3 zAxis)
        {
            var fwd = NormalizeDirectionOrDefault(lightForwardLH, new Vec3(0f, -1f, 0f));
            zAxis = -fwd;
            var upRef = MathF.Abs(zAxis.Y) > 0.96f ? Vec3.UnitZ : Vec3.UnitY;
            var xAxisRh = Vec3.Normalize(Vec3.Cross(upRef, zAxis));
            yAxis = Vec3.Cross(zAxis, xAxisRh);
            xAxis = -xAxisRh;
        }

        private static void ComputeHdrpCascadeSphere(
            in Mat4 view,
            in Mat4 projection,
            float sliceNear,
            float sliceFar,
            out Vec3 centerRWS,
            out float radius)
        {
            var camForward = NormalizeDirectionOrDefault(new Vec3(-view.M13, -view.M23, -view.M33), Vec3.UnitZ);
            if (PipelineUniformContext.IsOrthographic(projection))
            {
                float signedInvM11 = 1f / (MathF.Abs(projection.M11) > 1e-4f ? projection.M11 : (projection.M11 < 0f ? -1e-4f : 1e-4f));
                float signedInvM22 = 1f / (MathF.Abs(projection.M22) > 1e-4f ? projection.M22 : (projection.M22 < 0f ? -1e-4f : 1e-4f));
                float centerDist = 0.5f * (sliceNear + sliceFar);
                float halfDepth = 0.5f * (sliceFar - sliceNear);
                float shiftX = -projection.M41 * signedInvM11;
                float shiftY = -projection.M42 * signedInvM22;
                var camRight = NormalizeDirectionOrDefault(new Vec3(view.M11, view.M21, view.M31), Vec3.UnitX);
                var camUp = NormalizeDirectionOrDefault(new Vec3(view.M12, view.M22, view.M32), Vec3.UnitY);
                centerRWS = camRight * shiftX + camUp * shiftY + camForward * centerDist;
                radius = MathF.Sqrt(signedInvM11 * signedInvM11 + signedInvM22 * signedInvM22 + halfDepth * halfDepth);
                return;
            }

            bool isOblique = MathF.Abs(projection.M31) > 1e-4f || MathF.Abs(projection.M32) > 1e-4f;
            if (isOblique)
            {
                var camRight = NormalizeDirectionOrDefault(new Vec3(view.M11, view.M21, view.M31), Vec3.UnitX);
                var camUp = NormalizeDirectionOrDefault(new Vec3(view.M12, view.M22, view.M32), Vec3.UnitY);
                float signedInvM11 = 1f / (MathF.Abs(projection.M11) > 1e-4f ? projection.M11 : (projection.M11 < 0f ? -1e-4f : 1e-4f));
                float signedInvM22 = 1f / (MathF.Abs(projection.M22) > 1e-4f ? projection.M22 : (projection.M22 < 0f ? -1e-4f : 1e-4f));
                float m34Sign = projection.M34 < 0f ? -1f : 1f;
                Span<Vec3> viewCorners = stackalloc Vec3[8];
                int idx = 0;
                var viewCenter = Vec3.Zero;
                for (int ix = 0; ix < 2; ix++)
                {
                    float nx = ix == 0 ? -1f : 1f;
                    for (int iy = 0; iy < 2; iy++)
                    {
                        float ny = iy == 0 ? -1f : 1f;
                        for (int iz = 0; iz < 2; iz++)
                        {
                            float d = iz == 0 ? sliceNear : sliceFar;
                            float vx = (nx - m34Sign * projection.M31) * d * signedInvM11;
                            float vy = (ny - m34Sign * projection.M32) * d * signedInvM22;
                            var vc = new Vec3(vx, vy, d);
                            viewCorners[idx++] = vc;
                            viewCenter += vc;
                        }
                    }
                }
                viewCenter *= 0.125f;
                float maxDistSq = 0f;
                for (int i = 0; i < 8; i++)
                {
                    float dSq = Vec3.DistanceSquared(viewCenter, viewCorners[i]);
                    if (dSq > maxDistSq) maxDistSq = dSq;
                }
                centerRWS = camRight * viewCenter.X + camUp * viewCenter.Y + camForward * viewCenter.Z;
                radius = MathF.Sqrt(maxDistSq);
                return;
            }

            float tanHalfX = 1f / MathF.Max(1e-4f, MathF.Abs(projection.M11));
            float tanHalfY = 1f / MathF.Max(1e-4f, MathF.Abs(projection.M22));
            float k2 = tanHalfX * tanHalfX + tanHalfY * tanHalfY;
            float c = 0.5f * (sliceFar + sliceNear) * (1f + k2);
            if (c <= sliceFar)
            {
                float df = sliceFar - c;
                radius = MathF.Sqrt(df * df + k2 * sliceFar * sliceFar);
            }
            else
            {
                c = sliceFar;
                radius = MathF.Sqrt(k2) * sliceFar;
            }
            centerRWS = camForward * c;
        }
    }
}
