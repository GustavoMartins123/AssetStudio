// Sample the lens at the requested image coordinate, including per-channel offsets.
float2 WarpLens(float2 uv, float4 lensCenterAxis, float4 lensProjection)
{
    if (lensProjection.w == 0.0)
        return uv;
    float2 scaled = (uv - 0.5) * lensProjection.z + 0.5;
    float2 displacement = (scaled - 0.5 - lensCenterAxis.xy) * lensCenterAxis.zw;
    float radius = length(displacement);
    if (radius == 0.0)
        return scaled;
    float factor = lensProjection.w > 0.0
        ? tan(radius * lensProjection.x) / (radius * lensProjection.y)
        : lensProjection.x * atan(radius * lensProjection.y) / radius;
    return scaled + displacement * (factor - 1.0);
}
