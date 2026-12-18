// HDRP 12 / 14 / 17 Deferred Lit resolve (all 6 MaterialIDs + Clear Coat, Special Lights & Cookies,
// Spatial Box-Projected Multi-Probe IBL, Native HDRP Height Fog, and Screen-Space Contact Shadows).
// Build with fxc /T ps_5_0 /E main /O3 /Qstrip_debug. Define LIGHT_LAYERS for
// the layered material preview and SCENE_LIGHTING for the scene viewport.
Texture2D<float4> _GBufferTexture0 : register(t0);
Texture2D<float4> _GBufferTexture1 : register(t1);
Texture2D<float4> _GBufferTexture2 : register(t2);
Texture2D<float4> _GBufferTexture3 : register(t3);
#ifdef SCENE_LIGHTING
Texture2D<float> _SceneDepth : register(t4);
Texture2D<float4> _LightLayersTexture : register(t5);

struct SceneLight
{
    float4 positionRange;     // xyz = camera-relative pos (or -forward if dir), w = rangeAttenuationScale (-1 if dir)
    float4 colorLayers;       // xyz = linear color * intensity * fade, w = asfloat(lightLayers)
    float4 forwardAngleScale; // xyz = forwardLH, w = angleScale
    float4 attenuation;       // x = angleOffset, y = rangeAttenuationBias, z = radiusSq, w = asfloat(lobes)
    float4 shadowTintDimmer;  // xyz = linear shadow tint, w = shadow dimmer
    float4 shadowMeta;        // x = asfloat(shadowIndex), y = asfloat(gpuLightType), z = penumbraTint, w = range
    float4 rightIesCut;       // xyz = rightLH (pre-scaled for Spot/Pyramid/Box), w = iesCut
    float4 upCookieMode;      // xyz = upLH (pre-scaled for Spot/Pyramid/Box), w = asfloat(cookieMode)
    float4 size;              // x = width, y = height, z = cosBarnDoorAngle, w = barnDoorLength
    float4 cookieScaleOffset; // xy = scale, zw = offset in _CookieAtlas
};
struct HDDirectionalShadowData
{
    float4 sphereCascades[4];
    float3 cascadeDirection;
    float cascadeCount;
    float4 cascadeBorders;
};
struct HDShadowData
{
    float3 rotRow0;
    float3 rotRow1;
    float3 rotRow2;
    float3 pos;
    float4 proj;
    float2 atlasOffset;
    float worldTexelSize;
    float normalBias;
    float4 zBufferParam;
    float2 shadowMapSize;
    float4 filterParams0;
    float2 filterParams1;
    float3 cacheTranslationDelta;
    float isInCachedAtlas;
    float4x4 shadowToWorld;
};
struct HdrpGpuReflectionProbe
{
    float4 capturePosRWS_Multiplier; // xyz = capture pos RWS, w = multiplier
    float4 infPosRWS_Weight;         // xyz = influence center RWS, w = probe weight
    float4 right_InfExtX;            // xyz = probe X axis in world LH, w = influence halfExt.x (or sphere radius)
    float4 up_InfExtY;               // xyz = probe Y axis in world LH, w = influence halfExt.y
    float4 forward_InfExtZ;          // xyz = probe Z axis in world LH, w = influence halfExt.z
    float4 blendPos_SliceIdx;        // xyz = max(blendPos, 1e-4), w = asfloat(cubeSliceIndex)
    float4 blendNeg_Flags;           // xyz = max(blendNeg, 1e-4), w = asfloat(flags)
    float4 proxyExt_MinProjDist;     // xyz = proxy halfExt (or sphere radius), w = minProjDist
    uint4  layers_MaxMip_Pad;        // x = lightLayerMask, y = asuint(maxMip), z = proxyOffsetFlags, w = 0
};

StructuredBuffer<SceneLight> _Lights : register(t6);
StructuredBuffer<uint> _LightTileMasks : register(t7);
TextureCube<float4> _EnvironmentCube : register(t8);
Texture2D<float> _ShadowmapCascadeAtlas : register(t9);
Texture2D<float> _ShadowmapAtlas : register(t10);
StructuredBuffer<HDDirectionalShadowData> _HDDirectionalShadowData : register(t11);
StructuredBuffer<HDShadowData> _HDShadowDatas : register(t12);
Texture2DArray<float4> _LtcData : register(t13);
Texture2D<float4> _PreIntegratedFGD : register(t14);
Texture2D<float4> _CookieAtlas : register(t15);
StructuredBuffer<HdrpGpuReflectionProbe> _ActiveProbes : register(t16);
TextureCubeArray<float4> _ActiveProbeCubes : register(t17);
Texture2DArray<float4> _AmbientOcclusionTexture : register(t18);
Texture2D<float4> _ExposureTexture : register(t19);

SamplerState _EnvironmentSampler : register(s0);
SamplerComparisonState _ShadowComparisonSampler : register(s1);
#elif defined(LIGHT_LAYERS)
Texture2D<float4> _LightLayersTexture : register(t4);
#endif

cbuffer DeferredLighting : register(b0)
{
    float4 _WorldSpaceLightPos0; // xyz = direction, w = minimum roughness from the sun's angular diameter
    float4 _LightColor0;
    float4 _ScreenSize;
    float4x4 _InvViewProjMatrix;
    float4 _ViewForward;
#ifdef SCENE_LIGHTING
    uint _DirectionalLightLayerMask;
    uint _LightTileWords;
    uint _UseLightLayers;
    uint _DirectionalLobes;
    float _ExposureMultiplier;
    float _SpecularIblIntensity;
    float _SpecularIblMaxMip;
    uint _ReflectionLightingLayers;
    float4 _CascadeShadowAtlasSize;
    float4 _ShadowAtlasSize;
    float4 _DirectionalShadowTintDimmer; // rgb = linear shadow tint, a = shadow dimmer
    float4 _DirectionalShadowParams;     // x = asfloat(dirShadowIndex), y = asfloat(cascadeCount), z = penumbraTint, w = asfloat(hdrpGeneration)
    uint _ActiveProbeCount;
    uint _FogEnabled;
    uint _SkyOnlyPass;
    uint _SkyClearMode;                  // 0 = SkyCube, 1 = SolidColor
    float4 _CookieAtlasSize;             // xy = size, zw = invSize
    float4 _FogColorAndMode;             // rgb = constant color or sky tint (linear HDR), a = mode (0=Constant, 1=Sky)
    float4 _FogHeightAndExtinction;      // x = baseHeightRWS, y = invH, z = H, w = extinction
    float4 _FogMipAndMaxDist;            // x = mipNear, y = mipFar, z = mipMaxMip, w = maxFogDistance
    float4 _SkyBackgroundColor;          // rgb = clearColorHdr, a = skyMipCountMinusOne
    float4x4 _ViewProjMatrix;
    float4 _ProjCol2;                    // row 2 of C# proj matrix = col 2 of HLSL proj matrix
    float4 _ContactShadowParams0;        // x = length, y = opacity, z = distScaleFactor, w = rayBias * 0.01
    float4 _ContactShadowParams1;        // x = minDist, y = maxDist, z = oneOverFadeRange, w = oneOverFadeInRange
    float4 _ContactShadowParams2;        // x = thicknessScale * 10, y = sampleCount, z = enableContactShadows, w = ssaoDirectLightingStrength (<0 = disabled)
#else
    uint _DirectionalLightLayerMask;
    uint _HdrpGeneration;
    uint2 _PreviewPad0;
#endif
};

#ifdef SCENE_LIGHTING
cbuffer DiffusionProfiles : register(b1)
{
    float4 _DpShapeParamsAndMaxScatterDists[16];
    float4 _DpTransmissionTintsAndFresnel0[16];
    float4 _DpWorldScalesAndThicknessRemaps[16];
};
#endif

static const float PI = 3.14159265359;
static const float INV_PI = 0.31830988618;
static const float FLOAT_MIN_NORMAL = 1.175494351e-38;
static const float INV_TWO_PI = 0.15915494309;
static const float LOG2_E = 1.44269504089;
static const float TRANSMISSION_WRAP_LIGHT = 0.2588190451; // sin(15 deg)
static const float CLEAR_COAT_IOR = 1.5;
static const float CLEAR_COAT_IETA = 0.6666666667;
static const float CLEAR_COAT_F0 = 0.04;
static const float CLEAR_COAT_ROUGHNESS = 0.01;
static const float CLEAR_COAT_PERCEPTUAL_ROUGHNESS = 0.1;

float Sq(float x) { return x * x; }
float Pow5(float x) { float s = x * x; return s * s * x; }
float3 F_Schlick3(float3 f0, float cosTheta) { return lerp(f0, 1.0, Pow5(saturate(1.0 - cosTheta))); }
float F_Schlick1(float f0, float cosTheta) { return lerp(f0, 1.0, Pow5(saturate(1.0 - cosTheta))); }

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

float3 DecodeNormal(float3 packed)
{
    uint3 bytes = (uint3)(packed * 255.5);
    uint2 code = bytes.xy | (uint2(bytes.z & 15, bytes.z >> 4) << 8);
    float2 oct = code * (2.0 / 4095.0) - 1.0;
    float3 n = float3(oct, 1.0 - abs(oct.x) - abs(oct.y));
    float fold = saturate(-n.z);
    n.xy += float2(n.x >= 0 ? -fold : fold, n.y >= 0 ? -fold : fold);
    return normalize(n);
}

