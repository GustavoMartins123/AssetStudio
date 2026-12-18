// Projection and blending are independent for the mask and each material layer.
Texture2D LayerHeight0 : register(t32);
Texture2D LayerHeight1 : register(t33);
Texture2D LayerHeight2 : register(t34);
Texture2D LayerHeight3 : register(t35);
Texture2D LayerInfluenceMap : register(t36);

struct LayerCoordinates
{
    float2 uv, dx, dy;
    float3 position, dpdx, dpdy;
    float3 projection;
    float mode;
};

LayerCoordinates LayerUv(VsOut input, float2 uv, float2 dx, float2 dy, float3 dpdx, float3 dpdy,
    float4 st, float mode, float worldScale, float3 projection)
{
    LayerCoordinates c = (LayerCoordinates)0;
    c.position = input.posWS * worldScale;
    c.dpdx = dpdx * worldScale;
    c.dpdy = dpdy * worldScale;
    c.mode = mode;
    c.projection = projection;
    c.uv = (mode == 4 ? c.position.xz : uv) * st.xy + st.zw;
    c.dx = (mode == 4 ? c.dpdx.xz : dx) * st.xy;
    c.dy = (mode == 4 ? c.dpdy.xz : dy) * st.xy;
    return c;
}

float4 ReadLayerMap(Texture2D tex, LayerCoordinates c, float4 st, float level)
{
    float4 value = 0;
    if (c.mode != 5)
        value = level >= 0 ? tex.SampleLevel(LinearSampler, c.uv, level) : tex.SampleGrad(LinearSampler, c.uv, c.dx, c.dy);
    else
    {
        if (c.projection.x > 0)
        {
            float2 uv = c.position.zy * st.xy + st.zw;
            value += c.projection.x * (level >= 0 ? tex.SampleLevel(LinearSampler, uv, level)
                : tex.SampleGrad(LinearSampler, uv, c.dpdx.zy * st.xy, c.dpdy.zy * st.xy));
        }
        if (c.projection.y > 0)
        {
            float2 uv = c.position.xz * st.xy + st.zw;
            value += c.projection.y * (level >= 0 ? tex.SampleLevel(LinearSampler, uv, level)
                : tex.SampleGrad(LinearSampler, uv, c.dpdx.xz * st.xy, c.dpdy.xz * st.xy));
        }
        if (c.projection.z > 0)
        {
            float2 uv = c.position.xy * st.xy + st.zw;
            value += c.projection.z * (level >= 0 ? tex.SampleLevel(LinearSampler, uv, level)
                : tex.SampleGrad(LinearSampler, uv, c.dpdx.xy * st.xy, c.dpdy.xy * st.xy));
        }
    }
    return value;
}

float2 LayerNormalSlope(float4 packed, float scale)
{
    float2 xy = float2(packed.r * packed.a, packed.g) * 2.0 - 1.0;
    return xy * (scale * rsqrt(max(1.0 - dot(xy, xy), 0.0078125)));
}

float3 ReadLayerNormal(Texture2D tex, LayerCoordinates c, float4 st, float scale, float3 N, float3 T, float3 B)
{
    float3 grad = 0;
    if (c.mode < 4)
    {
        float2 slope = LayerNormalSlope(tex.SampleGrad(LinearSampler, c.uv, c.dx, c.dy), scale);
        grad = T * slope.x + B * slope.y;
    }
    else if (c.mode == 4)
        grad.xz = LayerNormalSlope(tex.SampleGrad(LinearSampler, c.uv, c.dx, c.dy), scale);
    else
    {
        if (c.projection.x > 0)
            grad.zy += c.projection.x * LayerNormalSlope(tex.SampleGrad(LinearSampler,
                c.position.zy * st.xy + st.zw, c.dpdx.zy * st.xy, c.dpdy.zy * st.xy), scale);
        if (c.projection.y > 0)
            grad.xz += c.projection.y * LayerNormalSlope(tex.SampleGrad(LinearSampler,
                c.position.xz * st.xy + st.zw, c.dpdx.xz * st.xy, c.dpdy.xz * st.xy), scale);
        if (c.projection.z > 0)
            grad.xy += c.projection.z * LayerNormalSlope(tex.SampleGrad(LinearSampler,
                c.position.xy * st.xy + st.zw, c.dpdx.xy * st.xy, c.dpdy.xy * st.xy), scale);
    }
    return grad - N * dot(grad, N);
}

