cbuffer SceneParticleCb : register(b0)
{
    row_major float4x4 ViewProj;
    row_major float4x4 View;
    row_major float4x4 InvViewProj;
    float4 CameraPosAndNear;
    float4 ScreenSizeAndFar;
    float4 DepthAndFeatureFlags;
    float4 LightDirAndStrength;
    float4 LightColorAndBlend;
    float4 AmbientSkyAndBump;
    float4 AmbientGroundAndMode;
    float4 FogColorAndDensity;
};

struct VsInput
{
    float3 Position : POSITION;
    float3 Normal : NORMAL;
    float4 Color : COLOR;
    float2 Uv0 : TEXCOORD0;
    float2 Uv1 : TEXCOORD1;
    float4 Params : TEXCOORD2;
};

struct VsOutput
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float4 Color : COLOR;
    float2 Uv0 : TEXCOORD2;
    float2 Uv1 : TEXCOORD3;
    float4 Params : TEXCOORD4;
    float ViewZ : TEXCOORD5;
};

VsOutput main(VsInput input)
{
    VsOutput o;
    float4 worldPos = float4(input.Position, 1.0);
    o.Position = mul(worldPos, ViewProj);
    o.WorldPos = input.Position;

    float4 viewPos = mul(worldPos, View);
    o.ViewZ = isfinite(viewPos.z) ? abs(viewPos.z) : 0.0;

    float nLenSq = dot(input.Normal, input.Normal);
    o.Normal = (isfinite(nLenSq) && nLenSq > 1e-6)
        ? (input.Normal * rsqrt(max(nLenSq, 1e-6)))
        : float3(0.0, 1.0, 0.0);

    o.Color = input.Color;
    o.Uv0 = input.Uv0;
    o.Uv1 = input.Uv1;
    o.Params = input.Params;
    return o;
}
