struct VolumetricLightGpu
{
    float4 PositionAndRange;
    float4 ColorAndShadow;
    float4 SpotDirAndType;
    float4 SpotParams;
};

struct VolumetricVolumeGpu
{
    float4 Row0;
    float4 Row1;
    float4 Row2;
    float4 HalfExtentsAndExtinction;
    float4 AlbedoAndAnisotropy;
    float4 PositiveFadeAndInvert;
    float4 NegativeFadeAndBlend;
    float4 DistanceFadeAndFlags;
};

cbuffer VolumetricFogCb : register(b0)
{
    row_major float4x4 InvViewProj;
    row_major float4x4 ShadowMatrix;
    row_major float4x4 PrevViewProj;
    float4 CameraPosAndNear;
    float4 Medium;                 // x = baseExtinction, y = baseHeight, z = invScaleHeight, w = depthExtent
    float4 Scattering;             // x = anisotropy, y = sliceUniformity, z = globalLightProbeDimmer, w = cascadeCount
    float4 AlbedoAndMaxDistance;   // xyz = albedoLinear, w = maxFogDistance
    float4 LightDirAndShadow;      // xyz = lightDirToLight, w = shadowStrength
    float4 LightColorAndExposure;  // xyz = lightColorLinear, w = exposureScale (<0 => sample ExposureTexture)
    float4 AmbientColor;           // xyz = ambientLinear, w = historyBlendWeight
    float4 GridSize;               // x = W, y = H, z = D, w = 1/D
    float4 ScreenAndOrtho;         // x = screenW, y = screenH, z = 1/screenW, w = isOrtho
    float4 CountsAndFlags;         // x = localLightCount, y = localVolumeCount, z = reversedZ, w = hasHistory
    float4 PrevCameraPosAndFar;    // xyz = prevEye, w = cameraFar
    float4 PrevMediumAndDistrib;   // x = prevNear, y = prevDepthExtent, z = prevSliceUniformity, w = transparentMode
    float4 ScreenExtra;            // x = 1/screenH, y = hasShadowMap, z = raymarchSteps, w = precomposed density
    float4 PrevCamForward;         // xyz = prevCameraForward, w = 0
};

cbuffer DirectionalCascades : register(b1)
{
    float4 Cascade[20];
};

Texture2D<float> ShadowAtlas : register(t0);
Texture2D<float4> ExposureTexture : register(t1);
StructuredBuffer<VolumetricLightGpu> LocalLights : register(t2);
StructuredBuffer<VolumetricVolumeGpu> LocalVolumes : register(t3);
Texture3D<float4> PrevFroxelHistory : register(t4);
Texture3D<float4> LocalDensity : register(t5);
SamplerState PointClamp : register(s0);
SamplerState LinearClamp : register(s1);
RWTexture3D<float4> Fog : register(u0);

static const float INV_FOUR_PI = 0.07957747154594767;

float PhaseCornetteShanksUnitMean(float cosTheta, float g)
{
    float clampedG = clamp(g, -0.98, 0.98);
    float g2 = clampedG * clampedG;
    float denom = max(1.0 + g2 - 2.0 * clampedG * cosTheta, 1e-5);
    return 1.5 * (1.0 - g2) * (1.0 + cosTheta * cosTheta) / ((2.0 + g2) * denom * sqrt(denom));
}

float PhaseCornetteShanks(float cosTheta, float g)
{
    return INV_FOUR_PI * PhaseCornetteShanksUnitMean(cosTheta, g);
}

float ComputeSunTransmittance(float3 worldPos, float extinction, float baseHeight, float invScaleH, float sunDirY)
{
    const float rOverH = 80.0;
    float clampedY = max(sunDirY, 0.0);
    float ry = rOverH * clampedY;
    float airmass = sqrt(ry * ry + 2.0 * rOverH + 1.0) - ry;
    float twilight = smoothstep(-0.18, 0.02, sunDirY);
    if (twilight <= 0.0)
        return 0.0;

    float h = worldPos.y - baseHeight;
    float density = exp(-max(h, 0.0) * invScaleH);
    float verticalColumn = max(-h, 0.0) + density / max(invScaleH, 1e-6);
    float opticalDepth = extinction * verticalColumn * airmass;
    return exp(-opticalDepth) * twilight;
}

