// Matches FallbackObjectCb and the shared scene geometry vertex shader.
cbuffer MaterialObject : register(b1)
{
    row_major float4x4 ObjectToWorld;
    row_major float4x4 WorldToObject;
    float4 WorldTransformParams;
    float4 LightmapST;
    float4 BaseColor;
    float4 EmissionColor;
    float4 UvScaleOffset;
    float4 PbrParams;
    float AlphaCutoff;
    uint MaskMode;
    uint SurfaceFlags;
    float LightmapHdrScale;
};

cbuffer ReflectionSurface : register(b2)
{
    float4 OpticalProperties;
    float4 BaseST;
    float4 NormalST;
    float4 MaskST;
    float4 MetallicSmoothnessRemap;
};

Texture2D<float4> BaseMap : register(t0);
Texture2D<float4> NormalMap : register(t1);
Texture2D<float4> MaskMap : register(t2);
SamplerState BaseSampler : register(s0);
SamplerState NormalSampler : register(s1);
SamplerState MaskSampler : register(s2);

struct SurfaceInput
{
    float4 position : SV_Position;
    float3 worldPosition : TEXCOORD0;
    float3 normalWS : TEXCOORD1;
    float4 tangentWS : TEXCOORD2;
    float4 color : TEXCOORD3;
    float4 uvs : TEXCOORD4;
};

struct SurfaceOutput
{
    float4 normalSmoothness : SV_Target0;
    float4 albedoMetallic : SV_Target1;
    float4 transmission : SV_Target2;
};

SurfaceOutput main(SurfaceInput input)
{
    float2 uv = (SurfaceFlags & (1u << 30)) != 0u ? input.uvs.zw : input.uvs.xy;
    float4 texel = BaseMap.Sample(BaseSampler, uv * BaseST.xy + BaseST.zw);
    float4 base = BaseColor * texel;
    if ((SurfaceFlags & (1u << 15)) != 0u) base *= input.color;
    if ((SurfaceFlags & 1u) != 0u) clip(base.a - AlphaCutoff);

    float3 n = normalize(input.normalWS);
    if ((SurfaceFlags & 2u) != 0u)
    {
        float4 map = NormalMap.Sample(NormalSampler, uv * NormalST.xy + NormalST.zw);
        float2 xy = ((SurfaceFlags & (1u << 18)) != 0u ? map.ag : map.rg) * 2.0 - 1.0;
        if ((SurfaceFlags & (1u << 20)) != 0u) xy.y *= -1.0;
        xy *= PbrParams.z;
        float3 t = input.tangentWS.xyz - n * dot(n, input.tangentWS.xyz);
        if ((SurfaceFlags & (1u << 19)) != 0u)
            n = normalize(mul((float3x3)WorldToObject, map.xyz * 2.0 - 1.0));
        else if (dot(t, t) > 1e-8)
        {
            t = normalize(t);
            float3 b = cross(n, t) * input.tangentWS.w * WorldTransformParams.w;
            n = normalize(t * xy.x + b * xy.y + n * sqrt(saturate(1.0 - dot(xy, xy))));
        }
    }
    float metallic = PbrParams.x;
    float smoothness = PbrParams.y;
    if ((SurfaceFlags & 4u) != 0u)
    {
        float4 mask = MaskMap.Sample(MaskSampler, uv * MaskST.xy + MaskST.zw);
        if (MaskMode == 1u || MaskMode == 2u)
        {
            metallic = mask.r;
            smoothness = mask.a;
        }
        else if (MaskMode == 3u || MaskMode == 5u)
        {
            metallic = mask.b;
            smoothness = 1.0 - mask.g;
        }
        else if (MaskMode == 6u) smoothness = mask.a;
        else if (MaskMode == 7u)
        {
            metallic = mask.g;
            smoothness = 1.0 - mask.r;
        }
        else if (MaskMode == 8u)
        {
            metallic = mask.r;
            smoothness = 1.0 - mask.g;
        }
    }
    if (MaskMode == 9u || (SurfaceFlags & (1u << 21)) != 0u) smoothness = texel.a;
    metallic = saturate(lerp(MetallicSmoothnessRemap.x, MetallicSmoothnessRemap.y, metallic));
    smoothness = saturate(lerp(MetallicSmoothnessRemap.z, MetallicSmoothnessRemap.w, smoothness));

    SurfaceOutput result;
    result.normalSmoothness = float4(n, smoothness);
    result.albedoMetallic = float4(base.rgb, metallic);
    result.transmission = OpticalProperties;
    return result;
}
