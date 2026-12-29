cbuffer SceneSsrCb : register(b0)
{
    row_major float4x4 InvViewProj;
    row_major float4x4 ViewProj;
    row_major float4x4 PrevViewProj;
    float4 CameraPosAndOrtho;
    float4 ScreenSize;
    float4 TraceParams;       // x = maxRaySteps, y = objectThickness, z = minSmoothness, w = smoothnessFadeStart
    float4 LimitParams;       // x = screenFadeDist, y = maxRayDist, z = temporalWeight, w = intensity
    float4 SkyAndDefault;     // xyz = skyAmbientFallback, w = defaultSmoothness
    float4 Flags;             // x = reversedZ, y = hasNormalRoughness, z = hasSkyCube, w = colorMipCount
    float4 EnvParams;         // x = maxSkyMip, y = exposureScale, z = reflectSky, w = hasHistory
    float4 ClipPlanes;        // x = near, y = far, z = gbufferLayout (0=none, 1=HDRP, 2=RawSigned, 3=Unorm01), w = hasBakedIbl
    float4 HdrpParams;        // x = hdrpGen, y = hasAlbedoOrG0, z = hasSpecularOrG2, w = 0
};

Texture2D<float4> SceneColor : register(t0);
Texture2D<float> SceneDepth : register(t1);
Texture2D<float4> NormalRoughness : register(t2);
Texture2D<float4> AlbedoOrG0 : register(t3);
TextureCube<float4> SkyCube : register(t4);
Texture2D<float4> PrevHistory : register(t5);
Texture2D<float4> SpecularOrG2 : register(t6);
Texture2D<float> PrevDepth : register(t7);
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

