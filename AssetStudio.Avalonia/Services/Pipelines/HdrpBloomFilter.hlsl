// ps_4_0, entry point HdrpBloomFilter
cbuffer Bloom : register(b0)
{
    float4 Threshold;
    float4 Step;
};

Texture2D<float4> Source : register(t0);
SamplerState LinearClamp : register(s0);

// Pair adjacent taps of a nine-tap binomial kernel using bilinear interpolation.
float3 FilterRow(float2 uv)
{
    float2 d1 = float2(Step.x * (4.0 / 3.0), 0);
    float2 d2 = float2(Step.x * (28.0 / 9.0), 0);
    return Source.SampleLevel(LinearClamp, uv, 0).rgb * (70.0 / 256.0)
        + (Source.SampleLevel(LinearClamp, uv - d1, 0).rgb + Source.SampleLevel(LinearClamp, uv + d1, 0).rgb) * (84.0 / 256.0)
        + (Source.SampleLevel(LinearClamp, uv - d2, 0).rgb + Source.SampleLevel(LinearClamp, uv + d2, 0).rgb) * (9.0 / 256.0);
}

float4 HdrpBloomFilter(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 d1 = float2(0, Step.y * (4.0 / 3.0));
    float2 d2 = float2(0, Step.y * (28.0 / 9.0));
    float3 sum = FilterRow(uv) * (70.0 / 256.0)
        + (FilterRow(uv - d1) + FilterRow(uv + d1)) * (84.0 / 256.0)
        + (FilterRow(uv - d2) + FilterRow(uv + d2)) * (9.0 / 256.0);
    return float4(sum, 1);
}
