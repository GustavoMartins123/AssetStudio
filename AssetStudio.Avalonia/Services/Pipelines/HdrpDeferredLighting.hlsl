// HDRP 14 Standard Lit. GBuffer1 stores two 12-bit octahedral coordinates in three bytes.
// Build with fxc /T ps_5_0 /E main /O3 /Qstrip_debug. Define LIGHT_LAYERS for
// the layered material preview and SCENE_LIGHTING for the scene viewport.
Texture2D<float4> _GBufferTexture0 : register(t0);
Texture2D<float4> _GBufferTexture1 : register(t1);
Texture2D<float4> _GBufferTexture2 : register(t2);
Texture2D<float4> _GBufferTexture3 : register(t3);
#ifdef SCENE_LIGHTING
Texture2D<float> _SceneDepth : register(t4);
Texture2D<float4> _LightLayersTexture : register(t5);

struct SceneLight
{
    float4 positionRange; // camera-relative position and inverse squared range, or direction and -1
    float4 colorLayers;
    float4 forwardAngleScale;
    float4 attenuation; // angle offset, range window bias, squared radius, lobe flags
};
StructuredBuffer<SceneLight> _Lights : register(t6);
StructuredBuffer<uint> _LightTileMasks : register(t7);
TextureCube<float4> _EnvironmentCube : register(t8);
SamplerState _EnvironmentSampler : register(s0);
#elif defined(LIGHT_LAYERS)
Texture2D<float4> _LightLayersTexture : register(t4);
#endif

cbuffer DeferredLighting : register(b0)
{
    float4 _WorldSpaceLightPos0;
    float4 _LightColor0;
    float4 _ScreenSize;
    float4x4 _InvViewProjMatrix;
    float4 _ViewForward;
#ifdef SCENE_LIGHTING
    uint _DirectionalLightLayerMask;
    uint _LightTileWords;
    uint _UseLightLayers;
    uint _DirectionalLobes;
    float _ExposureMultiplier;
    float _SpecularIblIntensity;
    float _SpecularIblMaxMip;
    uint _ReflectionLightingLayers;
#elif defined(LIGHT_LAYERS)
    uint _DirectionalLightLayerMask;
#endif
};

float3 DecodeNormal(float3 packed)
{
    uint3 bytes = (uint3)(packed * 255.5);
    uint2 code = bytes.xy | (uint2(bytes.z & 15, bytes.z >> 4) << 8);
    float2 oct = code * (2.0 / 4095.0) - 1.0;
    float3 n = float3(oct, 1.0 - abs(oct.x) - abs(oct.y));
    float fold = saturate(-n.z);
    n.xy += float2(n.x >= 0 ? -fold : fold, n.y >= 0 ? -fold : fold);
    return normalize(n);
}

float Pow5(float x)
{
    float square = x * x;
    return square * square * x;
}

float3 DirectLighting(float3 N, float3 V, float3 L, float3 diffuse, float3 f0, float perceptualRoughness, uint lobes)
{
    float nl = saturate(dot(N,L)), nv = max(0.0001, saturate(dot(N,V)));
    if (nl == 0.0) return 0.0;
    float3 halfway = L + V;
    float3 H = halfway * rsqrt(max(dot(halfway, halfway), 1e-8));
    float nh = saturate(dot(N,H)), lh = saturate(dot(L,H));
    float roughness = max(0.002, perceptualRoughness * perceptualRoughness);
    float a2 = roughness * roughness;
    float denom = (nh * nh) * (a2 - 1.0) + 1.0;
    float distribution = a2 / max(1e-7, 3.14159265 * denom * denom);
    float lambdaV = nl * sqrt(nv * nv * (1.0 - a2) + a2);
    float lambdaL = nv * sqrt(nl * nl * (1.0 - a2) + a2);
    float visibility = 0.5 / max(1e-6, lambdaV + lambdaL);
    float3 fresnel = lerp(f0, 1.0, Pow5(1.0 - lh));
    float fd90 = 0.5 + 2.0 * perceptualRoughness * lh * lh;
    float disney = lerp(1.0, fd90, Pow5(1.0 - nl)) * lerp(1.0, fd90, Pow5(1.0 - nv)) / (3.14159265 * 1.03571);
    return nl * (((lobes & 1) ? diffuse * disney : 0) + ((lobes & 2) ? distribution * visibility * fresnel : 0));
}

