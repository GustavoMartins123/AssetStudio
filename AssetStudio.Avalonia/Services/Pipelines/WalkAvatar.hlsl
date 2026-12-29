struct WalkAvatarVsIn
{
    float4 Position : POSITION0;
    float4 Normal : NORMAL0;
    float4 SmoothNormal : TEXCOORD1;
    float4 Uv : TEXCOORD0;
    float4 BlendWeights : BLENDWEIGHT0;
    uint4 BlendIndices : BLENDINDICES0;
};

struct WalkBoneMatrix
{
    float4 R0;
    float4 R1;
    float4 R2;
    float4 R3;
};

struct WalkAvatarLocalLightGpu
{
    float4 PosRange;
    float4 ColorType;
    float4 SpotDirCosOuter;
    float4 SpotParams;
};

cbuffer WalkAvatarFrameCb : register(b0)
{
    row_major float4x4 ViewProj;
    row_major float4x4 PrevViewProj;
    float4 CameraPos;
    float4 LightDir;
    float4 LightColor;
    float4 AmbientSky;
    float4 AmbientEquator;
    float4 AmbientGround;
    float4 FogParams;
    float4 FogColor;
    float4 CameraForward;
    float4 ShadowParams;
    float4 ShadowMapSize;
    float4 ShadowTint;
    float4 CascadeSplitSpheres[4];
    float4 CascadeSplitSqRadii;
    float4 CascadeBorders;
    float4 CascadeParams;
    float4 ShadowTileRects[4];
    row_major float4x4 WorldToShadow[4];
    float4 SHAr;
    float4 SHAg;
    float4 SHAb;
    float4 SHBr;
    float4 SHBg;
    float4 SHBb;
    float4 SHC;
};

cbuffer WalkAvatarObjectCb : register(b1)
{
    row_major float4x4 ObjectToWorld;
    row_major float4x4 WorldToObject;
    row_major float4x4 PrevObjectToWorld;
    float4 ObjectFlags;
    float4 PrevObjectFlags;
};

cbuffer WalkAvatarMaterialCb : register(b2)
{
    float4 BaseColorFactor;
    float4 MaterialParams;
    float4 MaterialFlags;
};

cbuffer WalkAvatarContactShadowCb : register(b4)
{
    row_major float4x4 ContactModelViewProj;
    float4 ContactShadowParams;
    float4 ContactFeetPos;
    float4 ContactFootStrengths;
};

cbuffer WalkAvatarShadowCb : register(b0)
{
    row_major float4x4 ShadowLightViewProj;
    row_major float4x4 ShadowObjectToWorld;
    float4 ShadowBiasParams;
    float4 ShadowLightDir;
    float4 ShadowCutoff;
};

Texture2D<float4> BaseColorMap : register(t0);
Texture2D<float4> MetallicRoughnessMap : register(t1);
Texture2D<float4> NormalMap : register(t2);
Texture2D<float> ShadowMap : register(t3);
StructuredBuffer<WalkBoneMatrix> SkinMatrices : register(t4);
StructuredBuffer<WalkBoneMatrix> PrevSkinMatrices : register(t5);
StructuredBuffer<WalkAvatarLocalLightGpu> LocalLights : register(t6);

SamplerState LinearWrapSampler : register(s0);
SamplerComparisonState ShadowCmpSampler : register(s1);

float4x4 LoadBoneMatrix(StructuredBuffer<WalkBoneMatrix> palette, uint index, uint jointCount)
{
    if (jointCount == 0u)
    {
        return float4x4(
            1.0, 0.0, 0.0, 0.0,
            0.0, 1.0, 0.0, 0.0,
            0.0, 0.0, 1.0, 0.0,
            0.0, 0.0, 0.0, 1.0);
    }
    uint safeIdx = min(index, jointCount - 1u);
    WalkBoneMatrix bm = palette[safeIdx];
    return float4x4(bm.R0, bm.R1, bm.R2, bm.R3);
}

float4x4 ComputeSkinMatrix(StructuredBuffer<WalkBoneMatrix> palette, uint4 indices, float4 weights, float hasSkin, float jointCountFloat)
{
    uint jointCount = (uint)max(0.0, round(jointCountFloat));
    if (hasSkin < 0.5 || jointCount == 0u)
    {
        return float4x4(
            1.0, 0.0, 0.0, 0.0,
            0.0, 1.0, 0.0, 0.0,
            0.0, 0.0, 1.0, 0.0,
            0.0, 0.0, 0.0, 1.0);
    }
    float4x4 m0 = LoadBoneMatrix(palette, indices.x, jointCount);
    float4x4 m1 = LoadBoneMatrix(palette, indices.y, jointCount);
    float4x4 m2 = LoadBoneMatrix(palette, indices.z, jointCount);
    float4x4 m3 = LoadBoneMatrix(palette, indices.w, jointCount);
    return m0 * weights.x + m1 * weights.y + m2 * weights.z + m3 * weights.w;
}

