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
float3 F_Schlick3(float3 f0, float cosTheta) { return lerp(f0, 1.0, Pow5(saturate(1.0 - cosTheta))); }
float F_Schlick1(float f0, float cosTheta) { return lerp(f0, 1.0, Pow5(saturate(1.0 - cosTheta))); }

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
#ifdef HDRP_SUBSURFACE
    float subsurfaceMask;
#endif
};

float3 DirectLightingBSDF(MaterialBSDF m, float3 V, float3 L, uint lobes, float minRoughness
#ifdef HDRP_SUBSURFACE
    , out float3 diffuseLighting
#endif
)
{
#ifdef HDRP_SUBSURFACE
    diffuseLighting = 0.0;
#endif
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
#ifdef HDRP_SUBSURFACE
        diffuseLighting = diffAccum;
#else
        outLit += diffAccum;
#endif
    }
    if (rawNl > 0.0 && (lobes & 2u))
    {
        outLit += specTerm * nl;
    }
    return outLit;
}

void PrepareHdrpRoughness(inout MaterialBSDF mat, float3 V, float nv)
{
    float coatMask = mat.coatMask;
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
}

void ApplyHdrpIridescence(inout MaterialBSDF mat, float3 V, float nv, float iridThickness)
{
    float coatMask = mat.coatMask;
    float3 N = mat.N;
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

float3 SafeNormalize3(float3 v)
{
    float lenSq = dot(v, v);
    return lenSq > 1e-12 ? v * rsqrt(lenSq) : float3(0.0, 0.0, 1.0);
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

bool EvalHdrpPunctualAttenAndDir(
    uint lightType,
    float3 positionRWS,
    float4 lightPosRange,
    float3 forward,
    float angleScale,
    float angleOffset,
    float rangeAttenBias,
    float radiusSq,
    float3 scaledRight,
    float iesCut,
    float3 scaledUp,
    uint cookieMode,
    float range,
    uint attenFlags,
    out float3 L,
    out float attenuation,
    out float2 posCS,
    out float lightDist)
{
    L = lightPosRange.xyz;
    attenuation = 1.0;
    posCS = 0.0;
    lightDist = -1.0;

    float rangeAttenScale = lightPosRange.w;
    if (rangeAttenScale < 0.0)
        return true;

    bool noRangeAtten = (attenFlags & 128u) != 0u;
    float3 lightToSample = positionRWS - lightPosRange.xyz;
    float z = dot(lightToSample, forward);

    if (lightType == 4u)
    {
        if (z <= 0.0 || (!noRangeAtten && z >= range))
            return false;
        float win = 1.0;
        if (!noRangeAtten)
        {
            win = saturate(rangeAttenBias - Sq(z * z * rangeAttenScale));
            if (win <= 0.0)
                return false;
        }
        attenuation = win * win;
        L = -forward;
        lightDist = z;
    }
    else
    {
        float3 toLight = -lightToSample;
        float distSq = dot(toLight, toLight);
        float win = 1.0;
        if (!noRangeAtten)
        {
            win = saturate(rangeAttenBias - Sq(distSq * rangeAttenScale));
            if (win <= 0.0)
                return false;
        }
        float invDist = rsqrt(max(1e-12, distSq));
        float invFalloff = rsqrt(max(1e-12, distSq + radiusSq));
        float angle = 1.0;
        if (lightType == 2u)
        {
            float cosFwd = z * invDist;
            angle = saturate(cosFwd * angleScale + angleOffset);
            if (angle <= 0.0)
                return false;
        }
        L = toLight * invDist;
        lightDist = distSq * invDist;
        float a = min(invFalloff, 100.0) * win * angle;
        attenuation = a * a;
    }

    if (lightType == 3u || lightType == 4u || (lightType == 2u && cookieMode != 0u))
    {
        float perspZ = (lightType != 4u) ? z : 1.0;
        if (lightType != 4u && perspZ <= 1e-5)
            return false;
        posCS = float2(dot(lightToSample, scaledRight), dot(lightToSample, scaledUp)) / perspZ;
        float rangeBound = noRangeAtten ? 0.0 : (abs(z - 0.5 * range) - 0.5 * range);
        float boxBound = max(max(abs(posCS.x), abs(posCS.y)), rangeBound + 1.0);
        if (boxBound > 1.0)
            return false;
        if (lightType == 2u && dot(posCS, posCS) > iesCut * iesCut)
            return false;
    }
    return true;
}

bool EvalHdrpAreaLightAnalytic(
    uint lightType,
    float3 positionRWS,
    float3 lightPosRWS,
    float3 right,
    float3 up,
    float3 forward,
    float range,
    float rangeAttenScale,
    float rangeAttenBias,
    float4 lightSize,
    uint attenFlags,
    MaterialBSDF m,
    float3 V,
    out float3 L,
    out float attenuation,
    out float diffuseScale,
    out float specularScale,
    out float lightDist)
{
    L = float3(0.0, 1.0, 0.0);
    attenuation = 0.0;
    diffuseScale = 1.0;
    specularScale = 1.0;
    lightDist = -1.0;

    bool noRangeAtten = ((attenFlags & 128u) != 0u) || (rangeAttenBias > 1.5);
    float2 areaSize = lightSize.xy;
    if (lightType == 7u)
    {
        float eqSide = areaSize.x * 0.8862269;
        areaSize = float2(eqSide, eqSide);
    }

    if (lightType == 5u)
    {
        float len = max(areaSize.x, 1e-4);
        float halfLen = 0.5 * len;
        float3 unL = lightPosRWS - positionRWS;
        float win = 1.0;
        if (!noRangeAtten)
        {
            float safeRange = max(range, 1e-4);
            float invAR = saturate(safeRange / max(safeRange + halfLen, 1e-4));
            float projL = dot(unL, right);
            float3 dEll = unL - (projL - projL * invAR) * right;
            float sqDistEll = dot(dEll, dEll);
            win = saturate(rangeAttenBias - (rangeAttenScale * sqDistEll) * (rangeAttenScale * sqDistEll));
            win *= win;
            if (win <= 0.0)
                return false;
        }

        float3 L0 = unL - right * halfLen;
        float3 L1 = unL + right * halfLen;
        float3 Ld = L1 - L0;
        float3 R = reflect(-V, m.N);
        float RdotLd = dot(R, Ld);
        float t = clamp((dot(R, L0) * RdotLd - dot(L0, Ld)) / max(dot(Ld, Ld) - RdotLd * RdotLd, 1e-6), 0.0, 1.0);
        float3 toClosestSpec = L0 + t * Ld;
        float distSqSpec = dot(toClosestSpec, toClosestSpec);
        float invDistSpec = rsqrt(max(1e-12, distSqSpec));
        L = toClosestSpec * invDistSpec;
        lightDist = distSqSpec * invDistSpec;

        float distSqDiff = dot(unL, unL);
        float invFalloff = rsqrt(max(1e-12, distSqDiff));
        float distDiff = distSqDiff * invFalloff;
        float alpha = max(Sq(m.perceptualRoughness), 0.002);
        specularScale = saturate(alpha / max(alpha + halfLen * invDistSpec, 1e-4));
        float areaNorm = min(invFalloff, 100.0);
        attenuation = (areaNorm * areaNorm) * win * (len / max(distDiff + halfLen, 1e-4));
        return attenuation > 0.0;
    }

    if (lightType == 6u)
    {
        ApplyBarnDoor(lightPosRWS, areaSize, lightSize.z, lightSize.w, right, up, forward, positionRWS);
    }
    if (areaSize.x <= 1e-5 || areaSize.y <= 1e-5)
        return false;

    float3 unL = lightPosRWS - positionRWS;
    if (dot(forward, unL) >= 1e-5)
        return false;

    float halfW = areaSize.x * 0.5;
    float halfH = areaSize.y * 0.5;
    float win = 1.0;
    if (!noRangeAtten)
    {
        float safeRange = max(range, 1e-4);
        float3 localL = float3(dot(unL, right), dot(unL, up), dot(unL, -forward));
        float3 u = localL / float3(safeRange + halfW, safeRange + halfH, safeRange);
        if (max(abs(u.x), max(abs(u.y), abs(u.z))) > 1.0)
            return false;
        float3 u2 = u * u;
        float sqDist = dot(u, u) - u2.x * u2.y - u2.y * u2.z - u2.z * u2.x + u2.x * u2.y * u2.z;
        win = saturate(rangeAttenBias - (rangeAttenScale * sqDist) * (rangeAttenScale * sqDist));
        win *= win;
        if (win <= 0.0)
            return false;
    }

    float3 R = reflect(-V, m.N);
    float denom = dot(R, forward);
    float3 samplePoint = lightPosRWS;
    if (denom < -1e-5)
    {
        float hitT = dot(unL, forward) / denom;
        if (hitT > 0.0)
        {
            float3 hitRel = R * hitT - unL;
            float px = clamp(dot(hitRel, right), -halfW, halfW);
            float py = clamp(dot(hitRel, up), -halfH, halfH);
            samplePoint = lightPosRWS + right * px + up * py;
        }
    }

    float3 toLight = samplePoint - positionRWS;
    float distSq = dot(toLight, toLight);
    float invDist = rsqrt(max(1e-12, distSq));
    L = toLight * invDist;
    lightDist = distSq * invDist;

    float emitCos = max(0.0, dot(forward, -L));
    if (emitCos <= 0.0)
        return false;

    float area = areaSize.x * areaSize.y;
    float effDistSq = max(distSq + area * INV_TWO_PI * 0.5, 1e-4);
    float alpha = max(Sq(m.perceptualRoughness), 0.002);
    float equivRadius = sqrt(area * INV_PI);
    specularScale = saturate(alpha / max(alpha + equivRadius * invDist, 1e-4));
    diffuseScale = 1.0;
    attenuation = (area * emitCos / effDistSq) * win;
    return attenuation > 0.0;
}
