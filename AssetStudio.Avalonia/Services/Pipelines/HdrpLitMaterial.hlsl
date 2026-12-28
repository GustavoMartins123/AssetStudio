#include "HdrpLitBrdf.hlsl"

struct HdrpLayer
{
    float4 color;
    float4 scaleOffset;
    float4 surface; // Metallic, smoothness, normal scale, minimum AO.
    float4 remap;
};

cbuffer HdrpLitMaterialCb : register(b6)
{
    float4 HdrpFeatures; // Material ID, assigned maps, layer count, vertex color mode.
#ifdef HDRP_LAYERED
    float4 LayerColorMipLevel;
#else
    float4 HdrpSpecular; // Coat, anisotropy, iridescence mask and thickness.
#endif
    float4 HdrpSubsurface; // Scattering mask, transmission mask, thickness and profile index.
    float4 HdrpRemap; // Thickness range, or maximum AO per layer for LayeredLit.
    float4 LayerMaskST;
#ifdef HDRP_LAYERED
    float4 LayerBlend; // Mask projection and world scale, height transition, main layer influence.
    float4 LayerHeightAmplitude;
    float4 LayerHeightCenter;
#else
    float4 DiffusionShape;
    float4 TransmissionTintAndFresnel;
    float4 WorldScaleAndThickness;
#endif
#ifdef HDRP_LAYERED
    HdrpLayer Layers[4];
    float4 LayerMapping;
    float4 LayerWorldScale;
    float4 LayerInheritColor;
    float4 LayerInheritNormal;
#else
    HdrpLayer Layers[4];
    float4 CoatMaskScaleOffset;
    float4 MetallicSmoothnessRemap;
    float4 AoRemapAndDetailScales;
    float4 SpecularColorAndDetailSmoothness;
    float4 EmissiveAndSpecializedKind;
    float4 SpecializedFlags;
    float4 SpecializedParams0;
    float4 SpecializedParams1;
#endif
};

// LayeredLit and single-layer Lit use mutually exclusive texture sets.
Texture2D LayerOrCoatMask : register(t22);
Texture2D Layer1ColorOrFeatureMask : register(t23);
Texture2D Layer1MaskOrThickness : register(t24);
Texture2D Layer1NormalOrTransmission : register(t25);
Texture2D Layer2Color : register(t26);
Texture2D Layer2Mask : register(t27);
Texture2D Layer2Normal : register(t28);
Texture2D Layer3Color : register(t29);
Texture2D Layer3Mask : register(t30);
Texture2D Layer3Normal : register(t31);

bool HasHdrpMap(uint slot)
{
    return ((uint)HdrpFeatures.y & (1u << slot)) != 0;
}

float3 HdrpTangentNormal(float4 sampleValue, float scale)
{
    float2 xy = (sampleValue.rg * 2.0 - 1.0) * scale;
    return float3(xy, sqrt(saturate(1.0 - dot(xy, xy))));
}

float3 HdrpTangent(float3 N, float3 tangent, float3 dp1, float3 dp2, float2 dx, float2 dy)
{
    float3 T = tangent - N * dot(tangent, N);
    if (dot(T, T) < 1e-8)
    {
        T = dp1 * dy.y - dp2 * dx.y;
        T = (T - N * dot(T, N)) * sign(dx.x * dy.y - dx.y * dy.x);
    }
    return T * rsqrt(max(1e-12, dot(T, T)));
}