float3x3 GetLocalFrame(float3 localZ)
{
    float x = localZ.x;
    float y = localZ.y;
    float z = localZ.z;
    float sz = (z >= 0.0) ? 1.0 : -1.0;
    float a = 1.0 / (sz + z);
    float ya = y * a;
    float b = x * ya;
    float c = x * sz;
    float3 localX = float3(c * x * a - 1.0, sz * b, c);
    float3 localY = float3(b, y * ya - sz, y);
    return float3x3(localX, localY, localZ);
}

float3x3 GetOrthoBasisViewNormal(float3 V, float3 N, float unclampedNdotV)
{
    float3 orthoX = V - N * unclampedNdotV;
    float lenSq = dot(orthoX, orthoX);
    float3x3 basis;
    if (lenSq <= 1e-8)
    {
        basis = GetLocalFrame(N);
    }
    else
    {
        float3 bx = orthoX * rsqrt(lenSq);
        float3 by = cross(N, bx);
        basis = float3x3(bx, by, N);
    }
    return basis;
}

float3 EvalSensitivity(float opd, float shift)
{
    float phase = 2.0 * PI * opd * 1e-6;
    float3 val = float3(5.4856e-13, 4.4201e-13, 5.2481e-13);
    float3 pos = float3(1.6810e+06, 1.7953e+06, 2.2084e+06);
    float3 var = float3(4.3278e+09, 9.3046e+09, 6.6121e+09);
    float3 xyz = val * sqrt(2.0 * PI * var) * cos(pos * phase + shift) * exp(-var * phase * phase);
    xyz.x += 9.7470e-14 * sqrt(2.0 * PI * 4.5282e+09) * cos(2.2399e+06 * phase + shift) * exp(-4.5282e+09 * phase * phase);
    xyz /= 1.0685e-7;
    const float3x3 XYZ_2_REC709 = float3x3(
         3.24096994, -1.53738318, -0.49861076,
        -0.96924364,  1.87596750,  0.04155506,
         0.05563008, -0.20397696,  1.05697151);
    return mul(XYZ_2_REC709, xyz);
}

float3 EvalIridescence(float eta_1, float cosTheta1, float iridescenceThickness, float3 baseLayerFresnel0)
{
    float Dinc = 3.0 * iridescenceThickness;
    float eta_2 = lerp(2.0, 1.0, iridescenceThickness);
    float sinTheta2Sq = Sq(eta_1 / eta_2) * (1.0 - Sq(cosTheta1));
    float cosTheta2Sq = 1.0 - sinTheta2Sq;
    if (cosTheta2Sq < 0.0)
        return float3(1.0, 1.0, 1.0);

    float cosTheta2 = sqrt(cosTheta2Sq);
    float r0ratio = (eta_2 - eta_1) / (eta_2 + eta_1);
    float R0 = r0ratio * r0ratio;
    float R12 = F_Schlick1(R0, cosTheta1);
    float T121 = 1.0 - R12;
    float3 R23 = F_Schlick3(baseLayerFresnel0, cosTheta2);

    float OPD = Dinc * cosTheta2;
    float phi = PI;
    float3 R123 = clamp(R12 * R23, 1e-5, 0.9999);
    float3 r123 = sqrt(R123);
    float3 Rs = Sq(T121) * R23 / (1.0 - R123);
    float3 I = R12 + Rs;

    float3 Cm = Rs - T121;
    [unroll] for (int m = 1; m <= 2; ++m)
    {
        Cm *= r123;
        float3 Sm = 2.0 * EvalSensitivity((float)m * OPD, (float)m * phi);
        I += Cm * Sm;
    }
    return max(I, 0.0);
}

float DV_SmithJointGGX(float nh, float nl, float nv, float roughness)
{
    float a2 = roughness * roughness;
    float s = (nh * a2 - nh) * nh + 1.0;
    float lambdaV = nl * sqrt((-nv * a2 + nv) * nv + a2);
    float lambdaL = nv * sqrt((-nl * a2 + nl) * nl + a2);
    return (INV_PI * 0.5) * a2 / max(s * s * (lambdaV + lambdaL), FLOAT_MIN_NORMAL);
}

float DV_SmithJointGGXAniso(
    float TdotH, float BdotH, float NdotH, float NdotV,
    float TdotL, float BdotL, float NdotL,
    float roughnessT, float roughnessB, float partLambdaV)
{
    float a2 = roughnessT * roughnessB;
    float3 v = float3(roughnessB * TdotH, roughnessT * BdotH, a2 * NdotH);
    float s = dot(v, v);
    float lambdaV = NdotL * partLambdaV;
    float lambdaL = NdotV * length(float3(roughnessT * TdotL, roughnessB * BdotL, NdotL));
    float dNum = a2 * a2 * a2;
    // The anisotropic GGX denominator can be smaller than epsilon at the highlight.
    float denom = max(s * s * (lambdaV + lambdaL), FLOAT_MIN_NORMAL);
    return (INV_PI * 0.5) * dNum / denom;
}

struct MaterialBSDF
{
    float3 N;
    float3 T;
    float3 B;
    float3 diffuse;
    float3 f0;
    float3 transmittance;
    float perceptualRoughness;
    float roughnessT;
    float roughnessB;
    float anisotropy;
    float iridescenceMask;
    float coatMask;
    float specularOcclusion;
    float partLambdaV;
    bool hasAniso;
    bool hasIrid;
    bool hasTransmission;
    bool hasCoat;
};

float3 DirectLightingBSDF(MaterialBSDF m, float3 V, float3 L, uint lobes, float minRoughness)
{
    float rawNl = dot(m.N, L);
    if (rawNl <= 0.0 && !m.hasTransmission)
        return 0.0;

    float nl = saturate(rawNl);
    float absNl = max(abs(rawNl), 1e-4);
    float nv = max(0.0001, saturate(dot(m.N, V)));
    float3 halfway = L + V;
    float invLenLV = rsqrt(max(dot(halfway, halfway), 1e-8));
    float3 H = halfway * invLenLV;
    float nh = saturate(dot(m.N, H));
    float lh = saturate(dot(L, H));

    float fd90 = 0.5 + 2.0 * m.perceptualRoughness * lh * lh;
    float diffTerm = lerp(1.0, fd90, Pow5(1.0 - absNl)) * lerp(1.0, fd90, Pow5(1.0 - nv)) / (PI * 1.03571);

    float3 specTerm = 0.0;
    if (rawNl > 0.0 && (lobes & 2u))
    {
        float3 F = F_Schlick3(m.f0, lh);
        if (m.hasIrid)
            F = lerp(F, m.f0, m.iridescenceMask);

        float dv;
        if (m.hasAniso)
        {
            float TdotH = dot(m.T, H);
            float BdotH = dot(m.B, H);
            float TdotL = dot(m.T, L);
            float BdotL = dot(m.B, L);
            dv = DV_SmithJointGGXAniso(TdotH, BdotH, nh, nv, TdotL, BdotL, absNl, m.roughnessT, m.roughnessB, m.partLambdaV);
        }
        else
        {
            dv = DV_SmithJointGGX(nh, absNl, nv, max(minRoughness, Sq(m.perceptualRoughness)));
        }
        specTerm = F * dv;
    }

    if (m.hasCoat)
    {
        float coatF = F_Schlick1(CLEAR_COAT_F0, lh) * m.coatMask;
        if (rawNl > 0.0 && (lobes & 2u))
        {
            float coatDv = DV_SmithJointGGX(nh, absNl, nv, CLEAR_COAT_ROUGHNESS);
            specTerm = specTerm * Sq(1.0 - coatF) + coatF * coatDv;
        }
        diffTerm *= lerp(1.0, 1.0 - coatF, m.coatMask);
    }

    float3 outLit = 0.0;
    if (lobes & 1u)
    {
        float3 diffAccum = m.diffuse * (diffTerm * nl);
        if (m.hasTransmission)
        {
            float wrapW = TRANSMISSION_WRAP_LIGHT;
            float flippedNl = saturate((-rawNl + wrapW) / ((1.0 + wrapW) * (1.0 + wrapW)));
            diffAccum += m.diffuse * m.transmittance * (diffTerm * flippedNl);
        }
        outLit += diffAccum;
    }
    if (rawNl > 0.0 && (lobes & 2u))
    {
        outLit += specTerm * nl;
    }
    return outLit;
}

#ifdef SCENE_LIGHTING
float3 ApplyHdrpShadowTint(float rawShadow, float dimmer, float3 tint, float penumbraTint)
{
    float s = lerp(1.0, rawShadow, dimmer);
    float3 lin = lerp(tint, 1.0, s);
    float3 pen = s * tint + (s * s * s) * (1.0 - tint);
    return lerp(lin, pen, penumbraTint);
}