bool IsSkyDepth(float d, bool reversedZ)
{
    if (!isfinite(d)) return true;
    return reversedZ ? (d <= 0.0) : (d >= 1.0);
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

float3 ReconstructDepthNormal(int2 pixel, float centerDepth, bool reversedZ)
{
    float2 uvC = (pixel + 0.5) * ScreenSize.zw;
    float3 pC = WorldFromUvDepth(uvC, centerDepth);

    int2 pR = ClampPixel(pixel + int2(1, 0));
    int2 pL = ClampPixel(pixel - int2(1, 0));
    int2 pD = ClampPixel(pixel + int2(0, 1));
    int2 pU = ClampPixel(pixel - int2(0, 1));

    float dR = SceneDepth.Load(int3(pR, 0));
    float dL = SceneDepth.Load(int3(pL, 0));
    float dD = SceneDepth.Load(int3(pD, 0));
    float dU = SceneDepth.Load(int3(pU, 0));

    float3 dx = 0.0;
    if (IsValidSceneDepth(dR, reversedZ) && (!IsValidSceneDepth(dL, reversedZ) || abs(dR - centerDepth) < abs(dL - centerDepth)))
        dx = WorldFromUvDepth((pR + 0.5) * ScreenSize.zw, dR) - pC;
    else if (IsValidSceneDepth(dL, reversedZ))
        dx = pC - WorldFromUvDepth((pL + 0.5) * ScreenSize.zw, dL);

    float3 dy = 0.0;
    if (IsValidSceneDepth(dD, reversedZ) && (!IsValidSceneDepth(dU, reversedZ) || abs(dD - centerDepth) < abs(dU - centerDepth)))
        dy = WorldFromUvDepth((pD + 0.5) * ScreenSize.zw, dD) - pC;
    else if (IsValidSceneDepth(dU, reversedZ))
        dy = pC - WorldFromUvDepth((pU + 0.5) * ScreenSize.zw, dU);

    float3 n = cross(dx, dy);
    float lenSq = dot(n, n);
    if (!isfinite(lenSq) || lenSq <= 1e-12)
        return float3(0.0, 0.0, 0.0);
    return n * rsqrt(lenSq);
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

float3 DecodeHdrpOctNormal(float3 packed)
{
    uint3 bytes = (uint3)(saturate(packed) * 255.5);
    uint2 code = bytes.xy | (uint2(bytes.z & 15u, bytes.z >> 4u) << 8u);
    float2 oct = code * (2.0 / 4095.0) - 1.0;
    float3 n = float3(oct, 1.0 - abs(oct.x) - abs(oct.y));
    float fold = saturate(-n.z);
    n.xy += float2(n.x >= 0.0 ? -fold : fold, n.y >= 0.0 ? -fold : fold);
    float lenSq = dot(n, n);
    return lenSq > 1e-10 ? n * rsqrt(lenSq) : float3(0.0, 1.0, 0.0);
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

float3 DecodeSceneNormal(float3 encoded, int2 pixel, float depth, bool reversedZ, float layout, float3 viewDir)
{
    if (layout > 0.5 && layout < 1.5)
        return DecodeHdrpOctNormal(encoded);
    if (layout >= 1.5)
    {
        float3 n = layout > 2.5 ? (encoded * 2.0 - 1.0) : encoded;
        float lenSq = dot(n, n);
        if (isfinite(lenSq) && lenSq > 1e-5)
            return n * rsqrt(lenSq);
    }
    float3 depthN = ReconstructDepthNormal(pixel, depth, reversedZ);
    if (dot(depthN, depthN) > 0.5)
        return dot(depthN, viewDir) < 0.0 ? -depthN : depthN;
    return float3(0.0, 1.0, 0.0);
}

float3 FresnelSchlickRoughness(float ndv, float3 f0, float roughness)
{
    float factor = pow(1.0 - saturate(ndv), 5.0);
    return f0 + (max((1.0 - roughness).xxx, f0) - f0) * factor;
}

float3 SampleColorPyramid(float2 uv, float roughness, float hitDistance, float maxMip)
{
    float r = saturate(roughness);
    float3 result = 0.0.xxx;
    if (maxMip >= 1.0)
    {
        float r2 = r * r;
        float coneSpread = hitDistance * tan(r * 1.15);
        float screenFootprint = coneSpread * max(ScreenSize.x, ScreenSize.y) / max(hitDistance + ClipPlanes.x, 0.05);
        float mip = clamp(max(r2 * maxMip, min(log2(max(1.0 + screenFootprint * r, 1.0)), maxMip)), 0.0, maxMip);
        float3 center = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, uv, mip).rgb);
        if (r <= 0.04)
        {
            result = center;
        }
        else
        {
            float2 texel = ScreenSize.zw * exp2(mip) * (0.5 + 0.5 * r);
            float3 s0 = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + float2(texel.x, texel.y)), mip).rgb);
            float3 s1 = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + float2(-texel.x, texel.y)), mip).rgb);
            float3 s2 = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + float2(texel.x, -texel.y)), mip).rgb);
            float3 s3 = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + float2(-texel.x, -texel.y)), mip).rgb);
            result = center * 0.4 + (s0 + s1 + s2 + s3) * 0.15;
        }
    }
    else
    {
        float3 centerSingle = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, uv, 0.0).rgb);
        if (r <= 0.02)
        {
            result = centerSingle;
        }
        else
        {
            float2 delta = ScreenSize.zw * (r * r * 6.0);
            float3 accum = centerSingle * 0.25;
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

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    int2 pixel = ClampPixel((int2)(uv * ScreenSize.xy));
    float2 centerUv = (pixel + 0.5) * ScreenSize.zw;
    float4 scene = SceneColor.Load(int3(pixel, 0));
    scene.rgb = SanitizeHdr(scene.rgb);

    bool reversedZ = Flags.x > 0.5;
    float depth = SceneDepth.Load(int3(pixel, 0));
    if (!IsValidSceneDepth(depth, reversedZ))
        return scene;

    float gbufferLayout = ClipPlanes.z;
    bool isHdrpGBuffer = gbufferLayout > 0.5 && gbufferLayout < 1.5;
    float4 gbuffer2 = (isHdrpGBuffer && HdrpParams.z > 0.5) ? SpecularOrG2.Load(int3(pixel, 0)) : float4(0.0, 0.0, 0.0, 0.0);
    if (isHdrpGBuffer && HdrpParams.z > 0.5 && gbuffer2.r < 0.0)
        return scene;

    float4 nr = Flags.y > 0.5 ? NormalRoughness.Load(int3(pixel, 0)) : float4(0.0, 0.0, 0.0, SkyAndDefault.w);
    float smoothness;
    if (isHdrpGBuffer && Flags.y > 0.5 && isfinite(nr.a))
        smoothness = saturate(1.0 - saturate(nr.a));
    else if (Flags.y > 0.5 && isfinite(nr.a) && HdrpParams.y > 0.5)
        smoothness = saturate(nr.a);
    else if (Flags.y > 0.5 && isfinite(nr.a) && nr.a > 0.0)
        smoothness = saturate(nr.a);
    else
        smoothness = saturate(SkyAndDefault.w);
    if (smoothness < TraceParams.z || smoothness <= 0.0)
        return scene;

    float3 worldPos = WorldFromUvDepth(centerUv, depth);
    float3 V = CameraPosAndOrtho.w > 0.5
        ? normalize(WorldFromUvDepth(centerUv, reversedZ ? 1.0 : 0.0) - WorldFromUvDepth(centerUv, reversedZ ? 0.0 : 1.0))
        : normalize(CameraPosAndOrtho.xyz - worldPos);
    float3 N = DecodeSceneNormal(nr.xyz, pixel, depth, reversedZ, Flags.y > 0.5 ? gbufferLayout : 0.0, V);
    float ndv = dot(N, V);
    if (!isfinite(ndv) || ndv <= 0.0)
        return scene;

    float3 R = reflect(-V, N);
    float roughness = saturate(1.0 - smoothness);
    float3 f0 = 0.04.xxx;
    if (isHdrpGBuffer && HdrpParams.z > 0.5)
    {
        float4 gbuffer0 = HdrpParams.y > 0.5 ? AlbedoOrG0.Load(int3(pixel, 0)) : float4(0.0, 0.0, 0.0, 1.0);
        uint hdrpGen = (uint)max(HdrpParams.x, 1.0);
        f0 = DecodeHdrpF0(gbuffer0, gbuffer2, hdrpGen);
    }
    else if (!isHdrpGBuffer && HdrpParams.y > 0.5)
    {
        float4 albMet = AlbedoOrG0.Load(int3(pixel, 0));
        float3 baseCol = SanitizeHdr(albMet.rgb);
        float metallic = saturate(albMet.a);
        f0 = lerp(0.04.xxx, baseCol, metallic);
    }
    float3 fresnel = FresnelSchlickRoughness(ndv, f0, roughness);

    int maxSteps = (int)max(TraceParams.x, 0.0);
    float maxDist = max(LimitParams.y, 0.0);
    float thickness = max(TraceParams.y, 0.0);
    float stepSize = maxSteps > 0 ? maxDist / max((float)maxSteps, 1.0) : 0.0;

    float3 startPos = worldPos + N * max(0.002 * max(length(CameraPosAndOrtho.xyz - worldPos), 1.0), 0.002);
    bool hit = false;
    bool hitIsSky = false;
    float2 hitUv = centerUv;
    float hitDist = 0.0;
    float backFaceConfidence = 1.0;

    float prevSignedDepth = 0.0;
    float prevT = 0.0;

    [loop]
    for (int i = 1; i <= maxSteps; ++i)
    {
        float t = stepSize * (float)i;
        float3 rayPos = startPos + R * t;
        float4 clip = mul(float4(rayPos, 1.0), ViewProj);
        if (!isfinite(clip.w) || clip.w <= 1e-6)
            break;

        float2 sampleUv = clip.xy / clip.w * float2(0.5, -0.5) + 0.5;
        if (any(sampleUv < 0.0) || any(sampleUv > 1.0))
            break;

        float rayDepthNdc = clip.z / clip.w;
        if (rayDepthNdc < 0.0 || rayDepthNdc > 1.0)
            break;

        int2 samplePixel = ClampPixel((int2)(sampleUv * ScreenSize.xy));
        float sceneDepth = SceneDepth.Load(int3(samplePixel, 0));
        if (IsSkyDepth(sceneDepth, reversedZ))
        {
            if (EnvParams.z > 0.5)
            {
                hit = true;
                hitIsSky = true;
                hitUv = sampleUv;
                hitDist = maxDist;
                backFaceConfidence = 1.0;
            }
            break;
        }

        float3 sceneWorld = WorldFromUvDepth(sampleUv, sceneDepth);
        float rayDepthLin = length(rayPos - CameraPosAndOrtho.xyz);
        float sceneDepthLin = length(sceneWorld - CameraPosAndOrtho.xyz);
        float signedDelta = rayDepthLin - sceneDepthLin;

        float maxPen = prevSignedDepth < 0.0
            ? max(thickness + stepSize, 0.001)
            : max(thickness, 0.001);
        if (signedDelta >= 0.0 && signedDelta <= maxPen)
        {
            // Refine crossing with a short bisection pass for crisp contact reflections.
            float lo = prevT;
            float hi = t;
            float2 bestUv = sampleUv;
            float bestDist = t;
            if (prevSignedDepth < 0.0)
            {
                [unroll]
                for (int b = 0; b < 4; ++b)
                {
                    float mid = 0.5 * (lo + hi);
                    float3 midPos = startPos + R * mid;
                    float4 midClip = mul(float4(midPos, 1.0), ViewProj);
                    if (midClip.w <= 1e-6) break;
                    float2 midUv = saturate(midClip.xy / midClip.w * float2(0.5, -0.5) + 0.5);
                    float midSceneD = SceneDepth.Load(int3(ClampPixel((int2)(midUv * ScreenSize.xy)), 0));
                    if (!IsValidSceneDepth(midSceneD, reversedZ)) break;
                    float3 midSceneW = WorldFromUvDepth(midUv, midSceneD);
                    float midDelta = length(midPos - CameraPosAndOrtho.xyz) - length(midSceneW - CameraPosAndOrtho.xyz);
                    if (midDelta >= 0.0)
                    {
                        hi = mid;
                        bestUv = midUv;
                        bestDist = mid;
                    }
                    else
                    {
                        lo = mid;
                    }
                }
            }

            int2 hitPixel = ClampPixel((int2)(bestUv * ScreenSize.xy));
            float hitSceneD = SceneDepth.Load(int3(hitPixel, 0));
            float3 hitNormal = ReconstructDepthNormal(hitPixel, hitSceneD, reversedZ);
            bool hitNormalValid = true;
            if (dot(hitNormal, hitNormal) > 0.5)
            {
                float2 hitCenterUv = (hitPixel + 0.5) * ScreenSize.zw;
                float3 hitToCam = CameraPosAndOrtho.w > 0.5
                    ? (WorldFromUvDepth(hitCenterUv, reversedZ ? 1.0 : 0.0) - WorldFromUvDepth(hitCenterUv, reversedZ ? 0.0 : 1.0))
                    : (CameraPosAndOrtho.xyz - WorldFromUvDepth(hitCenterUv, hitSceneD));
                if (dot(hitNormal, hitToCam) < 0.0)
                    hitNormal = -hitNormal;
                float facing = dot(hitNormal, -R);
                if (facing < -0.15)
                {
                    hitNormalValid = false;
                }
                else
                {
                    backFaceConfidence = smoothstep(-0.15, 0.1, facing);
                }
            }

            if (hitNormalValid)
            {
                hit = true;
                hitIsSky = false;
                hitUv = bestUv;
                hitDist = bestDist;
                break;
            }
        }

        prevSignedDepth = signedDelta;
        prevT = t;
    }

    float maxMip = max(Flags.w - 1.0, 0.0);
    float smoothFade = TraceParams.w > TraceParams.z ? smoothstep(TraceParams.z, TraceParams.w, smoothness) : 1.0;

    float3 reflected;
    float confidence;
    if (hit)
    {
        float edge = 1.0;
        if (LimitParams.x > 0.0)
        {
            float2 edgeXY = smoothstep(0.0, LimitParams.x, 1.0 - abs(hitUv * 2.0 - 1.0));
            edge = edgeXY.x * edgeXY.y;
        }
        float distFade = hitIsSky ? 1.0 : (1.0 - smoothstep(maxDist * 0.75, max(maxDist, 1e-4), hitDist));
        reflected = SampleColorPyramid(hitUv, hitIsSky ? roughness * 0.5 : roughness, hitDist, maxMip);
        confidence = saturate(edge * distFade * smoothFade * backFaceConfidence);
    }
    else
    {
        float sceneLuma = dot(scene.rgb, float3(0.2126729, 0.7151522, 0.0721750));
        bool allowMissSky = Flags.z > 0.5 && EnvParams.z > 0.5 && (ClipPlanes.w < 0.5 || sceneLuma <= 1e-5);
        if (allowMissSky)
        {
            float skyMip = clamp(roughness * max(EnvParams.x, 0.0), 0.0, max(EnvParams.x, 0.0));
            reflected = SanitizeHdr(SkyCube.SampleLevel(LinearClamp, R, skyMip).rgb) * max(EnvParams.y, 0.0);
            confidence = saturate(smoothFade * 0.5);
        }
        else
        {
            reflected = SanitizeHdr(SkyAndDefault.rgb);
            confidence = 0.0;
        }
    }

    float3 finalRefl = reflected * fresnel * max(LimitParams.w, 0.0);
    float3 composed = scene.rgb + finalRefl * confidence;

    if (EnvParams.w > 0.5 && LimitParams.z > 0.0)
    {
        float4 prevClip = mul(float4(worldPos, 1.0), PrevViewProj);
        if (isfinite(prevClip.w) && prevClip.w > 1e-6)
        {
            float2 prevUv = prevClip.xy / prevClip.w * float2(0.5, -0.5) + 0.5;
            float prevExpectedDepth = prevClip.z / prevClip.w;
            if (all(prevUv >= 0.0) && all(prevUv <= 1.0) && isfinite(prevExpectedDepth) && prevExpectedDepth >= 0.0 && prevExpectedDepth <= 1.0)
            {
                int2 prevPixel = ClampPixel((int2)(prevUv * ScreenSize.xy));
                float prevStoredDepth = PrevDepth.Load(int3(prevPixel, 0));
                float dR = SceneDepth.Load(int3(ClampPixel(pixel + int2(1, 0)), 0));
                float dL = SceneDepth.Load(int3(ClampPixel(pixel - int2(1, 0)), 0));
                float dD = SceneDepth.Load(int3(ClampPixel(pixel + int2(0, 1)), 0));
                float dU = SceneDepth.Load(int3(ClampPixel(pixel - int2(0, 1)), 0));
                float localSlope = max(max(abs(dR - depth), abs(dL - depth)), max(abs(dD - depth), abs(dU - depth)));
                float depthTol = max(localSlope, max(abs(depth), abs(prevStoredDepth)) * 1e-4 + 1e-6);
                bool depthConsistent = IsValidSceneDepth(prevStoredDepth, reversedZ)
                    && abs(prevExpectedDepth - prevStoredDepth) <= depthTol;

                if (depthConsistent)
                {
                    float4 histSample = PrevHistory.SampleLevel(LinearClamp, prevUv, 0.0);
                    if (all(isfinite(histSample.rgb)) && all(histSample.rgb >= 0.0) && all(histSample.rgb <= 65504.0))
                    {
                        float3 hist = histSample.rgb;
                        float3 m1 = 0.0.xxx;
                        float3 m2 = 0.0.xxx;
                        float3 minBox = scene.rgb;
                        float3 maxBox = scene.rgb;
                        [unroll]
                        for (int oy = -1; oy <= 1; ++oy)
                        {
                            [unroll]
                            for (int ox = -1; ox <= 1; ++ox)
                            {
                                float3 s = (ox == 0 && oy == 0)
                                    ? scene.rgb
                                    : SanitizeHdr(SceneColor.Load(int3(ClampPixel(pixel + int2(ox, oy)), 0)).rgb);
                                m1 += s;
                                m2 += s * s;
                                minBox = min(minBox, s);
                                maxBox = max(maxBox, s);
                            }
                        }
                        float3 mean = m1 * (1.0 / 9.0);
                        float3 variance = max(m2 * (1.0 / 9.0) - mean * mean, 0.0.xxx);
                        float3 sigma = sqrt(variance);
                        float3 reflDelta = max(composed - scene.rgb, 0.0.xxx);
                        float3 lo = max(minBox, mean - sigma);
                        float3 hi = min(maxBox, mean + sigma) + reflDelta;
                        float3 clampedHist = clamp(hist, lo, hi);
                        float clipErr = length(hist - clampedHist);
                        float clipScale = length(hist) + length(clampedHist);
                        float varianceAgree = clipScale > 0.0 ? saturate(1.0 - clipErr / clipScale) : 1.0;
                        float weight = saturate(LimitParams.z) * varianceAgree;
                        composed = lerp(composed, clampedHist, weight);
                    }
                }
            }
        }
    }

    return float4(max(composed, 0.0), scene.a);
}
