// ps_4_0, entry point PostFxFinalLdrPs
cbuffer PostFxFinalLdrCb : register(b0)
{
    float4 GrainParams0;      // x=intensity, y=response, z=scalePixels, w=colored
    float4 GrainParams1;      // x=width, y=height, z=seed, w=enabled
    float4 GrainParams2;      // x=presetIndex, y=hasCustomTex, z=ditheringEnabled, w=passThroughGamma
    float4 OutputParams;      // x=preserveOutputAlpha, y=0 gamma, 1 linear to display, 2 keep linear, zw=grain size
};

Texture2D<float4> SourceTex : register(t0);
Texture2D<float4> GrainTex : register(t1);
SamplerState LinearClamp : register(s0);
SamplerState LinearWrap : register(s1);

float3 LinearToSrgb(float3 c)
{
    c = saturate(c);
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(max(c, 1e-6), 1.0 / 2.4) - 0.055;
    return (c <= 0.0031308) ? lo : hi;
}

// Integer scrambling keeps the film pattern independent of floating-point FMA contraction.
float GrainNoise(uint2 cell, uint frame, uint channel)
{
    uint bits = cell.x * 0x9e3779b9u + cell.y * 0x85ebca6bu + frame * 0xc2b2ae35u + channel;
    bits ^= bits >> 16u;
    bits *= 0x7feb352du;
    bits ^= bits >> 15u;
    bits *= 0x846ca68bu;
    bits ^= bits >> 16u;
    return (bits >> 8u) * (1.0 / 16777216.0);
}

float InterleavedGradientNoise(float2 pos)
{
    return frac(52.9829189 * frac(dot(pos, float2(0.06711056, 0.00583715))));
}

float3 EvaluateGrainPreset(float2 pixelPos, float seed, float preset, float scalePx, bool colored)
{
    float p = floor(preset + 0.5);
    float grainFreq = max(scalePx, 0.25);
    if (p >= 2.0 && p <= 7.0)
        grainFreq *= 1.0 + (p - 2.0) * 0.15;
    else if (p >= 8.0)
        grainFreq *= 1.65;

    uint2 cell = (uint2)floor(pixelPos / grainFreq);
    uint frame = asuint(seed);
    float baseN = GrainNoise(cell, frame, 1u) + GrainNoise(cell, frame, 2u) - 1.0;
    if (p == 1.0 || p == 5.0 || p == 7.0 || p == 9.0)
    {
        uint2 fine = (uint2)floor(pixelPos * 1.7 / grainFreq);
        baseN = lerp(baseN, GrainNoise(fine, frame, 3u) * 2.0 - 1.0, 0.35);
    }

    if (!colored)
        return baseN.xxx;

    float r = GrainNoise(cell, frame, 4u) * 2.0 - 1.0;
    float g = GrainNoise(cell, frame, 5u) * 2.0 - 1.0;
    float b = GrainNoise(cell, frame, 6u) * 2.0 - 1.0;
    return float3(r, g, b);
}

float4 PostFxFinalLdrPs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float4 src = SourceTex.SampleLevel(LinearClamp, uv, 0);
    float3 c = src.rgb;
    bool3 ok = (c >= -3.402823e38) && (c <= 3.402823e38);
    c = max(ok ? c : 0.0, 0.0);

    if (GrainParams1.w > 0.5 && GrainParams0.x > 0.0)
    {
        float3 grain;
        if (GrainParams2.y > 0.5)
        {
            float2 tileUv = uv * (GrainParams1.xy / max(GrainParams0.z * OutputParams.zw, 1.0)) + float2(GrainParams1.z * 0.37, GrainParams1.z * 0.61);
            float4 texG = GrainTex.SampleLevel(LinearWrap, tileUv, 0) * 2.0 - 1.0;
            grain = GrainParams0.w > 0.5 ? texG.rgb : texG.aaa;
        }
        else
        {
            float2 pixelCenter = floor(uv * GrainParams1.xy) + 0.5;
            grain = EvaluateGrainPreset(pixelCenter, GrainParams1.z, GrainParams2.x, GrainParams0.z, GrainParams0.w > 0.5);
        }

        float lum = dot(c, float3(0.2126729, 0.7151522, 0.0721750));
        float response = lerp(1.0, 1.0 - sqrt(saturate(lum)), saturate(GrainParams0.y));
        c += c * grain * (GrainParams0.x * response);
    }

    float outAlpha = OutputParams.x > 0.5 ? saturate(src.a) : 1.0;
    if (OutputParams.y > 1.5)
        return float4(max(c, 0.0), outAlpha);

    if (OutputParams.y > 0.5 && GrainParams2.w <= 0.5)
        c = LinearToSrgb(c);
    else
        c = saturate(c);

    if (GrainParams2.z > 0.5)
    {
        float n0 = InterleavedGradientNoise(position.xy);
        float n1 = InterleavedGradientNoise(position.xy + float2(17.0, 31.0));
        float tri = (n0 + n1 - 1.0) * (1.0 / 255.0);
        c = saturate(c + tri);
    }

    return float4(c, outAlpha);
}