float ShadowVisibility(float3 position, bool reversedZ)
{
    uint atlasW, atlasH;
    ShadowAtlas.GetDimensions(atlasW, atlasH);
    if (atlasW == 0 || atlasH == 0)
        return 1.0;

    [loop]
    for (int i = 0; i < (int)Scattering.w; ++i)
    {
        int index = i * 5;
        float4 p = float4(position - CameraPosAndNear.xyz, 1.0);
        float3 light = float3(dot(Cascade[index], p), dot(Cascade[index + 1], p), dot(Cascade[index + 2], p));
        float4 projection = Cascade[index + 3];
        float3 ndc = light * projection.xyz;
        ndc.z += projection.w;
        if (any(abs(ndc.xy) >= 1.0) || ndc.z <= 0.0 || ndc.z >= 1.0)
            continue;
        float4 tile = Cascade[index + 4];
        float2 uv = saturate((ndc.xy * 0.5 + 0.5) * tile.zw + tile.xy);
        float occluder = ShadowAtlas.SampleLevel(PointClamp, uv, 0);
        bool occluded = reversedZ ? (ndc.z + 0.000015 < occluder) : (ndc.z - 0.000015 > occluder);
        return occluded ? (1.0 - LightDirAndShadow.w) : 1.0;
    }
    return 1.0;
}

float3 Unproject(float2 ndc, float depth)
{
    float4 p = mul(float4(ndc, depth, 1.0), InvViewProj);
    float invW = abs(p.w) > 1e-7 ? rcp(p.w) : 0.0;
    return p.xyz * invW;
}

float SliceDistance(float t, float nearD, float farD, float uniformity)
{
    float safeNear = max(nearD, 1e-4);
    float safeFar = max(farD, safeNear + 1e-3);
    float expD = safeNear * exp2(log2(safeFar / safeNear) * t);
    float linD = lerp(safeNear, safeFar, t);
    return lerp(expD, linD, saturate(uniformity));
}

float InverseSliceDistance(float dist, float nearD, float farD, float uniformity)
{
    float safeNear = max(nearD, 1e-4);
    float safeFar = max(farD, safeNear + 1e-3);
    float d = clamp(dist, safeNear, safeFar);
    float u = saturate(uniformity);
    if (u >= 0.9999)
        return (d - safeNear) / (safeFar - safeNear);
    if (u <= 0.0001)
        return log2(d / safeNear) / log2(safeFar / safeNear);
    float lo = 0.0;
    float hi = 1.0;
    [unroll]
    for (int i = 0; i < 8; ++i)
    {
        float mid = 0.5 * (lo + hi);
        if (SliceDistance(mid, safeNear, safeFar, u) < d)
            lo = mid;
        else
            hi = mid;
    }
    return 0.5 * (lo + hi);
}

