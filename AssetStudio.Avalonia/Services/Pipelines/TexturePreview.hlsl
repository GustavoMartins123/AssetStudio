cbuffer Preview : register(b0)
{
    float4 Transform;
    float4 Channels;
    float2 SourceSize;
    float AlphaOnly;
    float Premultiplied;
};

#ifdef RGB24
Texture2DArray<float> Image : register(t0);

float ReadByte(uint x, uint y)
{
    uint row = y * 3 + x / (uint)SourceSize.x;
    return Image.Load(int4(x % (uint)SourceSize.x, row % (uint)SourceSize.y, row / (uint)SourceSize.y, 0));
}

float3 ReadPixel(int2 position)
{
    uint2 p = clamp(position, 0, (int2)SourceSize - 1);
    uint x = p.x * 3;
    return float3(ReadByte(x, p.y), ReadByte(x + 1, p.y), ReadByte(x + 2, p.y));
}

float4 ReadImage(float2 uv)
{
    float2 texel = uv * SourceSize - 0.5;
    int2 p = (int2)floor(texel);
    float2 f = frac(texel);
    float3 a = lerp(ReadPixel(p), ReadPixel(p + int2(1, 0)), f.x);
    float3 b = lerp(ReadPixel(p + int2(0, 1)), ReadPixel(p + 1), f.x);
    return float4(lerp(a, b, f.y), 1.0);
}
#else
Texture2D<float4> Image : register(t0);
SamplerState LinearClamp : register(s0);

float4 ReadImage(float2 uv)
{
    return Image.SampleLevel(LinearClamp, uv, 0);
}
#endif

float4 main(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 source = uv * Transform.xy + Transform.zw;
    if (any(source < 0.0) || any(source > 1.0))
        return float4(0.15, 0.15, 0.15, 1.0);
    float4 color = ReadImage(source);
    if (AlphaOnly > 0.5)
        return float4(color.aaa, 1.0);
    if (Premultiplied > 0.5 && Channels.a == 0 && color.a > 0.0)
        color.rgb /= color.a;
    if (Premultiplied == 0 && Channels.a > 0.5)
        color.rgb *= color.a;
    return float4(color.rgb * Channels.rgb, Channels.a > 0.5 ? color.a : 1.0);
}