#ifdef HDRP_LAYERED
#include "HdrpLayeredLit.hlsl"
#else
void AccumulateLayer(uint layerIndex, float weight, Texture2D colorTex, Texture2D maskTex, Texture2D normalTex,
    float2 uv, float2 dx, float2 dy, inout float4 color, inout float3 surface, inout float3 normalTS)
{
    HdrpLayer layer = Layers[layerIndex];
    uint slot = layerIndex * 3u - 2u;
    float2 st = uv * layer.scaleOffset.xy + layer.scaleOffset.zw;
    dx *= layer.scaleOffset.xy;
    dy *= layer.scaleOffset.xy;
    float4 c = layer.color;
    if (HasHdrpMap(slot))
        c *= colorTex.SampleGrad(LinearSampler, st, dx, dy);
    float3 m = float3(layer.surface.xy, 1.0);
    if (HasHdrpMap(slot + 1u))
    {
        float4 mask = maskTex.SampleGrad(LinearSampler, st, dx, dy);
        m.xy = lerp(layer.remap.xz, layer.remap.yw, mask.ra);
        m.z = lerp(layer.surface.w, HdrpRemap[layerIndex], mask.g);
    }
    float3 n = float3(0, 0, 1);
    if (HasHdrpMap(slot + 2u))
        n = HdrpTangentNormal(normalTex.SampleGrad(LinearSampler, st, dx, dy), layer.surface.z);
    color += weight * c;
    surface += weight * m;
    normalTS += weight * n;
}

void BlendHdrpLayers(VsOut input, float2 uv, float2 dx, float2 dy, float3 dp1, float3 dp2,
    inout float3 albedo, inout float alpha, inout float metallic, inout float smoothness, inout float ao, inout float3 N)
{
    float2 uv0 = (uv - UvScaleOffset.zw) / UvScaleOffset.xy;
    float2 dx0 = dx / UvScaleOffset.xy, dy0 = dy / UvScaleOffset.xy;
    float4 masks = 1.0;
    if (HasHdrpMap(0))
        masks = LayerOrCoatMask.SampleGrad(LinearSampler, uv0 * LayerMaskST.xy + LayerMaskST.zw, dx0 * LayerMaskST.xy, dy0 * LayerMaskST.xy);
    if (HdrpFeatures.w == 1.0) masks *= saturate(input.color);
    if (HdrpFeatures.w == 2.0) masks = saturate(masks + 2.0 * input.color - 1.0);
    // Higher layers take priority. Alpha controls the remaining contribution of layer zero.
    float4 weights;
    weights.w = HdrpFeatures.z == 4.0 ? masks.b : 0.0;
    weights.z = HdrpFeatures.z >= 3.0 ? min(masks.g, 1.0 - weights.w) : 0.0;
    weights.y = min(masks.r, saturate(1.0 - weights.w - weights.z));
    weights.x = min(masks.a, saturate(1.0 - weights.w - weights.z - weights.y));
    float4 color = weights.x * float4(albedo, alpha);
    float3 surface = float3(metallic, smoothness, ao);
    if ((SurfaceFlags & FLAG_HAS_MASK) != 0u)
    {
        surface.xy = lerp(Layers[0].remap.xz, Layers[0].remap.yw, surface.xy);
        surface.z = lerp(Layers[0].surface.w, HdrpRemap.x, ao);
    }
    surface *= weights.x;
    float3 normalTS = float3(0, 0, 1);
    if ((SurfaceFlags & FLAG_HAS_NORMAL) != 0u)
        normalTS = HdrpTangentNormal(NormalMap.SampleGrad(LinearSampler, uv, dx, dy), Layers[0].surface.z);
    normalTS *= weights.x;
    if (weights.y > 0.0)
        AccumulateLayer(1, weights.y, Layer1ColorOrFeatureMask, Layer1MaskOrThickness, Layer1NormalOrTransmission,
            uv0, dx0, dy0, color, surface, normalTS);
    if (weights.z > 0.0)
        AccumulateLayer(2, weights.z, Layer2Color, Layer2Mask, Layer2Normal, uv0, dx0, dy0, color, surface, normalTS);
    if (weights.w > 0.0)
        AccumulateLayer(3, weights.w, Layer3Color, Layer3Mask, Layer3Normal, uv0, dx0, dy0, color, surface, normalTS);
    if (dot(normalTS.xy, normalTS.xy) > 0.0)
    {
        float3 T = HdrpTangent(N, input.tangentWS.xyz, dp1, dp2, dx, dy);
        float3 B = cross(N, T) * sign(input.tangentWS.w * WorldTransformParams.w);
        N = normalize(T * normalTS.x + B * normalTS.y + N * normalTS.z);
    }
    albedo = color.rgb;
    alpha = saturate(color.a);
    metallic = surface.x;
    smoothness = surface.y;
    ao = surface.z;
}
#endif

