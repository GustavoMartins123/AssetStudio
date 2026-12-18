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
#ifdef HDRP_ADVANCED
    float3 diffusionWidth;
#endif
};

float3 DirectLightingBSDF(MaterialBSDF m, float3 V, float3 L, uint lobes, float minRoughness)
{
    float rawNl = dot(m.N, L);
    if (rawNl <= 0.0 && !m.hasTransmission
#ifdef HDRP_ADVANCED
        && !any(m.diffusionWidth > -rawNl)
#endif
        )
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
#ifdef HDRP_ADVANCED
        if (any(m.diffusionWidth > 0.0))
        {
            // Integrate the clamped cosine over the local footprint of the diffusion profile.
            float3 width = max(m.diffusionWidth, 1e-6);
            float3 edge = max(0.0, width - abs(rawNl));
            diffAccum += m.diffuse * diffTerm * (edge * edge / (4.0 * width));
        }
#endif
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
