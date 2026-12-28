// ps_4_0, entry point PostFxLensDistortionPs
cbuffer PostFxLensDistortionCb : register(b0)
{
    float4 LensP1;   // xy=center*2-1, z=xMultiplier, w=yMultiplier
    float4 LensP2;   // x=thetaOrInvTheta, y=sigma, z=invScale, w=intensity100
};

Texture2D<float4> ColorTex : register(t0);
SamplerState LinearClamp : register(s0);

#include "PostFxLensWarp.hlsli"

float4 PostFxLensDistortionPs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 warped = WarpLens(uv, LensP1, LensP2);
    if (any(warped < 0.0) || any(warped > 1.0))
        return float4(0.0, 0.0, 0.0, 1.0);
    float4 c = ColorTex.SampleLevel(LinearClamp, warped, 0);
    bool3 ok = (c.rgb >= -3.402823e38) && (c.rgb <= 3.402823e38);
    return float4(max(ok ? c.rgb : 0.0, 0.0), c.a);
}