float SampleShadowPcf9(Texture2D<float> atlas, float2 uv, float depth, float2 tileMin, float2 tileMax, float2 invAtlasSize)
{
    float2 uvMin = tileMin + 0.5 * invAtlasSize;
    float2 uvMax = tileMax - 0.5 * invAtlasSize;
    float sum = 0.0;
    sum += atlas.SampleCmpLevelZero(_ShadowComparisonSampler, clamp(uv + float2(-1.0, -1.0) * invAtlasSize, uvMin, uvMax), depth) * 1.0;
    sum += atlas.SampleCmpLevelZero(_ShadowComparisonSampler, clamp(uv + float2( 0.0, -1.0) * invAtlasSize, uvMin, uvMax), depth) * 2.0;
    sum += atlas.SampleCmpLevelZero(_ShadowComparisonSampler, clamp(uv + float2( 1.0, -1.0) * invAtlasSize, uvMin, uvMax), depth) * 1.0;
    sum += atlas.SampleCmpLevelZero(_ShadowComparisonSampler, clamp(uv + float2(-1.0,  0.0) * invAtlasSize, uvMin, uvMax), depth) * 2.0;
    sum += atlas.SampleCmpLevelZero(_ShadowComparisonSampler, clamp(uv,                                       uvMin, uvMax), depth) * 4.0;
    sum += atlas.SampleCmpLevelZero(_ShadowComparisonSampler, clamp(uv + float2( 1.0,  0.0) * invAtlasSize, uvMin, uvMax), depth) * 2.0;
    sum += atlas.SampleCmpLevelZero(_ShadowComparisonSampler, clamp(uv + float2(-1.0,  1.0) * invAtlasSize, uvMin, uvMax), depth) * 1.0;
    sum += atlas.SampleCmpLevelZero(_ShadowComparisonSampler, clamp(uv + float2( 0.0,  1.0) * invAtlasSize, uvMin, uvMax), depth) * 2.0;
    sum += atlas.SampleCmpLevelZero(_ShadowComparisonSampler, clamp(uv + float2( 1.0,  1.0) * invAtlasSize, uvMin, uvMax), depth) * 1.0;
    return sum * (1.0 / 16.0);
}

float EvalCascadeShadow(int shadowIndex, float3 positionRWS, float3 N)
{
    HDShadowData sd = _HDShadowDatas[shadowIndex];
    float3 biasedPos = positionRWS + N * (sd.normalBias * sd.worldTexelSize);
    float3 vp = float3(
        dot(sd.rotRow0, biasedPos),
        dot(sd.rotRow1, biasedPos),
        dot(sd.rotRow2, biasedPos)) + sd.pos;
    float2 ndcXY = vp.xy * sd.proj.xy;
    float depth = vp.z * sd.proj.z + sd.proj.w + 0.000015;
    if (depth <= 0.0 || depth >= 1.0 || abs(ndcXY.x) > 1.0 || abs(ndcXY.y) > 1.0)
        return 1.0;
    float2 tileScale = sd.shadowMapSize * _CascadeShadowAtlasSize.zw;
    float2 uv = (ndcXY * 0.5 + 0.5) * tileScale + sd.atlasOffset;
    return SampleShadowPcf9(_ShadowmapCascadeAtlas, uv, depth, sd.atlasOffset, sd.atlasOffset + tileScale, _CascadeShadowAtlasSize.zw);
}

float EvalDirectionalShadow(int dirShadowIndex, uint cascadeCount, float3 positionRWS, float3 N)
{
    HDDirectionalShadowData dirData = _HDDirectionalShadowData[0];
    uint count = min(cascadeCount, 4u);
    int selected = -1;
    float ratioSq = 0.0;
    [unroll] for (uint c = 0u; c < 4u; c++)
    {
        if (c < count && selected < 0)
        {
            float4 sphere = dirData.sphereCascades[c];
            float3 delta = positionRWS - sphere.xyz;
            float distSq = dot(delta, delta);
            if (distSq <= sphere.w && sphere.w > 1e-6)
            {
                selected = (int)c;
                ratioSq = distSq / sphere.w;
            }
        }
    }
    if (selected < 0) return 1.0;

    float shadow = EvalCascadeShadow(dirShadowIndex + selected, positionRWS, N);
    float border = dirData.cascadeBorders[selected];
    if (border > 1e-4)
    {
        float t = saturate((ratioSq - (1.0 - border)) / border);
        if (t > 0.0)
        {
            float nextShadow = ((uint)(selected + 1) < count)
                ? EvalCascadeShadow(dirShadowIndex + selected + 1, positionRWS, N)
                : 1.0;
            shadow = lerp(shadow, nextShadow, t);
        }
    }
    return shadow;
}

uint CubeMapFaceID(float3 dir)
{
    float3 a = abs(dir);
    if (a.x >= a.y && a.x >= a.z) return dir.x >= 0.0 ? 0u : 1u;
    if (a.y >= a.x && a.y >= a.z) return dir.y >= 0.0 ? 2u : 3u;
    return dir.z >= 0.0 ? 4u : 5u;
}

float EvalPunctualShadow(int shadowIndex, uint lightType, float3 positionRWS, float3 N)
{
    int idx = shadowIndex;
    if (lightType == 1u)
    {
        float3 lightPosRWS = _HDShadowDatas[shadowIndex].pos;
        idx = shadowIndex + (int)CubeMapFaceID(positionRWS - lightPosRWS);
    }
    HDShadowData sd = _HDShadowDatas[idx];
    float3 toPos = positionRWS - sd.pos;
    float dist = length(toPos);
    float3 biasedPos = positionRWS + N * (sd.normalBias * sd.worldTexelSize * dist);
    float3 rel = biasedPos - sd.pos;
    float3 vp = float3(
        dot(sd.rotRow0, rel),
        dot(sd.rotRow1, rel),
        dot(sd.rotRow2, rel));
    float negZ = -vp.z;
    if (negZ <= 1e-5) return 1.0;
    float invNegZ = 1.0 / negZ;
    float2 ndcXY = vp.xy * sd.proj.xy * invNegZ;
    float depth = (vp.z * sd.proj.z + sd.proj.w) * invNegZ + 0.000015;
    if (depth <= 0.0 || depth >= 1.0 || abs(ndcXY.x) > 1.0 || abs(ndcXY.y) > 1.0)
        return 1.0;
    float2 tileScale = sd.shadowMapSize * _ShadowAtlasSize.zw;
    float2 uv = (ndcXY * 0.5 + 0.5) * tileScale + sd.atlasOffset;
    return SampleShadowPcf9(_ShadowmapAtlas, uv, depth, sd.atlasOffset, sd.atlasOffset + tileScale, _ShadowAtlasSize.zw);
}

// --- Contact Shadows (HDRP screen-space depth raymarch along directional light) ---

float EvalContactShadow(float3 positionRWS, float3 sunDir, float2 screenXY)
{
    float linearDepth = dot(positionRWS, -_ViewForward.xyz);
    float minDist = _ContactShadowParams1.x;
    float maxDist = _ContactShadowParams1.y;
    if (linearDepth <= minDist || linearDepth >= maxDist)
        return 1.0;

    float csLen = _ContactShadowParams0.x;
    float rayLength = csLen * max(0.5, linearDepth * _ContactShadowParams0.z);
    if (rayLength <= 1e-5)
        return 1.0;

    float dither = frac(52.9829189 * frac(dot(screenXY, float2(0.06711056, 0.00583715)))) - 0.5;
    float3 rayStartWS = positionRWS - positionRWS * _ContactShadowParams0.w;
    float3 rayEndWS = rayStartWS + sunDir * rayLength;

    float4 rayStartCS = mul(_ViewProjMatrix, float4(rayStartWS, 1.0));
    float4 rayEndCS = mul(_ViewProjMatrix, float4(rayEndWS, 1.0));
    if (rayStartCS.w <= 1e-5 || rayEndCS.w <= 1e-5)
        return 1.0;

    float4 rayOrthoCS = rayStartCS - _ProjCol2 * rayLength;
    float orthoZ = rayOrthoCS.z / max(rayOrthoCS.w, 1e-5);
    rayStartCS.xyz /= rayStartCS.w;
    rayEndCS.xyz /= rayEndCS.w;
    float3 rayDirCS = rayEndCS.xyz - rayStartCS.xyz;

    int sampleCount = clamp((int)_ContactShadowParams2.y, 4, 10);
    float stepSize = 1.0 / (float)sampleCount;
    float compareThreshold = abs(orthoZ - rayStartCS.z) * _ContactShadowParams2.x * max(0.07, stepSize);

    float2 startUV = float2(rayStartCS.x * 0.5 + 0.5, 0.5 - rayStartCS.y * 0.5);
    float3 rayStart = float3(startUV, rayStartCS.z);
    float3 rayDir = float3(rayDirCS.x * 0.5, -rayDirCS.y * 0.5, rayDirCS.z);
    float t = stepSize * dither + stepSize;
    float occluded = 0.0;

    [loop] for (int i = 0; i < sampleCount; ++i)
    {
        float3 samplePos = rayStart + t * rayDir;
        if (any(samplePos.xy < 0.0) || any(samplePos.xy > 1.0) || samplePos.z <= 0.0)
            break;
        int2 px = clamp((int2)(samplePos.xy * _ScreenSize.xy), int2(0, 0), (int2)_ScreenSize.xy - 1);
        float sampleDepth = _SceneDepth.Load(int3(px, 0));
        float depthDiff = sampleDepth - samplePos.z;
        if (depthDiff > 0.0 && abs(compareThreshold - depthDiff) < compareThreshold)
        {
            occluded = 1.0;
            break;
        }
        t += stepSize;
    }

    if (occluded <= 0.0)
        return 1.0;

    float2 vignette = max(6.0 * abs(rayStartCS.xy + rayDirCS.xy * t) - 5.0, 0.0);
    float fade = saturate(1.0 - dot(vignette, vignette));
    fade *= saturate((linearDepth - minDist) * _ContactShadowParams1.w);
    fade *= saturate((maxDist - linearDepth) * _ContactShadowParams1.z);
    return 1.0 - _ContactShadowParams0.y * fade;
}