float3 TransformNormalRowVec(float3 n, float3x3 m)
{
    float3 c0 = cross(m[1], m[2]);
    float3 c1 = cross(m[2], m[0]);
    float3 c2 = cross(m[0], m[1]);
    float det = dot(m[0], c0);
    if (abs(det) > 1e-8)
    {
        return n.x * c0 + n.y * c1 + n.z * c2;
    }
    return mul(n, m);
}

float3 LinearToSrgb(float3 lin)
{
    float3 c = max(lin, 0.0);
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(max(c, 1e-6), 1.0 / 2.4) - 0.055;
    return lerp(lo, hi, step(0.0031308, c));
}

float3 SanitizeNonNeg(float3 v)
{
    bool3 ok = (v >= -3.402823e38) && (v <= 3.402823e38);
    return max(ok ? v : 0.0, 0.0);
}

float3 ApplySceneFog(float3 color, float3 rws)
{
    int fogMode = (int)round(AmbientGround.w);
    if (fogMode <= 0)
    {
        return color;
    }

    float dist = FogColor.w > 0.5
        ? length(rws)
        : max(0.0, dot(rws, CameraForward.xyz));
    float fogFactor = 1.0;
    if (fogMode == 1)
    {
        fogFactor = saturate(dist * FogParams.z + FogParams.w);
    }
    else if (fogMode == 2)
    {
        float f = max(0.0, FogParams.y * dist);
        fogFactor = saturate(exp2(-f));
    }
    else
    {
        float f = max(0.0, FogParams.x * dist);
        fogFactor = saturate(exp2(-(f * f)));
    }
    return lerp(SanitizeNonNeg(FogColor.rgb), color, fogFactor);
}

float3 EvalShIrradiance(float3 normalWS)
{
    float4 n4 = float4(normalWS, 1.0);
    float3 l1 = float3(dot(SHAr, n4), dot(SHAg, n4), dot(SHAb, n4));
    float4 vB = normalWS.xyzz * normalWS.yzzx;
    float3 l2 = float3(dot(SHBr, vB), dot(SHBg, vB), dot(SHBb, vB));
    float vC = normalWS.x * normalWS.x - normalWS.y * normalWS.y;
    return SanitizeNonNeg(l1 + l2 + SHC.rgb * vC);
}

float ComputeLocalLightAtten(float distSq, float dist, float range)
{
    if (range <= 1e-4 || dist >= range)
    {
        return 0.0;
    }
    float ratio = dist / range;
    float r2 = ratio * ratio;
    float win = saturate(1.0 - r2 * r2);
    return (win * win) / max(distSq, 0.01);
}

float3 PerturbNormal(float3 N, float3 rws, float2 uv, float strength)
{
    float3 mapN = NormalMap.Sample(LinearWrapSampler, uv).xyz * 2.0 - 1.0;
    mapN.xy *= strength;
    float3 dp1 = ddx(rws);
    float3 dp2 = ddy(rws);
    float2 duv1 = ddx(uv);
    float2 duv2 = ddy(uv);
    float3 dp2perp = cross(dp2, N);
    float3 dp1perp = cross(N, dp1);
    float3 T = dp2perp * duv1.x + dp1perp * duv2.x;
    float3 B = dp2perp * duv1.y + dp1perp * duv2.y;
    float maxLenSq = max(dot(T, T), dot(B, B));
    if (maxLenSq <= 1e-10)
    {
        return N;
    }
    float invMax = rsqrt(maxLenSq);
    float3x3 tbn = float3x3(T * invMax, B * invMax, N);
    return normalize(mul(mapN, tbn));
}

float3 EvalCookTorrancePbr(float3 N, float3 V, float3 L, float3 radiance, float3 baseColor, float metallic, float roughness, float3 F0)
{
    float NdotL = max(dot(N, L), 0.0);
    if (NdotL <= 1e-5)
    {
        return 0.0;
    }
    float3 H = normalize(V + L);
    float NdotV = max(dot(N, V), 1e-3);
    float NdotH = max(dot(N, H), 0.0);
    float HdotV = max(dot(H, V), 0.0);

    float a = roughness * roughness;
    float a2 = max(a * a, 1e-4);
    float denom = NdotH * NdotH * (a2 - 1.0) + 1.0;
    float D = a2 / max(3.14159265 * denom * denom, 1e-5);

    float k = roughness + 1.0;
    k = (k * k) * 0.125;
    float gV = NdotV / (NdotV * (1.0 - k) + k);
    float gL = NdotL / (NdotL * (1.0 - k) + k);
    float G = gV * gL;

    float3 F = F0 + (1.0 - F0) * pow(max(1.0 - HdotV, 0.0), 5.0);
    float3 specular = (D * G * F) / max(4.0 * NdotV * NdotL, 1e-4);
    float3 kD = (1.0 - F) * (1.0 - metallic);
    float3 diffuse = kD * baseColor * 0.31830989;
    return (diffuse + specular) * radiance * NdotL;
}

