cbuffer SceneRefractionCb : register(b0)
{
    row_major float4x4 View;
    row_major float4x4 Projection;
    row_major float4x4 InvViewProj;
    float4 CameraPosAndOrtho;
    float4 ScreenSize;          // w, h, 1/w, 1/h
    float4 DepthAndMipFlags;    // x = reversedZ, y = colorMipCount, z = near, w = far
    float4 SkyAndEdge;          // x = hasSky, y = maxSkyMip, z = skyExposure, w = edgeFadeDist
};

Texture2D<float4> SceneColor : register(t0);
Texture2D<float> SceneDepth : register(t1);
Texture2D<float4> SurfaceNormalRoughness : register(t2);
Texture2D<float4> RefractionParamsTex : register(t3);   // x = ior, y = thickness, z = dispersion, w = activeMask
Texture2D<float4> RefractionTintTex : register(t4);     // xyz = absorption tint, w = metallic
TextureCube<float4> SkyCube : register(t5);
Texture2D<float> SurfaceDepth : register(t6);
SamplerState LinearClamp : register(s0);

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

int2 ClampPixel(int2 p)
{
    uint w, h;
    SceneDepth.GetDimensions(w, h);
    int2 maxCoord = max(int2((int)w - 1, (int)h - 1), int2(0, 0));
    return clamp(p, int2(0, 0), maxCoord);
}

float3 WorldFromUvDepth(float2 uv, float depth)
{
    float2 ndc = uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 world = mul(float4(ndc, depth, 1.0), InvViewProj);
    float invW = abs(world.w) > 1e-7 ? rcp(world.w) : 0.0;
    return world.xyz * invW;
}

float LinearViewDistance(float2 uv, float depth)
{
    return abs(mul(float4(WorldFromUvDepth(uv, depth), 1.0), View).z);
}

float3 SampleColorPyramid(float2 uv, float roughness, float thickness, float surfaceDist, float maxMip)
{
    float r = saturate(roughness);
    float3 result = 0.0.xxx;
    if (maxMip >= 1.0)
    {
        float r2 = r * r;
        float coneSpread = max(thickness, 0.05) * tan(r * 1.15);
        float screenFootprint = coneSpread * ScreenSize.y / max(surfaceDist + DepthAndMipFlags.z, 0.05);
        float mip = clamp(max(r2 * maxMip, min(log2(max(1.0 + screenFootprint * r, 1.0)), maxMip)), 0.0, maxMip);
        result = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, uv, mip).rgb);
    }
    else
    {
        float3 center = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, uv, 0.0).rgb);
        if (r <= 0.02)
        {
            result = center;
        }
        else
        {
            float2 delta = ScreenSize.zw * (r * r * 5.0);
            float3 accum = center * 0.25;
            accum += SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + delta), 0.0).rgb) * 0.1875;
            accum += SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv - delta), 0.0).rgb) * 0.1875;
            delta.x = -delta.x;
            accum += SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + delta), 0.0).rgb) * 0.1875;
            accum += SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv - delta), 0.0).rgb) * 0.1875;
            result = accum;
        }
    }
    return result;
}

bool ComputeRefractedUv(float3 worldPos, float3 V, float3 N, float ior, float thickness, out float2 outUv, out float3 outDir)
{
    outUv = 0.0;
    outDir = -V;
    bool exiting = dot(N, V) < 0.0;
    float eta = exiting ? ior : rcp(ior);
    if (exiting) N = -N;
    float3 inc = -V;
    float ndi = dot(N, inc);
    float k = 1.0 - eta * eta * max(0.0, 1.0 - ndi * ndi);
    if (k < 0.0)
        return false;

    float3 refrDir = eta * inc - (eta * ndi + sqrt(max(k, 0.0))) * N;
    float rLenSq = dot(refrDir, refrDir);
    if (!isfinite(rLenSq) || rLenSq <= 1e-6)
        return false;

    refrDir *= rsqrt(max(rLenSq, 1e-6));
    outDir = refrDir;
    float3 exitPos = worldPos + refrDir * max(thickness, 0.0);
    float4 exitView = mul(float4(exitPos, 1.0), View);
    float4 exitClip = mul(exitView, Projection);
    if (!isfinite(exitClip.w) || exitClip.w <= 1e-6)
        return false;

    float2 ndc = exitClip.xy / max(exitClip.w, 1e-6);
    float2 uv = ndc * float2(0.5, -0.5) + 0.5;
    if (!isfinite(uv.x) || !isfinite(uv.y))
        return false;

    outUv = uv;
    return true;
}

