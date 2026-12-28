cbuffer SceneUiCb : register(b0)
{
    row_major float4x4 WorldViewProj;
    float4 ClipRect;
    float4 MaskSoftness;
    float4 UiColor;
    float4 ModeAndRounding;
    float4 SdfParams0;
    float4 SdfParams1;
    float4 SdfParams2;
    float4 SdfOutlineColor;
    float4 SdfUnderlayColor;
    float4 BorderColor;
    float4 CornerRadii;
    float4 ElementRect;
};

struct VsInput
{
    float3 Position : POSITION;
    float2 Uv0 : TEXCOORD0;
    float2 ClipPos : TEXCOORD1;
    float4 Color : COLOR;
    float4 Extra : TEXCOORD2;
};

struct VsOutput
{
    float4 Position : SV_Position;
    float2 Uv0 : TEXCOORD0;
    float2 ClipPos : TEXCOORD1;
    float4 Color : COLOR;
    float4 Extra : TEXCOORD2;
};

VsOutput main(VsInput input)
{
    VsOutput o;
    o.Position = mul(float4(input.Position, 1.0), WorldViewProj);
    o.Uv0 = input.Uv0;
    o.ClipPos = input.ClipPos;
    o.Color = input.Color;
    o.Extra = input.Extra;
    return o;
}
