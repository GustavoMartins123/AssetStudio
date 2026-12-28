// ps_4_0, entry point PostFxStopNaNPs
Texture2D<float4> Source : register(t0);
SamplerState PointClamp : register(s0);

float4 PostFxStopNaNPs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float4 c = Source.SampleLevel(PointClamp, uv, 0);
    bool3 rgbFinite = (c.rgb >= -3.402823e38) && (c.rgb <= 3.402823e38);
    bool aFinite = (c.a >= -3.402823e38) && (c.a <= 3.402823e38);
    return float4(rgbFinite ? c.rgb : 0.0, aFinite ? c.a : 1.0);
}