float SampleShadowAttenuationSingle(float2 uv, float compareDepth, float2 tileMin, float2 tileMax, bool soft)
{
    float2 invAtlas = ShadowMapSize.xy;
    float2 uvMin = tileMin + 0.5 * invAtlas;
    float2 uvMax = tileMax - 0.5 * invAtlas;
    if (any(uv < tileMin) || any(uv > tileMax) || compareDepth <= 0.0 || compareDepth >= 1.0)
    {
        return 1.0;
    }
    if (!soft)
    {
        return ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv, uvMin, uvMax), compareDepth);
    }
    float sum = 0.0;
    sum += ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2(-1.0, -1.0) * invAtlas, uvMin, uvMax), compareDepth) * 1.0;
    sum += ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2( 0.0, -1.0) * invAtlas, uvMin, uvMax), compareDepth) * 2.0;
    sum += ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2( 1.0, -1.0) * invAtlas, uvMin, uvMax), compareDepth) * 1.0;
    sum += ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2(-1.0,  0.0) * invAtlas, uvMin, uvMax), compareDepth) * 2.0;
    sum += ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv,                                uvMin, uvMax), compareDepth) * 4.0;
    sum += ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2( 1.0,  0.0) * invAtlas, uvMin, uvMax), compareDepth) * 2.0;
    sum += ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2(-1.0,  1.0) * invAtlas, uvMin, uvMax), compareDepth) * 1.0;
    sum += ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2( 0.0,  1.0) * invAtlas, uvMin, uvMax), compareDepth) * 2.0;
    sum += ShadowMap.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2( 1.0,  1.0) * invAtlas, uvMin, uvMax), compareDepth) * 1.0;
    return sum * (1.0 / 16.0);
}

int SelectCascadeIndex(float3 rwsPos)
{
    int cascadeCount = clamp((int)round(CascadeParams.x), 1, 4);
    [unroll] for (int i = 0; i < 4; ++i)
    {
        if (i >= cascadeCount)
        {
            break;
        }
        float3 d = rwsPos - CascadeSplitSpheres[i].xyz;
        if (dot(d, d) < CascadeSplitSqRadii[i])
        {
            return i;
        }
    }
    return -1;
}

float SampleWalkAvatarShadow(float3 rws, float3 worldNormal)
{
    int shadowMode = (int)round(AmbientEquator.w);
    if (shadowMode <= 0 || ShadowParams.x <= 1e-5)
    {
        return 1.0;
    }

    int cascadeIdx = 0;
    if (shadowMode >= 2)
    {
        cascadeIdx = SelectCascadeIndex(rws);
        if (cascadeIdx < 0)
        {
            return 1.0;
        }
    }

    float3 biasedPos = rws + worldNormal * ShadowParams.z;
    float4 shadowCoord = mul(float4(biasedPos, 1.0), WorldToShadow[cascadeIdx]);
    if (abs(shadowCoord.w) <= 1e-6)
    {
        return 1.0;
    }
    float3 ndc = shadowCoord.xyz / shadowCoord.w;
    float2 tileMin = ShadowTileRects[cascadeIdx].xy;
    float2 tileMax = ShadowTileRects[cascadeIdx].zw;
    float compareDepth = ndc.z + ShadowParams.w;
    bool soft = ShadowParams.y > 0.5;
    float rawShadow = SampleShadowAttenuationSingle(ndc.xy, compareDepth, tileMin, tileMax, soft);

    float camDist = length(rws);
    float fade = 1.0;
    if (CascadeParams.y > 1e-6)
    {
        fade = saturate(1.0 - (camDist * camDist * CascadeParams.y + CascadeParams.z));
    }
    return lerp(1.0, rawShadow, fade);
}

struct WalkAvatarMainVsOut
{
    float4 Position : SV_Position;
    float3 RwsPos : TEXCOORD0;
    float3 WorldNormal : TEXCOORD1;
    float3 WorldSmoothNormal : TEXCOORD2;
    float3 AvatarForward : TEXCOORD3;
    float2 Uv : TEXCOORD4;
    float DetSign : TEXCOORD5;
};

WalkAvatarMainVsOut WalkAvatarMainVs(WalkAvatarVsIn input)
{
    float4x4 skinMat = ComputeSkinMatrix(SkinMatrices, input.BlendIndices, input.BlendWeights, ObjectFlags.x, ObjectFlags.w);
    float4x4 combined = mul(skinMat, ObjectToWorld);
    float3x3 m3 = (float3x3)combined;
    float det = determinant(m3);
    float4 worldRws = mul(float4(input.Position.xyz, 1.0), combined);
    float3 rws = worldRws.xyz;

    WalkAvatarMainVsOut o;
    o.Position = mul(worldRws, ViewProj);
    o.RwsPos = rws;
    o.WorldNormal = TransformNormalRowVec(input.Normal.xyz, m3);
    o.WorldSmoothNormal = TransformNormalRowVec(input.SmoothNormal.xyz, m3);
    o.AvatarForward = mul(float3(0.0, 0.0, 1.0), (float3x3)ObjectToWorld);
    o.Uv = input.Uv.xy;
    o.DetSign = det < 0.0 ? -1.0 : 1.0;
    return o;
}

