// ps_4_0, entry point HdrpProbeFilter. The source mip chain may already be filtered.
TextureCube<float4> Source : register(t0);
SamplerState LinearClamp : register(s0);

cbuffer ProbeFace : register(b0)
{
    uint Face;
    uint SampleCount;
    float DecodeScale;
    float DecodeExponent;
    float ProjectionScale;
    float DecodeAlphaScale;
};

cbuffer ProbeKernel : register(b1)
{
    float4 Samples[89];
};

float3 FaceDirection(float2 uv)
{
    float2 p = 2.0 * uv - 1.0;
    if (Face == 0) return float3(1, -p.y, -p.x);
    if (Face == 1) return float3(-1, -p.y, p.x);
    if (Face == 2) return float3(p.x, 1, p.y);
    if (Face == 3) return float3(p.x, -1, -p.y);
    if (Face == 4) return float3(p.x, -p.y, 1);
    return float3(-p.x, -p.y, -1);
}

float3 Radiance(float3 direction)
{
    float4 s = Source.SampleLevel(LinearClamp, direction, 0);
    if (DecodeExponent > 0.0 || DecodeScale > 0.0)
    {
        float alpha = max(DecodeAlphaScale * (s.a - 1.0) + 1.0, 0.0);
        float scale = DecodeScale > 0.0 ? DecodeScale : 1.0;
        float gain = DecodeExponent > 0.0 ? (alpha > 0.0 ? scale * pow(alpha, DecodeExponent) : 0.0) : scale;
        s.rgb *= gain;
    }
    return s.rgb;
}

float3 OctahedralDirection(float2 uv)
{
    float2 p = (uv * 2.0 - 1.0) * ProjectionScale;
    if (abs(p.x) > 1.0) p = float2(2.0 * sign(p.x) - p.x, -p.y);
    if (abs(p.y) > 1.0) p = float2(-p.x, 2.0 * sign(p.y) - p.y);
    float3 n = float3(p, 1.0 - abs(p.x) - abs(p.y));
    n.xy += float2(n.x < 0.0 ? 1.0 : -1.0, n.y < 0.0 ? 1.0 : -1.0) * saturate(-n.z);
    return n;
}

float4 HdrpProbeFilter(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float3 n = normalize(ProjectionScale > 0.0 ? OctahedralDirection(uv) : FaceDirection(uv));
    if (SampleCount == 1)
        return float4(Radiance(n), 1);

    float signZ = n.z >= 0.0 ? 1.0 : -1.0;
    float a = 1.0 / (signZ + n.z);
    float xy = n.x * n.y * a;
    float3 tangent = float3(signZ * n.x * n.x * a - 1.0, signZ * xy, signZ * n.x);
    float3 bitangent = float3(xy, n.y * n.y * a - signZ, n.y);
    float3 color = 0.0;
    [loop]
    for (uint i = 0; i < SampleCount; ++i)
    {
        float4 s = Samples[i];
        color += Radiance(tangent * s.x + bitangent * s.y + n * s.z) * s.w;
    }
    return float4(color, 1);
}
