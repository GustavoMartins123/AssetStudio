// fxc /O3 /T ps_5_0 /E HighlightPlusComposite /Fo HighlightPlusComposite.dxbc HighlightPlus.hlsl
Texture2D<float> silhouette : register(t0);
Texture2D<float> cameraDepth : register(t1);

cbuffer Highlight : register(b0)
{
    float4 tint;
    float radius;
    float visibility;
    float layer;
    float quality;
    float4 viewport;
};

// Both depth buffers are reversed Z. A displaced fragment must pass the
// visibility test at its source as well as at the position it covers.
float Coverage(int2 pixel, float receiver)
{
    if (any(pixel < viewport.xy) || any(pixel >= viewport.zw))
        return 0;
    float depth = silhouette.Load(int3(pixel, 0));
    if (depth == 0)
        return 0;
    if (layer == 1 || visibility == 1)
        return 1;
    float front = max(receiver, cameraDepth.Load(int3(pixel, 0)));
    return visibility == 0 ? depth >= front : depth < front;
}

// Interpolate coverage instead of depth so subpixel widths never create
// fictitious surfaces between the model and empty space.
float DisplacedCoverage(float2 pixel, float receiver)
{
    int2 p = (int2)floor(pixel);
    float2 f = frac(pixel);
    float a = lerp(Coverage(p, receiver), Coverage(p + int2(1, 0), receiver), f.x);
    float b = lerp(Coverage(p + int2(0, 1), receiver), Coverage(p + int2(1, 1), receiver), f.x);
    return lerp(a, b, f.y);
}

float DirectionalCoverage(int2 pixel, float receiver)
{
    float result = 0;
    float count = 0;
    [loop]
    for (int i = 0; i < 8; i++)
    {
        if ((quality == 3 && i < 4) || (quality == 0 && i >= 4))
            continue;
        float2 direction = float2((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1);
        if (i < 4)
            direction = (i & 2) == 0 ? float2(direction.x, 0) : float2(0, direction.x);
        else
            direction *= rsqrt(2.0);
        float sampleValue = DisplacedCoverage(pixel + direction * radius, receiver);
        if (layer == 1)
            sampleValue = 1 - sampleValue;
        result = layer == 2 ? max(result, sampleValue) : result + sampleValue;
        count++;
    }
    return layer == 2 ? result : result / count;
}

// Highest quality uses the whole neighbourhood of the silhouette. The
// projected width and the actual viewport determine the sampling footprint.
float FilteredCoverage(int2 pixel, float receiver)
{
    float sum = 0;
    float weights = 0;
    float outline = 0;
    int2 extent = (int2)min(ceil(radius), viewport.zw - viewport.xy);
    [loop]
    for (int y = -extent.y; y <= extent.y; y++)
    {
        [loop]
        for (int x = -extent.x; x <= extent.x; x++)
        {
            float distance = length(float2(x, y));
            float coverage = saturate(radius + 1 - distance);
            if (coverage == 0)
                continue;
            float sampleValue = Coverage(pixel + int2(x, y), receiver);
            outline = max(outline, sampleValue * coverage);
            float weight = coverage * exp(-0.5 * distance * distance / (radius * radius));
            sum += weight * sampleValue;
            weights += weight;
        }
    }
    return layer == 2 ? outline : sum / weights;
}

float4 HighlightPlusComposite(float4 position : SV_Position) : SV_Target
{
    int2 pixel = (int2)position.xy;
    float center = silhouette.Load(int3(pixel, 0));
    if ((center > 0) != (layer < 2))
        discard;
    float receiver = cameraDepth.Load(int3(pixel, 0));
    if (layer < 2 && center < receiver)
        discard;
    float coverage = 1;
    if (layer > 0)
    {
        [branch]
        if (quality == 2)
            coverage = FilteredCoverage(pixel, receiver);
        else
            coverage = DirectionalCoverage(pixel, receiver);
    }
    float weight = tint.a * coverage;
    return float4(tint.rgb * weight, saturate(weight));
}
