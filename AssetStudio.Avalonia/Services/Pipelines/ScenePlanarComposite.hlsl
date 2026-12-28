cbuffer PlanarCompositeCb : register(b0)
{
    row_major float4x4 InvViewProj;
    row_major float4x4 PlanarReflViewProj;
    float4 OriginAndThickness;
    float4 NormalAndIntensity;
    float4 RightAndExtentX;
    float4 ForwardAndExtentZ;
    float4 CameraAndBlend;
    float4 ScreenSize;
    float4 ExtraParams;       // x = reversedZ, y = hasMips, z = maxMip, w = fallbackSmoothness
    float4 SurfaceFlags;      // x = gbufferLayout (0=none, 1=HDRP, 2=Generic), y = hasAlbedoOrG0, z = probeWeight, w = edgeFadeDist
    float4 HdrpParams;        // x = hdrpGen, y = hasSpecularOrG2, z = 0, w = 0
};

Texture2D<float4> SceneColor : register(t0);
Texture2D<float> SceneDepth : register(t1);
Texture2D<float4> PlanarColor : register(t2);
Texture2D<float4> NormalRoughness : register(t3);
Texture2D<float4> AlbedoOrG0 : register(t4);
Texture2D<float4> SpecularOrG2 : register(t5);
SamplerState LinearClamp : register(s0);
SamplerState PointClamp : register(s1);

float3 SanitizeHdr(float3 c)
{
    return float3(
        isfinite(c.x) ? max(c.x, 0.0) : 0.0,
        isfinite(c.y) ? max(c.y, 0.0) : 0.0,
        isfinite(c.z) ? max(c.z, 0.0) : 0.0);
}

bool IsValidSceneDepth(float d, bool reversedZ)
{
    if (!isfinite(d)) return false;
    return reversedZ ? (d > 0.0 && d <= 1.0) : (d >= 0.0 && d < 1.0);
}

float3 WorldFromUvDepth(float2 uv, float depth)
{
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 world = mul(float4(ndc, depth, 1.0), InvViewProj);
    float invW = abs(world.w) > 1e-7 ? rcp(world.w) : 0.0;
    return world.xyz * invW;
}

float3 FastSRGBToLinear(float3 c)
{
    return c * (c * (c * 0.305306011 + 0.682171111) + 0.012522878);
}

void UnpackFloatInt8bit(float val, float maxi, out float f, out uint i)
{
    float t1 = ((256.0 / maxi) - 1.0) / 255.0;
    float t2 = (256.0 / maxi) / 255.0;
    uint idx = (uint)max(0.0, floor(val / t2 + (1.0 / 255.0)));
    i = min(idx, (uint)(maxi - 1.0));
    f = saturate((val - t2 * (float)i) / t1);
}

float3 DecodeHdrpF0(float4 gbuffer0, float4 gbuffer2, uint hdrpGen)
{
    uint materialFeatureId = 0u;
    bool coloredTransmission = false;
    uint packed2a = (uint)clamp(floor(gbuffer2.a * 255.0 + 0.5), 0.0, 255.0);
    if (hdrpGen >= 17u)
    {
        materialFeatureId = packed2a & 7u;
        coloredTransmission = (materialFeatureId == 2u) && ((packed2a & 8u) != 0u);
    }
    else
    {
        float unusedCoat;
        UnpackFloatInt8bit(gbuffer2.a, 8.0, unusedCoat, materialFeatureId);
    }

    float3 f0 = 0.04.xxx;
    if (materialFeatureId == 1u || materialFeatureId == 2u || materialFeatureId == 3u)
    {
        f0 = coloredTransmission ? 0.02777778.xxx : 0.04.xxx;
    }
    else if (materialFeatureId == 4u || materialFeatureId == 5u)
    {
        float metallic;
        uint unusedFlags;
        UnpackFloatInt8bit(gbuffer2.b, 8.0, metallic, unusedFlags);
        f0 = lerp(0.04.xxx, SanitizeHdr(gbuffer0.rgb), saturate(metallic));
    }
    else
    {
        f0 = FastSRGBToLinear(saturate(gbuffer2.rgb));
    }
    return f0;
}