float4 WalkAvatarMainPs(WalkAvatarMainVsOut input, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    float3 rawN = dot(input.WorldNormal, input.WorldNormal) > 1e-10 ? normalize(input.WorldNormal) : float3(0.0, 1.0, 0.0);
    float3 smoothN = dot(input.WorldSmoothNormal, input.WorldSmoothNormal) > 1e-10 ? normalize(input.WorldSmoothNormal) : rawN;
    float facingSign = (isFrontFace ? 1.0 : -1.0) * input.DetSign;
    if (facingSign < 0.0)
    {
        rawN = -rawN;
        smoothN = -smoothN;
    }

    float4 baseSample = float4(1.0, 1.0, 1.0, 1.0);
    if (MaterialFlags.x > 0.5)
    {
        baseSample = BaseColorMap.Sample(LinearWrapSampler, input.Uv);
        baseSample.rgb = max(baseSample.rgb, 0.0);
    }

    int alphaMode = (int)round(MaterialFlags.w);
    float outAlpha = saturate(BaseColorFactor.a * baseSample.a);
    if (alphaMode == 1 && outAlpha < MaterialParams.z)
    {
        discard;
    }
    if (alphaMode == 0)
    {
        outAlpha = 1.0;
    }

    float3 baseColor = max(BaseColorFactor.rgb * baseSample.rgb, 0.0);
    float metallic = saturate(MaterialParams.x);
    float roughness = clamp(MaterialParams.y, 0.04, 1.0);
    if (MaterialFlags.y > 0.5)
    {
        float3 mr = MetallicRoughnessMap.Sample(LinearWrapSampler, input.Uv).rgb;
        roughness = clamp(roughness * mr.g, 0.04, 1.0);
        metallic = saturate(metallic * mr.b);
    }

    float rwsLenSq = dot(input.RwsPos, input.RwsPos);
    float3 V = rwsLenSq > 1e-10 ? (-input.RwsPos * rsqrt(rwsLenSq)) : float3(0.0, 0.0, -1.0);
    float lLenSq = dot(LightDir.xyz, LightDir.xyz);
    float3 L = lLenSq > 1e-10 ? (LightDir.xyz * rsqrt(lLenSq)) : float3(0.0, 1.0, 0.0);
    float3 mainLightColor = SanitizeNonNeg(LightColor.rgb);
    float3 ambientSky = SanitizeNonNeg(AmbientSky.rgb);
    float3 ambientGround = SanitizeNonNeg(AmbientGround.rgb);
    float3 ambientEquator = SanitizeNonNeg(AmbientEquator.rgb);
    bool hasSh = SHC.w > 0.5;
    bool isHdrp = LightColor.w > 0.5;
    int localLightCount = (int)max(0.0, round(AmbientSky.w));
    int shadingMode = (int)round(LightDir.w);
    int region = (int)round(MaterialParams.w);
    bool outputLinearHdr = CameraForward.w > 0.5;

    float rawShadow = SampleWalkAvatarShadow(input.RwsPos, rawN);
    float shadowStrength = saturate(ShadowParams.x);
    float3 dirShadowFactor = isHdrp
        ? lerp(ShadowTint.rgb, float3(1.0, 1.0, 1.0), lerp(1.0, rawShadow, shadowStrength))
        : lerp(1.0, rawShadow, shadowStrength).xxx;

    if (shadingMode == 1)
    {
        float3 pbrN = normalize(lerp(rawN, smoothN, 0.14));
        if (MaterialFlags.z > 0.5)
        {
            pbrN = PerturbNormal(pbrN, input.RwsPos, input.Uv, 1.0);
        }

        float3 F0 = lerp(float3(0.04, 0.04, 0.04), baseColor, metallic);
        float3 pbrColor = EvalCookTorrancePbr(pbrN, V, L, mainLightColor * dirShadowFactor, baseColor, metallic, roughness, F0);

        [loop] for (int li = 0; li < localLightCount; li++)
        {
            WalkAvatarLocalLightGpu ll = LocalLights[li];
            float3 toLight = ll.PosRange.xyz - input.RwsPos;
            float distSq = dot(toLight, toLight);
            float dist = sqrt(max(distSq, 1e-8));
            float atten = ComputeLocalLightAtten(distSq, dist, ll.PosRange.w);
            if (atten > 1e-6)
            {
                float3 lDir = toLight / dist;
                float spot = 1.0;
                if (ll.ColorType.w > 1.5)
                {
                    float cosTheta = dot(lDir, ll.SpotDirCosOuter.xyz);
                    spot = ll.SpotParams.x > 0.0
                        ? saturate((cosTheta - ll.SpotDirCosOuter.w) * ll.SpotParams.x)
                        : (cosTheta >= ll.SpotDirCosOuter.w ? 1.0 : 0.0);
                }
                if (spot > 1e-5)
                {
                    pbrColor += EvalCookTorrancePbr(pbrN, V, lDir, SanitizeNonNeg(ll.ColorType.rgb) * (atten * spot), baseColor, metallic, roughness, F0);
                }
            }
        }

        float3 envAmb;
        if (hasSh)
        {
            envAmb = EvalShIrradiance(pbrN);
        }
        else
        {
            float pbrY = pbrN.y;
            envAmb = pbrY >= 0.0
                ? lerp(ambientEquator, ambientSky, pbrY)
                : lerp(ambientEquator, ambientGround, -pbrY);
        }
        float pbrNdotV = max(dot(pbrN, V), 0.0);
        float3 ambF = F0 + (max(float3(1.0 - roughness, 1.0 - roughness, 1.0 - roughness), F0) - F0) * pow(max(1.0 - pbrNdotV, 0.0), 5.0);
        float3 ambKd = (1.0 - ambF) * (1.0 - metallic);
        pbrColor += ambKd * baseColor * envAmb + ambF * envAmb * (1.0 - roughness * 0.65);

        pbrColor = ApplySceneFog(SanitizeNonNeg(pbrColor), input.RwsPos);
        if (!outputLinearHdr)
        {
            pbrColor = LinearToSrgb(saturate(pbrColor));
        }
        return float4(pbrColor, outAlpha);
    }

    float smoothBlend = (region == 1) ? 0.72 : 0.38;
    float normStrength = (region == 1) ? 0.22 : 0.45;
    float3 N = normalize(lerp(rawN, smoothN, smoothBlend));
    if (MaterialFlags.z > 0.5)
    {
        N = PerturbNormal(N, input.RwsPos, input.Uv, normStrength);
    }

    float3 H = normalize(V + L);
    float rawHalfLambert = dot(N, L) * 0.5 + 0.5;
    float shadowLuma = dot(dirShadowFactor, float3(0.2126, 0.7152, 0.0722));
    float hemiUp = N.y * 0.5 + 0.5;
    float NdotV = max(dot(N, V), 0.0);
    float NdotH = max(dot(N, H), 0.0);
    float baseLuma = dot(baseColor, float3(0.2126, 0.7152, 0.0722));

    float3 skyTint = hasSh ? EvalShIrradiance(float3(0.0, 1.0, 0.0)) : ambientSky;
    float3 groundTint = hasSh ? EvalShIrradiance(float3(0.0, -1.0, 0.0)) : ambientGround;

    float3 shadeN = N;
    float celLit;
    float celMid;
    float celBright;
    float terminatorBand;

    if (region == 1)
    {
        float fLenSq = dot(input.AvatarForward, input.AvatarForward);
        float3 avatarFwd = fLenSq > 1e-8 ? (input.AvatarForward * rsqrt(fLenSq)) : float3(0.0, 0.0, 1.0);
        float3 faceBiasDir = normalize(V * 0.50 + avatarFwd * 0.30 + float3(0.0, 0.42, 0.0));
        float3 faceN = normalize(lerp(N, faceBiasDir, 0.34));
        shadeN = faceN;
        float faceHl = dot(faceN, L) * 0.5 + 0.5;
        float shadedFaceHl = lerp(faceHl, min(faceHl, 0.35 + 0.65 * shadowLuma), 0.65);
        celLit = smoothstep(0.32, 0.56, shadedFaceHl);
        celMid = smoothstep(0.16, 0.34, shadedFaceHl);
        celBright = smoothstep(0.76, 0.90, shadedFaceHl);
        terminatorBand = smoothstep(0.28, 0.44, shadedFaceHl) * (1.0 - smoothstep(0.44, 0.60, shadedFaceHl));
    }
    else
    {
        float shadedHl = lerp(rawHalfLambert, min(rawHalfLambert, 0.34 + 0.66 * shadowLuma), 0.75);
        celLit = smoothstep(0.48, 0.55, shadedHl);
        celMid = smoothstep(0.24, 0.35, shadedHl);
        celBright = smoothstep(0.78, 0.90, shadedHl);
        terminatorBand = smoothstep(0.39, 0.50, shadedHl) * (1.0 - smoothstep(0.50, 0.61, shadedHl));
    }

    float3 color;
    if (region == 2)
    {
        float eyeShade = lerp(0.80, 1.03, smoothstep(0.18, 0.65, rawHalfLambert));
        float eyeCatchlight = smoothstep(0.91, 0.97, NdotH) * smoothstep(0.03, 0.14, baseLuma) * 0.36;
        color = baseColor * max(mainLightColor, skyTint) * eyeShade + float3(1.0, 0.99, 0.98) * eyeCatchlight;
    }
    else
    {
        float3 warmTerminatorShift = baseColor * float3(1.12, 0.56, 0.38) * terminatorBand * ((region == 1 ? 0.11 : 0.14) * (1.0 - metallic));
        float shadowSat = (region == 3) ? 1.32 : (region == 1 ? 1.18 : 1.24);
        float3 shadowAlbedo = max(lerp(baseLuma.xxx, baseColor, shadowSat), 0.0);

        float3 skyAmbLift = skyTint;
        float3 deepShadowColor;
        float3 midShadowColor;
        if (region == 1)
        {
            deepShadowColor = shadowAlbedo * lerp(groundTint, skyAmbLift, 0.45);
            midShadowColor = shadowAlbedo * lerp(groundTint, skyAmbLift, 0.78);
        }
        else
        {
            deepShadowColor = shadowAlbedo * lerp(groundTint, skyAmbLift, 0.35);
            midShadowColor = shadowAlbedo * lerp(groundTint, skyAmbLift, 0.72);
        }
        float3 shadowColor = lerp(deepShadowColor, midShadowColor, celMid);
        float3 litColor = baseColor * (mainLightColor * (0.95 + 0.07 * celBright) + skyTint * 0.18);
        float darkMask = 1.0 - smoothstep(0.02, 0.18, baseLuma);
        float3 darkFoldLift = baseColor * darkMask * (0.08 * celLit + 0.04 * celMid);
        color = lerp(shadowColor, litColor, celLit) + warmTerminatorShift + darkFoldLift;

        if (region == 3)
        {
            float3 hairUp = float3(0.0, 1.0, 0.0);
            float3 hairBitangent = hairUp - N * dot(hairUp, N);
            float hbLenSq = dot(hairBitangent, hairBitangent);
            hairBitangent = hbLenSq > 1e-8 ? (hairBitangent * rsqrt(hbLenSq)) : hairUp;
            float3 shiftedB = normalize(hairBitangent + N * 0.24);
            float bDotH = dot(shiftedB, H);
            float sinBH = sqrt(max(1.0 - bDotH * bDotH, 0.0));
            float angelRingBand = smoothstep(0.87, 0.945, sinBH) * smoothstep(-0.05, 0.45, N.y);
            float angelRingSoft = pow(sinBH, 14.0) * 0.18 * smoothstep(-0.15, 0.35, N.y);
            float hairSheen = (angelRingBand * 0.34 + angelRingSoft) * (0.35 + 0.65 * celLit);
            float3 hairHighlightTint = lerp(baseColor * 1.40 + 0.15, float3(0.96, 0.98, 1.0), 0.38);
            color += hairHighlightTint * mainLightColor * hairSheen;
        }
        else if (region != 1)
        {
            float specPow = lerp(64.0, 18.0, roughness);
            float specVal = pow(NdotH, specPow);
            float specCore = smoothstep(0.52, 0.64, specVal);
            float specBand = specCore * (1.0 - roughness * 0.80) * (0.14 + metallic * 0.38) * celLit;
            float3 specTint = lerp(float3(1.0, 0.99, 0.97), baseColor + 0.18, metallic * 0.60);
            color += specTint * mainLightColor * specBand;
        }

        float fresnel = pow(max(1.0 - NdotV, 0.0), 3.6);
        float rimStrength = (region == 1) ? 0.12 : 0.22;
        float rim = smoothstep(0.54, 0.82, fresnel) * (0.20 + 0.80 * celLit) * (0.60 + 0.40 * hemiUp);
        color += lerp(skyTint, mainLightColor, 0.50) * rim * rimStrength;
    }

    [loop] for (int li = 0; li < localLightCount; li++)
    {
        WalkAvatarLocalLightGpu ll = LocalLights[li];
        float3 toLight = ll.PosRange.xyz - input.RwsPos;
        float distSq = dot(toLight, toLight);
        float dist = sqrt(max(distSq, 1e-8));
        float atten = ComputeLocalLightAtten(distSq, dist, ll.PosRange.w);
        if (atten > 1e-6)
        {
            float3 lDir = toLight / dist;
            float spot = 1.0;
            if (ll.ColorType.w > 1.5)
            {
                float cosTheta = dot(lDir, ll.SpotDirCosOuter.xyz);
                spot = ll.SpotParams.x > 0.0
                    ? saturate((cosTheta - ll.SpotDirCosOuter.w) * ll.SpotParams.x)
                    : (cosTheta >= ll.SpotDirCosOuter.w ? 1.0 : 0.0);
            }
            if (spot > 1e-5)
            {
                float lHl = dot(shadeN, lDir) * 0.5 + 0.5;
                float localCel = (region == 2)
                    ? lerp(0.68, 1.0, smoothstep(0.20, 0.60, lHl))
                    : (region == 1
                        ? smoothstep(0.32, 0.56, lHl)
                        : smoothstep(0.42, 0.56, lHl));
                color += baseColor * SanitizeNonNeg(ll.ColorType.rgb) * (atten * spot * localCel);
            }
        }
    }

    color = ApplySceneFog(SanitizeNonNeg(color), input.RwsPos);
    if (!outputLinearHdr)
    {
        color = LinearToSrgb(saturate(color));
    }
    return float4(color, outAlpha);
}

