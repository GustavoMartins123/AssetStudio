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

cbuffer LocalFogMask : register(b1)
{
    float4 TilingAndIndex;
    float4 ScrollAndMask;
};

Texture3D<float4> Previous : register(t0);
Texture3D<float4> Mask : register(t1);
StructuredBuffer<VolumetricVolumeGpu> LocalVolumes : register(t3);
SamplerState MaskSampler : register(s0);
RWTexture3D<float4> Density : register(u0);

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

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= (uint2)GridSize.xy))
        return;

    float2 ndc = (id.xy + 0.5) / GridSize.xy * float2(2.0, -2.0) + float2(-1.0, 1.0);
    bool reversedZ = CountsAndFlags.z > 0.5;
    float nearDepth = reversedZ ? 1.0 : 0.0;
    float farDepth = reversedZ ? 0.0001 : 0.9999;
    float3 origin = ScreenAndOrtho.w > 0.5 ? Unproject(ndc, nearDepth) : CameraPosAndNear.xyz;
    float3 dir = normalize(Unproject(ndc, farDepth) - origin);

    int index = (int)TilingAndIndex.w;
    VolumetricVolumeGpu vol = LocalVolumes[index];
    float start = CameraPosAndNear.w;

    [loop]
    for (uint z = 0; z < (uint)GridSize.z; ++z)
    {
        float sliceEnd = SliceDistance((z + 1) * GridSize.w, CameraPosAndNear.w, Medium.w, Scattering.y);
        float camDist = 0.5 * (start + sliceEnd);
        float3 worldPos = origin + dir * camDist;
        start = sliceEnd;

        float globalExt = max(0.0, Medium.x) * exp(-max(worldPos.y - Medium.y, 0.0) * max(Medium.z, 1e-6));
        float4 medium = index == 0 ? float4(AlbedoAndMaxDistance.rgb, 1.0) * globalExt
                                   : Previous.Load(int4(id.xy, z, 0));

        float4 wp = float4(worldPos, 1.0);
        float3 localPos = float3(dot(vol.Row0, wp), dot(vol.Row1, wp), dot(vol.Row2, wp));
        float3 halfExt = max(vol.HalfExtentsAndExtinction.xyz, 1e-4.xxx);
        float3 nPos = localPos / halfExt;
        if (any(abs(nPos) > 1.0))
        {
            Density[uint3(id.xy, z)] = medium;
            continue;
        }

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

        float4 mask = 1.0.xxxx;
        if (ScrollAndMask.w > 0.5)
            mask = Mask.SampleLevel(MaskSampler, frac(uPos * TilingAndIndex.xyz + ScrollAndMask.xyz), 0);

        float fade = saturate(boxFade * distFade);
        float extinction = vol.HalfExtentsAndExtinction.w * mask.a;
        float3 albedo = vol.AlbedoAndAnisotropy.rgb * mask.rgb;
        int mode = (int)vol.DistanceFadeAndFlags.w;
        if (mode == 2)
            medium *= lerp(1.0.xxxx, float4(saturate(albedo * extinction), extinction), fade);
        else
        {
            extinction *= fade;
            float4 local = float4(saturate(albedo * extinction), extinction);
            if (mode == 0)
                medium = local;
            else if (mode == 1)
                medium += local;
            else if (mode == 3)
                medium = min(medium, local);
            else if (mode == 4)
                medium = max(medium, local);
        }
        Density[uint3(id.xy, z)] = max(medium, 0.0.xxxx);
    }
}