float4 HeightMasks(float4 mask, float4 heights)
{
    float lowest = min(heights.x, heights.y);
    if (HdrpFeatures.z >= 3) lowest = min(lowest, heights.z);
    if (HdrpFeatures.z == 4) lowest = min(lowest, heights.w);
    float4 relative = (heights - lowest) * mask;
    float peak = max(max(relative.x, relative.y), max(relative.z, relative.w));
    float4 blend = (max(relative - peak + LayerBlend.z, 0.0) + 1e-6) * mask;
    return blend / max(1e-6, max(max(blend.x, blend.y), max(blend.z, blend.w)));
}

struct LayerSurface
{
    float4 color;
    float3 mean;
    float3 surface;
    float3 slope;
};

LayerSurface ReadLayer(uint i, LayerCoordinates c, Texture2D colorMap, Texture2D maskMap,
    Texture2D normalMap, float3 N, float3 T, float3 B, bool computeMean)
{
    HdrpLayer layer = Layers[i];
    uint slot = i * 3u - 2u;
    LayerSurface s = (LayerSurface)0;
    s.color = i == 0 ? BaseColor : layer.color;
    s.mean = s.color.rgb;
    if (i == 0 || HasHdrpMap(slot))
    {
        s.color *= ReadLayerMap(colorMap, c, layer.scaleOffset, -1);
        if (computeMean)
            s.mean *= ReadLayerMap(colorMap, c, layer.scaleOffset, LayerColorMipLevel[i]).rgb;
    }
    s.surface = float3(i == 0 ? PbrParams.xy : layer.surface.xy, 1.0);
    if (i == 0 ? (SurfaceFlags & FLAG_HAS_MASK) != 0 : HasHdrpMap(slot + 1u))
    {
        float4 mask = ReadLayerMap(maskMap, c, layer.scaleOffset, -1);
        s.surface.xy = lerp(layer.remap.xz, layer.remap.yw, mask.ra);
        s.surface.z = lerp(layer.surface.w, HdrpRemap[i], mask.g);
    }
    if (i == 0 ? (SurfaceFlags & FLAG_HAS_NORMAL) != 0 : HasHdrpMap(slot + 2u))
        s.slope = ReadLayerNormal(normalMap, c, layer.scaleOffset, layer.surface.z, N, T, B);
    return s;
}

void AddLayer(inout LayerSurface sum, LayerSurface layer, float weight)
{
    sum.color += weight * layer.color;
    sum.mean += weight * layer.mean;
    sum.surface += weight * layer.surface;
    sum.slope += weight * layer.slope;
}