struct WalkAvatarOutlineVsOut
{
    float4 Position : SV_Position;
    float3 RwsPos : TEXCOORD0;
    float2 Uv : TEXCOORD1;
};

WalkAvatarOutlineVsOut WalkAvatarOutlineVs(WalkAvatarVsIn input)
{
    float4x4 skinMat = ComputeSkinMatrix(SkinMatrices, input.BlendIndices, input.BlendWeights, ObjectFlags.x, ObjectFlags.w);
    float4x4 combined = mul(skinMat, ObjectToWorld);
    float3x3 m3 = (float3x3)combined;
    float detSign = determinant(m3) < 0.0 ? -1.0 : 1.0;
    float4 worldRws = mul(float4(input.Position.xyz, 1.0), combined);
    float3 worldN = TransformNormalRowVec(input.SmoothNormal.xyz, m3) * detSign;
    float nLenSq = dot(worldN, worldN);
    worldN = nLenSq > 1e-10 ? (worldN * rsqrt(nLenSq)) : float3(0.0, 1.0, 0.0);

    float camDist = length(worldRws.xyz);
    int region = (int)round(MaterialParams.w);
    float regionScale = (region == 1 || region == 2) ? 0.55 : 1.0;
    float adaptiveWidth = max(0.0, ObjectFlags.y) * regionScale * max(camDist * 0.26, 0.0);
    worldRws.xyz += worldN * adaptiveWidth;

    WalkAvatarOutlineVsOut o;
    o.Position = mul(worldRws, ViewProj);
    o.RwsPos = worldRws.xyz;
    o.Uv = input.Uv.xy;
    return o;
}