// --- Light Cookie Sampling ---

float3 SampleCookie2D(float2 uv, float4 scaleOffset, float lod)
{
    float2 tileTexels = max(scaleOffset.xy * _CookieAtlasSize.xy, 1.0);
    float2 pad = 0.5 * exp2(lod) / tileTexels;
    float2 safeUv = clamp(uv, pad, 1.0 - pad);
    float2 atlasUv = safeUv * scaleOffset.xy + scaleOffset.zw;
    return _CookieAtlas.SampleLevel(_EnvironmentSampler, atlasUv, lod).rgb;
}

float2 PackNormalOctQuadEncode(float3 n)
{
    float l1 = abs(n.x) + abs(n.y) + abs(n.z);
    float3 p = n / max(l1, 1e-6);
    float2 oct = p.xy;
    if (p.z < 0.0)
    {
        float2 signs = float2(oct.x >= 0.0 ? 1.0 : -1.0, oct.y >= 0.0 ? 1.0 : -1.0);
        oct = (1.0 - abs(oct.yx)) * signs;
    }
    return oct;
}

float3 SamplePointCookie(float3 lightToSampleLS, float4 scaleOffset)
{
    float2 oct = PackNormalOctQuadEncode(lightToSampleLS);
    float2 uv = saturate(oct * 0.5 + 0.5);
    return SampleCookie2D(uv, scaleOffset, 0.0);
}

float3 SampleAreaLightCookie(float4 cookieScaleOffset, float4x3 L, float3 F, float perceptualRoughness)
{
    float3 origin = L[0];
    float3 right = L[3] - origin;
    float3 up = L[1] - origin;
    float3 normal = cross(right, up);
    float sqArea = dot(normal, normal);
    if (sqArea <= 1e-10) return 1.0;
    normal *= rsqrt(sqArea);

    float denom = dot(F, normal);
    if (abs(denom) <= 1e-6) return 1.0;
    float hitDistance = dot(origin, normal) / denom;
    float3 hitPosition = hitDistance * F - origin;

    float recSqRight = 1.0 / max(dot(right, right), 1e-8);
    float upRightMix = dot(up, right);
    float3 ortho = up - upRightMix * right * recSqRight;
    float v = dot(hitPosition, ortho) / max(dot(ortho, ortho), 1e-8);
    float u = (dot(hitPosition, right) - upRightMix * v) * recSqRight;
    float2 hitUV = saturate(float2(1.0 - u, v));

    float cookieWidth = max(cookieScaleOffset.x * _CookieAtlasSize.x, 1.0);
    float cookieMipCount = min(round(log2(cookieWidth)), 5.0);
    float mipLevel = 0.5 * log2(1e-8 + PI * hitDistance * hitDistance * rsqrt(sqArea)) + cookieMipCount;
    float mipTrimming = saturate((0.3 - perceptualRoughness) / 0.3);
    mipLevel = clamp(mipLevel, 0.0, lerp(cookieMipCount, 3.0, mipTrimming));
    return SampleCookie2D(hitUV, cookieScaleOffset, mipLevel);
}

// --- Heitz 2016 / Unity HDRP LTC Area Light (Rectangle & Tube) ---

float3 ComputeEdgeFactor(float3 V1, float3 V2)
{
    float V1oV2 = dot(V1, V2);
    float3 V1xV2 = cross(V1, V2);
    float x = abs(V1oV2);
    float y = 1.5707921083647782 + x * (-0.9995697178013095 + x * (0.778026455830408 + x * (-0.6173111361273548 + x * (0.4202724111150622 + x * (-0.19452783598217288 + x * 0.04232040013661036)))));
    if (V1oV2 < 0.0)
        y = PI * rsqrt(max(1e-5, saturate(1.0 - V1oV2 * V1oV2))) - y;
    return V1xV2 * y;
}

float3 SafeNormalize3(float3 v)
{
    float lenSq = dot(v, v);
    return lenSq > 1e-12 ? v * rsqrt(lenSq) : float3(0.0, 0.0, 1.0);
}

float3 PolygonFormFactor(float4x3 L)
{
    L[0] = SafeNormalize3(L[0]);
    L[1] = SafeNormalize3(L[1]);
    L[2] = SafeNormalize3(L[2]);
    L[3] = SafeNormalize3(L[3]);
    float3 F = ComputeEdgeFactor(L[0], L[1]);
    F += ComputeEdgeFactor(L[1], L[2]);
    F += ComputeEdgeFactor(L[2], L[3]);
    F += ComputeEdgeFactor(L[3], L[0]);
    return INV_TWO_PI * F;
}

float PolygonIrradianceFromVectorFormFactor(float3 F)
{
    float l = length(F);
    return max(0.0, (l * l + F.z) / (l + 1.0));
}

float LineIrradiance(float l1, float l2, float3 normal, float3 tangent)
{
    float d = max(length(normal), 1e-5);
    float rcpD = 1.0 / d;
    float l1rcpD = l1 * rcpD;
    float l2rcpD = l2 * rcpD;
    float tLDDL1 = l1rcpD / (d * d + l1 * l1);
    float tLDDL2 = l2rcpD / (d * d + l2 * l2);
    float intWt = l2 * tLDDL2 - l1 * tLDDL1;
    float intP0 = (tLDDL2 + rcpD * rcpD * atan(l2rcpD)) - (tLDDL1 + rcpD * rcpD * atan(l1rcpD));
    return intP0 * normal.z + intWt * tangent.z;
}

float ComputeLineWidthFactor(float3x3 invM, float3 ortho)
{
    float det = invM._11 * invM._22 - invM._22 * invM._31 * invM._13;
    float3x3 cof = float3x3(
        invM._22, 0.0, -invM._22 * invM._31,
        0.0, invM._11 - invM._13 * invM._31, 0.0,
        -invM._13 * invM._22, 0.0, invM._11 * invM._22);
    float denom = max(length(mul(ortho, cof)), 1e-6);
    return abs(det) / denom;
}

float LTCEvaluateLine(float3 P1, float3 P2, float3 B, float3x3 invM)
{
    P1 = mul(P1, invM);
    P2 = mul(P2, invM);
    if (P1.z <= 0.0 && P2.z <= 0.0)
        return 0.0;

    float width = ComputeLineWidthFactor(invM, B);
    if (P1.z > P2.z)
    {
        float3 tmp = P1;
        P1 = P2;
        P2 = tmp;
    }

    float3 seg = P2 - P1;
    float len = length(seg);
    if (len <= 1e-6)
        return 0.0;
    float3 T = seg / len;

    if (P1.z <= 0.0)
    {
        float t = -P1.z / max(T.z, 1e-6);
        P1 = float3(P1.xy + t * T.xy, 0.0);
        len = max(0.0, len - t);
    }

    float proj = dot(P1, T);
    float3 P0 = P1 - proj * T;
    float l1 = proj;
    float l2 = l1 + len;
    float irradiance = LineIrradiance(l1, l2, P0, T);
    return max(INV_PI * width * irradiance, 0.0);
}

void ApplyBarnDoor(inout float3 lightPosRWS, inout float2 lightSize, float cosBarnDoor, float barnDoorLen, float3 right, float3 up, float3 forward, float3 posRWS)
{
    if (cosBarnDoor <= 0.017 || barnDoorLen <= 0.05)
        return;

    float halfW = lightSize.x * 0.5;
    float halfH = lightSize.y * 0.5;
    float3 rel = posRWS - lightPosRWS;
    float3 pLS = float3(dot(rel, right), dot(rel, up), dot(rel, forward));
    float maxDepth = cosBarnDoor * barnDoorLen;
    float pointDepth = min(pLS.z, maxDepth);
    float depthRatio = pointDepth / max(maxDepth, 1e-5);
    float sinTheta = sqrt(max(0.0, 1.0 - cosBarnDoor * cosBarnDoor));
    float bdProj = sinTheta * barnDoorLen * depthRatio;

    float2 pSign = float2(pLS.x >= 0.0 ? 1.0 : -1.0, pLS.y >= 0.0 ? 1.0 : -1.0);
    pLS.xy = pSign * max(abs(pLS.xy), float2(halfW, halfH) + bdProj.xx);
    float3 corner = float3(pSign.x * (halfW + bdProj), pSign.y * (halfH + bdProj), pointDepth);
    float3 proj = pLS - corner;
    float cosPhi = max(0.0, proj.z);
    float2 tanPhi = cosPhi > 0.001 ? abs(proj.xy) / cosPhi : 99999.0;
    float2 projDist = pointDepth * tanPhi;

    float2 xRange = float2(-halfW, halfW) + (projDist.x - bdProj) * float2(max(0.0, -pSign.x), -max(0.0, pSign.x));
    float2 yRange = float2(-halfH, halfH) + (projDist.y - bdProj) * float2(max(0.0, -pSign.y), -max(0.0, pSign.y));
    xRange = clamp(xRange, -halfW, halfW);
    yRange = clamp(yRange, -halfH, halfH);

    float2 offset = 0.5 * float2(xRange.x + xRange.y, yRange.x + yRange.y);
    lightSize = max(float2(xRange.y - xRange.x, yRange.y - yRange.x), 0.0);
    lightPosRWS += right * offset.x + up * offset.y;
}