void BlendHdrpLayers(VsOut input, float2 uv, float2 dx, float2 dy, float3 dp1, float3 dp2,
    inout float3 albedo, inout float alpha, inout float metallic, inout float smoothness, inout float ao, inout float3 N)
{
    float3 projection = max(abs(N) - 0.2, 0.0);
    projection *= projection * projection;
    projection /= dot(projection, 1.0);
    LayerCoordinates blend = LayerUv(input, uv, dx, dy, dp1, dp2, LayerMaskST, LayerBlend.x, LayerBlend.y, projection);
    float4 masks = 1.0;
    if (HasHdrpMap(0)) masks = ReadLayerMap(LayerOrCoatMask, blend, LayerMaskST, -1);
    if (HdrpFeatures.w == 1) masks *= saturate(input.color);
    if (HdrpFeatures.w == 2) masks = saturate(masks + 2.0 * input.color - 1.0);
    float4 m = masks.argb;
    if (HdrpFeatures.z < 4) m.w = 0;
    if (HdrpFeatures.z < 3) m.z = 0;

    LayerCoordinates c0 = LayerUv(input, uv, dx, dy, dp1, dp2, Layers[0].scaleOffset, LayerMapping.x, LayerWorldScale.x, projection);
    LayerCoordinates c1 = LayerUv(input, uv, dx, dy, dp1, dp2, Layers[1].scaleOffset, LayerMapping.y, LayerWorldScale.y, projection);
    LayerCoordinates c2 = LayerUv(input, uv, dx, dy, dp1, dp2, Layers[2].scaleOffset, LayerMapping.z, LayerWorldScale.z, projection);
    LayerCoordinates c3 = LayerUv(input, uv, dx, dy, dp1, dp2, Layers[3].scaleOffset, LayerMapping.w, LayerWorldScale.w, projection);
    if (LayerBlend.z > 0)
    {
        float4 h = LayerHeightCenter;
        if (HasHdrpMap(10)) h.x = ReadLayerMap(LayerHeight0, c0, Layers[0].scaleOffset, -1).r;
        if (HasHdrpMap(11)) h.y = ReadLayerMap(LayerHeight1, c1, Layers[1].scaleOffset, -1).r;
        if (HasHdrpMap(12)) h.z = ReadLayerMap(LayerHeight2, c2, Layers[2].scaleOffset, -1).r;
        if (HasHdrpMap(13)) h.w = ReadLayerMap(LayerHeight3, c3, Layers[3].scaleOffset, -1).r;
        m = HeightMasks(m, (h - LayerHeightCenter) * LayerHeightAmplitude);
    }
    float4 w;
    w.w = m.w;
    w.z = min(m.z, 1.0 - w.w);
    w.y = min(m.y, saturate(1.0 - w.w - w.z));
    w.x = min(m.x, saturate(1.0 - w.w - w.z - w.y));

    float influence = LayerBlend.w;
    if (HasHdrpMap(14))
        influence *= ReadLayerMap(LayerInfluenceMap, c0, Layers[0].scaleOffset, -1).r;
    float inheritColor = influence * dot(w, LayerInheritColor) * masks.a;
    float inheritNormal = influence * dot(w, LayerInheritNormal);
    float3 T = HdrpTangent(N, input.tangentWS.xyz, dp1, dp2, dx, dy);
    float3 B = cross(N, T) * sign(input.tangentWS.w * WorldTransformParams.w);
    LayerSurface base = ReadLayer(0, c0, BaseMap, MaskMap, NormalMap, N, T, B, inheritColor > 0);
    LayerSurface sum = (LayerSurface)0;
    AddLayer(sum, base, w.x);
    if (w.y > 0)
        AddLayer(sum, ReadLayer(1, c1, Layer1ColorOrFeatureMask, Layer1MaskOrThickness, Layer1NormalOrTransmission,
            N, T, B, inheritColor > 0), w.y);
    if (w.z > 0)
        AddLayer(sum, ReadLayer(2, c2, Layer2Color, Layer2Mask, Layer2Normal, N, T, B, inheritColor > 0), w.z);
    if (w.w > 0)
        AddLayer(sum, ReadLayer(3, c3, Layer3Color, Layer3Mask, Layer3Normal, N, T, B, inheritColor > 0), w.w);

    if (inheritColor > 0)
    {
        float3 delta = base.color.rgb - sum.mean;
        float3 dark = base.color.rgb * sum.color.rgb / max(sum.mean, 0.001) - sum.color.rgb;
        sum.color.rgb += inheritColor * (sum.color.rgb > sum.mean ? delta : dark);
    }
    sum.slope += base.slope * (inheritNormal * inheritNormal * masks.a);
    N = normalize(N + sum.slope);
    albedo = sum.color.rgb;
    alpha = saturate(sum.color.a);
    metallic = sum.surface.x;
    smoothness = sum.surface.y;
    ao = sum.surface.z;
}
