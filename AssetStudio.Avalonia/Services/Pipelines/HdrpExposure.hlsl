// ps_4_0. Define the upper-case entry point name for each shader.
Texture2D<float4> Input : register(t0);
SamplerState LinearClamp : register(s0);

#ifdef HDRPAUTOEXPDOWN128PS
Texture2D<float4> Exposure : register(t1);
cbuffer Meter : register(b0)
{
    float4 MeterParams;    // mode, calibration, histogram, mask softness
    float4 SourceParams;   // texel size, EV limits
    float4 Mask;           // center, radii
};

float Weight(float2 uv, float2 size)
{
    float distance = length((uv - 0.5) * size);
    float diagonal = 0.5 * (size.x + size.y);
    if (MeterParams.x == 1)
        return saturate(1.0 + 0.075 * diagonal - distance);
    if (MeterParams.x == 2)
        return saturate(1.0 - distance / diagonal);
    if (MeterParams.x == 3)
        return saturate(1.0 - pow(length((uv - Mask.xy) / Mask.zw), MeterParams.w));
    return 1.0;
}

float MeterEV(float2 uv, float scale, float minLuminance)
{
    float3 color = Input.SampleLevel(LinearClamp, uv, 0).rgb;
    float luminance = max(dot(color, float3(0.2126, 0.7152, 0.0722)) * scale, minLuminance);
    return log2(luminance * (100.0 / MeterParams.y));
}

float4 HdrpAutoExpDown128Ps(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float scale = Exposure.Load(int3(0, 0, 0)).y;
    if (MeterParams.z > 0.0)
    {
        float ev = MeterEV(uv, scale, 1e-10);
        float range = max(SourceParams.w - SourceParams.z, 1e-5);
        float bin = floor(127.0 * saturate((ev - SourceParams.z) / range));
        return float4(bin, Weight(uv, rcp(SourceParams.xy)), 0, 0);
    }
    float2 offset = 0.25 / 128.0;
    float ev = 0.25 * (MeterEV(uv - offset, scale, 1e-4) + MeterEV(uv + offset, scale, 1e-4)
        + MeterEV(uv + float2(offset.x, -offset.y), scale, 1e-4)
        + MeterEV(uv + float2(-offset.x, offset.y), scale, 1e-4));
    float weight = Weight(uv, rcp(SourceParams.xy));
    return float4(ev * weight, weight, 0, 0);
}
#endif

#ifdef HDRPAUTOEXPREDUCEPS
cbuffer Reduction : register(b0)
{
    float4 Step;
};

float4 HdrpAutoExpReducePs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    if (Step.z == 1.0)
    {
        int2 pixel = int2(uv * 32.0);
        float4 bins = pixel.x * 4 + float4(0, 1, 2, 3);
        float4 weights = 0;
        [loop] for (int i = 0; i < 512; i++)
        {
            int2 coord = int2(i & 127, pixel.y * 4 + (i >> 7));
            float2 metered = Input.Load(int3(coord, 0)).xy;
            weights += (bins == metered.x) * metered.y;
        }
        return weights;
    }
    if (Step.z == 2.0)
    {
        int2 pixel = int2(uv * 8.0);
        int column = pixel.x + pixel.y * 8;
        float4 sum = 0;
        if (column < 32)
        {
            [loop] for (int y = 0; y < 32; y++)
                sum += Input.Load(int3(column, y, 0));
        }
        return sum;
    }
    float2 d = Step.xy;
    return 0.25 * (Input.SampleLevel(LinearClamp, uv - d, 0) + Input.SampleLevel(LinearClamp, uv + d, 0)
        + Input.SampleLevel(LinearClamp, uv + float2(d.x, -d.y), 0)
        + Input.SampleLevel(LinearClamp, uv + float2(-d.x, d.y), 0));
}
#endif

#ifdef HDRPAUTOEXPRESOLVEPS
Texture2D<float4> Previous : register(t1);
Texture2D<float4> Exposure : register(t2);
cbuffer Resolve : register(b0)
{
    float4 Limits;        // histogram, minimum EV, maximum EV, compensation
    float4 Meter;         // calibration, lens, low and high percentiles
    float4 Adaptation;    // camera cut, seconds, dark to light, light to dark
};

float HistogramEV()
{
    float4 total = 0;
    [loop] for (int row = 0; row < 32; row++)
        total += Input.Load(int3(row & 7, row >> 3, 0));
    float2 window = Meter.zw * dot(total, 1.0);
    float current = 0;
    float weighted = 0;
    float count = 0;
    [loop] for (int index = 0; index < 32; index++)
    {
        float4 weights = Input.Load(int3(index & 7, index >> 3, 0));
        float4 lower = current + float4(0, weights.x, weights.x + weights.y, weights.x + weights.y + weights.z);
        float4 selected = max(0, min(lower + weights, window.y) - max(lower, window.x));
        float4 bins = (index * 4 + float4(0, 1, 2, 3)) / 127.0;
        weighted += dot(selected, lerp(Limits.y, Limits.z, bins));
        count += dot(selected, 1.0);
        current += dot(weights, 1.0);
    }
    return weighted / max(count, 1e-4);
}

float AverageEV()
{
    float2 total = 0;
    [loop] for (int i = 0; i < 64; i++)
        total += Input.Load(int3(i & 7, i >> 3, 0)).xy;
    return total.x / max(total.y, 1e-4);
}

float4 HdrpAutoExpResolvePs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float ev = (Limits.x > 0 ? HistogramEV() : AverageEV()) - Limits.w;
    if (Adaptation.x == 0)
    {
        float previous = Previous.Load(int3(0, 0, 0)).w;
        float speed = ev > previous ? Adaptation.z : Adaptation.w;
        ev = lerp(previous, ev, 1.0 - exp2(-speed * Adaptation.y));
    }
    ev = clamp(ev, Limits.y, Limits.z);
    float multiplier = clamp(rcp(Meter.y * exp2(ev)), 1e-5, 1e5);
    return float4(multiplier, rcp(multiplier), multiplier * Exposure.Load(int3(0, 0, 0)).y, ev);
}
#endif