float3x3 LoadLtcMatrix(float2 uv, float slice)
{
    float4 t = _LtcData.SampleLevel(_EnvironmentSampler, float3(uv, slice), 0.0);
    float3x3 m = (float3x3)0;
    m._m00 = t.x;
    m._m02 = t.y;
    m._m11 = t.z;
    m._m20 = t.w;
    m._m22 = 1.0;
    return m;
}

float3 EvalAreaLight(
    SceneLight light, uint lightType, float3 positionRWS,
    MaterialBSDF m, float3x3 orthoBasis, float3x3 ltcDiff, float3x3 ltcSpec, float3x3 ltcCoat,
    float diffuseFGD, float3 specularFGD, float coatIblF)
{
    uint lobes = asuint(light.attenuation.w);
    float3 lightPos = light.positionRange.xyz;
    float3 right = light.rightIesCut.xyz;
    float3 up = light.upCookieMode.xyz;
    float3 forward = light.forwardAngleScale.xyz;
    float range = max(light.shadowMeta.w, 1e-4);
    float scale = light.positionRange.w;
    float bias = light.attenuation.y;
    float2 areaSize = light.size.xy;
    if (lightType == 7u)
    {
        // Disc area light: equivalent square area (w = h = sqrt(pi/4) * diameter)
        float eqSide = areaSize.x * 0.8862269;
        areaSize = float2(eqSide, eqSide);
    }

    float3 diffLit = 0.0;
    float3 specLit = 0.0;

    if (lightType == 5u) // Tube
    {
        float len = max(areaSize.x, 1e-4);
        float3 unL = lightPos - positionRWS;
        float invAR = saturate(range / max(range + 0.5 * len, 1e-4));
        float projL = dot(unL, right);
        float3 dEll = unL - (projL - projL * invAR) * right;
        float sqDist = dot(dEll, dEll);
        float win = saturate(bias - (scale * sqDist) * (scale * sqDist));
        win *= win;
        if (win <= 0.0) return 0.0;

        float3 P1 = mul((unL - right * (0.5 * len)), transpose(orthoBasis));
        float3 P2 = mul((unL + right * (0.5 * len)), transpose(orthoBasis));
        float3 crossP = cross(P1, P2);
        float crossLenSq = dot(crossP, crossP);
        if (crossLenSq <= 1e-12) return 0.0;
        float3 B = crossP * rsqrt(crossLenSq);

        if (lobes & 1u)
        {
            float ltcD = LTCEvaluateLine(P1, P2, B, ltcDiff) * win;
            diffLit = diffuseFGD * ltcD;
            if (m.hasTransmission)
            {
                float3x3 flipM = float3x3(-1, 0, 0, 0, 1, 0, 0, 0, -1);
                float ltcT = LTCEvaluateLine(P1, P2, B, flipM) * win;
                diffLit += m.transmittance * ltcT;
            }
        }
        if (lobes & 2u)
        {
            float ltcS = LTCEvaluateLine(P1, P2, B, ltcSpec) * win;
            specLit = specularFGD * ltcS;
            if (m.hasCoat)
            {
                float ltcC = LTCEvaluateLine(P1, P2, B, ltcCoat) * win;
                diffLit *= (1.0 - coatIblF);
                specLit = specLit * (1.0 - coatIblF) + coatIblF * ltcC;
            }
        }
    }
    else // Rectangle (6) or Disc (7)
    {
        if (lightType == 6u)
            ApplyBarnDoor(lightPos, areaSize, light.size.z, light.size.w, right, up, forward, positionRWS);
        if (areaSize.x <= 1e-5 || areaSize.y <= 1e-5)
            return 0.0;

        float3 unL = lightPos - positionRWS;
        if (dot(forward, unL) >= 1e-5)
            return 0.0;

        float halfW = areaSize.x * 0.5;
        float halfH = areaSize.y * 0.5;
        float3 localL = float3(dot(unL, right), dot(unL, up), dot(unL, -forward));
        float3 u = localL / float3(range + halfW, range + halfH, range);
        if (max(abs(u.x), max(abs(u.y), abs(u.z))) > 1.0)
            return 0.0;
        float3 u2 = u * u;
        float sqDist = dot(u, u) - u2.x * u2.y - u2.y * u2.z - u2.z * u2.x + u2.x * u2.y * u2.z;
        float win = saturate(bias - (scale * sqDist) * (scale * sqDist));
        win *= win;
        if (win <= 0.0) return 0.0;

        float4x3 verts;
        verts[0] = unL - right * halfW - up * halfH;
        verts[1] = unL - right * halfW + up * halfH;
        verts[2] = unL + right * halfW + up * halfH;
        verts[3] = unL + right * halfW - up * halfH;
        verts = mul(verts, transpose(orthoBasis));

        uint cookieMode = asuint(light.upCookieMode.w);
        bool hasCookie = (cookieMode != 0u && light.cookieScaleOffset.x > 0.0);

        if (lobes & 1u)
        {
            float4x3 LD = mul(verts, ltcDiff);
            float3 ffD = PolygonFormFactor(LD);
            float3 irrD = PolygonIrradianceFromVectorFormFactor(ffD) * win;
            if (hasCookie)
                irrD *= SampleAreaLightCookie(light.cookieScaleOffset, LD, ffD, 1.0);
            diffLit = diffuseFGD * irrD;

            if (m.hasTransmission)
            {
                float3x3 flipM = float3x3(-1, 0, 0, 0, 1, 0, 0, 0, -1);
                float4x3 LTD = mul(verts, flipM);
                float3 ffTD = PolygonFormFactor(LTD);
                float3 irrTD = PolygonIrradianceFromVectorFormFactor(ffTD) * win;
                if (hasCookie)
                    irrTD *= SampleAreaLightCookie(light.cookieScaleOffset, LTD, ffTD, 1.0);
                diffLit += m.transmittance * irrTD;
            }
        }
        if (lobes & 2u)
        {
            float4x3 LS = mul(verts, ltcSpec);
            float3 ffS = PolygonFormFactor(LS);
            float3 irrS = PolygonIrradianceFromVectorFormFactor(ffS) * win;
            if (hasCookie)
                irrS *= SampleAreaLightCookie(light.cookieScaleOffset, LS, ffS, m.perceptualRoughness);
            specLit = specularFGD * irrS;

            if (m.hasCoat)
            {
                float4x3 LSCC = mul(verts, ltcCoat);
                float3 ffC = PolygonFormFactor(LSCC);
                float3 irrC = PolygonIrradianceFromVectorFormFactor(ffC) * win;
                if (hasCookie)
                    irrC *= SampleAreaLightCookie(light.cookieScaleOffset, LSCC, ffC, CLEAR_COAT_PERCEPTUAL_ROUGHNESS);
                diffLit *= (1.0 - coatIblF);
                specLit = specLit * (1.0 - coatIblF) + coatIblF * irrC;
            }
        }
    }

    return (diffLit * m.diffuse + specLit) * light.colorLayers.rgb;
}

// --- Native HDRP Height Fog & Mip Sky Fog ---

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

float3 GetHdrpFogColor(float3 V, float dist)
{
    float3 col = _FogColorAndMode.rgb;
    if (_FogColorAndMode.a > 0.5)
    {
        float t = saturate((dist - _FogMipAndMaxDist.x) / max(_FogMipAndMaxDist.y - _FogMipAndMaxDist.x, 1e-5));
        float mip = (1.0 - _FogMipAndMaxDist.z * t) * _SkyBackgroundColor.a;
        col *= max(_EnvironmentCube.SampleLevel(_EnvironmentSampler, -V, mip).rgb, 0.0);
    }
    return col;
}

float ResolveSceneExposureMultiplier()
{
    float resultExp = _ExposureMultiplier;
    if (_ExposureMultiplier < 0.0)
    {
        float gpuExp = _ExposureTexture.Load(int3(0, 0, 0)).x;
        resultExp = (gpuExp == gpuExp && gpuExp > 0.0 && gpuExp < 1e6) ? gpuExp : 1.0;
    }
    return resultExp;
}

float3 ApplyHdrpFog(float3 preExposedScene, float3 V, float dist, float expMul)
{
    float clampedDist = min(dist, _FogMipAndMaxDist.w);
    float od = OpticalDepthHeightFog(
        _FogHeightAndExtinction.w,
        _FogHeightAndExtinction.x,
        _FogHeightAndExtinction.y,
        _FogHeightAndExtinction.z,
        -V.y,
        clampedDist);
    float tr = exp(-od);
    float3 fogCol = GetHdrpFogColor(V, clampedDist) * expMul;
    return preExposedScene * tr + fogCol * (1.0 - tr);
}

// --- Spatial Box-Projected Multi-Probe IBL ---

float PerceptualRoughnessToMip(float pr, float maxMip)
{
    return pr * (1.7 - 0.7 * pr) * maxMip;
}

