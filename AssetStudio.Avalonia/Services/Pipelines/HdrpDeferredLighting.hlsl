// HDRP 14 Standard Lit. GBuffer1 stores two 12-bit octahedral coordinates in three bytes.
// Compile with the Windows SDK fxc /T ps_5_0 /E main /O3 /Qstrip_debug /Fo HdrpDeferredLighting.dxbc HdrpDeferredLighting.hlsl.
Texture2D<float4> _GBufferTexture0 : register(t0);
Texture2D<float4> _GBufferTexture1 : register(t1);
Texture2D<float4> _GBufferTexture2 : register(t2);
Texture2D<float4> _GBufferTexture3 : register(t3);

cbuffer DeferredLighting : register(b0)
{
    float4 _WorldSpaceLightPos0;
    float4 _LightColor0;
    float4 _ScreenSize;
    float4x4 _InvViewProjMatrix;
    float4 _ViewForward;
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

float4 main(float4 screen : SV_Position) : SV_Target
{
    int3 pixel = int3(screen.xy, 0);
    float4 specular = _GBufferTexture2.Load(pixel);
    if (specular.r < 0.0) discard;

    float3 diffuse = _GBufferTexture0.Load(pixel).rgb;
    float4 normalRoughness = _GBufferTexture1.Load(pixel);
    float3 indirect = _GBufferTexture3.Load(pixel).rgb;
    // With no baked lighting or emission HDRP stores AO between two marker values here.
    if (indirect.r == 2048.0 && indirect.b == 1024.0) indirect = 0.0;
    float3 N = DecodeNormal(normalRoughness.rgb);
    float2 ndc = screen.xy * _ScreenSize.zw * float2(2,-2) + float2(-1,1);
    float4 positionRWS = mul(_InvViewProjMatrix, float4(ndc, 0.5, 1));
    float3 V = _ViewForward.w > 0 ? _ViewForward.xyz : -normalize(positionRWS.xyz / positionRWS.w);
    float3 L = _WorldSpaceLightPos0.xyz;
    float nl = saturate(dot(N,L)), nv = max(0.0001, saturate(dot(N,V)));
    if (nl == 0.0 || !any(_LightColor0.rgb)) return float4(indirect, 1);
    float3 halfway = L + V;
    float3 H = halfway * rsqrt(max(dot(halfway, halfway), 1e-8));
    float nh = saturate(dot(N,H)), lh = saturate(dot(L,H));
    float perceptualRoughness = normalRoughness.a;
    float roughness = max(0.002, perceptualRoughness * perceptualRoughness);
    float a2 = roughness * roughness;
    float denom = (nh * nh) * (a2 - 1.0) + 1.0;
    float distribution = a2 / max(1e-7, 3.14159265 * denom * denom);
    float lambdaV = nl * sqrt(nv * nv * (1.0 - a2) + a2);
    float lambdaL = nv * sqrt(nl * nl * (1.0 - a2) + a2);
    float visibility = 0.5 / max(1e-6, lambdaV + lambdaL);
    float3 f0 = specular.rgb * (specular.rgb * (specular.rgb * 0.305306011 + 0.682171111) + 0.012522878);
    float3 fresnel = lerp(f0, 1.0, Pow5(1.0 - lh));
    float fd90 = 0.5 + 2.0 * perceptualRoughness * lh * lh;
    float disney = lerp(1.0, fd90, Pow5(1.0 - nl)) * lerp(1.0, fd90, Pow5(1.0 - nv)) / (3.14159265 * 1.03571);
    return float4(indirect + _LightColor0.rgb * nl * (diffuse * disney + distribution * visibility * fresnel), 1);
}