float4 main(float4 screen : SV_Position) : SV_Target
{
    int3 pixel = int3(screen.xy, 0);
    float4 specular = _GBufferTexture2.Load(pixel);
    if (specular.r < 0.0) discard;
    float4 gbuffer0 = _GBufferTexture0.Load(pixel);
    float3 diffuse = gbuffer0.rgb;
    float specularOcclusion = gbuffer0.a;
    float4 normalRoughness = _GBufferTexture1.Load(pixel);
    float3 result = _GBufferTexture3.Load(pixel).rgb;
    if (result.r == 2048.0 && result.b == 1024.0) result = 0.0;
    float depth = 0.5;
    uint layers = 255, sunLayers = 255, sunLobes = 3;
#ifdef SCENE_LIGHTING
    depth = _SceneDepth.Load(pixel);
    if (_UseLightLayers) layers = (uint)(_LightLayersTexture.Load(pixel).a * 255.5);
    sunLayers = _UseLightLayers ? _DirectionalLightLayerMask : 255;
    sunLobes = _DirectionalLobes;
#elif defined(LIGHT_LAYERS)
    layers = (uint)(_LightLayersTexture.Load(pixel).a * 255.5);
    sunLayers = _DirectionalLightLayerMask;
#endif
    float2 ndc = screen.xy * _ScreenSize.zw * float2(2,-2) + float2(-1,1);
    float4 position = mul(_InvViewProjMatrix, float4(ndc, depth, 1));
    float3 positionRWS = position.xyz / position.w;
    float3 V = _ViewForward.w > 0 ? _ViewForward.xyz : -normalize(positionRWS);
    float3 N = DecodeNormal(normalRoughness.rgb);
    float3 f0 = specular.rgb * (specular.rgb * (specular.rgb * 0.305306011 + 0.682171111) + 0.012522878);
    float3 direct = 0.0;
    if ((layers & sunLayers) && any(_LightColor0.rgb))
        direct += _LightColor0.rgb * DirectLighting(N, V, _WorldSpaceLightPos0.xyz, diffuse, f0, normalRoughness.a, sunLobes);
#ifdef SCENE_LIGHTING
    const uint tileSize = 16;
    uint2 grid = ((uint2)_ScreenSize.xy + tileSize - 1) / tileSize;
    uint2 tile = (uint2)screen.xy / tileSize;
    uint tileIndex = tile.y * grid.x + tile.x;
    [loop] for (uint word = 0; word < _LightTileWords; word++)
    {
        uint mask = _LightTileMasks[word * grid.x * grid.y + tileIndex];
        [loop] while (mask != 0)
        {
            uint i = word * 32 + firstbitlow(mask);
            mask &= mask - 1;
            SceneLight light = _Lights[i];
            if (_UseLightLayers && !(layers & asuint(light.colorLayers.w))) continue;
            float3 L = light.positionRange.xyz;
            float attenuation = 1;
            if (light.positionRange.w >= 0)
            {
                L -= positionRWS;
                float distSq = dot(L, L);
                float window = distSq * light.positionRange.w;
                window = saturate(light.attenuation.y - window * window);
                if (window == 0) continue;
                float invFalloff = rsqrt(max(1e-12, distSq + light.attenuation.z));
                float cosForward = -dot(light.forwardAngleScale.xyz, L) * invFalloff;
                float angle = saturate(cosForward * light.forwardAngleScale.w + light.attenuation.x);
                L *= rsqrt(max(1e-12, distSq));
                float a = min(invFalloff, 100.0) * window * angle;
                attenuation = a * a;
            }
            direct += light.colorLayers.rgb * attenuation * DirectLighting(N, V, L, diffuse, f0, normalRoughness.a, asuint(light.attenuation.w));
        }
    }
    float3 specularIbl = 0.0;
    if (_SpecularIblIntensity > 0.0 && (!_UseLightLayers || (layers & _ReflectionLightingLayers) != 0u))
    {
        float perceptualRoughness = saturate(normalRoughness.a);
        float nv = max(0.0001, saturate(dot(N, V)));
        float3 R = reflect(-V, N);
        float mip = perceptualRoughness * (1.7 - 0.7 * perceptualRoughness) * _SpecularIblMaxMip;
        float3 envRadiance = max(_EnvironmentCube.SampleLevel(_EnvironmentSampler, R, mip).rgb, 0.0);
        float3 oneMinusRough = 1.0 - perceptualRoughness;
        float3 fresnelRough = f0 + (max(oneMinusRough, f0) - f0) * Pow5(1.0 - nv);
        float roughness = max(0.002, perceptualRoughness * perceptualRoughness);
        float envScale = 1.0 / (roughness * roughness + 1.0);
        specularIbl = envRadiance * fresnelRough * envScale * specularOcclusion * _SpecularIblIntensity;
    }
    result += (direct + specularIbl) * _ExposureMultiplier;
#else
    result += direct;
#endif
    return float4(result, 1);
}