void EvalReflectionProbesAndSky(
    float3 positionRWS, float3 N, float3 V, float3 R, float3 coatR,
    float iblPr, uint layers, bool hasCoat,
    out float3 baseEnvRad, out float3 coatEnvRad)
{
    baseEnvRad = 0.0;
    coatEnvRad = 0.0;
    float totalW = 0.0;
    float coatTotalW = 0.0;

    // Specular dominant direction blend matching HDRP Lit.hlsl:2027-2032
    float p = iblPr;
    float a = 1.0 - p * p;
    float nv = max(0.0001, saturate(dot(N, V)));
    float lerpFactor = (sqrt(max(a, 0.0)) + p * p) * saturate(a * a + lerp(0.0, a, nv * nv));
    float3 domR = lerp(N, R, lerpFactor);
    float rough = p * p;
    float3 specR = normalize(lerp(domR, R, saturate(smoothstep(0.0, 1.0, rough * rough))));

    [loop] for (uint i = 0u; i < _ActiveProbeCount && totalW < 0.999; ++i)
    {
        HdrpGpuReflectionProbe prb = _ActiveProbes[i];
        if (_UseLightLayers && (prb.layers_MaxMip_Pad.x & layers) == 0u)
            continue;

        uint flags = asuint(prb.blendNeg_Flags.w);
        uint infShape = flags & 3u;
        uint proxyShape = (flags >> 2) & 3u;
        bool useDBR = (flags & 16u) != 0u;

        float3 dPos = positionRWS - prb.infPosRWS_Weight.xyz;
        float3 right = prb.right_InfExtX.xyz;
        float3 up = prb.up_InfExtY.xyz;
        float3 fwd = prb.forward_InfExtZ.xyz;
        float3 infExt = float3(prb.right_InfExtX.w, prb.up_InfExtY.w, prb.forward_InfExtZ.w);
        float3 localPos = float3(dot(dPos, right), dot(dPos, up), dot(dPos, fwd));

        float w;
        if (infShape == 1u)
        {
            float dist = length(localPos);
            if (dist >= infExt.x) continue;
            w = saturate((infExt.x - dist) / prb.blendPos_SliceIdx.x);
        }
        else
        {
            if (any(abs(localPos) >= infExt)) continue;
            float3 dp = (infExt - localPos) / prb.blendPos_SliceIdx.xyz;
            float3 dn = (infExt + localPos) / prb.blendNeg_Flags.xyz;
            w = saturate(min(min(dp.x, min(dp.y, dp.z)), min(dn.x, min(dn.y, dn.z))));
        }
        w = w * w * (3.0 - 2.0 * w) * prb.infPosRWS_Weight.w;
        if (w <= 1e-4) continue;

        float3 proxyExt = prb.proxyExt_MinProjDist.xyz;
        float minProjDist = prb.proxyExt_MinProjDist.w;
        float3 localR = float3(dot(specR, right), dot(specR, up), dot(specR, fwd));
        float projDist = minProjDist;
        float3 sampleDir = specR;
        bool validHit = true;

        if (proxyShape == 0u) // Box proxy
        {
            float3 safeR = float3(
                abs(localR.x) < 1e-6 ? 1e-6 : localR.x,
                abs(localR.y) < 1e-6 ? 1e-6 : localR.y,
                abs(localR.z) < 1e-6 ? 1e-6 : localR.z);
            float3 tMax = (proxyExt - localPos) / safeR;
            float3 tMin = (-proxyExt - localPos) / safeR;
            float3 tPos = max(tMax, tMin);
            projDist = max(minProjDist, min(tPos.x, min(tPos.y, tPos.z)));
            sampleDir = (positionRWS + projDist * specR) - prb.capturePosRWS_Multiplier.xyz;
        }
        else if (proxyShape == 1u) // Sphere proxy
        {
            float b = dot(localR, localPos);
            float c = dot(localPos, localPos) - proxyExt.x * proxyExt.x;
            float disc = b * b - c;
            if (disc < 0.0) validHit = false;
            else
            {
                projDist = max(minProjDist, abs(-b + sqrt(disc)));
                sampleDir = (positionRWS + projDist * specR) - prb.capturePosRWS_Multiplier.xyz;
            }
        }
        if (!validHit) continue;

        float dbr = lerp(clamp(projDist / max(length(sampleDir), 1e-4) * iblPr, 0.0, iblPr), iblPr, iblPr);
        float effPr = useDBR ? dbr : iblPr;
        float maxMip = asfloat(prb.layers_MaxMip_Pad.y);
        float mip = PerceptualRoughnessToMip(effPr, maxMip);
        float sliceIdx = (float)asuint(prb.blendPos_SliceIdx.w);
        float3 rad = max(_ActiveProbeCubes.SampleLevel(_EnvironmentSampler, float4(sampleDir, sliceIdx), mip).rgb, 0.0)
            * prb.capturePosRWS_Multiplier.w;

        float contrib = min(w, 1.0 - totalW);
        baseEnvRad += contrib * rad;
        totalW += contrib;

        if (hasCoat && coatTotalW < 0.999)
        {
            float3 coatSampleDir = coatR;
            if (proxyShape == 0u)
            {
                float3 localCR = float3(dot(coatR, right), dot(coatR, up), dot(coatR, fwd));
                float3 safeCR = float3(
                    abs(localCR.x) < 1e-6 ? 1e-6 : localCR.x,
                    abs(localCR.y) < 1e-6 ? 1e-6 : localCR.y,
                    abs(localCR.z) < 1e-6 ? 1e-6 : localCR.z);
                float3 tPosC = max((proxyExt - localPos) / safeCR, (-proxyExt - localPos) / safeCR);
                float distC = max(minProjDist, min(tPosC.x, min(tPosC.y, tPosC.z)));
                coatSampleDir = (positionRWS + distC * coatR) - prb.capturePosRWS_Multiplier.xyz;
            }
            else if (proxyShape == 1u)
            {
                float3 localCR = float3(dot(coatR, right), dot(coatR, up), dot(coatR, fwd));
                float bC = dot(localCR, localPos);
                float cC = dot(localPos, localPos) - proxyExt.x * proxyExt.x;
                float discC = bC * bC - cC;
                if (discC >= 0.0)
                {
                    float distC = max(minProjDist, abs(-bC + sqrt(discC)));
                    coatSampleDir = (positionRWS + distC * coatR) - prb.capturePosRWS_Multiplier.xyz;
                }
            }
            float3 coatRad = max(_ActiveProbeCubes.SampleLevel(_EnvironmentSampler, float4(coatSampleDir, sliceIdx), 0.0).rgb, 0.0)
                * prb.capturePosRWS_Multiplier.w;
            float coatContrib = min(w, 1.0 - coatTotalW);
            coatEnvRad += coatContrib * coatRad;
            coatTotalW += coatContrib;
        }
    }

    if (_SpecularIblIntensity > 0.0)
    {
        if (totalW < 0.999)
        {
            float skyMip = PerceptualRoughnessToMip(iblPr, _SpecularIblMaxMip);
            float3 skyRad = max(_EnvironmentCube.SampleLevel(_EnvironmentSampler, specR, skyMip).rgb, 0.0) * _SpecularIblIntensity;
            baseEnvRad += (1.0 - totalW) * skyRad;
        }
        if (hasCoat && coatTotalW < 0.999)
        {
            float3 skyCoatRad = max(_EnvironmentCube.SampleLevel(_EnvironmentSampler, coatR, 0.0).rgb, 0.0) * _SpecularIblIntensity;
            coatEnvRad += (1.0 - coatTotalW) * skyCoatRad;
        }
    }
}
#endif