float3 FresnelSchlickRoughness(float ndv, float3 f0, float roughness)
{
    float factor = pow(1.0 - saturate(ndv), 5.0);
    return f0 + (max((1.0 - roughness).xxx, f0) - f0) * factor;
}

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    uint sw, sh;
    SceneDepth.GetDimensions(sw, sh);
    int2 maxCoord = max(int2((int)sw - 1, (int)sh - 1), int2(0, 0));
    int2 pixel = clamp((int2)(uv * ScreenSize.xy), int2(0, 0), maxCoord);
    float2 centerUv = (pixel + 0.5) * ScreenSize.zw;

    float4 scene = SceneColor.Load(int3(pixel, 0));
    scene.rgb = SanitizeHdr(scene.rgb);

    bool reversedZ = ExtraParams.x > 0.5;
    float depth = SceneDepth.Load(int3(pixel, 0));
    if (!IsValidSceneDepth(depth, reversedZ))
        return scene;

    float intensity = max(NormalAndIntensity.w, 0.0);
    float probeWeight = saturate(SurfaceFlags.z);
    if (intensity <= 1e-5 || probeWeight <= 1e-5)
        return scene;

    float3 worldPos = WorldFromUvDepth(centerUv, depth);
    float3 planeOrigin = OriginAndThickness.xyz;
    float planeThickness = max(OriginAndThickness.w, 1e-4);
    float3 planeNormal = normalize(NormalAndIntensity.xyz);
    float3 planeRight = normalize(RightAndExtentX.xyz);
    float3 planeForward = normalize(ForwardAndExtentZ.xyz);

    float3 rel = worldPos - planeOrigin;
    float distPlane = abs(dot(rel, planeNormal));
    if (distPlane > planeThickness)
        return scene;

    float coordX = abs(dot(rel, planeRight));
    float coordZ = abs(dot(rel, planeForward));
    float extX = max(RightAndExtentX.w, 1e-4);
    float extZ = max(ForwardAndExtentZ.w, 1e-4);
    if (coordX > extX || coordZ > extZ)
        return scene;

    float3 camDir = CameraAndBlend.xyz - worldPos;
    float camDistSq = dot(camDir, camDir);
    if (!isfinite(camDistSq) || camDistSq <= 1e-10)
        return scene;
    float3 V = camDir * rsqrt(camDistSq);

    float ndv = dot(planeNormal, V);
    if (ndv <= 0.0)
        return scene;

    float4 reflClip = mul(float4(worldPos, 1.0), PlanarReflViewProj);
    if (!isfinite(reflClip.w) || reflClip.w <= 1e-6)
        return scene;
    float2 reflUv = reflClip.xy / reflClip.w * float2(0.5, -0.5) + 0.5;
    if (any(reflUv < 0.0) || any(reflUv > 1.0))
        return scene;

    float gbufferLayout = SurfaceFlags.x;
    bool isHdrpGBuffer = gbufferLayout > 0.5 && gbufferLayout < 1.5;
    float4 gbuffer2 = (isHdrpGBuffer && HdrpParams.y > 0.5) ? SpecularOrG2.Load(int3(pixel, 0)) : float4(0.0, 0.0, 0.0, 0.0);
    if (isHdrpGBuffer && HdrpParams.y > 0.5 && gbuffer2.r < 0.0)
        return scene;

    float smoothness = saturate(ExtraParams.w);
    if (isHdrpGBuffer)
    {
        float4 nr = NormalRoughness.Load(int3(pixel, 0));
        if (isfinite(nr.a))
            smoothness = saturate(1.0 - saturate(nr.a));
    }
    else if (gbufferLayout >= 1.5)
    {
        float4 nr = NormalRoughness.Load(int3(pixel, 0));
        if (SurfaceFlags.y > 0.5 && nr.a < 0.0)
            return scene;
        if (isfinite(nr.a) && (SurfaceFlags.y > 0.5 || nr.a > 0.0))
            smoothness = saturate(nr.a);
    }
    float roughness = saturate(1.0 - smoothness);

    float3 f0 = 0.04.xxx;
    if (isHdrpGBuffer && HdrpParams.y > 0.5)
    {
        float4 gbuffer0 = SurfaceFlags.y > 0.5 ? AlbedoOrG0.Load(int3(pixel, 0)) : float4(0.0, 0.0, 0.0, 1.0);
        uint hdrpGen = (uint)max(HdrpParams.x, 1.0);
        f0 = DecodeHdrpF0(gbuffer0, gbuffer2, hdrpGen);
    }
    else if (!isHdrpGBuffer && SurfaceFlags.y > 0.5)
    {
        float4 albMet = AlbedoOrG0.Load(int3(pixel, 0));
        float3 baseCol = SanitizeHdr(albMet.rgb);
        float metallic = saturate(albMet.a);
        f0 = lerp(0.04.xxx, baseCol, metallic);
    }
    float3 fresnel = FresnelSchlickRoughness(ndv, f0, roughness);

    float maxMip = ExtraParams.y > 0.5 ? max(ExtraParams.z, 0.0) : 0.0;
    float mip = clamp(roughness * roughness * maxMip, 0.0, maxMip);
    float3 reflColor = SanitizeHdr(PlanarColor.SampleLevel(LinearClamp, reflUv, mip).rgb);

    float blendDist = CameraAndBlend.w;
    float fadeN = blendDist > 0.0 ? (1.0 - smoothstep(max(planeThickness - blendDist, 0.0), planeThickness, distPlane)) : 1.0;
    float fadeX = blendDist > 0.0 ? (1.0 - smoothstep(max(extX - blendDist, 0.0), extX, coordX)) : 1.0;
    float fadeZ = blendDist > 0.0 ? (1.0 - smoothstep(max(extZ - blendDist, 0.0), extZ, coordZ)) : 1.0;

    float screenEdgeFade = 1.0;
    if (SurfaceFlags.w > 0.0)
    {
        float2 eXY = smoothstep(0.0, SurfaceFlags.w, 1.0 - abs(reflUv * 2.0 - 1.0));
        screenEdgeFade = eXY.x * eXY.y;
    }

    float spatialWeight = saturate(fadeN * fadeX * fadeZ * screenEdgeFade * probeWeight);
    float3 weightRgb = saturate(fresnel * intensity) * spatialWeight;
    float3 composed = lerp(scene.rgb, reflColor, weightRgb);
    return float4(max(composed, 0.0), scene.a);
}
