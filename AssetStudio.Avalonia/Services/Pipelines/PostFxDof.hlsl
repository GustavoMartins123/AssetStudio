// ps_4_0, entry point PostFxDofPs
cbuffer PostFxDofCb : register(b0)
{
    float4 Params0;       // x=mode (1=Gaussian, 2=Bokeh, 3=Manual), y=focusOrStart, z=cocScaleOrInvSpan, w=maxBlurPx
    float4 Params1;       // x=invW, y=invH, z=nearClip, w=farClip
    float4 Params2;       // x=nearStart, y=nearEnd, z=farStart, w=farEnd
    float4 ZBufferParams;
    float4 Params4;       // x=nearMaxBlur, y=farMaxBlur, z=isOrtho, w=isReversedZ
    float4 BokehParams;   // x=bladeCount, y=bladeCurvature, z=bladeRotationRad, w=highQualitySampling
};

Texture2D<float4> ColorTex : register(t0);
Texture2D<float> DepthTex : register(t1);
SamplerState LinearClamp : register(s0);
SamplerState PointClamp : register(s1);

float3 SanitizeHdr(float3 c)
{
    bool3 ok = (c >= -3.402823e38) && (c <= 3.402823e38);
    return max(ok ? c : 0.0, 0.0);
}

float ComputeLinearEyeDepth(float rawDepth)
{
    float nearP = max(Params1.z, 1e-5);
    float farP = max(Params1.w, nearP + 1e-4);
    bool valid = (rawDepth >= -3.402823e38) && (rawDepth <= 3.402823e38);
    if (!valid)
        return farP;
    if (Params4.w > 0.5)
    {
        if (rawDepth <= 0.0)
            return farP;
        if (Params4.z > 0.5)
            return lerp(farP, nearP, saturate(rawDepth));
        return nearP * farP / max(nearP + saturate(rawDepth) * (farP - nearP), 1e-6);
    }
    if (rawDepth >= 1.0)
        return farP;
    if (Params4.z > 0.5)
        return lerp(nearP, farP, saturate(rawDepth));
    return nearP * farP / max(farP - saturate(rawDepth) * (farP - nearP), 1e-6);
}

float ComputeCoCPixels(float eyeDepth)
{
    float mode = Params0.x;
    if (mode < 1.5)
    {
        float t = saturate((eyeDepth - Params0.y) * Params0.z);
        return t * Params0.w;
    }
    if (mode < 2.5)
    {
        float focus = max(Params0.y, 1e-4);
        float signedCoc = (eyeDepth - focus) / max(eyeDepth, 1e-4);
        return min(abs(signedCoc) * Params0.z * 12.0, Params0.w);
    }
    float nearCoc = 0.0;
    if (Params2.y > Params2.x && eyeDepth < Params2.y)
    {
        nearCoc = saturate((Params2.y - eyeDepth) / max(Params2.y - Params2.x, 1e-5)) * Params4.x;
    }
    float farCoc = 0.0;
    if (Params2.w > Params2.z && eyeDepth > Params2.z)
    {
        farCoc = saturate((eyeDepth - Params2.z) / max(Params2.w - Params2.z, 1e-5)) * Params4.y;
    }
    return max(nearCoc, farCoc);
}

float ComputeBokehApertureScale(float angle)
{
    float n = max(3.0, BokehParams.x);
    float curvature = saturate(BokehParams.y);
    if (curvature >= 0.999)
        return 1.0;
    float sector = 6.2831853 / n;
    float a = angle - BokehParams.z;
    float wrapped = a - floor(a / sector) * sector - 0.5 * sector;
    float halfSector = 0.5 * sector;
    float polyR = cos(halfSector) / max(cos(wrapped), 1e-4);
    return lerp(polyR, 1.0, curvature);
}

float4 PostFxDofPs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float4 centerSample = ColorTex.SampleLevel(LinearClamp, uv, 0);
    float3 centerColor = SanitizeHdr(centerSample.rgb);
    float centerDepth = ComputeLinearEyeDepth(DepthTex.SampleLevel(PointClamp, uv, 0).r);
    float centerCoc = ComputeCoCPixels(centerDepth);
    float maxGatherRadius = max(centerCoc, Params0.w);
    if (maxGatherRadius <= 0.25)
        return float4(centerColor, centerSample.a);

    bool isBokeh = (Params0.x >= 1.5 && Params0.x < 2.5);
    bool hq = BokehParams.w > 0.5;
    int rings = hq ? 5 : 3;
    int baseSamplesPerRing = hq ? 8 : 6;

    float3 colorAccum = centerColor;
    float weightAccum = 1.0;

    [loop] for (int r = 1; r <= rings; r++)
    {
        float ringFrac = (float)r / (float)rings;
        int ringCount = baseSamplesPerRing * r;
        float invRingCount = rcp((float)ringCount);
        float ringRadius = ringFrac * maxGatherRadius;
        if (ringRadius <= 1e-4)
            continue;

        [loop] for (int s = 0; s < ringCount; s++)
        {
            float angle = ((float)s + 0.5 * (float)(r & 1)) * invRingCount * 6.2831853;
            float2 dir;
            sincos(angle, dir.y, dir.x);
            float apertureScale = isBokeh ? ComputeBokehApertureScale(angle) : 1.0;
            float2 offsetUv = uv + dir * (ringRadius * apertureScale) * Params1.xy;
            float sDepth = ComputeLinearEyeDepth(DepthTex.SampleLevel(PointClamp, offsetUv, 0).r);
            float sCoc = ComputeCoCPixels(sDepth);
            float sampleWeight = 0.0;
            if (sDepth < centerDepth - 1e-3)
            {
                sampleWeight = sCoc >= ringRadius ? saturate((sCoc - ringRadius + 1.0)) : 0.0;
            }
            else if (centerCoc > 0.25 && ringRadius <= centerCoc + 0.5)
            {
                sampleWeight = saturate(min(centerCoc, sCoc) / max(ringRadius, 1e-4));
            }
            if (!isBokeh)
            {
                sampleWeight *= exp(-2.0 * ringFrac * ringFrac);
            }
            if (sampleWeight > 1e-5)
            {
                colorAccum += SanitizeHdr(ColorTex.SampleLevel(LinearClamp, offsetUv, 0).rgb) * sampleWeight;
                weightAccum += sampleWeight;
            }
        }
    }

    return float4(colorAccum / max(weightAccum, 1e-6), centerSample.a);
}