float4 main(float4 screen : SV_Position) : SV_Target
{
    int3 pixel = int3(screen.xy, 0);
#ifdef SCENE_LIGHTING
    if (_SkyOnlyPass != 0u)
    {
        float skyDepth = _SceneDepth.Load(pixel);
        if (skyDepth > 0.0) discard;
        float2 ndcSky = screen.xy * _ScreenSize.zw * float2(2.0, -2.0) + float2(-1.0, 1.0);
        float3 rayDir;
        if (_ViewForward.w > 0.5)
        {
            rayDir = normalize(-_ViewForward.xyz);
        }
        else
        {
            float4 farPos = mul(_InvViewProjMatrix, float4(ndcSky, 0.0, 1.0));
            rayDir = normalize(farPos.xyz / farPos.w);
        }
        float3 skyRadiance = (_SkyClearMode == 1u)
            ? _SkyBackgroundColor.rgb
            : max(_EnvironmentCube.SampleLevel(_EnvironmentSampler, rayDir, 0.0).rgb, 0.0);
        float expMulSky = ResolveSceneExposureMultiplier();
        float3 skyPreExposed = skyRadiance * expMulSky;
        if (_FogEnabled != 0u)
            skyPreExposed = ApplyHdrpFog(skyPreExposed, -rayDir, _FogMipAndMaxDist.w, expMulSky);
        return float4(skyPreExposed, 1.0);
    }
#endif

    float4 specular = _GBufferTexture2.Load(pixel);
    if (specular.r < 0.0) discard;
    float4 gbuffer0 = _GBufferTexture0.Load(pixel);
    float4 normalRoughness = _GBufferTexture1.Load(pixel);
    float3 result = _GBufferTexture3.Load(pixel).rgb;
    if (result.r == 2048.0 && result.b == 1024.0) result = 0.0;

    float depth = 0.5;
    uint layers = 0xFFFFu, sunLayers = 0xFFFFu, sunLobes = 3u;
#ifdef SCENE_LIGHTING
    uint hdrpGen = asuint(_DirectionalShadowParams.w);
    if (hdrpGen == 0u) hdrpGen = 14u;
    depth = _SceneDepth.Load(pixel);
    if (_UseLightLayers)
    {
        float4 layerTex = _LightLayersTexture.Load(pixel);
        layers = (hdrpGen >= 17u)
            ? (((uint)(layerTex.x * 255.5) << 8) | (uint)(layerTex.y * 255.5))
            : (uint)(layerTex.a * 255.5);
    }
    sunLayers = _UseLightLayers ? _DirectionalLightLayerMask : 0xFFFFu;
    sunLobes = _DirectionalLobes;
#else
    uint hdrpGen = _HdrpGeneration != 0u ? _HdrpGeneration : 14u;
    #ifdef LIGHT_LAYERS
    float4 layerTex = _LightLayersTexture.Load(pixel);
    layers = (hdrpGen >= 17u)
        ? (((uint)(layerTex.x * 255.5) << 8) | (uint)(layerTex.y * 255.5))
        : (uint)(layerTex.a * 255.5);
    sunLayers = _DirectionalLightLayerMask;
    #endif
#endif

    float2 ndc = screen.xy * _ScreenSize.zw * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 position = mul(_InvViewProjMatrix, float4(ndc, depth, 1.0));
    float3 positionRWS = position.xyz / position.w;
    float3 V = _ViewForward.w > 0.0 ? _ViewForward.xyz : -normalize(positionRWS);
    float3 N = DecodeNormal(normalRoughness.rgb);
    float nv = max(0.0001, saturate(dot(N, V)));

    // Decode GBuffer2.a (HDRP 12/14 PackFloatInt8bit vs HDRP 17 bit-packed layout)
    uint materialFeatureId = 0u;
    float coatMask = 0.0;
    bool coloredTransmission = false;
    uint packed2a = (uint)clamp(floor(specular.a * 255.0 + 0.5), 0.0, 255.0);
    if (hdrpGen >= 17u)
    {
        materialFeatureId = packed2a & 7u;
        coloredTransmission = (materialFeatureId == 2u) && ((packed2a & 8u) != 0u);
        if (materialFeatureId == 2u)
            coatMask = coloredTransmission ? 0.0 : ((packed2a >> 4) & 15u) * (1.0 / 15.0);
        else
            coatMask = ((packed2a >> 3) & 31u) * (1.0 / 31.0);
    }
    else
    {
        UnpackFloatInt8bit(specular.a, 8.0, coatMask, materialFeatureId);
    }

    MaterialBSDF mat = (MaterialBSDF)0;
    mat.N = N;
    mat.perceptualRoughness = saturate(normalRoughness.a);
    mat.coatMask = coatMask;
    mat.hasCoat = coatMask > 0.0;

    if (materialFeatureId == 1u || materialFeatureId == 2u || materialFeatureId == 3u)
    {
        mat.diffuse = gbuffer0.rgb;
        mat.specularOcclusion = specular.r;
        mat.hasTransmission = (materialFeatureId == 2u || materialFeatureId == 3u);
        if (coloredTransmission)
        {
            uint gByte = (uint)clamp(floor(specular.g * 255.0 + 0.5), 0.0, 255.0);
            uint bByte = (uint)clamp(floor(specular.b * 255.0 + 0.5), 0.0, 255.0);
            uint rgb20 = (gByte << 12) | (bByte << 4) | (packed2a >> 4);
            mat.transmittance = float3(
                (float)(rgb20 & 0x7Fu) * (1.0 / 127.0),
                (float)((rgb20 >> 7) & 0x7Fu) * (1.0 / 127.0),
                (float)((rgb20 >> 14) & 0x3Fu) * (1.0 / 63.0));
            mat.f0 = 0.02777778;
        }
        else
        {
            float transMaskRaw;
            uint profileIdx;
            UnpackFloatInt8bit(specular.b, 16.0, transMaskRaw, profileIdx);
            float transMask = (hdrpGen <= 12u) ? 1.0 : transMaskRaw;
#ifdef SCENE_LIGHTING
            uint pid = min(profileIdx, 15u);
            float4 dpTintF0 = _DpTransmissionTintsAndFresnel0[pid];
            mat.f0 = dpTintF0.aaa;
            if (mat.hasTransmission)
            {
                float2 remap = _DpWorldScalesAndThicknessRemaps[pid].zw;
                float thickness = remap.x + remap.y * specular.g;
                float3 S = _DpShapeParamsAndMaxScatterDists[pid].rgb;
                float3 exp13 = exp2((-LOG2_E / 3.0) * thickness * S);
                mat.transmittance = dpTintF0.rgb * (exp13 * (exp13 * exp13 + 3.0)) * transMask;
            }
#else
            mat.f0 = 0.04;
            if (mat.hasTransmission)
                mat.transmittance = (0.25 * exp2(-specular.g * 2.0)) * transMask;
#endif
        }
    }
    else if (materialFeatureId == 4u)
    {
        mat.hasAniso = true;
        mat.anisotropy = specular.r * 2.0 - 1.0;
        float metallic;
        uint tangentFlags;
        UnpackFloatInt8bit(specular.b, 8.0, metallic, tangentFlags);
        mat.diffuse = gbuffer0.rgb * (1.0 - metallic);
        mat.f0 = lerp(0.04, gbuffer0.rgb, metallic);
        mat.specularOcclusion = gbuffer0.a;

        float3x3 frame = GetLocalFrame(N);
        float sinOrCos = (0.5 / 256.0 * rsqrt(2.0)) + (255.0 / 256.0 * rsqrt(2.0)) * specular.g;
        float cosOrSin = sqrt(max(0.0, 1.0 - sinOrCos * sinOrCos));
        bool storeSin = tangentFlags != 0u;
        float sinFrame = storeSin ? sinOrCos : cosOrSin;
        float cosFrame = storeSin ? cosOrSin : sinOrCos;
        mat.T = normalize(sinFrame * frame[1] + cosFrame * frame[0]);
        mat.B = cross(N, mat.T);
    }
    else if (materialFeatureId == 5u)
    {
        mat.hasIrid = true;
        mat.iridescenceMask = specular.r;
        float iridThickness = specular.g;
        float metallic;
        uint unusedFlags;
        UnpackFloatInt8bit(specular.b, 8.0, metallic, unusedFlags);
        mat.diffuse = gbuffer0.rgb * (1.0 - metallic);
        mat.f0 = lerp(0.04, gbuffer0.rgb, metallic);
        mat.specularOcclusion = gbuffer0.a;

        float viewAngle = nv;
        float topIor = 1.0;
        if (mat.hasCoat)
        {
            topIor = lerp(1.0, CLEAR_COAT_IOR, coatMask);
            viewAngle = sqrt(max(0.0, 1.0 + Sq(1.0 / topIor) * (Sq(dot(N, V)) - 1.0)));
        }
        if (mat.iridescenceMask > 0.0)
        {
            float3 iridF = EvalIridescence(topIor, viewAngle, iridThickness, mat.f0);
            mat.f0 = lerp(mat.f0, iridF, mat.iridescenceMask);
        }
    }
    else
    {
        mat.diffuse = gbuffer0.rgb;
        mat.specularOcclusion = gbuffer0.a;
        mat.f0 = FastSRGBToLinear(specular.rgb);
    }

    if (mat.hasCoat)
    {
        float ieta = lerp(1.0, CLEAR_COAT_IETA, coatMask);
        float baseR = max(0.002, mat.perceptualRoughness * mat.perceptualRoughness);
        float sigma = 2.0 / max(baseR * baseR, 1e-6) - 2.0;
        float rMod = sqrt(2.0 / max(sigma * ieta * ieta + 2.0, 1e-6));
        mat.perceptualRoughness = sqrt(clamp(rMod, 0.002, 1.0));
        mat.f0 = lerp(mat.f0, saturate(-0.0256868 + mat.f0 * (0.326846 + (0.978946 - 0.283835 * mat.f0) * mat.f0)), coatMask);
    }

    if (mat.hasAniso)
    {
        float baseRoughness = max(0.002, Sq(mat.perceptualRoughness));
        mat.roughnessT = max(0.002, baseRoughness * (1.0 + mat.anisotropy));
        mat.roughnessB = max(0.002, baseRoughness * (1.0 - mat.anisotropy));
        float TdotV = dot(mat.T, V);
        float BdotV = dot(mat.B, V);
        mat.partLambdaV = length(float3(mat.roughnessT * TdotV, mat.roughnessB * BdotV, nv));
    }

    float3 direct = 0.0;
    if ((layers & sunLayers) && any(_LightColor0.rgb))
    {
        float3 sunLit = DirectLightingBSDF(mat, V, _WorldSpaceLightPos0.xyz, sunLobes, _WorldSpaceLightPos0.w);
        if (any(sunLit))
        {
            float3 sunShadow = 1.0;
#ifdef SCENE_LIGHTING
            float rawShadow = 1.0;
            bool hasShadow = false;
            int dirShadowIdx = asint(_DirectionalShadowParams.x);
            uint cascadeCount = asuint(_DirectionalShadowParams.y);
            if (dirShadowIdx >= 0 && cascadeCount > 0u && _DirectionalShadowTintDimmer.a > 0.0)
            {
                rawShadow = EvalDirectionalShadow(dirShadowIdx, cascadeCount, positionRWS, N);
                hasShadow = true;
            }
            if (_ContactShadowParams2.z > 0.5 && dot(N, _WorldSpaceLightPos0.xyz) > 0.0)
            {
                float cs = EvalContactShadow(positionRWS, _WorldSpaceLightPos0.xyz, screen.xy);
                if (hasShadow)
                    rawShadow = min(rawShadow, cs);
                else
                    sunShadow = cs.xxx;
            }
            if (hasShadow)
                sunShadow = ApplyHdrpShadowTint(rawShadow, _DirectionalShadowTintDimmer.a, _DirectionalShadowTintDimmer.rgb, _DirectionalShadowParams.z);
#endif
            direct += _LightColor0.rgb * sunShadow * sunLit;
        }
    }

#ifdef SCENE_LIGHTING
    // Preintegrated FGD (shared by Area Lights + IBL)
    float2 fgdUv = float2(sqrt(nv), mat.perceptualRoughness) * (63.0 / 64.0) + (0.5 / 64.0);
    float4 fgd = _PreIntegratedFGD.SampleLevel(_EnvironmentSampler, fgdUv, 0.0);
    float3 specularFGD = lerp(fgd.xxx, fgd.yyy, mat.f0);
    float diffuseFGD = fgd.z + 0.5;
    float coatIblF = mat.hasCoat ? (F_Schlick1(CLEAR_COAT_F0, nv) * coatMask) : 0.0;

    bool ltcReady = false;
    float3x3 orthoBasis = (float3x3)0;
    float3x3 ltcDiff = (float3x3)0;
    float3x3 ltcSpec = (float3x3)0;
    float3x3 ltcCoat = (float3x3)0;

    const uint tileSize = 16;
    uint2 grid = ((uint2)_ScreenSize.xy + tileSize - 1) / tileSize;
    uint2 tile = (uint2)screen.xy / tileSize;
    uint tileIndex = tile.y * grid.x + tile.x;
    [loop] for (uint word = 0; word < _LightTileWords; word++)
    {
        uint mask = _LightTileMasks[word * grid.x * grid.y + tileIndex];
        [loop] while (mask != 0)
        {
            uint i = word * 32 + firstbitlow(mask);
            mask &= mask - 1;
            SceneLight light = _Lights[i];
            if (_UseLightLayers && !(layers & asuint(light.colorLayers.w))) continue;

            uint lightType = asuint(light.shadowMeta.y);
            if (lightType == 5u || lightType == 6u || lightType == 7u)
            {
                if (!ltcReady)
                {
                    orthoBasis = GetOrthoBasisViewNormal(V, N, dot(N, V));
                    float cosThetaParam = sqrt(max(0.0, 1.0 - nv));
                    float2 ltcUv = float2(mat.perceptualRoughness, cosThetaParam) * (63.0 / 64.0) + (0.5 / 64.0);
                    ltcSpec = LoadLtcMatrix(ltcUv, 0.0);
                    ltcDiff = LoadLtcMatrix(ltcUv, 1.0);
                    if (mat.hasCoat)
                    {
                        float2 coatUv = float2(CLEAR_COAT_PERCEPTUAL_ROUGHNESS, cosThetaParam) * (63.0 / 64.0) + (0.5 / 64.0);
                        ltcCoat = LoadLtcMatrix(coatUv, 0.0);
                    }
                    ltcReady = true;
                }
                direct += EvalAreaLight(light, lightType, positionRWS, mat, orthoBasis, ltcDiff, ltcSpec, ltcCoat, diffuseFGD, specularFGD, coatIblF);
                continue;
            }

            float3 L = light.positionRange.xyz;
            float attenuation = 1.0;
            float3 cookieColor = 1.0;

            if (light.positionRange.w >= 0.0)
            {
                float3 lightToSample = positionRWS - light.positionRange.xyz;
                float z = dot(lightToSample, light.forwardAngleScale.xyz);
                float range = light.shadowMeta.w;

                if (lightType == 4u) // ProjectorBox (orthographic, no 1/d^2 falloff)
                {
                    if (z <= 0.0 || z >= range) continue;
                    float win = saturate(light.attenuation.y - Sq(z * z * light.positionRange.w));
                    if (win <= 0.0) continue;
                    attenuation = win * win;
                    L = -light.forwardAngleScale.xyz;
                }
                else
                {
                    float3 toLight = -lightToSample;
                    float distSq = dot(toLight, toLight);
                    float win = saturate(light.attenuation.y - Sq(distSq * light.positionRange.w));
                    if (win <= 0.0) continue;
                    float invFalloff = rsqrt(max(1e-12, distSq + light.attenuation.z));
                    float angle = 1.0;
                    if (lightType == 2u)
                    {
                        float cosFwd = z * invFalloff;
                        angle = saturate(cosFwd * light.forwardAngleScale.w + light.attenuation.x);
                        if (angle <= 0.0) continue;
                    }
                    L = toLight * rsqrt(max(1e-12, distSq));
                    float a = min(invFalloff, 100.0) * win * angle;
                    attenuation = a * a;
                }

                uint cookieMode = asuint(light.upCookieMode.w);
                if (lightType == 3u || lightType == 4u || (lightType == 2u && cookieMode != 0u))
                {
                    float perspZ = (lightType != 4u) ? z : 1.0;
                    if (lightType != 4u && perspZ <= 1e-5) continue;
                    float2 posCS = float2(dot(lightToSample, light.rightIesCut.xyz), dot(lightToSample, light.upCookieMode.xyz)) / perspZ;
                    float boxBound = max(max(abs(posCS.x), abs(posCS.y)), abs(z - 0.5 * range) - 0.5 * range + 1.0);
                    if (boxBound > 1.0) continue;
                    if (lightType == 2u && dot(posCS, posCS) > light.rightIesCut.w * light.rightIesCut.w) continue;
                    if (cookieMode != 0u && light.cookieScaleOffset.x > 0.0)
                    {
                        float2 uv = posCS * 0.5 + 0.5;
                        uv = (cookieMode == 2u) ? frac(uv) : saturate(uv);
                        cookieColor = SampleCookie2D(uv, light.cookieScaleOffset, 0.0);
                    }
                }
                else if (lightType == 1u && cookieMode != 0u && light.cookieScaleOffset.x > 0.0)
                {
                    float3 dirLS = float3(
                        dot(lightToSample, light.rightIesCut.xyz),
                        dot(lightToSample, light.upCookieMode.xyz),
                        dot(lightToSample, light.forwardAngleScale.xyz));
                    cookieColor = SamplePointCookie(dirLS, light.cookieScaleOffset);
                }
            }

            float3 lit = DirectLightingBSDF(mat, V, L, asuint(light.attenuation.w), 0.002);
            if (any(lit))
            {
                float3 punctualShadow = 1.0;
                int shadowIndex = asint(light.shadowMeta.x);
                if (shadowIndex >= 0 && light.shadowTintDimmer.a > 0.0 && light.positionRange.w >= 0.0)
                {
                    float rawShadow = EvalPunctualShadow(shadowIndex, lightType, positionRWS, N);
                    punctualShadow = ApplyHdrpShadowTint(rawShadow, light.shadowTintDimmer.a, light.shadowTintDimmer.rgb, light.shadowMeta.z);
                }
                direct += light.colorLayers.rgb * cookieColor * attenuation * punctualShadow * lit;
            }
        }
    }

    float3 specularIbl = 0.0;
    if ((_ActiveProbeCount > 0u || _SpecularIblIntensity > 0.0) && (!_UseLightLayers || (layers & _ReflectionLightingLayers) != 0u))
    {
        float iblPr = mat.perceptualRoughness;
        float3 iblN = N;
        if (mat.hasAniso)
        {
            float3 grainDir = (mat.anisotropy >= 0.0) ? mat.B : mat.T;
            float3 grainNormal = SafeNormalize3(V - grainDir * dot(V, grainDir));
            float stretch = abs(mat.anisotropy) * saturate(1.5 * sqrt(iblPr));
            iblN = normalize(lerp(N, grainNormal, stretch));
            iblPr = iblPr * saturate(1.2 - abs(mat.anisotropy));
        }

        float3 R = reflect(-V, iblN);
        float3 coatR = reflect(-V, N);
        float3 baseEnvRad, coatEnvRad;
        EvalReflectionProbesAndSky(positionRWS, N, V, R, coatR, iblPr, layers, mat.hasCoat, baseEnvRad, coatEnvRad);

        float3 envContrib = baseEnvRad * specularFGD;
        if (mat.hasCoat)
            envContrib = envContrib * Sq(1.0 - coatIblF) + coatEnvRad * coatIblF;
        specularIbl = envContrib * mat.specularOcclusion;
    }

    float ssao = 1.0;
    float directAo = 1.0;
    if (_ContactShadowParams2.w >= 0.0)
    {
        float2 ssaoUv = screen.xy * _ScreenSize.zw;
        float invAo = _AmbientOcclusionTexture.SampleLevel(_EnvironmentSampler, float3(ssaoUv, 0.0), 0.0).x;
        ssao = saturate(1.0 - invAo);
        directAo = lerp(1.0, ssao, saturate(_ContactShadowParams2.w));
    }

    float expMul = ResolveSceneExposureMultiplier();
    result = result * ssao + (direct * directAo + specularIbl * ssao) * expMul;
    if (_FogEnabled != 0u)
    {
        float fragDist = length(positionRWS);
        result = ApplyHdrpFog(result, V, fragDist, expMul);
    }
#else
    result += direct;
#endif
    return float4(result, 1.0);
}