void EvaluateLocalFogVolumes(
    float3 worldPos,
    float camDist,
    inout float totalExtinction,
    inout float3 weightedAlbedo,
    inout float weightedAnisotropy)
{
    int count = (int)max(CountsAndFlags.y, 0.0);
    if (count <= 0)
        return;

    float baseExt = max(totalExtinction, 0.0);
    float weightSum = baseExt;
    float3 albedoSum = weightedAlbedo * baseExt;
    float anisoSum = weightedAnisotropy * baseExt;

    [loop]
    for (int i = 0; i < count; ++i)
    {
        VolumetricVolumeGpu vol = LocalVolumes[i];
        if (vol.DistanceFadeAndFlags.z < 0.5 || vol.HalfExtentsAndExtinction.w <= 0.0)
            continue;

        float4 wp = float4(worldPos, 1.0);
        float3 localPos = float3(dot(vol.Row0, wp), dot(vol.Row1, wp), dot(vol.Row2, wp));
        float3 halfExt = max(vol.HalfExtentsAndExtinction.xyz, 1e-4.xxx);
        float3 nPos = localPos / halfExt;
        if (any(abs(nPos) > 1.0))
            continue;

        float3 uPos = nPos * 0.5 + 0.5;
        float3 blendNorm = max(vol.NegativeFadeAndBlend.w, 0.0) / max(halfExt * 2.0, 1e-4.xxx);
        float3 posFade = max(max(vol.PositiveFadeAndInvert.xyz, blendNorm), 1e-4.xxx);
        float3 negFade = max(max(vol.NegativeFadeAndBlend.xyz, blendNorm), 1e-4.xxx);
        float3 wPos = saturate((1.0 - uPos) / posFade);
        float3 wNeg = saturate(uPos / negFade);
        float3 axisW = wPos * wNeg;
        float boxFade = axisW.x * axisW.y * axisW.z;
        if (vol.DistanceFadeAndFlags.z > 1.5)
            boxFade = pow(boxFade, 2.2);
        if (vol.PositiveFadeAndInvert.w > 0.5)
            boxFade = 1.0 - boxFade;

        float fadeStart = vol.DistanceFadeAndFlags.x;
        float fadeEnd = vol.DistanceFadeAndFlags.y;
        float distFade = fadeEnd > fadeStart ? saturate((fadeEnd - camDist) / (fadeEnd - fadeStart))
                                               : (camDist < fadeEnd ? 1.0 : 0.0);

        float localExt = vol.HalfExtentsAndExtinction.w * saturate(boxFade * distFade);
        if (localExt > 1e-6)
        {
            totalExtinction += localExt;
            albedoSum += max(vol.AlbedoAndAnisotropy.xyz, 0.0.xxx) * localExt;
            anisoSum += vol.AlbedoAndAnisotropy.w * localExt;
            weightSum += localExt;
        }
    }

    if (weightSum > 1e-6)
    {
        float invW = rcp(weightSum);
        weightedAlbedo = albedoSum * invW;
        weightedAnisotropy = anisoSum * invW;
    }
}

float3 EvaluateLocalLights(float3 worldPos, float3 rayDir, float anisotropy)
{
    int count = (int)max(CountsAndFlags.x, 0.0);
    if (count <= 0)
        return 0.0.xxx;

    float3 total = 0.0.xxx;
    [loop]
    for (int i = 0; i < count; ++i)
    {
        VolumetricLightGpu light = LocalLights[i];
        float range = light.PositionAndRange.w;
        float shadow = saturate(light.ColorAndShadow.w);
        if (range <= 1e-4 || shadow <= 0.0)
            continue;

        float3 toLight = light.PositionAndRange.xyz - worldPos;
        float distSq = dot(toLight, toLight);
        float rangeSq = range * range;
        if (distSq >= rangeSq || distSq <= 1e-8)
            continue;

        float invDist = rsqrt(distSq);
        float3 lightDir = toLight * invDist;
        float ratio = distSq / rangeSq;
        float win = max(0.0, 1.0 - ratio * ratio);
        float atten = (win * win) / (1.0 + distSq);

        if (light.SpotParams.y > 0.5)
        {
            float spotCos = dot(-lightDir, light.SpotDirAndType.xyz);
            float outerCos = light.SpotDirAndType.w;
            float innerCos = light.SpotParams.x;
            float spotFactor = saturate((spotCos - outerCos) / max(innerCos - outerCos, 1e-4));
            atten *= spotFactor * spotFactor;
            if (atten <= 1e-6)
                continue;
        }

        float phase = PhaseCornetteShanks(dot(rayDir, lightDir), anisotropy);
        total += max(light.ColorAndShadow.xyz, 0.0.xxx) * (atten * phase * shadow);
    }
    return total;
}