float4 WalkAvatarOutlinePs(WalkAvatarOutlineVsOut input) : SV_Target
{
    float4 baseSample = float4(1.0, 1.0, 1.0, 1.0);
    if (MaterialFlags.x > 0.5)
    {
        baseSample = BaseColorMap.Sample(LinearWrapSampler, input.Uv);
        baseSample.rgb = max(baseSample.rgb, 0.0);
    }

    int alphaMode = (int)round(MaterialFlags.w);
    float outAlpha = saturate(BaseColorFactor.a * baseSample.a);
    if (alphaMode == 1 && outAlpha < MaterialParams.z)
    {
        discard;
    }

    float3 baseColor = max(BaseColorFactor.rgb * baseSample.rgb, 0.0);
    float luma = dot(baseColor, float3(0.2126, 0.7152, 0.0722));
    float3 saturated = max(lerp(luma.xxx, baseColor, 1.35), 0.0);
    float3 inkLinear = saturated * float3(0.095, 0.095, 0.125) + float3(0.002, 0.0025, 0.0045);
    inkLinear = ApplySceneFog(SanitizeNonNeg(inkLinear), input.RwsPos);
    if (CameraForward.w <= 0.5)
    {
        inkLinear = LinearToSrgb(saturate(inkLinear));
    }
    return float4(inkLinear, 1.0);
}

