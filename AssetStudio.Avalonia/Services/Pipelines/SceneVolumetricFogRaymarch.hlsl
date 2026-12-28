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
    float4 Scattering;             // x = anisotropy, y = sliceUniformity, z = globalLightProbeDimmer, w = hasShadow
    float4 AlbedoAndMaxDistance;   // xyz = albedoLinear, w = maxFogDistance
    float4 LightDirAndShadow;      // xyz = lightDirToLight, w = shadowStrength
    float4 LightColorAndExposure;  // xyz = lightColorLinear, w = exposureScale
    float4 AmbientColor;           // xyz = ambientLinear, w = historyBlendWeight
    float4 GridSize;               // x = W, y = H, z = D, w = 1/D
    float4 ScreenAndOrtho;         // x = screenW, y = screenH, z = 1/screenW, w = isOrtho
    float4 CountsAndFlags;         // x = localLightCount, y = localVolumeCount, z = reversedZ, w = hasHistory
    float4 PrevCameraPosAndFar;    // xyz = prevEye, w = cameraFar
    float4 PrevMediumAndDistrib;   // x = prevNear, y = prevDepthExtent, z = prevSliceUniformity, w = transparentMode
    float4 ScreenExtra;            // x = 1/screenH, y = hasShadowMap, z = raymarchSteps, w = 0
    float4 PrevCamForward;         // xyz = prevCameraForward, w = 0
};

Texture2D<float4> SceneColor : register(t0);
Texture2D<float> SceneDepth : register(t1);
StructuredBuffer<VolumetricLightGpu> LocalLights : register(t2);
StructuredBuffer<VolumetricVolumeGpu> LocalVolumes : register(t3);
Texture2D<float> ShadowMap : register(t4);
SamplerState LinearClamp : register(s0);
SamplerState PointClamp : register(s1);

static const float INV_FOUR_PI = 0.07957747154594767;

float3 SanitizeHdr(float3 c)
{
    return float3(
        isfinite(c.x) ? max(c.x, 0.0) : 0.0,
        isfinite(c.y) ? max(c.y, 0.0) : 0.0,
        isfinite(c.z) ? max(c.z, 0.0) : 0.0);
}

bool IsSkyDepth(float d, bool reversedZ)
{
    if (!isfinite(d)) return true;
    return reversedZ ? (d <= 0.0) : (d >= 1.0);
}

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
    return exp(-extinction * verticalColumn * airmass) * twilight;
}

float SampleDirectionalShadow(float3 worldPos, bool reversedZ)
{
    if (Scattering.w <= 0.0 || ScreenExtra.y <= 0.5)
        return 1.0;

    float4 sc = mul(float4(worldPos, 1.0), ShadowMatrix);
    if (!isfinite(sc.w) || abs(sc.w) < 1e-6)
        return 1.0;
    float3 proj = sc.xyz / sc.w;
    if (any(proj.xy < 0.0) || any(proj.xy > 1.0) || proj.z < 0.0 || proj.z > 1.0)
        return 1.0;

    float mapDepth = ShadowMap.SampleLevel(PointClamp, proj.xy, 0.0);
    bool occluded = reversedZ ? (proj.z + 0.0005 < mapDepth) : (proj.z - 0.0005 > mapDepth);
    return occluded ? (1.0 - saturate(LightDirAndShadow.w)) : 1.0;
}

float3 WorldFromUvDepth(float2 uv, float depth)
{
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 world = mul(float4(ndc, depth, 1.0), InvViewProj);
    float invW = abs(world.w) > 1e-7 ? rcp(world.w) : 0.0;
    return world.xyz * invW;
}