float SampleChannelRefracted(
    float2 baseUv,
    float surfaceDist,
    float3 worldPos,
    float3 V,
    float3 N,
    float ior,
    float thickness,
    float roughness,
    float maxMip,
    float edgeFadeDist,
    bool reversedZ,
    int channel,
    out float validWeight)
{
    validWeight = 0.0;
    float value = 0.0;
    float2 refrUv;
    float3 refrDir;
    if (ComputeRefractedUv(worldPos, V, N, ior, thickness, refrUv, refrDir) && all(refrUv >= 0.0) && all(refrUv <= 1.0))
    {
        int2 samplePixel = ClampPixel((int2)(refrUv * ScreenSize.xy));
        float sampleDepth = SceneDepth.Load(int3(samplePixel, 0));
        if (IsValidSceneDepth(sampleDepth, reversedZ))
        {
            // Reject pixels closer to the camera than the refractive surface to prevent foreground bleeding.
            float sampleDist = LinearViewDistance((samplePixel + 0.5) * ScreenSize.zw, sampleDepth);
            if (sampleDist + 1e-3 >= surfaceDist)
            {
                float edge = 1.0;
                if (edgeFadeDist > 0.0)
                {
                    float2 eXY = smoothstep(0.0, edgeFadeDist, 1.0 - abs(refrUv * 2.0 - 1.0));
                    edge = eXY.x * eXY.y;
                }
                float3 col = SampleColorPyramid(refrUv, roughness, thickness, surfaceDist, maxMip);
                validWeight = saturate(edge);
                value = channel == 0 ? col.r : (channel == 1 ? col.g : col.b);
            }
        }
        else if (SkyAndEdge.x > 0.5)
        {
            float skyMip = clamp(roughness * max(SkyAndEdge.y, 0.0), 0.0, max(SkyAndEdge.y, 0.0));
            float3 skyCol = SanitizeHdr(SkyCube.SampleLevel(LinearClamp, refrDir, skyMip).rgb) * max(SkyAndEdge.z, 0.0);
            validWeight = 1.0;
            value = channel == 0 ? skyCol.r : (channel == 1 ? skyCol.g : skyCol.b);
        }
    }
    return value;
}

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    int2 pixel = ClampPixel((int2)(uv * ScreenSize.xy));
    float2 centerUv = (pixel + 0.5) * ScreenSize.zw;
    float4 baseScene = SceneColor.Load(int3(pixel, 0));
    baseScene.rgb = SanitizeHdr(baseScene.rgb);

    bool reversedZ = DepthAndMipFlags.x > 0.5;
    float depth = SurfaceDepth.Load(int3(pixel, 0));
    if (!IsValidSceneDepth(depth, reversedZ))
        return baseScene;

    float4 optics = RefractionParamsTex.Load(int3(pixel, 0));
    if (!all(isfinite(optics)) || optics.w <= 0.0 || optics.x < 1.0)
        return baseScene;
    float4 tintMetallic = RefractionTintTex.Load(int3(pixel, 0));
    float maskWeight = saturate(optics.w) * (1.0 - saturate(tintMetallic.a));
    if (maskWeight <= 0.0)
        return baseScene;
    float ior = optics.x;
    float thickness = max(optics.y, 0.0);
    float dispersion = max(optics.z, 0.0);
    float3 absorptionTint = SanitizeHdr(tintMetallic.rgb);
    float4 nr = SurfaceNormalRoughness.Load(int3(pixel, 0));
    float lenSq = dot(nr.xyz, nr.xyz);
    if (!isfinite(lenSq) || lenSq <= 0.0 || !isfinite(nr.a) || nr.a < 0.0)
        return baseScene;
    float3 N = nr.xyz * rsqrt(lenSq);
    float roughness = saturate(1.0 - nr.a);

    float3 worldPos = WorldFromUvDepth(centerUv, depth);
    float surfaceDist = abs(mul(float4(worldPos, 1.0), View).z);
    float3 V = CameraPosAndOrtho.w > 0.5
        ? normalize(WorldFromUvDepth(centerUv, reversedZ ? 1.0 : 0.0) - WorldFromUvDepth(centerUv, reversedZ ? 0.0 : 1.0))
        : normalize(CameraPosAndOrtho.xyz - worldPos);

    float maxMip = max(DepthAndMipFlags.y - 1.0, 0.0);
    float edgeFadeDist = max(SkyAndEdge.w, 0.0);

    // Beer-Lambert optical thickness absorption from the linear transmission tint.
    float3 safeTint = clamp(absorptionTint, 1e-5.xxx, 1.0.xxx);
    float3 extinctionCoeff = -log(safeTint);
    float3 transmittance = exp(-extinctionCoeff * thickness);

    float3 result = baseScene.rgb;
    if (dispersion > 1e-5)
    {
        float dispOffset = dispersion * 0.05;
        float wR, wG, wB;
        float cR = SampleChannelRefracted(centerUv, surfaceDist, worldPos, V, N, max(1.001, ior - dispOffset), thickness, roughness, maxMip, edgeFadeDist, reversedZ, 0, wR);
        float cG = SampleChannelRefracted(centerUv, surfaceDist, worldPos, V, N, ior, thickness, roughness, maxMip, edgeFadeDist, reversedZ, 1, wG);
        float cB = SampleChannelRefracted(centerUv, surfaceDist, worldPos, V, N, max(1.001, ior + dispOffset), thickness, roughness, maxMip, edgeFadeDist, reversedZ, 2, wB);
        float3 absRgb = float3(cR, cG, cB) * transmittance;
        result.r = lerp(baseScene.r, absRgb.r, maskWeight * wR);
        result.g = lerp(baseScene.g, absRgb.g, maskWeight * wG);
        result.b = lerp(baseScene.b, absRgb.b, maskWeight * wB);
    }
    else
    {
        float2 refrUv;
        float3 refrDir;
        float combinedWeight = 0.0;
        float3 refractedColor = baseScene.rgb;
        if (ComputeRefractedUv(worldPos, V, N, ior, thickness, refrUv, refrDir) && all(refrUv >= 0.0) && all(refrUv <= 1.0))
        {
            int2 samplePixel = ClampPixel((int2)(refrUv * ScreenSize.xy));
            float sampleDepth = SceneDepth.Load(int3(samplePixel, 0));
            if (IsValidSceneDepth(sampleDepth, reversedZ))
            {
                float sampleDist = LinearViewDistance((samplePixel + 0.5) * ScreenSize.zw, sampleDepth);
                if (sampleDist + 1e-3 >= surfaceDist)
                {
                    float edge = 1.0;
                    if (edgeFadeDist > 0.0)
                    {
                        float2 eXY = smoothstep(0.0, edgeFadeDist, 1.0 - abs(refrUv * 2.0 - 1.0));
                        edge = eXY.x * eXY.y;
                    }
                    refractedColor = SampleColorPyramid(refrUv, roughness, thickness, surfaceDist, maxMip);
                    combinedWeight = saturate(edge);
                }
            }
            else if (SkyAndEdge.x > 0.5)
            {
                float skyMip = clamp(roughness * max(SkyAndEdge.y, 0.0), 0.0, max(SkyAndEdge.y, 0.0));
                refractedColor = SanitizeHdr(SkyCube.SampleLevel(LinearClamp, refrDir, skyMip).rgb) * max(SkyAndEdge.z, 0.0);
                combinedWeight = 1.0;
            }
        }
        float3 absorbed = refractedColor * transmittance;
        result = lerp(baseScene.rgb, absorbed, maskWeight * combinedWeight);
    }

    return float4(max(result, 0.0), baseScene.a);
}