struct WalkAvatarContactShadowVsOut
{
    float4 Position : SV_Position;
    float2 LocalXZ : TEXCOORD0;
};

WalkAvatarContactShadowVsOut WalkAvatarContactShadowVs(float4 pos : POSITION0)
{
    WalkAvatarContactShadowVsOut o;
    o.Position = mul(float4(pos.x, 0.0, pos.y, 1.0), ContactModelViewProj);
    o.LocalXZ = pos.zw;
    return o;
}

float4 WalkAvatarContactShadowPs(WalkAvatarContactShadowVsOut input) : SV_Target
{
    float r2 = dot(input.LocalXZ, input.LocalXZ);
    float dist = sqrt(r2);
    if (dist > 1.0)
    {
        discard;
    }

    float radial = exp(-r2 * 2.85) * smoothstep(1.0, 0.08, dist);
    float2 dl = (input.LocalXZ - ContactFeetPos.xy) * float2(3.6, 2.5);
    float2 dr = (input.LocalXZ - ContactFeetPos.zw) * float2(3.6, 2.5);
    float leftSole = exp(-dot(dl, dl) * 2.5) * ContactFootStrengths.x;
    float rightSole = exp(-dot(dr, dr) * 2.5) * ContactFootStrengths.y;
    float soleContact = saturate(max(leftSole, rightSole));
    float opacity = ContactShadowParams.x;
    float alpha = saturate(radial * opacity + soleContact * (opacity * 0.62));
    if (alpha < 0.004)
    {
        discard;
    }
    float3 shadowTint = CameraForward.w > 0.5
        ? float3(0.0019, 0.0023, 0.0035)
        : float3(0.025, 0.030, 0.045);
    return float4(shadowTint, alpha);
}

