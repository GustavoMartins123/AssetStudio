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
        private void ComputeHdrpDirectionalCascades(
            SceneFrameContext frameCtx,
            Vec3 lightForwardLH,
            in EvaluatedHdrpShadowSettings settings,
            int cascadeCount,
            int tileSize,
            int atlasW,
            int atlasH,
            float normalBias,
            float slopeBias,
            int casterCount,
            CancellationToken token)
        {
            BuildHdrpLightBasis(lightForwardLH, out var xAxis, out var yAxis, out var zAxis);
            var lightViewPureRot = new Mat4(
                xAxis.X, yAxis.X, zAxis.X, 0f,
                xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                0f, 0f, 0f, 1f);

            float maxDist = MathF.Min(MathF.Max(settings.MaxShadowDistance, 1f), MathF.Max(frameCtx.Far, frameCtx.Near + 1f));
            float nearDist = MathF.Min(MathF.Max(frameCtx.Near, 0.05f), maxDist * 0.5f);
            Span<float> splits = stackalloc float[5];
            splits[0] = nearDist;
            if (cascadeCount == 1)
            {
                splits[1] = maxDist;
            }
            else if (cascadeCount == 2)
            {
                float s0 = Math.Clamp(settings.CascadeShadowSplit0, 0.01f, 0.98f);
                splits[1] = MathF.Max(nearDist + 0.05f, s0 * maxDist);
                splits[2] = MathF.Max(splits[1] + 0.05f, maxDist);
            }
            else if (cascadeCount == 3)
            {
                float s0 = Math.Clamp(settings.CascadeShadowSplit0, 0.01f, 0.96f);
                float s1 = Math.Clamp(settings.CascadeShadowSplit1, s0 + 0.01f, 0.98f);
                splits[1] = MathF.Max(nearDist + 0.05f, s0 * maxDist);
                splits[2] = MathF.Max(splits[1] + 0.05f, s1 * maxDist);
                splits[3] = MathF.Max(splits[2] + 0.05f, maxDist);
            }
            else
            {
                float s0 = Math.Clamp(settings.CascadeShadowSplit0, 0.01f, 0.94f);
                float s1 = Math.Clamp(settings.CascadeShadowSplit1, s0 + 0.01f, 0.96f);
                float s2 = Math.Clamp(settings.CascadeShadowSplit2, s1 + 0.01f, 0.98f);
                splits[1] = MathF.Max(nearDist + 0.05f, s0 * maxDist);
                splits[2] = MathF.Max(splits[1] + 0.05f, s1 * maxDist);
                splits[3] = MathF.Max(splits[2] + 0.05f, s2 * maxDist);
                splits[4] = MathF.Max(splits[3] + 0.05f, maxDist);
            }

            Span<Vec4> sphereCascades = stackalloc Vec4[4];
            sphereCascades.Clear();

            var absX = Vec3.Abs(xAxis);
            var absY = Vec3.Abs(yAxis);
            var absZ = Vec3.Abs(zAxis);
            var dirToLight = zAxis;
            const float lightNear = 0.5f;

            // Determine per-cascade static cache hits and LBVH-cull dirty cascades on CPU.
            const ulong fnvPrime = 1099511628211UL;
            int staticDirtyCount = 0;
            bool anyDynamicOverlayNeeded = false;
            bool anyCascadeHasDynamic = false;
            for (int c = 0; c < cascadeCount; c++)
            {
                token.ThrowIfCancellationRequested();
                ComputeHdrpCascadeSphere(frameCtx.View, frameCtx.RenderProjection, splits[c], splits[c + 1], out var centerRWS, out float radius);
                radius = MathF.Max(radius, 0.5f);
                sphereCascades[c] = new Vec4(centerRWS, radius * radius);

                // Pad by 4 texels per side so 7x7 / 5x5 PCF never crosses cascade tile edges in the 2x2 atlas.
                float halfExtent = radius * (tileSize / MathF.Max(1f, tileSize - 8f));
                float worldTexelSize = (2f * halfExtent) / tileSize;

                // Snap ortho XY center in absolute world light-basis space to prevent shadow edge swimming on camera motion.
                var centerWS = centerRWS + frameCtx.Eye;
                float cx = MathF.Round(Vec3.Dot(centerWS, xAxis) / worldTexelSize) * worldTexelSize;
                float cy = MathF.Round(Vec3.Dot(centerWS, yAxis) / worldTexelSize) * worldTexelSize;

                float sphereCenterZ = Vec3.Dot(centerWS, zAxis);
                float sphereMaxZ = sphereCenterZ + radius;
                float sphereMinZ = sphereCenterZ - radius;
                float zPad = MathF.Max(radius * 0.25f, 4f);
                float maxNearPullback = sphereMaxZ + MathF.Max(radius * 4f, 150f);

                _hdrpCascadeCxScratch[c] = cx;
                _hdrpCascadeCyScratch[c] = cy;
                _hdrpCascadeHalfExtentScratch[c] = halfExtent;
                _hdrpCascadeTexelSizeScratch[c] = worldTexelSize;

                float farWorldZ = sphereMinZ - zPad;
                var culledIndices = _hdrpCascadeCulledIndices[c];
                culledIndices.Clear();
                float casterMaxZ = sphereMaxZ;
                float rawCasterMaxZ = float.NegativeInfinity;

                if (!ForceBruteForceShadowCulling)
                {
                    // Use a conservative epsilon on the LBVH query so 1-ULP rounding can never drop a boundary caster,
                    // then refine with the exact light-basis test so casterMaxZ and rendered casters match brute-force bit-for-bit.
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
                        float px = Vec3.Dot(b.Center, xAxis);
                        float ex = Vec3.Dot(b.Extent, absX);
                        if (px + ex < cx - halfExtent || px - ex > cx + halfExtent) continue;
                        float py = Vec3.Dot(b.Center, yAxis);
                        float ey = Vec3.Dot(b.Extent, absY);
                        if (py + ey < cy - halfExtent || py - ey > cy + halfExtent) continue;
                        float pzMax = Vec3.Dot(b.Center, zAxis) + Vec3.Dot(b.Extent, absZ);
                        if (pzMax > rawCasterMaxZ) rawCasterMaxZ = pzMax;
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
                        float px = Vec3.Dot(b.Center, xAxis);
                        float ex = Vec3.Dot(b.Extent, absX);
                        if (px + ex < cx - halfExtent || px - ex > cx + halfExtent) continue;
                        float py = Vec3.Dot(b.Center, yAxis);
                        float ey = Vec3.Dot(b.Extent, absY);
                        if (py + ey < cy - halfExtent || py - ey > cy + halfExtent) continue;
                        float pzMax = Vec3.Dot(b.Center, zAxis) + Vec3.Dot(b.Extent, absZ);
                        if (pzMax > rawCasterMaxZ) rawCasterMaxZ = pzMax;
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
                for (int k = 0; k < culledIndices.Count; k++)
                {
                    int idx = culledIndices[k];
                    ulong h = _hdrpShadowCasterCache[idx].Hash;
                    if (_hdrpCasterBoundsScratch[idx].IsAnimated)
                    {
                        dynamicIndices.Add(idx);
                        dynamicHash = (dynamicHash ^ h) * fnvPrime;
                    }
                    else
                    {
                        staticIndices.Add(idx);
                        staticHash = (staticHash ^ h) * fnvPrime;
                    }
                }
                _hdrpCascadeStaticHashScratch[c] = staticHash;
                _hdrpCascadeDynamicHashScratch[c] = dynamicHash;
                if (dynamicIndices.Count > 0)
                {
                    anyCascadeHasDynamic = true;
                }

                ref readonly var cached = ref _hdrpCascadeCache[c];
                bool staticHit = !ForceDisableShadowCache
                    && cached.Valid
                    && cached.LightForwardLH == lightForwardLH
                    && cached.TileSize == tileSize
                    && cached.SlopeBias == slopeBias
                    && cached.HalfExtent == halfExtent
                    && cached.Cx == cx
                    && cached.Cy == cy
                    && cached.StaticCastersHash == staticHash
                    && cached.StaticCasterCount == staticIndices.Count
                    && sphereMinZ >= cached.FarWorldZ
                    && MathF.Min(MathF.Max(sphereMaxZ, cached.RawCasterMaxZ), maxNearPullback) <= cached.NearWorldZ;

                if (staticHit && ((dynamicIndices.Count == 0 && cached.DynamicCasterCount == 0)
                    || (cached.DynamicCasterCount == dynamicIndices.Count
                        && cached.DynamicCastersHash == dynamicHash
                        && cached.LastTime == frameCtx.Time)))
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

                float nearWorldZ = MathF.Min(casterMaxZ + zPad, maxNearPullback);
                float zSpan = MathF.Max(nearWorldZ - farWorldZ, 2f);
                float lightFar = lightNear + zSpan;
                var originWS = xAxis * cx + yAxis * cy + zAxis * (nearWorldZ + lightNear);
                var orthoForward = Mat4.CreateOrthographic(2f * halfExtent, 2f * halfExtent, lightNear, lightFar);
                var orthoRev = ConvertProjectionToReversedZ(orthoForward);

                _hdrpCascadeRawMaxZScratch[c] = rawCasterMaxZ;
                _hdrpCascadeNearZScratch[c] = nearWorldZ;
                _hdrpCascadeFarZScratch[c] = farWorldZ;
                _hdrpCascadeLightFarScratch[c] = lightFar;
                _hdrpCascadeOriginScratch[c] = originWS;
                _hdrpCascadeOrthoRevScratch[c] = orthoRev;
            }

            // Ensure every cascade is backed up in _hdrpStaticCascadeShadowAtlas before copying it over _hdrpCascadeShadowAtlas.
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
                                _hdrpCascadeRawMaxZScratch[c] = _hdrpCascadeCache[c].RawCasterMaxZ;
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

            // Clear and render static-dirty cascades (into backup atlas when dynamic overlays exist), then overlay dynamic casters.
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

                        int col = c & 1;
                        int row = c >> 1;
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
                        if (_hdrpCascadeDynamicIndices[c].Count == 0)
                        {
                            continue;
                        }
                        int col = c & 1;
                        int row = c >> 1;
                        RenderHdrpShadowTile(
                            _hdrpCascadeShadowAtlas,
                            col * tileSize,
                            row * tileSize,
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
                            HalfExtent = _hdrpCascadeHalfExtentScratch[c],
                            Cx = _hdrpCascadeCxScratch[c],
                            Cy = _hdrpCascadeCyScratch[c],
                            RawCasterMaxZ = wasDynamicOnly ? _hdrpCascadeCache[c].RawCasterMaxZ : _hdrpCascadeRawMaxZScratch[c],
                            NearWorldZ = wasDynamicOnly ? _hdrpCascadeCache[c].NearWorldZ : _hdrpCascadeNearZScratch[c],
                            FarWorldZ = wasDynamicOnly ? _hdrpCascadeCache[c].FarWorldZ : _hdrpCascadeFarZScratch[c],
                            OriginWS = _hdrpCascadeOriginScratch[c],
                            OrthoRev = _hdrpCascadeOrthoRevScratch[c],
                            StaticCastersHash = _hdrpCascadeStaticHashScratch[c],
                            StaticCasterCount = _hdrpCascadeStaticIndices[c].Count,
                            DynamicCastersHash = _hdrpCascadeDynamicHashScratch[c],
                            DynamicCasterCount = _hdrpCascadeDynamicIndices[c].Count,
                            HasStaticBackup = useStaticBackup,
                            LastTime = frameCtx.Time
                        };
                    LastFrameHdrpShadowCascadeRedraws++;
                }

                _device.ClearBindings();
            }

            // 3. Write camera-relative HdShadowData for every cascade (hits and redraws alike).
            for (int c = 0; c < cascadeCount; c++)
            {
                if (_hdrpCascadeCacheHitScratch[c])
                {
                    LastFrameHdrpShadowCascadeCacheHits++;
                }

                int col = c & 1;
                int row = c >> 1;
                int vpX = col * tileSize;
                int vpY = row * tileSize;
                var originWS = _hdrpCascadeOriginScratch[c];
                var orthoRev = _hdrpCascadeOrthoRevScratch[c];
                var relEye = frameCtx.Eye - originWS;
                var orthoPos = new Vec3(Vec3.Dot(xAxis, relEye), Vec3.Dot(yAxis, relEye), Vec3.Dot(zAxis, relEye));
                // proj.y MUST have opposite sign to D3D11 RT M22 because HDRP samples uv.y = ndc.y * 0.5 + 0.5.
                var hdProj = new Vec4(orthoRev.M11, -orthoRev.M22, orthoRev.M33, orthoRev.M43);
                var atlasOffset = new Vec2(vpX / (float)atlasW, vpY / (float)atlasH);

                HdrpRenderPipelineProvider.WriteHdShadowData(
                    _hdrpShadowDatasScratch.AsSpan(c * HdrpRenderPipelineProvider.HdShadowDataStride, HdrpRenderPipelineProvider.HdShadowDataStride),
                    rotRow0: xAxis,
                    rotRow1: yAxis,
                    rotRow2: zAxis,
                    pos: orthoPos,
                    proj: hdProj,
                    atlasOffset: atlasOffset,
                    worldTexelSize: _hdrpCascadeTexelSizeScratch[c],
                    normalBias: normalBias,
                    shadowMapSize: new Vec2(tileSize, tileSize));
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
            float maxDistSq = maxDist * maxDist;
            float fadeScale, fadeBias;
            if (lastBorder < 0.0001f)
            {
                fadeScale = 1000f;
                fadeBias = -maxDistSq * 1000f;
            }
            else
            {
                float b = 1f - lastBorder;
                float fadeNear = b * b * maxDistSq;
                float denom = MathF.Max(1e-4f, maxDistSq - fadeNear);
                fadeScale = 1f / denom;
                fadeBias = -fadeNear / denom;
            }

            HdrpRenderPipelineProvider.WriteDirectionalShadowData(
                _hdrpDirectionalShadowDataScratch,
                sphereCascades,
                lightForwardLH,
                cascadeCount,
                borders,
                fadeScale,
                fadeBias);
        }

        private void WriteAndRenderPunctualShadow(
            SceneFrameContext frameCtx,
            in HdrpAllocatedPunctualShadow alloc,
            int flatBaseIndex,
            List<int> sphereCasterIndices,
            CancellationToken token)
        {
            var posRWS = alloc.PositionWS - frameCtx.Eye;
            Span<Vec4> planes = stackalloc Vec4[6];

            if (alloc.TileCount == 1)
            {
                BuildHdrpLightBasis(alloc.ForwardLH, out var xAxis, out var yAxis, out var zAxis);
                var lightViewPureRot = new Mat4(
                    xAxis.X, yAxis.X, zAxis.X, 0f,
                    xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                    xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                    0f, 0f, 0f, 1f);
                var perspForward = Mat4.CreatePerspectiveFieldOfView(alloc.FovDeg * (MathF.PI / 180f), 1f, alloc.NearPlane, alloc.FarPlane);
                var perspRev = ConvertProjectionToReversedZ(perspForward);

                int tileIdx = _hdrpPunctualAssignedTile[flatBaseIndex];
                bool renderTile = _hdrpPunctualTileNeedsRender[flatBaseIndex];
                int vpX = (tileIdx % HdrpPunctualGridDim) * HdrpPunctualTileSize;
                int vpY = (tileIdx / HdrpPunctualGridDim) * HdrpPunctualTileSize;

                if (renderTile)
                {
                    ClearHdrpShadowAtlasTile(_hdrpPunctualShadowAtlas, vpX, vpY, HdrpPunctualTileSize);
                    var vp = lightViewPureRot * perspRev;
                    SceneVisibility.ExtractFrustumPlanes6(in vp, reversedZ: true, planes);
                    _hdrpPunctualFaceIndices.Clear();
                    for (int sIdx = 0; sIdx < sphereCasterIndices.Count; sIdx++)
                    {
                        int c = sphereCasterIndices[sIdx];
                        ref readonly var b = ref _hdrpCasterBoundsScratch[c];
                        if (SceneVisibility.AabbIntersectsFrustum(b.Min - alloc.PositionWS, b.Max - alloc.PositionWS, planes))
                        {
                            _hdrpPunctualFaceIndices.Add(c);
                        }
                    }

                    RenderHdrpShadowTile(
                        _hdrpPunctualShadowAtlas,
                        vpX,
                        vpY,
                        HdrpPunctualTileSize,
                        in lightViewPureRot,
                        in perspRev,
                        alloc.PositionWS,
                        alloc.NearPlane,
                        alloc.FarPlane,
                        zAxis,
                        alloc.SlopeBias,
                        frameCtx,
                        _hdrpPunctualFaceIndices,
                        token);

                    _hdrpPunctualTileSlots[tileIdx] = new HdrpPunctualTileSlot
                    {
                        Valid = !ForceDisableShadowCache,
                        SourceLightIndex = alloc.SourceIndex,
                        FaceIndex = 0,
                        IsPoint = false,
                        PositionWS = alloc.PositionWS,
                        ForwardLH = alloc.ForwardLH,
                        FovDeg = alloc.FovDeg,
                        NearPlane = alloc.NearPlane,
                        FarPlane = alloc.FarPlane,
                        SlopeBias = alloc.SlopeBias,
                        IntersectingCasterHash = alloc.IntersectingCasterHash,
                        AnyAnimatedCaster = alloc.AnyAnimatedCaster,
                        LastTime = frameCtx.Time,
                        LastUsedFrameId = frameCtx.FrameId
                    };
                }

                float worldTexelSize = MathF.Min(2f / MathF.Max(1e-4f, MathF.Abs(perspRev.M11)), 4f) / HdrpPunctualTileSize;
                var hdProj = new Vec4(perspRev.M11, -perspRev.M22, perspRev.M33, perspRev.M43);
                var atlasOffset = new Vec2(vpX / (float)HdrpPunctualAtlasSize, vpY / (float)HdrpPunctualAtlasSize);
                HdrpRenderPipelineProvider.WriteHdShadowData(
                    _hdrpShadowDatasScratch.AsSpan(alloc.ShadowSlotBase * HdrpRenderPipelineProvider.HdShadowDataStride, HdrpRenderPipelineProvider.HdShadowDataStride),
                    rotRow0: xAxis,
                    rotRow1: yAxis,
                    rotRow2: zAxis,
                    pos: posRWS,
                    proj: hdProj,
                    atlasOffset: atlasOffset,
                    worldTexelSize: worldTexelSize,
                    normalBias: alloc.NormalBias,
                    shadowMapSize: new Vec2(HdrpPunctualTileSize, HdrpPunctualTileSize));
                return;
            }

            // Point light: 6 cubemap faces (+X, -X, +Y, -Y, +Z, -Z) with 2-texel seam guard for 5x5 PCF.
            float paddedPointFov = 2f * MathF.Atan(1f + 4f / HdrpPunctualTileSize);
            var pointForward = Mat4.CreatePerspectiveFieldOfView(paddedPointFov, 1f, alloc.NearPlane, alloc.FarPlane);
            var pointRev = ConvertProjectionToReversedZ(pointForward);
            float pointTexelSize = (2f / MathF.Abs(pointRev.M11)) / HdrpPunctualTileSize;
            var pointProj = new Vec4(pointRev.M11, -pointRev.M22, pointRev.M33, pointRev.M43);

            for (int face = 0; face < 6; face++)
            {
                token.ThrowIfCancellationRequested();
                BuildHdrpLightBasis(HdrpPointFaceForwards[face], out var xAxis, out var yAxis, out var zAxis);
                int tileIdx = _hdrpPunctualAssignedTile[flatBaseIndex + face];
                bool renderTile = _hdrpPunctualTileNeedsRender[flatBaseIndex + face];
                int vpX = (tileIdx % HdrpPunctualGridDim) * HdrpPunctualTileSize;
                int vpY = (tileIdx / HdrpPunctualGridDim) * HdrpPunctualTileSize;

                if (renderTile)
                {
                    ClearHdrpShadowAtlasTile(_hdrpPunctualShadowAtlas, vpX, vpY, HdrpPunctualTileSize);
                    var lightViewPureRot = new Mat4(
                        xAxis.X, yAxis.X, zAxis.X, 0f,
                        xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                        xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                        0f, 0f, 0f, 1f);
                    var vp = lightViewPureRot * pointRev;
                    SceneVisibility.ExtractFrustumPlanes6(in vp, reversedZ: true, planes);
                    _hdrpPunctualFaceIndices.Clear();
                    for (int sIdx = 0; sIdx < sphereCasterIndices.Count; sIdx++)
                    {
                        int c = sphereCasterIndices[sIdx];
                        ref readonly var b = ref _hdrpCasterBoundsScratch[c];
                        if (SceneVisibility.AabbIntersectsFrustum(b.Min - alloc.PositionWS, b.Max - alloc.PositionWS, planes))
                        {
                            _hdrpPunctualFaceIndices.Add(c);
                        }
                    }

                    RenderHdrpShadowTile(
                        _hdrpPunctualShadowAtlas,
                        vpX,
                        vpY,
                        HdrpPunctualTileSize,
                        in lightViewPureRot,
                        in pointRev,
                        alloc.PositionWS,
                        alloc.NearPlane,
                        alloc.FarPlane,
                        zAxis,
                        alloc.SlopeBias,
                        frameCtx,
                        _hdrpPunctualFaceIndices,
                        token);

                    _hdrpPunctualTileSlots[tileIdx] = new HdrpPunctualTileSlot
                    {
                        Valid = !ForceDisableShadowCache,
                        SourceLightIndex = alloc.SourceIndex,
                        FaceIndex = face,
                        IsPoint = true,
                        PositionWS = alloc.PositionWS,
                        ForwardLH = alloc.ForwardLH,
                        FovDeg = alloc.FovDeg,
                        NearPlane = alloc.NearPlane,
                        FarPlane = alloc.FarPlane,
                        SlopeBias = alloc.SlopeBias,
                        IntersectingCasterHash = alloc.IntersectingCasterHash,
                        AnyAnimatedCaster = alloc.AnyAnimatedCaster,
                        LastTime = frameCtx.Time,
                        LastUsedFrameId = frameCtx.FrameId
                    };
                }

                var atlasOffset = new Vec2(vpX / (float)HdrpPunctualAtlasSize, vpY / (float)HdrpPunctualAtlasSize);
                HdrpRenderPipelineProvider.WriteHdShadowData(
                    _hdrpShadowDatasScratch.AsSpan((alloc.ShadowSlotBase + face) * HdrpRenderPipelineProvider.HdShadowDataStride, HdrpRenderPipelineProvider.HdShadowDataStride),
                    rotRow0: xAxis,
                    rotRow1: yAxis,
                    rotRow2: zAxis,
                    pos: posRWS,
                    proj: pointProj,
                    atlasOffset: atlasOffset,
                    worldTexelSize: pointTexelSize,
                    normalBias: alloc.NormalBias,
                    shadowMapSize: new Vec2(HdrpPunctualTileSize, HdrpPunctualTileSize));
            }
        }

        private static void BuildHdrpLightBasis(Vec3 lightForwardLH, out Vec3 xAxis, out Vec3 yAxis, out Vec3 zAxis)
        {
            var fwd = NormalizeDirectionOrDefault(lightForwardLH, new Vec3(0f, -1f, 0f));
            // Left-handed light view basis (det = -1) matching main camera's X-mirror convention
            // so FrontCounterClockwise = !isMirrored matches 1:1.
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
                float halfW = 1f / MathF.Max(1e-4f, MathF.Abs(projection.M11));
                float halfH = 1f / MathF.Max(1e-4f, MathF.Abs(projection.M22));
                float centerDist = 0.5f * (sliceNear + sliceFar);
                float halfDepth = 0.5f * (sliceFar - sliceNear);
                centerRWS = camForward * centerDist;
                radius = MathF.Sqrt(halfW * halfW + halfH * halfH + halfDepth * halfDepth);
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
