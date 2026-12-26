// cs_5_0, entry point HdrpVolumetricFog
cbuffer VolumetricFogCb : register(b0)
{
    row_major float4x4 InvViewProj;
    row_major float4x4 ShadowMatrix;
    float4 CameraPosAndNear;
    float4 Medium;               // extinction, base height, inverse scale height, depth extent
    float4 Scattering;          // anisotropy, depth distribution, probe dimmer, cascade count
    float4 AlbedoAndMaxDistance;
    float4 LightDirAndShadow;
    float4 LightColorAndExposure;
    float4 AmbientColor;
    float4 GridSize;
    float4 ScreenAndOrtho;
};

cbuffer DirectionalCascades : register(b1)
{
    float4 Cascade[20];
};

Texture2D<float> ShadowAtlas : register(t0);
Texture2D<float4> ExposureTexture : register(t1);
SamplerState PointClamp : register(s0);
RWTexture3D<float4> Fog : register(u0);

float ShadowVisibility(float3 position)
{
    [loop]
    for (int i = 0; i < (int)Scattering.w; ++i)
    {
        int index = i * 5;
        float4 p = float4(position - CameraPosAndNear.xyz, 1.0);
        float3 light = float3(dot(Cascade[index], p), dot(Cascade[index + 1], p), dot(Cascade[index + 2], p));
        float4 projection = Cascade[index + 3];
        float3 ndc = light * projection.xyz;
        ndc.z += projection.w;
        if (any(abs(ndc.xy) >= 1.0) || ndc.z <= 0 || ndc.z >= 1)
            continue;
        float4 tile = Cascade[index + 4];
        float2 uv = (ndc.xy * 0.5 + 0.5) * tile.zw + tile.xy;
        float occluder = ShadowAtlas.SampleLevel(PointClamp, uv, 0);
        return ndc.z + 0.000015 < occluder ? 1.0 - LightDirAndShadow.w : 1.0;
    }
    return 1.0;
}

float3 Unproject(float2 ndc, float depth)
{
    float4 p = mul(float4(ndc, depth, 1), InvViewProj);
    return p.xyz / p.w;
}

float SliceDistance(float t)
{
    float near = CameraPosAndNear.w;
    float far = Medium.w;
    return lerp(near * exp2(log2(far / near) * t), lerp(near, far, t), Scattering.y);
}

[numthreads(8, 8, 1)]
void HdrpVolumetricFog(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= (uint2)GridSize.xy))
        return;
    float2 ndc = (id.xy + 0.5) / GridSize.xy * float2(2, -2) + float2(-1, 1);
    float3 origin = ScreenAndOrtho.w > 0.5 ? Unproject(ndc, 1) : CameraPosAndNear.xyz;
    float3 dir = normalize(Unproject(ndc, 0.0001) - origin);
    float mu = dot(dir, LightDirAndShadow.xyz);
    float g = Scattering.x;
    float g2 = g * g;
    float phase = 1.0;
    if (g != 0.0)
        phase = 1.5 * (1.0 - g2) * (1.0 + mu * mu) / ((2.0 + g2) * pow(max(1.0 + g2 - 2.0 * g * mu, 1e-5), 1.5));
    float3 source = LightColorAndExposure.rgb * phase;
    float3 ambient = AmbientColor.rgb * Scattering.z;
    float expScale = LightColorAndExposure.w < 0.0 ? ExposureTexture.Load(int3(0, 0, 0)).x : LightColorAndExposure.w;
    float invLightY = rcp(max(LightDirAndShadow.y, 0.001));
    float3 radiance = 0.0;
    float visibility = 1.0;
    float start = CameraPosAndNear.w;
    [loop]
    for (uint z = 0; z < (uint)GridSize.z; ++z)
    {
        float end = SliceDistance((z + 1) * GridSize.w);
        float3 p = origin + dir * (0.5 * (start + end));
        float h = p.y - Medium.y;
        float density = exp(-max(h, 0.0) * Medium.z);
        float column = max(-h, 0.0) + density / Medium.z;
        float sunlight = exp(-Medium.x * column * invLightY);
        if (Scattering.w > 0)
            sunlight *= ShadowVisibility(p);
        float3 scatter = (ambient + source * sunlight) * AlbedoAndMaxDistance.xyz * expScale;
        float halfStep = exp(-0.5 * Medium.x * density * (end - start));
        radiance += visibility * (1.0 - halfStep) * scatter;
        visibility *= halfStep;
        Fog[uint3(id.xy, z)] = float4(radiance, visibility);
        radiance += visibility * (1.0 - halfStep) * scatter;
        visibility *= halfStep;
        start = end;
    }
}
