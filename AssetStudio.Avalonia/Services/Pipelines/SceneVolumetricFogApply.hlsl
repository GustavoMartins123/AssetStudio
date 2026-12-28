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
    float4 LightColorAndExposure;  // xyz = lightColorLinear, w = exposureScale (<0 => sample ExposureTexture)
    float4 AmbientColor;           // xyz = ambientLinear, w = historyBlendWeight
    float4 GridSize;               // x = W, y = H, z = D, w = 1/D
    float4 ScreenAndOrtho;         // x = screenW, y = screenH, z = 1/screenW, w = isOrtho
    float4 CountsAndFlags;         // x = localLightCount, y = localVolumeCount, z = reversedZ, w = hasHistory
    float4 PrevCameraPosAndFar;    // xyz = prevEye, w = cameraFar
    float4 PrevMediumAndDistrib;   // x = prevNear, y = prevDepthExtent, z = prevSliceUniformity, w = transparentMode
    float4 ScreenExtra;            // x = 1/screenH, y = hasShadowMap, z = raymarchSteps, w = 0
    float4 PrevCamForward;         // xyz = prevCameraForward, w = 0
    float4 AnalyticFogColorAndMode;// xyz = linear fog color/tint, w = 0 (off), 1 (ConstantColor), 2 (SkyColor)
    float4 AnalyticFogMipAndMaxMip;// x = mipNear, y = mipFar, z = mipMax, w = skyMaxMip
};

Texture2D<float4> SceneColor : register(t0);
Texture2D<float> SceneDepth : register(t1);
Texture3D<float4> FroxelTex : register(t2);
Texture2D<float4> ExposureTexture : register(t3);
TextureCube<float4> SkyCube : register(t4);
SamplerState LinearClamp : register(s0);
SamplerState PointClamp : register(s1);
SamplerState SkySampler : register(s2);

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

float OpticalDepthHeightFog(float ext, float baseH, float invH, float H, float cosZ, float dist)
{
    float absZ = max(abs(cosZ), 0.001);
    float endH = dist * cosZ;
    float minH = min(0.0, endH);
    float h = max(minH - baseH, 0.0);
    float homD = clamp((baseH - minH) / absZ, 0.0, dist);
    float expD = dist - homD;
    float od = ext * (homD + exp(-h * invH) * (1.0 - exp(-expD * absZ * invH)) * (H / absZ));
    return max(od, 0.0);
}

float ResolveExposureScale()
{
    float expScale = LightColorAndExposure.w;
    if (expScale < 0.0)
    {
        float gpuExp = ExposureTexture.Load(int3(0, 0, 0)).x;
        expScale = (isfinite(gpuExp) && gpuExp > 0.0 && gpuExp < 1e6) ? gpuExp : 1.0;
    }
    return (isfinite(expScale) && expScale >= 0.0) ? expScale : 1.0;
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
    float nearDepth = reversedZ ? 1.0 : 0.0;
    float farDepth = reversedZ ? 0.0001 : 0.9999;
    float3 origin = ScreenAndOrtho.w > 0.5
        ? WorldFromUvDepth(centerUv, nearDepth)
        : CameraPosAndNear.xyz;
    float3 rayDir = normalize(WorldFromUvDepth(centerUv, farDepth) - origin);

    float depth = SceneDepth.Load(int3(pixel, 0));
    bool isSky = IsSkyDepth(depth, reversedZ);
    bool hasAnalyticFarFog = AnalyticFogColorAndMode.w > 0.5;
    float maxFogDist = max(AlbedoAndMaxDistance.w, 0.0);

    float dist;
    if (isSky)
    {
        dist = hasAnalyticFarFog
            ? (maxFogDist > 0.0 ? maxFogDist : max(Medium.w, 5000.0))
            : Medium.w;
    }
    else
    {
        float3 worldPos = WorldFromUvDepth(centerUv, depth);
        float3 toFrag = worldPos - origin;
        dist = length(toFrag);
        if (dist > 1e-5)
            rayDir = toFrag * rcp(dist);
    }

    if (maxFogDist > 0.0)
        dist = min(dist, maxFogDist);

    if (!isfinite(dist) || dist <= CameraPosAndNear.w)
        return scene;

    // Integrate analytic HDRP height fog beyond the volumetric frustum depth extent, matching HDRP EvaluateAtmosphericScattering.
    if (hasAnalyticFarFog && dist > Medium.w && Medium.x > 0.0)
    {
        float farStart = max(Medium.w, CameraPosAndNear.w);
        float farLen = dist - farStart;
        if (farLen > 1e-5)
        {
            float startY = origin.y + rayDir.y * farStart;
            float invH = max(Medium.z, 1e-6);
            float scaleH = rcp(invH);
            float od = OpticalDepthHeightFog(Medium.x, Medium.y - startY, invH, scaleH, rayDir.y, farLen);
            float farTr = exp(-od);
            float3 farCol = max(AnalyticFogColorAndMode.rgb, 0.0.xxx);
            if (AnalyticFogColorAndMode.w > 1.5)
            {
                float t = saturate((dist - AnalyticFogMipAndMaxMip.x) / max(AnalyticFogMipAndMaxMip.y - AnalyticFogMipAndMaxMip.x, 1e-5));
                float mip = (1.0 - AnalyticFogMipAndMaxMip.z * t) * AnalyticFogMipAndMaxMip.w;
                farCol *= max(SkyCube.SampleLevel(SkySampler, rayDir, mip).rgb, 0.0.xxx);
            }
            farCol = SanitizeHdr(farCol) * ResolveExposureScale();
            scene.rgb = scene.rgb * farTr + farCol * (1.0 - farTr);
        }
    }

    float volDist = min(dist, Medium.w);
    float sliceT = InverseSliceDistance(volDist, CameraPosAndNear.w, Medium.w, Scattering.y);
    float4 fog = FroxelTex.SampleLevel(LinearClamp, float3(saturate(centerUv), saturate(sliceT)), 0.0);
    float3 inScatter = SanitizeHdr(fog.rgb);
    float transmittance = isfinite(fog.a) ? saturate(fog.a) : 1.0;

    // Scene target already contains composited opaques and transparents; apply atmospheric transmittance and in-scattering uniformly.
    return float4(max(scene.rgb * transmittance + inScatter, 0.0.xxx), scene.a);
}