[numthreads(8, 8, 1)]
void HdrpVolumetricFog(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= (uint2)GridSize.xy))
        return;

    float2 ndc = (id.xy + 0.5) / GridSize.xy * float2(2.0, -2.0) + float2(-1.0, 1.0);
    bool reversedZ = CountsAndFlags.z > 0.5;
    float nearDepth = reversedZ ? 1.0 : 0.0;
    float farDepth = reversedZ ? 0.0001 : 0.9999;
    float3 origin = ScreenAndOrtho.w > 0.5 ? Unproject(ndc, nearDepth) : CameraPosAndNear.xyz;
    float3 dir = normalize(Unproject(ndc, farDepth) - origin);

    float expScale = LightColorAndExposure.w < 0.0
        ? ExposureTexture.Load(int3(0, 0, 0)).x
        : LightColorAndExposure.w;
    if (!isfinite(expScale) || expScale < 0.0)
        expScale = 1.0;

    float3 ambientBase = max(AmbientColor.xyz, 0.0.xxx) * max(Scattering.z, 0.0);
    float baseExt = max(Medium.x, 0.0);
    float invScaleH = max(Medium.z, 1e-6);
    float maxFogDist = max(AlbedoAndMaxDistance.w, 0.0);
    float histWeight = (CountsAndFlags.w > 0.5) ? saturate(AmbientColor.w) : 0.0;

    float3 radiance = 0.0.xxx;
    float visibility = 1.0;
    float start = CameraPosAndNear.w;
    float expRatio = LightColorAndExposure.w < 0.0
        ? ExposureTexture.Load(int3(0, 0, 0)).z
        : PrevCamForward.w;
    if (!isfinite(expRatio) || expRatio <= 0.0)
        expRatio = 1.0;
    const float maxHalf = 65504.0;

    [loop]
    for (uint z = 0; z < (uint)GridSize.z; ++z)
    {
        float sliceEnd = SliceDistance((z + 1) * GridSize.w, CameraPosAndNear.w, Medium.w, Scattering.y);
        float midDist = 0.5 * (start + sliceEnd);
        float stepLen = max(sliceEnd - start, 0.0);
        float3 pStart = origin + dir * start;
        float3 p = origin + dir * midDist;

        float h = p.y - Medium.y;
        float ext = baseExt * exp(-max(h, 0.0) * invScaleH);
        float3 albedo = max(AlbedoAndMaxDistance.xyz, 0.0.xxx);
        float aniso = Scattering.x;

        if (ScreenExtra.w > 0.5)
        {
            float4 density = LocalDensity.Load(int4(id.xy, z, 0));
            ext = density.a;
            albedo = ext > 0.0 ? density.rgb / ext : 0.0.xxx;
        }
        else
            EvaluateLocalFogVolumes(p, midDist, ext, albedo, aniso);

        if (maxFogDist > 0.0 && midDist > maxFogDist)
            ext = 0.0;

        float dirPhase = PhaseCornetteShanksUnitMean(dot(dir, LightDirAndShadow.xyz), aniso);
        float sunlight = ComputeSunTransmittance(p, baseExt, Medium.y, invScaleH, LightDirAndShadow.y);
        if (Scattering.w > 0.0 && sunlight > 0.0)
            sunlight *= ShadowVisibility(p, reversedZ);

        float3 directScatter = max(LightColorAndExposure.xyz, 0.0.xxx) * (dirPhase * sunlight);
        float3 localScatter = EvaluateLocalLights(p, dir, aniso);
        float3 scatter = (ambientBase + directScatter + localScatter) * albedo * expScale;

        float currHalfTr = saturate(exp(-0.5 * ext * stepLen));
        float3 rawHalfEmit = (1.0 - currHalfTr) * scatter;
        float3 currHalfEmit = float3(
            isfinite(rawHalfEmit.x) ? clamp(rawHalfEmit.x, 0.0, maxHalf) : 0.0,
            isfinite(rawHalfEmit.y) ? clamp(rawHalfEmit.y, 0.0, maxHalf) : 0.0,
            isfinite(rawHalfEmit.z) ? clamp(rawHalfEmit.z, 0.0, maxHalf) : 0.0);

        float3 blendedHalfEmit = currHalfEmit;
        float blendedHalfTr = currHalfTr;

        if (histWeight > 0.0)
        {
            float4 prevClipMid = mul(float4(p, 1.0), PrevViewProj);
            if (isfinite(prevClipMid.w) && prevClipMid.w > 1e-6)
            {
                float2 prevUvMid = prevClipMid.xy / prevClipMid.w * float2(0.5, -0.5) + 0.5;
                float prevDistMid = ScreenAndOrtho.w > 0.5
                    ? dot(p - PrevCameraPosAndFar.xyz, PrevCamForward.xyz)
                    : length(p - PrevCameraPosAndFar.xyz);
                if (all(prevUvMid >= 0.0) && all(prevUvMid <= 1.0)
                    && prevDistMid >= PrevMediumAndDistrib.x && prevDistMid <= PrevMediumAndDistrib.y)
                {
                    float prevTMid = InverseSliceDistance(prevDistMid, PrevMediumAndDistrib.x, PrevMediumAndDistrib.y, PrevMediumAndDistrib.z);
                    float4 histMid = PrevFroxelHistory.SampleLevel(LinearClamp, float3(prevUvMid, prevTMid), 0.0);
                    bool histMidValid = all(isfinite(histMid))
                        && all(histMid.rgb >= 0.0) && all(histMid.rgb <= maxHalf)
                        && histMid.a >= 0.0 && histMid.a <= 1.0;

                    float4 histStart = float4(0.0, 0.0, 0.0, 1.0);
                    bool histStartValid = false;
                    float prevDistStart = ScreenAndOrtho.w > 0.5
                        ? dot(pStart - PrevCameraPosAndFar.xyz, PrevCamForward.xyz)
                        : length(pStart - PrevCameraPosAndFar.xyz);
                    if (z == 0u && prevDistStart <= PrevMediumAndDistrib.x + 1e-4)
                    {
                        histStartValid = true;
                    }
                    else
                    {
                        float4 prevClipStart = mul(float4(pStart, 1.0), PrevViewProj);
                        if (isfinite(prevClipStart.w) && prevClipStart.w > 1e-6)
                        {
                            float2 prevUvStart = prevClipStart.xy / prevClipStart.w * float2(0.5, -0.5) + 0.5;
                            if (all(prevUvStart >= 0.0) && all(prevUvStart <= 1.0)
                                && prevDistStart >= PrevMediumAndDistrib.x && prevDistStart <= PrevMediumAndDistrib.y)
                            {
                                float prevTStart = InverseSliceDistance(prevDistStart, PrevMediumAndDistrib.x, PrevMediumAndDistrib.y, PrevMediumAndDistrib.z);
                                histStart = PrevFroxelHistory.SampleLevel(LinearClamp, float3(prevUvStart, prevTStart), 0.0);
                                histStartValid = all(isfinite(histStart))
                                    && all(histStart.rgb >= 0.0) && all(histStart.rgb <= maxHalf)
                                    && histStart.a >= 0.0 && histStart.a <= 1.0;
                            }
                        }
                    }

                    if (histMidValid && histStartValid && histStart.a > 1e-4)
                    {
                        float histHalfTr = saturate(histMid.a / histStart.a);
                        float3 histDelta = max(histMid.rgb - histStart.rgb, 0.0.xxx) * expRatio;
                        float3 histHalfEmit = clamp(histDelta / histStart.a, 0.0.xxx, maxHalf.xxx);
                        float radErr = length(histHalfEmit - currHalfEmit);
                        float radScale = length(histHalfEmit) + length(currHalfEmit);
                        float radAgree = (radScale > 0.0) ? saturate(1.0 - radErr / radScale) : 1.0;
                        float trAgree = saturate(1.0 - abs(histHalfTr - currHalfTr));
                        float effWeight = histWeight * radAgree * trAgree;
                        blendedHalfEmit = clamp(lerp(currHalfEmit, histHalfEmit, effWeight), 0.0.xxx, maxHalf.xxx);
                        blendedHalfTr = saturate(lerp(currHalfTr, histHalfTr, effWeight));
                    }
                }
            }
        }

        float3 midRadiance = clamp(radiance + visibility * blendedHalfEmit, 0.0.xxx, maxHalf.xxx);
        float midVis = saturate(visibility * blendedHalfTr);
        Fog[uint3(id.xy, z)] = float4(midRadiance, midVis);

        radiance = clamp(midRadiance + midVis * blendedHalfEmit, 0.0.xxx, maxHalf.xxx);
        visibility = saturate(midVis * blendedHalfTr);
        start = sliceEnd;
    }
}