float SliceDistance(float t, float nearD, float farD, float uniformity)
{
    float safeNear = max(nearD, 1e-4);
    float safeFar = max(farD, safeNear + 1e-3);
    float expD = safeNear * exp2(log2(safeFar / safeNear) * t);
    float linD = lerp(safeNear, safeFar, t);
    return lerp(expD, linD, saturate(uniformity));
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
        float3 axisW = min(wPos, wNeg);
        float boxFade = axisW.x * axisW.y * axisW.z;
        if (vol.PositiveFadeAndInvert.w > 0.5)
            boxFade = 1.0 - boxFade;

        float fadeStart = vol.DistanceFadeAndFlags.x;
        float fadeEnd = vol.DistanceFadeAndFlags.y;
        float distFade = (fadeEnd > fadeStart)
            ? (1.0 - smoothstep(fadeStart, fadeEnd, camDist))
            : 1.0;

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

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    uint sw, sh;
    SceneDepth.GetDimensions(sw, sh);
    int2 maxCoord = max(int2((int)sw - 1, (int)sh - 1), int2(0, 0));
    int2 pixel = clamp((int2)(uv * ScreenAndOrtho.xy), int2(0, 0), maxCoord);
    float2 centerUv = (pixel + 0.5) * float2(ScreenAndOrtho.z, ScreenExtra.x > 0.0 ? ScreenExtra.x : rcp(max(ScreenAndOrtho.y, 1.0)));

    float4 scene = SceneColor.Load(int3(pixel, 0));
    scene.rgb = SanitizeHdr(scene.rgb);

    bool reversedZ = CountsAndFlags.z > 0.5;
    float depth = SceneDepth.Load(int3(pixel, 0));
    float nearDepth = reversedZ ? 1.0 : 0.0;
    float farDepth = reversedZ ? 0.0001 : 0.9999;
    float3 origin = ScreenAndOrtho.w > 0.5
        ? WorldFromUvDepth(centerUv, nearDepth)
        : CameraPosAndNear.xyz;
    float3 farPoint = WorldFromUvDepth(centerUv, farDepth);
    float3 dir = normalize(farPoint - origin);

    float maxDist = IsSkyDepth(depth, reversedZ)
        ? Medium.w
        : min(length(WorldFromUvDepth(centerUv, depth) - origin), Medium.w);
    float maxFogDist = max(AlbedoAndMaxDistance.w, 0.0);
    if (maxFogDist > 0.0)
        maxDist = min(maxDist, maxFogDist);

    if (!isfinite(maxDist) || maxDist <= CameraPosAndNear.w)
        return scene;

    int steps = (int)(ScreenExtra.z > 0.5 ? ScreenExtra.z : max(GridSize.z, 1.0));
    float invSteps = rcp(max((float)steps, 1.0));
    float baseExt = max(Medium.x, 0.0);
    float invScaleH = max(Medium.z, 1e-6);
    float expScale = isfinite(LightColorAndExposure.w) && LightColorAndExposure.w >= 0.0 ? LightColorAndExposure.w : 1.0;
    float3 ambientBase = max(AmbientColor.xyz, 0.0.xxx) * max(Scattering.z, 0.0);

    float3 radiance = 0.0.xxx;
    float visibility = 1.0;
    float start = CameraPosAndNear.w;

    [loop]
    for (int i = 0; i < steps; ++i)
    {
        float sliceEnd = min(SliceDistance((i + 1) * invSteps, CameraPosAndNear.w, maxDist, Scattering.y), maxDist);
        if (sliceEnd <= start)
            break;

        float midDist = 0.5 * (start + sliceEnd);
        float stepLen = sliceEnd - start;
        float3 p = origin + dir * midDist;

        float h = p.y - Medium.y;
        float ext = baseExt * exp(-max(h, 0.0) * invScaleH);
        float3 albedo = max(AlbedoAndMaxDistance.xyz, 0.0.xxx);
        float aniso = Scattering.x;

        EvaluateLocalFogVolumes(p, midDist, ext, albedo, aniso);

        float dirPhase = PhaseCornetteShanksUnitMean(dot(dir, LightDirAndShadow.xyz), aniso);
        float sunlight = ComputeSunTransmittance(p, baseExt, Medium.y, invScaleH, LightDirAndShadow.y);
        if (sunlight > 0.0)
            sunlight *= SampleDirectionalShadow(p, reversedZ);

        float3 directScatter = max(LightColorAndExposure.xyz, 0.0.xxx) * (dirPhase * sunlight);
        float3 localScatter = EvaluateLocalLights(p, dir, aniso);
        float3 scatter = (ambientBase + directScatter + localScatter) * albedo * expScale;

        float stepT = exp(-ext * stepLen);
        radiance += visibility * (1.0 - stepT) * scatter;
        visibility *= stepT;
        start = sliceEnd;
    }

    // Scene target already contains composited opaques and transparents; apply atmospheric transmittance and in-scattering uniformly.
    return float4(max(scene.rgb * visibility + radiance, 0.0.xxx), scene.a);
}
