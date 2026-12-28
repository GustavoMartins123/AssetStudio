// ps_4_0, entry point PostFxPaniniPs
cbuffer PostFxPaniniCb : register(b0)
{
    float4 Params0;   // x=distance (d), y=cropScale (S), z=projPosX, w=invTanHalfFovY
    float4 Params1;   // x=viewExtentsX, y=viewExtentsY, z=aspect, w=cropToFit
};

Texture2D<float4> ColorTex : register(t0);
SamplerState LinearClamp : register(s0);

float4 PostFxPaniniPs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float d = max(Params0.x, 0.0);
    if (d <= 1e-5)
        return ColorTex.SampleLevel(LinearClamp, uv, 0);

    float2 pos = uv * 2.0 - 1.0;
    float2 viewPos = pos * Params1.xy;
    float S = Params0.y;
    float k = viewPos.x * viewPos.x / max((d + 1.0) * (d + 1.0), 1e-6);
    float dscr = k * k * d * d - (k + 1.0) * (k * d * d - 1.0);
    float clon = (-k * d + sqrt(max(dscr, 0.0))) / max(k + 1.0, 1e-6);
    float sNorm = (d + 1.0) / max(d + clon, 1e-6);
    float2 projPos = float2(viewPos.x * sNorm, viewPos.y * sNorm);

    if (Params1.w > 0.5 && S > 1e-5)
    {
        projPos /= S;
    }

    float2 warpedUv = (projPos / max(Params1.xy, 1e-6)) * 0.5 + 0.5;
    float4 c = ColorTex.SampleLevel(LinearClamp, saturate(warpedUv), 0);
    bool3 ok = (c.rgb >= -3.402823e38) && (c.rgb <= 3.402823e38);
    return float4(max(ok ? c.rgb : 0.0, 0.0), c.a);
}
