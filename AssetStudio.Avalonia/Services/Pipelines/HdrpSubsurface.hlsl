cbuffer SubsurfaceCamera : register(b0)
{
    float4 Screen; // Size in pixels, vertical focal length, perspective flag.
    float4 ProjectionZ;
    float SampleBudget;
};
cbuffer DiffusionProfiles : register(b1)
{
    float4 Shape[16];
    float4 Transmission[16];
    float4 ScaleAndRadius[16];
};

Texture2D<float4> Light : register(t0);
Texture2D<float4> Material : register(t1);
Texture2D<float> Depth : register(t2);

float EyeDepth(float depth)
{
    return abs((ProjectionZ.y - depth * ProjectionZ.w) / (depth * ProjectionZ.z - ProjectionZ.x));
}

// Invert the Burley distribution for a unit scattering distance.
float Radius(float probability, out float inverseDensity)
{
    float u = 1.0 - probability;
    float g = 1.0 + 4.0 * u * (2.0 * u + sqrt(1.0 + 4.0 * u * u));
    float p = exp2(log2(g) / 3.0);
    float e = 4.0 * u / (1.0 + p + rcp(p));
    inverseDensity = rcp(e * (1.0 + e * e));
    return -3.0 * log(e);
}

float4 HdrpSubsurface(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    int2 pixel = int2(uv * Screen.xy);
    float4 data = Material.Load(int3(pixel, 0));
    uint tag = (uint)round(data.a * 255.0);
    if (tag == 0u) discard;

    float4 center = Light.Load(int3(pixel, 0));
    float depth = Depth.Load(int3(pixel, 0));
    // A later opaque object may cover a scattering surface.
    if (abs(depth - center.a) > max(6e-8, abs(depth) * 0.001)) discard;

    uint profile = tag >> 4;
    float mask = (float)(tag & 15u) / 15.0;
    float4 shape = Shape[profile];
    float distance = EyeDepth(depth);
    float mmPerUnit = 1000.0 * ScaleAndRadius[profile].x / mask;
    float unitsPerPixel = max(1e-4, lerp(1.0, distance, Screen.w) / Screen.z);
    float pixelsPerMm = rcp(mmPerUnit * unitsPerPixel);
    float extent = ScaleAndRadius[profile].y * pixelsPerMm;
    uint count = (uint)min(SampleBudget, 0.78539816 * extent * extent);
    if (count < 1u) return float4(center.rgb * data.rgb, 0.0);

    float phase = frac(dot(pixel, float2(0.754877666, 0.569840296))) * 6.28318531;
    float2 direction;
    sincos(phase, direction.y, direction.x);
    float3 total = 0, weightSum = 0;
    [loop] for (uint i = 0u; i < count; ++i)
    {
        float inverseDensity;
        float radius = Radius((i + 0.5) / count, inverseDensity) * shape.w;
        int2 samplePixel = pixel + int2(round(direction * (radius * pixelsPerMm)));
        // Rotate by the golden angle without evaluating two trigonometric functions per tap.
        direction = direction * -0.737368878 + float2(-direction.y, direction.x) * 0.675490294;
        if (any(samplePixel < 0) || any(samplePixel >= (int2)Screen.xy)) continue;
        uint neighbor = (uint)round(Material.Load(int3(samplePixel, 0)).a * 255.0);
        if ((neighbor >> 4) != profile) continue;
        float4 light = Light.Load(int3(samplePixel, 0));
        float sampleDepth = Depth.Load(int3(samplePixel, 0));
        if (abs(sampleDepth - light.a) > max(6e-8, abs(sampleDepth) * 0.001)) continue;
        float z = (EyeDepth(sampleDepth) - distance) * mmPerUnit;
        float r = sqrt(radius * radius + z * z);
        float3 e = exp2(-0.48089835 * r * shape.rgb);
        float3 weight = e * (1.0 + e * e) * inverseDensity;
        total += light.rgb * weight;
        weightSum += weight;
    }
    return float4(data.rgb * total / max(weightSum, 1e-20), 0.0);
}
