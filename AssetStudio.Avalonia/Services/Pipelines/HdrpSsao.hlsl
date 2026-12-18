// ps_4_0. HdrpSsao writes the half-resolution mask. HdrpSsaoBlur filters it.
cbuffer AmbientOcclusion : register(b0)
{
    row_major float4x4 InverseViewProjection;
    float4 ScreenSize;
    float4 Projection;
    float4 Filter;
};
Texture2D<float4> Source : register(t0);
SamplerState PointClamp : register(s0);

float3 Reconstruct(float2 pixel, float depth)
{
    float2 ndc = (pixel + 0.5) * ScreenSize.zw * float2(2, -2) + float2(-1, 1);
    float4 p = mul(float4(ndc, depth, 1), InverseViewProjection);
    return p.xyz / max(abs(p.w), 1e-8);
}

float3 Tangent(float2 pixel, float2 step, float depth, float3 center)
{
    float low = Source.SampleLevel(PointClamp, (pixel - step + 0.5) * ScreenSize.zw, 0).r;
    float high = Source.SampleLevel(PointClamp, (pixel + step + 0.5) * ScreenSize.zw, 0).r;
    bool forward = high > 0 && (low == 0 || abs(high - depth) < abs(low - depth));
    float orientation = forward ? 1.0 : -1.0;
    return (Reconstruct(pixel + step * orientation, forward ? high : low) - center) * orientation;
}

float4 HdrpSsao(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 pixel = floor(uv * ScreenSize.xy + 0.001);
    float depth = Source.SampleLevel(PointClamp, (pixel + 0.5) * ScreenSize.zw, 0).r;
    if (depth <= 0)
        return 0;
    float3 center = Reconstruct(pixel, depth);
    float3 dx = Tangent(pixel, float2(1, 0), depth, center);
    float3 dy = Tangent(pixel, float2(0, 1), depth, center);
    float3 n = cross(dx, dy);
    n *= rsqrt(max(dot(n, n), 1e-20));
    if (dot(n, center) > 0)
        n = -n;
    float projected = Projection.x * Projection.y;
    float radius = min(Projection.z, max(2.0, Filter.w > 0.5 ? projected : projected / max(length(center), 0.05)));
    float invRadiusSq = rcp(Projection.y * Projection.y);
    // Each 4 x 4 tile covers all sixteen rotations. Adjacent pixels sample opposite sides.
    float2 cell = fmod(floor(position.xy), 4.0);
    float phase = frac(cell.x * 0.5 + cell.y * 0.25 + floor(cell.x * 0.5) * 0.125 + floor(cell.y * 0.5) * 0.0625);
    float2 dir;
    sincos(phase * 6.2831853, dir.y, dir.x);
    float sum = 0;
    [unroll] for (int i = 0; i < 8; i++)
    {
        float distance = (0.35 + i * 0.085) * radius;
        float2 p = pixel + round(dir * distance);
        float z = Source.SampleLevel(PointClamp, (p + 0.5) * ScreenSize.zw, 0).r;
        float3 delta = Reconstruct(p, z) - center;
        float distSq = dot(delta, delta);
        float cosine = saturate((dot(n, delta) * rsqrt(max(distSq, 1e-8)) - 0.05) / 0.95);
        float falloff = saturate(1.0 - distSq * invRadiusSq);
        sum += z > 0 ? cosine * falloff * falloff : 0;
        // Rotate by the golden angle without evaluating trigonometric functions for each tap.
        dir = float2(-0.7373689 * dir.x - 0.6754903 * dir.y, 0.6754903 * dir.x - 0.7373689 * dir.y);
    }
    float obscurance = saturate(sum * Projection.w * 0.21);
    // Two normalized bytes preserve depth in the existing RGBA8 target.
    float encoded = depth * 255.0;
    return float4(obscurance, floor(encoded) / 255.0, frac(encoded), 1);
}

float DecodeDepth(float4 value)
{
    return value.g + value.b / 255.0;
}

float4 HdrpSsaoBlur(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float4 center = Source.SampleLevel(PointClamp, uv, 0);
    if (center.a == 0) return 0;
    float depth = DecodeDepth(center);
    float precision = Filter.z / max(depth, 1e-5);
    float2 accum = float2(center.r, 1.0);
    [unroll] for (int y = -2; y <= 2; y++)
    [unroll] for (int x = -2; x <= 2; x++)
    {
        int d = x * x + y * y;
        if (d > 0 && d <= 5)
        {
            float4 sampleAO = Source.SampleLevel(PointClamp, uv + float2(x, y) * Filter.xy, 0);
            float difference = (DecodeDepth(sampleAO) - depth) * precision;
            float weight = sampleAO.a * saturate(1.0 - 0.5 * abs(difference)) * (1.0 - d * 0.1);
            accum += float2(sampleAO.r, 1.0) * weight;
        }
    }
    return float4((accum.x / accum.y).xxx, 1);
}
