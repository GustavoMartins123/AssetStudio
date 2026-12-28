// ps_4_0, entry point HdrpBloomFilter
cbuffer Bloom : register(b0)
{
    float4 Threshold;
    float4 Step;
    float4 AnisoParams;
};

Texture2D<float4> Source : register(t0);
Texture2D<float4> LowSource : register(t1);
SamplerState LinearClamp : register(s0);

float3 SanitizeFinite(float3 c)
{
    bool3 ok = (c >= -3.402823e38) && (c <= 3.402823e38);
    return max(ok ? c : 0.0, 0.0);
}

float3 FilterRow(float2 uv, float stepX)
{
    float2 d1 = float2(stepX * (4.0 / 3.0), 0.0);
    float2 d2 = float2(stepX * (28.0 / 9.0), 0.0);
    float3 c0 = SanitizeFinite(Source.SampleLevel(LinearClamp, uv, 0).rgb);
    float3 c1 = SanitizeFinite(Source.SampleLevel(LinearClamp, uv - d1, 0).rgb)
              + SanitizeFinite(Source.SampleLevel(LinearClamp, uv + d1, 0).rgb);
    float3 c2 = SanitizeFinite(Source.SampleLevel(LinearClamp, uv - d2, 0).rgb)
              + SanitizeFinite(Source.SampleLevel(LinearClamp, uv + d2, 0).rgb);
    return c0 * (70.0 / 256.0) + c1 * (84.0 / 256.0) + c2 * (9.0 / 256.0);
}

float3 SampleBicubicCatmullRom(float2 uv, float2 texSize, float2 texelSize)
{
    float2 samplePos = uv * texSize;
    float2 tc = floor(samplePos - 0.5) + 0.5;
    float2 f = samplePos - tc;
    float2 f2 = f * f;
    float2 f3 = f2 * f;

    float2 w0 = f2 - 0.5 * (f3 + f);
    float2 w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
    float2 w3 = 0.5 * (f3 - f2);
    float2 w2 = 1.0 - w0 - w1 - w3;

    float2 w12 = w1 + w2;
    float2 tc0 = (tc - 1.0) * texelSize;
    float2 tc3 = (tc + 2.0) * texelSize;
    float2 tc12 = (tc + w2 / max(w12, 1e-6)) * texelSize;

    float w00 = w12.x * w0.y;
    float w01 = w0.x * w12.y;
    float w11 = w12.x * w12.y;
    float w21 = w3.x * w12.y;
    float w12y = w12.x * w3.y;
    float wSum = w00 + w01 + w11 + w21 + w12y;

    float3 result = 0.0;
    result += SanitizeFinite(LowSource.SampleLevel(LinearClamp, float2(tc12.x, tc0.y), 0).rgb) * w00;
    result += SanitizeFinite(LowSource.SampleLevel(LinearClamp, float2(tc0.x, tc12.y), 0).rgb) * w01;
    result += SanitizeFinite(LowSource.SampleLevel(LinearClamp, float2(tc12.x, tc12.y), 0).rgb) * w11;
    result += SanitizeFinite(LowSource.SampleLevel(LinearClamp, float2(tc3.x, tc12.y), 0).rgb) * w21;
    result += SanitizeFinite(LowSource.SampleLevel(LinearClamp, float2(tc12.x, tc3.y), 0).rgb) * w12y;
    return max(result / max(wSum, 1e-5), 0.0);
}

float3 SampleTentUpsample(float2 uv, float2 d)
{
    float3 s = 0.0;
    s += SanitizeFinite(LowSource.SampleLevel(LinearClamp, uv + float2(-d.x, -d.y), 0).rgb) * 1.0;
    s += SanitizeFinite(LowSource.SampleLevel(LinearClamp, uv + float2( 0.0, -d.y), 0).rgb) * 2.0;
    s += SanitizeFinite(LowSource.SampleLevel(LinearClamp, uv + float2( d.x, -d.y), 0).rgb) * 1.0;
    s += SanitizeFinite(LowSource.SampleLevel(LinearClamp, uv + float2(-d.x,  0.0), 0).rgb) * 2.0;
    s += SanitizeFinite(LowSource.SampleLevel(LinearClamp, uv,                       0).rgb) * 4.0;
    s += SanitizeFinite(LowSource.SampleLevel(LinearClamp, uv + float2( d.x,  0.0), 0).rgb) * 2.0;
    s += SanitizeFinite(LowSource.SampleLevel(LinearClamp, uv + float2(-d.x,  d.y), 0).rgb) * 1.0;
    s += SanitizeFinite(LowSource.SampleLevel(LinearClamp, uv + float2( 0.0,  d.y), 0).rgb) * 2.0;
    s += SanitizeFinite(LowSource.SampleLevel(LinearClamp, uv + float2( d.x,  d.y), 0).rgb) * 1.0;
    return s * (1.0 / 16.0);
}

float4 HdrpBloomFilter(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 aniso = max(AnisoParams.xy, 0.0);
    float scaleX = aniso.x > 0.0 ? aniso.x : 1.0;
    float scaleY = aniso.y > 0.0 ? aniso.y : 1.0;
    float2 stepScaled = float2(Step.x * scaleX, Step.y * scaleY);

    if (AnisoParams.w > 0.5)
    {
        float3 highSample = SanitizeFinite(Source.SampleLevel(LinearClamp, uv, 0).rgb);
        float3 lowSample;
        if (AnisoParams.z > 0.5)
        {
            uint lw = 1u;
            uint lh = 1u;
            LowSource.GetDimensions(lw, lh);
            float2 realTexSize = max(float2(lw, lh), 1.0);
            float2 realTexelSize = rcp(realTexSize);
            float2 spreadOffset = float2(Step.x * (scaleX - 1.0), Step.y * (scaleY - 1.0)) * 0.5;
            if (dot(spreadOffset, spreadOffset) > 1e-10)
            {
                lowSample = SampleBicubicCatmullRom(uv, realTexSize, realTexelSize) * 0.5
                    + SampleBicubicCatmullRom(saturate(uv - spreadOffset), realTexSize, realTexelSize) * 0.25
                    + SampleBicubicCatmullRom(saturate(uv + spreadOffset), realTexSize, realTexelSize) * 0.25;
            }
            else
            {
                lowSample = SampleBicubicCatmullRom(uv, realTexSize, realTexelSize);
            }
        }
        else
        {
            lowSample = SampleTentUpsample(uv, stepScaled);
        }
        return float4(lerp(highSample, lowSample, Step.z), 1.0);
    }

    float2 d1 = float2(0.0, stepScaled.y * (4.0 / 3.0));
    float2 d2 = float2(0.0, stepScaled.y * (28.0 / 9.0));
    float3 sum = FilterRow(uv, stepScaled.x) * (70.0 / 256.0)
        + (FilterRow(uv - d1, stepScaled.x) + FilterRow(uv + d1, stepScaled.x)) * (84.0 / 256.0)
        + (FilterRow(uv - d2, stepScaled.x) + FilterRow(uv + d2, stepScaled.x)) * (9.0 / 256.0);
    return float4(sum, 1.0);
}