struct WalkAvatarShadowVsOut
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

WalkAvatarShadowVsOut WalkAvatarShadowVs(WalkAvatarVsIn input)
{
    float4x4 skinMat = ComputeSkinMatrix(SkinMatrices, input.BlendIndices, input.BlendWeights, ShadowBiasParams.z, ShadowBiasParams.w);
    float4x4 combined = mul(skinMat, ShadowObjectToWorld);
    float3x3 m3 = (float3x3)combined;
    float detSign = determinant(m3) < 0.0 ? -1.0 : 1.0;
    float4 worldPos = mul(float4(input.Position.xyz, 1.0), combined);
    float3 worldN = TransformNormalRowVec(input.Normal.xyz, m3) * detSign;
    float nLenSq = dot(worldN, worldN);
    worldN = nLenSq > 1e-10 ? (worldN * rsqrt(nLenSq)) : float3(0.0, 1.0, 0.0);

    float3 lightDirWS = ShadowLightDir.xyz;
    float lLenSq = dot(lightDirWS, lightDirWS);
    lightDirWS = lLenSq > 1e-8 ? (lightDirWS * rsqrt(lLenSq)) : float3(0.0, 1.0, 0.0);
    float invNdotL = 1.0 - saturate(dot(lightDirWS, worldN));
    worldPos.xyz += lightDirWS * ShadowBiasParams.x;
    worldPos.xyz += worldN * (invNdotL * ShadowBiasParams.y);
    float4 clipPos = mul(worldPos, ShadowLightViewProj);

    WalkAvatarShadowVsOut o;
    o.Position = clipPos;
    o.Uv = input.Uv.xy;
    return o;
}

void WalkAvatarShadowOpaquePs(WalkAvatarShadowVsOut input)
{
}

void WalkAvatarShadowAlphaClipPs(WalkAvatarShadowVsOut input)
{
    float alpha = ShadowCutoff.y;
    if (ShadowCutoff.z > 0.5)
    {
        alpha *= BaseColorMap.Sample(LinearWrapSampler, input.Uv).a;
    }
    if (alpha < ShadowCutoff.x)
    {
        discard;
    }
}

struct WalkAvatarMotionVsOut
{
    float4 Position : SV_Position;
    float4 CurrClip : TEXCOORD0;
    float4 PrevClip : TEXCOORD1;
    float2 Uv : TEXCOORD2;
};

WalkAvatarMotionVsOut WalkAvatarMotionVs(WalkAvatarVsIn input)
{
    float4x4 currSkin = ComputeSkinMatrix(SkinMatrices, input.BlendIndices, input.BlendWeights, ObjectFlags.x, ObjectFlags.w);
    float4 currWorld = mul(float4(input.Position.xyz, 1.0), mul(currSkin, ObjectToWorld));
    float4 currClip = mul(currWorld, ViewProj);

    float4x4 prevSkin = ComputeSkinMatrix(PrevSkinMatrices, input.BlendIndices, input.BlendWeights, PrevObjectFlags.x, PrevObjectFlags.y);
    float4 prevWorld = mul(float4(input.Position.xyz, 1.0), mul(prevSkin, PrevObjectToWorld));
    float4 prevClip = mul(prevWorld, PrevViewProj);

    WalkAvatarMotionVsOut o;
    o.Position = currClip;
    o.CurrClip = currClip;
    o.PrevClip = prevClip;
    o.Uv = input.Uv.xy;
    return o;
}

float4 WalkAvatarMotionPs(WalkAvatarMotionVsOut input) : SV_Target
{
    int alphaMode = (int)round(MaterialFlags.w);
    if (alphaMode == 1)
    {
        float alpha = BaseColorFactor.a;
        if (MaterialFlags.x > 0.5)
        {
            alpha *= BaseColorMap.Sample(LinearWrapSampler, input.Uv).a;
        }
        if (alpha < MaterialParams.z)
        {
            discard;
        }
    }

    if (abs(input.CurrClip.w) <= 1e-6 || abs(input.PrevClip.w) <= 1e-6)
    {
        return float4(0.0, 0.0, 0.0, 1.0);
    }
    float2 currNdc = input.CurrClip.xy / input.CurrClip.w;
    float2 prevNdc = input.PrevClip.xy / input.PrevClip.w;
    float2 currUv = float2(currNdc.x * 0.5 + 0.5, 0.5 - currNdc.y * 0.5);
    float2 prevUv = float2(prevNdc.x * 0.5 + 0.5, 0.5 - prevNdc.y * 0.5);
    return float4(currUv - prevUv, 0.0, 1.0);
}
