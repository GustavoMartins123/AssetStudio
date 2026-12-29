// ps_4_0, entry point PostFxMotionBlurPs
cbuffer PostFxMotionBlurCb : register(b0)
{
    row_major float4x4 InvViewProj;
    row_major float4x4 PrevViewProj;
    float4 Params0;   // x=intensity, y=maxVelocity, z=sampleCount, w=minVelocity
    float4 Params1;   // x=invW, y=invH, z=explicitVelX, w=explicitVelY
    float4 Params2;   // x=hasPerObjectMotionTex, y=isReversedZ, z=shutterScale, w=hasCameraHistory
    float4 Params3;   // x=currentJitterUvX, y=-currentJitterUvY, z=0, w=0
};

Texture2D<float4> ColorTex : register(t0);
Texture2D<float> DepthTex : register(t1);
Texture2D<float4> MotionVectorsTex : register(t2);
SamplerState LinearClamp : register(s0);
SamplerState PointClamp : register(s1);

float3 SanitizeHdr(float3 c)
{
    bool3 ok = (c >= -3.402823e38) && (c <= 3.402823e38);
    return max(ok ? c : 0.0, 0.0);
}

float4 PostFxMotionBlurPs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float4 center = ColorTex.SampleLevel(LinearClamp, uv, 0);
    float3 centerRgb = SanitizeHdr(center.rgb);

    float2 explicitVel = Params1.zw;
    float2 velocity = 0.0;
    if (Params2.w > 0.5)
    {
        float depth = DepthTex.SampleLevel(PointClamp, uv, 0).r;
        bool validDepth = (depth >= -3.402823e38) && (depth <= 3.402823e38);
        float z = validDepth ? saturate(depth) : (Params2.y > 0.5 ? 0.0 : 1.0);
        float2 ndc = float2(uv.x * 2.0 - 1.0, (1.0 - uv.y) * 2.0 - 1.0);
        float4 worldH = mul(float4(ndc, z, 1.0), InvViewProj);
        if (abs(worldH.w) > 1e-8)
        {
            float3 worldPos = worldH.xyz / worldH.w;
            float4 prevH = mul(float4(worldPos, 1.0), PrevViewProj);
            if (abs(prevH.w) > 1e-8)
            {
                float2 prevNdc = prevH.xy / prevH.w;
                float2 prevUv = float2(prevNdc.x * 0.5 + 0.5, 0.5 - prevNdc.y * 0.5);
                velocity = (uv - Params3.xy) - prevUv;
            }
        }
    }

    if (Params2.x > 0.5)
    {
        float4 mvSample = MotionVectorsTex.SampleLevel(PointClamp, uv, 0);
        float2 objMv = mvSample.xy;
        bool2 ok = (objMv >= -3.402823e38) && (objMv <= 3.402823e38);
        bool isWritten = ok.x && ok.y
            && ((mvSample.a > 0.5)
                || (mvSample.a < -0.5 && !(abs(objMv.x) > 1e3 || abs(objMv.y) > 1e3))
                || (mvSample.a >= -0.5 && dot(objMv, objMv) > 1e-10));
        if (isWritten)
        {
            velocity = objMv;
        }
    }

    velocity += explicitVel;

    velocity *= Params0.x * Params2.z;
    float speed = length(velocity);
    if (!(speed >= 0.0 && speed <= 3.402823e38) || speed <= max(Params0.w, 1e-7))
        return float4(centerRgb, center.a);

    if (Params0.y > 0.0 && speed > Params0.y)
        velocity *= (Params0.y / speed);

    int samples = max(1, (int)round(Params0.z));
    if (samples <= 1)
        return float4(centerRgb, center.a);

    float3 sum = 0.0;
    float weightSum = 0.0;
    float invDenom = rcp((float)(samples - 1));
    [loop] for (int i = 0; i < samples; i++)
    {
        float t = (float)i * invDenom * 2.0 - 1.0;
        float w = 1.0 - 0.5 * abs(t);
        float2 sampleUv = saturate(uv + velocity * t);
        sum += SanitizeHdr(ColorTex.SampleLevel(LinearClamp, sampleUv, 0).rgb) * w;
        weightSum += w;
    }

    return float4(sum * rcp(max(weightSum, 1e-6)), center.a);
}