MaterialBSDF BuildHdrpLitMaterial(VsOut input, float3 N, float3 V, float3 albedo, float metallic,
    float pr, float nv, float2 dx, float2 dy, float3 dp1, float3 dp2)
{
    MaterialBSDF mat = (MaterialBSDF)0;
    mat.N = N;
    mat.diffuse = albedo * (1.0 - metallic);
    mat.f0 = lerp(0.04, albedo, metallic);
    mat.perceptualRoughness = pr;
#ifndef HDRP_LAYERED
    float2 uv = input.uvs.xy;
    uint feature = (uint)HdrpFeatures.x;
    uint specializedKind = (uint)(EmissiveAndSpecializedKind.w + 0.5);
    mat.coatMask = HdrpSpecular.x;
    if (mat.coatMask > 0 && HasHdrpMap(0))
    {
        float2 coatUv = uv * CoatMaskScaleOffset.xy + CoatMaskScaleOffset.zw;
        mat.coatMask *= LayerOrCoatMask.SampleGrad(LinearSampler, coatUv, dx * CoatMaskScaleOffset.xy, dy * CoatMaskScaleOffset.xy).r;
    }
    mat.hasCoat = mat.coatMask > 0;
    if (feature == 4u)
    {
        float3 specCol = max(SpecularColorAndDetailSmoothness.rgb, 0.0);
        mat.f0 = specCol;
        float maxSpec = max(specCol.r, max(specCol.g, specCol.b));
        mat.diffuse = albedo * saturate(1.0 - maxSpec);
    }
    else if (feature == 2u)
    {
        mat.hasAniso = true;
        mat.anisotropy = HdrpSpecular.y;
        if (HasHdrpMap(1)) mat.anisotropy *= Layer1ColorOrFeatureMask.SampleGrad(LinearSampler, uv, dx, dy).r;
        mat.T = HdrpTangent(N, input.tangentWS.xyz, dp1, dp2, dx, dy);
        mat.B = cross(N, mat.T);
        if (HasHdrpMap(2))
        {
            float2 axis = Layer1MaskOrThickness.SampleGrad(LinearSampler, uv, dx, dy).rg * 2.0 - 1.0;
            mat.T = normalize(axis.x * mat.T + axis.y * mat.B * sign(input.tangentWS.w * WorldTransformParams.w));
            mat.B = cross(N, mat.T);
        }
    }
    else if (feature == 3u)
    {
        mat.hasIrid = true;
        mat.iridescenceMask = HdrpSpecular.z;
        if (HasHdrpMap(1)) mat.iridescenceMask *= Layer1ColorOrFeatureMask.SampleGrad(LinearSampler, uv, dx, dy).r;
        float thickness = HdrpSpecular.w;
        if (HasHdrpMap(2)) thickness = HdrpRemap.x + HdrpRemap.y * Layer1MaskOrThickness.SampleGrad(LinearSampler, uv, dx, dy).r;
        ApplyHdrpIridescence(mat, V, nv, thickness);
    }
    else if (feature == 0u || feature == 5u)
    {
        bool transmissionEnabled = feature == 5u || HdrpSubsurface.y > 0.0;
        mat.f0 = transmissionEnabled ? TransmissionTintAndFresnel.a : 0.04;
        mat.diffuse = albedo;
#ifdef HDRP_SUBSURFACE
        mat.subsurfaceMask = HdrpSubsurface.x;
        if (HasHdrpMap(1)) mat.subsurfaceMask *= Layer1ColorOrFeatureMask.SampleGrad(LinearSampler, uv, dx, dy).r;
        // Split the albedo between lighting and diffusion unless the profile requests post-scatter texturing.
        if (mat.subsurfaceMask > 0.0)
        {
            mat.f0 = TransmissionTintAndFresnel.a;
            mat.diffuse = HdrpRemap.w > 0.0 ? 1.0 : sqrt(albedo);
        }
#endif
        float transmission = HdrpSubsurface.y;
        if (HasHdrpMap(3)) transmission *= Layer1NormalOrTransmission.SampleGrad(LinearSampler, uv, dx, dy).r;
        mat.hasTransmission = transmission > 0;
        if (mat.hasTransmission)
        {
            float thickness = HdrpSubsurface.z;
            if (HasHdrpMap(2)) thickness = HdrpRemap.x + HdrpRemap.y * Layer1MaskOrThickness.SampleGrad(LinearSampler, uv, dx, dy).r;
            thickness = WorldScaleAndThickness.z + WorldScaleAndThickness.w * thickness;
            float3 e = exp2((-LOG2_E / 3.0) * thickness * DiffusionShape.rgb);
            mat.transmittance = TransmissionTintAndFresnel.rgb * (e * (e * e + 3.0)) * transmission;
        }
    }
    if (specializedKind == 1u)
    {
        mat.diffuse = albedo;
        mat.f0 = max(SpecializedParams0.rgb, 0.04);
    }
    else if (specializedKind == 2u)
    {
        mat.f0 = max(SpecializedParams0.rgb, 0.04);
        mat.hasAniso = true;
        mat.anisotropy = HdrpSpecular.y;
        if (HasHdrpMap(1)) mat.anisotropy *= Layer1ColorOrFeatureMask.SampleGrad(LinearSampler, uv, dx, dy).r;
        float3 baseT = HdrpTangent(N, input.tangentWS.xyz, dp1, dp2, dx, dy);
        float tangentSign = (input.tangentWS.w * WorldTransformParams.w) < 0.0 ? -1.0 : 1.0;
        float3 baseB = cross(N, baseT) * tangentSign;
        if (HasHdrpMap(2))
        {
            float2 axis = Layer1MaskOrThickness.SampleGrad(LinearSampler, uv, dx, dy).rg * 2.0 - 1.0;
            float3 mappedT = axis.x * baseT + axis.y * baseB;
            if (dot(mappedT, mappedT) > 1e-8)
            {
                baseT = normalize(mappedT);
                baseB = cross(N, baseT) * tangentSign;
            }
        }
        mat.T = normalize(baseT + N * SpecializedParams0.w);
        mat.B = baseB;
    }
    else if (specializedKind == 3u)
    {
        float ior = max(SpecializedParams0.w, 1.0);
        float f0r = (ior - 1.0) / (ior + 1.0);
        mat.f0 = (f0r * f0r).xxx;
        mat.diffuse = albedo;
    }
    else if (specializedKind == 4u)
    {
        if (HdrpSpecular.z > 0.0 && feature != 3u)
        {
            mat.hasIrid = true;
            mat.iridescenceMask = HdrpSpecular.z;
            ApplyHdrpIridescence(mat, V, nv, HdrpSpecular.w);
        }
    }
#endif
    PrepareHdrpRoughness(mat, V, nv);
    return mat;
}

float3 ResolveHdrpLitEmission(float3 baseEmission, float liveInverseExposureScale)
{
#ifdef HDRP_LAYERED
    return baseEmission;
#else
    float3 result = baseEmission;
    uint emissiveFlags = (uint)SpecializedFlags.y;
    if ((emissiveFlags & 1u) != 0u && EmissiveAndSpecializedKind.y > 0.5)
    {
        result *= max(EmissiveAndSpecializedKind.z, 0.0);
    }
    if ((emissiveFlags & 2u) != 0u && liveInverseExposureScale > 0.0)
    {
        float weight = saturate(EmissiveAndSpecializedKind.x);
        result *= lerp(liveInverseExposureScale, 1.0, weight);
    }
    return result;
#endif
}
