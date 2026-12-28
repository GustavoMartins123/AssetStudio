// ps_4_0, entry point PostFxChromaticAberrationPs
#include "PostFxLensWarp.hlsli"
cbuffer PostFxCaCb : register(b0)
{
    float4 CaParams;   // x=intensity, y=maxSamples, z=hasSpectralLut, w=URP channel sampling
    float4 LensP1;
    float4 LensP2;
};

Texture2D<float4> ColorTex : register(t0);
Texture2D<float4> SpectralLutTex : register(t1);
SamplerState LinearClamp : register(s0);

float3 SanitizeHdr(float3 c)
{
    bool3 ok = (c >= -3.402823e38) && (c <= 3.402823e38);
    return max(ok ? c : 0.0, 0.0);
}

float3 AnalyticSpectrum(float t)
{
    float r = saturate(1.0 - abs(t - 0.17) * 3.0);
    float g = saturate(1.0 - abs(t - 0.50) * 3.0);
    float b = saturate(1.0 - abs(t - 0.83) * 3.0);
    return float3(r, g, b);
}

float4 PostFxChromaticAberrationPs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float intensity = max(CaParams.x, 0.0);
    if (intensity <= 1e-6)
        return ColorTex.SampleLevel(LinearClamp, uv, 0);

    float2 coords = 2.0 * uv - 1.0;
    float2 end = uv - coords * dot(coords, coords) * intensity * 0.05;
    float2 delta = end - uv;
    if (CaParams.w > 0.5)
    {
        float2 step = delta / 3.0;
        float4 color = ColorTex.SampleLevel(LinearClamp, WarpLens(uv, LensP1, LensP2), 0);
        color.g = ColorTex.SampleLevel(LinearClamp, WarpLens(uv + step, LensP1, LensP2), 0).g;
        color.b = ColorTex.SampleLevel(LinearClamp, WarpLens(uv + 2.0 * step, LensP1, LensP2), 0).b;
        return float4(SanitizeHdr(color.rgb), color.a);
    }
    uint width, height;
    ColorTex.GetDimensions(width, height);
    float maxSamples = max(3.0, CaParams.y);
    int samples = max(3, (int)min(maxSamples, ceil(length(delta * float2(width, height))) + 3.0));
    float2 stepUv = delta / (float)samples;

    float3 sum = 0.0;
    float3 filterSum = 0.0;
    float invCount = rcp((float)(samples - 1));
    [loop] for (int i = 0; i < samples; i++)
    {
        float t = ((float)i + 0.5) / (float)samples;
        float tWeight = (float)i * invCount;
        float3 w = CaParams.z > 0.5
            ? max(SpectralLutTex.SampleLevel(LinearClamp, float2(t, 0.5), 0).rgb, 0.0)
            : AnalyticSpectrum(tWeight);
        float2 sampleUv = saturate(uv + stepUv * (float)i);
        sum += SanitizeHdr(ColorTex.SampleLevel(LinearClamp, sampleUv, 0).rgb) * w;
        filterSum += w;
    }

    float3 outRgb = sum / max(filterSum, 1e-6);
    float alpha = ColorTex.SampleLevel(LinearClamp, uv, 0).a;
    return float4(outRgb, alpha);
}
