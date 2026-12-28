// ps_5_0, entry point PostFxColorGradingTonemapPs
#include "PostFxLensWarp.hlsli"
cbuffer PostFxGradingCb : register(b0)
{
    float4 CameraColor;           // x=postExposureMult, y=contrast, z=saturation, w=mode (0=inspect, 1..3=LDR, 4..6=HDR, 7..8=LDR Custom/Ext, 9..10=HDR Custom/Ext)
    float4 ColorFilterAndHue;     // rgb=filter, w=hueShiftTurns
    float4 BloomTintAndIntensity; // rgb=tintNorm, w=bloomIntensity
    float4 BloomDirtParams;       // x=dirtIntensity, y=useAutoExp, z=isUrpLinearBloom, w=preserveOutputAlpha
    float4 WhiteBalanceCoeffs;    // rgb=LMS balance, w=active
    float4 LggLift;               // rgb, w=active
    float4 LggGamma;              // rgb=invGamma
    float4 LggGain;               // rgb
    float4 SmhShadows;            // rgb, w=active
    float4 SmhMidtones;           // rgb
    float4 SmhHighlights;         // rgb
    float4 SmhRanges;             // shadowsStart, shadowsEnd, highlightsStart, highlightsEnd
    float4 ChannelMixerR;         // rgb, w=active
    float4 ChannelMixerG;         // rgb
    float4 ChannelMixerB;         // rgb
    float4 SplitToningShadows;    // rgb, w=balance [-1..1]
    float4 SplitToningHighlights; // rgb, w=active
    float4 CurvesAndLutParams;    // x=hasCurves, y=lutContribution, z=lutKind (0=none, 1=2D strip, 2=3D), w=lutIsLogHdr
    float4 LutDims;               // x=lutSize, y=invLutWidth, z=invLutHeight, w=reserved
    float4 ExtLutDims;            // x=extLutSize, y=invExtLutWidth, z=invExtLutHeight, w=extTonemapLutKind (0=none, 1=2D strip, 2=3D)
    float4 CustomToneParams0;     // toeStrength, toeLength, shoulderStrength, shoulderLength
    float4 CustomToneParams1;     // shoulderAngle, gamma, extTonemapContribution, passThroughGamma
    float4 IsolationFlags0;       // x=bloom, y=whiteBalance, z=colorAdjustments, w=channelMixer
    float4 IsolationFlags1;       // x=splitToning, y=lgg, z=smh, w=colorCurves
    float4 IsolationFlags2;       // x=colorLookup, y=tonemapping, z=outputLinear, w=capture before tonemapping
    float4 VignetteParams0;      // center, intensity, smoothness
    float4 VignetteParams1;      // roundness exponent, aspect, opacity, mode
    float4 VignetteColor;
    float4 LensP1;
    float4 LensP2;
    float4 BloomThreshold;
    float4 DirtScaleOffset;
};

Texture2D<float4> SourceTex : register(t0);
Texture2D<float4> BloomTex : register(t1);
Texture2D<float4> AutoExpTex : register(t2);
Texture2D<float4> BloomDirtTex : register(t3);
Texture2D<float4> ColorCurvesTex : register(t4);
Texture2D<float4> ColorLookup2D : register(t5);
Texture3D<float4> ColorLookup3D : register(t6);
Texture2D<float4> ExternalTonemapLut2D : register(t7);
Texture3D<float4> ExternalTonemapLut3D : register(t8);
Texture2D<float4> VignetteMask : register(t9);
SamplerState LinearClamp : register(s0);

float3 SanitizeFinite(float3 c)
{
    bool3 ok = (c >= -3.402823e38) && (c <= 3.402823e38);
    return ok ? c : 0.0;
}

float3 LinearToSrgb(float3 c)
{
    c = max(c, 0.0);
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(max(c, 1e-6), 1.0 / 2.4) - 0.055;
    return (c <= 0.0031308) ? lo : hi;
}

float3 SrgbToLinear(float3 c)
{
    c = max(c, 0.0);
    float3 lo = c / 12.92;
    float3 hi = pow(max((c + 0.055) / 1.055, 1e-6), 2.4);
    return (c <= 0.04045) ? lo : hi;
}

float Luminance(float3 c)
{
    return dot(c, float3(0.2126729, 0.7151522, 0.0721750));
}

float3 LinearToLogC(float3 x)
{
    x = max(x, 0.0);
    const float cut = 0.011361;
    const float a = 5.555556;
    const float b = 0.047996;
    const float c = 0.244161;
    const float d = 0.386036;
    const float e = 5.301883;
    const float f = 0.092819;
    float3 lo = e * x + f;
    float3 hi = c * log10(max(a * x + b, 1e-6)) + d;
    return (x > cut) ? hi : lo;
}

float3 LogCToLinear(float3 x)
{
    const float cut = 0.153054;
    const float a = 5.555556;
    const float b = 0.047996;
    const float c = 0.244161;
    const float d = 0.386036;
    const float e = 5.301883;
    const float f = 0.092819;
    float3 lo = (x - f) / e;
    float3 hi = (pow(10.0, (x - d) / c) - b) / a;
    return max((x > cut) ? hi : lo, 0.0);
}

float3 RgbToHsv(float3 c)
{
    float4 K = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
    float4 p = lerp(float4(c.bg, K.wz), float4(c.gb, K.xy), step(c.b, c.g));
    float4 q = lerp(float4(p.xyw, c.r), float4(c.r, p.yzx), step(p.x, c.r));
    float d = q.x - min(q.w, q.y);
    float e = 1.0e-10;
    return float3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x);
}

float3 HsvToRgb(float3 c)
{
    float4 K = float4(1.0, 2.0 / 3.0, 1.0 / 3.0, 3.0);
    float3 p = abs(frac(c.xxx + K.xyz) * 6.0 - K.www);
    return c.z * lerp(K.xxx, saturate(p - K.xxx), c.y);
}

float3 ApplyWhiteBalance(float3 c)
{
    float3 lms;
    lms.x = dot(c, float3(0.390405, 0.549941, 0.00892632));
    lms.y = dot(c, float3(0.0708416, 0.963172, 0.00135775));
    lms.z = dot(c, float3(0.0231082, 0.128021, 0.936245));
    lms *= WhiteBalanceCoeffs.rgb;
    float3 outRgb;
    outRgb.x = dot(lms, float3(2.85847, -1.62879, -0.024891));
    outRgb.y = dot(lms, float3(-0.210182, 1.15820, 0.000324281));
    outRgb.z = dot(lms, float3(-0.0418120, -0.118169, 1.06867));
    return outRgb;
}

float3 ApplyColorAdjustments(float3 c, bool hdrMode)
{
    c *= ColorFilterAndHue.rgb;
    if (hdrMode)
    {
        float3 logC = LinearToLogC(max(c, 0.0));
        logC = (logC - 0.391007) * CameraColor.y + 0.391007;
        c = LogCToLinear(logC);
    }
    else
    {
        c = (c - 0.5) * CameraColor.y + 0.5;
    }

    if (abs(ColorFilterAndHue.w) > 1e-5)
    {
        float3 hsv = RgbToHsv(max(c, 0.0));
        hsv.x = frac(hsv.x + ColorFilterAndHue.w + 1.0);
        c = HsvToRgb(hsv);
    }

    float luma = Luminance(c);
    c = (c - luma) * CameraColor.z + luma;
    return max(c, 0.0);
}

float3 ApplyChannelMixer(float3 c)
{
    return max(float3(
        dot(c, ChannelMixerR.rgb),
        dot(c, ChannelMixerG.rgb),
        dot(c, ChannelMixerB.rgb)), 0.0);
}

float3 SoftLightChannel(float3 a, float3 b)
{
    float3 s = step(0.5, b);
    float3 lo = 2.0 * a * b + a * a * (1.0 - 2.0 * b);
    float3 hi = 2.0 * a * (1.0 - b) + sqrt(max(a, 0.0)) * (2.0 * b - 1.0);
    return lerp(lo, hi, s);
}

float3 ApplySplitToning(float3 c)
{
    float balance = SplitToningShadows.w;
    float lum = saturate(Luminance(c) + balance);
    float3 shadows = max(SplitToningShadows.rgb, 0.0);
    float3 highlights = max(SplitToningHighlights.rgb, 0.0);
    float3 t = lerp(shadows, highlights, lum);
    float3 baseLdr = saturate(c);
    float3 excessHdr = max(c - 1.0, 0.0);
    float3 excessTint = max(t - 1.0, 0.0) * max(c, 0.0);
    return max(SoftLightChannel(baseLdr, saturate(t)) + excessTint + excessHdr, 0.0);
}

float3 ApplyLiftGammaGain(float3 c)
{
    c = c * LggGain.rgb + LggLift.rgb;
    float3 sgn = sign(c);
    return max(sgn * pow(max(abs(c), 1e-6), LggGamma.rgb), 0.0);
}

float3 ApplyShadowsMidtonesHighlights(float3 c)
{
    float luma = Luminance(c);
    float shadowsWeight = 1.0 - smoothstep(SmhRanges.x, SmhRanges.y, luma);
    float highlightsWeight = smoothstep(SmhRanges.z, SmhRanges.w, luma);
    float midtonesWeight = max(1.0 - shadowsWeight - highlightsWeight, 0.0);
    return max(c * SmhShadows.rgb * shadowsWeight
        + c * SmhMidtones.rgb * midtonesWeight
        + c * SmhHighlights.rgb * highlightsWeight, 0.0);
}

float3 ApplyColorCurves(float3 c, bool hdrMode)
{
    uint cw = 1u;
    uint ch = 1u;
    ColorCurvesTex.GetDimensions(cw, ch);
    float wf = max((float)cw, 1.0);
    float cScale = (wf - 1.0) / wf;
    float cOffset = 0.5 / wf;

    float3 workFull = hdrMode ? LinearToLogC(max(c, 0.0)) : max(c, 0.0);
    float3 excess = max(workFull - 1.0, 0.0);
    float3 work = saturate(workFull);

    float3 masterOut;
    masterOut.r = ColorCurvesTex.SampleLevel(LinearClamp, float2(work.r * cScale + cOffset, 0.25), 0).a;
    masterOut.g = ColorCurvesTex.SampleLevel(LinearClamp, float2(work.g * cScale + cOffset, 0.25), 0).a;
    masterOut.b = ColorCurvesTex.SampleLevel(LinearClamp, float2(work.b * cScale + cOffset, 0.25), 0).a;

    float3 mSat = saturate(masterOut);
    float3 graded;
    graded.r = ColorCurvesTex.SampleLevel(LinearClamp, float2(mSat.r * cScale + cOffset, 0.25), 0).r;
    graded.g = ColorCurvesTex.SampleLevel(LinearClamp, float2(mSat.g * cScale + cOffset, 0.25), 0).g;
    graded.b = ColorCurvesTex.SampleLevel(LinearClamp, float2(mSat.b * cScale + cOffset, 0.25), 0).b;

    float3 hsv = RgbToHsv(max(graded, 0.0));
    float hueU = frac(hsv.x) * cScale + cOffset;
    float satU = saturate(hsv.y) * cScale + cOffset;
    float lumU = saturate(Luminance(graded)) * cScale + cOffset;

    float2 hueSatSample = ColorCurvesTex.SampleLevel(LinearClamp, float2(hueU, 0.75), 0).rg;
    float satSample = ColorCurvesTex.SampleLevel(LinearClamp, float2(satU, 0.75), 0).b;
    float lumSample = ColorCurvesTex.SampleLevel(LinearClamp, float2(lumU, 0.75), 0).a;

    hsv.x = frac(hsv.x + (hueSatSample.r - 0.5) + 1.0);
    hsv.y = saturate(hsv.y * (hueSatSample.g * 2.0) * (satSample * 2.0) * (lumSample * 2.0));
    float3 outWork = HsvToRgb(hsv) + excess;
    return hdrMode ? LogCToLinear(outWork) : outWork;
}

float3 SampleColorLookupStrip2D(float3 uvw, float4 dims)
{
    float size = max(dims.x, 2.0);
    float invW = dims.y > 0.0 ? dims.y : rcp(max(size * size, 1.0));
    float invH = dims.z > 0.0 ? dims.z : rcp(max(size, 1.0));
    float3 s = saturate(uvw) * (size - 1.0);
    float zSlice = floor(s.z);
    float zFrac = s.z - zSlice;
    float zNext = min(zSlice + 1.0, size - 1.0);
    float u0 = (zSlice * size + s.x + 0.5) * invW;
    float u1 = (zNext * size + s.x + 0.5) * invW;
    float v = (s.y + 0.5) * invH;
    float3 c0 = ColorLookup2D.SampleLevel(LinearClamp, float2(u0, v), 0).rgb;
    float3 c1 = ColorLookup2D.SampleLevel(LinearClamp, float2(u1, v), 0).rgb;
    return lerp(c0, c1, zFrac);
}

float3 SampleExternalTonemapStrip2D(float3 uvw, float4 dims)
{
    float size = max(dims.x, 2.0);
    float invW = dims.y > 0.0 ? dims.y : rcp(max(size * size, 1.0));
    float invH = dims.z > 0.0 ? dims.z : rcp(max(size, 1.0));
    float3 s = saturate(uvw) * (size - 1.0);
    float zSlice = floor(s.z);
    float zFrac = s.z - zSlice;
    float zNext = min(zSlice + 1.0, size - 1.0);
    float u0 = (zSlice * size + s.x + 0.5) * invW;
    float u1 = (zNext * size + s.x + 0.5) * invW;
    float v = (s.y + 0.5) * invH;
    float3 c0 = ExternalTonemapLut2D.SampleLevel(LinearClamp, float2(u0, v), 0).rgb;
    float3 c1 = ExternalTonemapLut2D.SampleLevel(LinearClamp, float2(u1, v), 0).rgb;
    return lerp(c0, c1, zFrac);
}

float3 ApplyColorLookupLut(float3 c, bool logHdr, float contribution)
{
    float3 result = c;
    float lutKind = CurvesAndLutParams.z;
    if (lutKind >= 0.5 && contribution > 0.0)
    {
        float size = max(LutDims.x, 2.0);
        float3 uvw = logHdr ? saturate(LinearToLogC(max(c, 0.0))) : saturate(LinearToSrgb(max(c, 0.0)));
        float3 mapped;
        if (lutKind > 1.5)
        {
            float scale = (size - 1.0) / size;
            float offset = 0.5 / size;
            mapped = ColorLookup3D.SampleLevel(LinearClamp, uvw * scale + offset, 0).rgb;
        }
        else
        {
            mapped = SampleColorLookupStrip2D(uvw, LutDims);
        }
        float3 outLinear = logHdr ? mapped : SrgbToLinear(mapped);
        result = lerp(c, max(outLinear, 0.0), saturate(contribution));
    }
    return result;
}

float3 ApplyExternalTonemapLut(float3 c, float contribution)
{
    float3 result = c;
    float lutKind = ExtLutDims.w;
    if (lutKind >= 0.5 && contribution > 0.0)
    {
        float size = max(ExtLutDims.x, 2.0);
        float3 uvw = saturate(LinearToLogC(max(c, 0.0)));
        float3 mapped;
        if (lutKind > 1.5)
        {
            float scale = (size - 1.0) / size;
            float offset = 0.5 / size;
            mapped = ExternalTonemapLut3D.SampleLevel(LinearClamp, uvw * scale + offset, 0).rgb;
        }
        else
        {
            mapped = SampleExternalTonemapStrip2D(uvw, ExtLutDims);
        }
        result = lerp(c, max(mapped, 0.0), saturate(contribution));
    }
    return result;
}

float3 NeutralCurve(float3 x, float a, float b, float c, float d, float e, float f)
{
    return ((x * (a * x + c * b) + d * e) / (x * (a * x + b) + d * f)) - e / f;
}

float3 TonemapNeutral(float3 x)
{
    x = max(x, 0.0);
    const float a = 0.2;
    const float b = 0.29;
    const float c = 0.24;
    const float d = 0.272;
    const float e = 0.02;
    const float f = 0.3;
    const float whiteLevel = 5.3;
    float whiteScale = 1.0 / max(NeutralCurve(whiteLevel.xxx, a, b, c, d, e, f).x, 1e-6);
    x = NeutralCurve(x * whiteScale, a, b, c, d, e, f) * whiteScale;
    return saturate(x);
}

float3 Rec709ToAp0(float3 x)
{
    return float3(dot(x, float3(0.439701, 0.382978, 0.177335)),
                  dot(x, float3(0.0897923, 0.813423, 0.0967616)),
                  dot(x, float3(0.017544, 0.111544, 0.870704)));
}

float3 Ap0ToAp1(float3 x)
{
    return float3(dot(x, float3(1.4514393, -0.2365107, -0.2149286)),
                  dot(x, float3(-0.0765538, 1.1762297, -0.0996759)),
                  dot(x, float3(0.0083161, -0.0060324, 0.9977163)));
}

float Ap1Luminance(float3 color)
{
    return dot(color, float3(0.272229, 0.674082, 0.0536895));
}

float3 TonemapAces(float3 color)
{
    color = max(color, 0.0);
    float3 ap0 = Rec709ToAp0(color);
    float low = min(ap0.r, min(ap0.g, ap0.b));
    float high = max(ap0.r, max(ap0.g, ap0.b));
    float sat = (max(high, 0.0001) - max(low, 0.0001)) / max(high, 0.01);
    float chroma = sqrt(max(dot(ap0, ap0 - ap0.gbr), 0.0));
    float yc = (ap0.r + ap0.g + ap0.b + 1.75 * chroma) / 3.0;
    float shape = (sat - 0.4) / 0.2;
    float t = max(1.0 - abs(shape) * 0.5, 0.0);
    float glow = 0.025 * (1.0 + sign(shape) * (1.0 - t * t));
    ap0 *= 1.0 + glow * clamp(0.08 / max(yc, 1e-6) - 0.5, 0.0, 1.0);
    float hue = high == low ? 0.0 : degrees(atan2(1.7320508 * (ap0.g - ap0.b), 2.0 * ap0.r - ap0.g - ap0.b));
    float red = smoothstep(0.0, 1.0, 1.0 - abs(hue) / 67.5);
    ap0.r += red * red * sat * (0.03 - ap0.r) * 0.18;

    float3 ap1 = max(Ap0ToAp1(ap0), 0.0);
    ap1 = 0.96 * ap1 + 0.04 * Ap1Luminance(ap1);
    float3 a = ap1 * (ap1 + 0.0245786) - 0.000090537;
    float3 b = ap1 * (0.983729 * ap1 + 0.4329510) + 0.238081;
    ap1 = max(a / max(b, 1e-6), 0.0);
    float y = Ap1Luminance(ap1);
    ap1 *= y > 0.0 ? pow(max(y, 1e-10), -0.0189) : 0.0;
    ap1 = 0.93 * ap1 + 0.07 * Ap1Luminance(ap1);
    float3 outRgb = float3(
        dot(ap1, float3(1.705052, -0.621791, -0.083259)),
        dot(ap1, float3(-0.130257, 1.140803, -0.010548)),
        dot(ap1, float3(-0.024003, -0.128969, 1.152972)));
    return saturate(outRgb);
}

float3 TonemapCustom(float3 x)
{
    x = max(x, 0.0);
    float toeStrength = saturate(CustomToneParams0.x);
    float toeLength = pow(max(saturate(CustomToneParams0.y), 1e-4), 2.2);
    float shoulderStrength = max(CustomToneParams0.z, 0.0);
    float shoulderLength = max(CustomToneParams0.w, 1e-4);
    float shoulderAngle = saturate(CustomToneParams1.x);
    float gamma = max(CustomToneParams1.y, 1e-4);

    float x0 = max(toeLength * 0.5, 1e-5);
    float y0 = max((1.0 - toeStrength) * x0, 1e-5);
    float remainingY = max(1.0 - y0, 1e-5);
    float initialW = x0 + remainingY;
    float y1Offset = (1.0 - toeLength) * remainingY;
    float x1 = x0 + y1Offset;
    float y1 = y0 + y1Offset;
    float extraW = exp2(shoulderStrength) - 1.0;
    float w = initialW + extraW;

    float k = (1.0 - y1) / max(w - x1, 1e-4);
    float overshootX = w * 2.0 * shoulderAngle * shoulderStrength;
    float overshootY = 0.5 * shoulderAngle * shoulderLength;

    float toePower = max(1.0 + toeStrength, 1.0);
    float3 toeVal = y0 * pow(max(x / x0, 0.0), toePower);

    float linSlope = (y1 - y0) / max(x1 - x0, 1e-4);
    float3 linVal = y0 + linSlope * (x - x0);

    float sDenom = max(w + overshootX - x1, 1e-4);
    float3 sT = max((x - x1) / sDenom, 0.0);
    float sSlope = (1.0 + overshootY - y1) / sDenom;
    float sExp = max(linSlope / max(sSlope, 1e-4), 0.25);
    float3 shVal = (1.0 + overshootY) - (1.0 + overshootY - y1) / (1.0 + pow(sT, sExp) * (k + shoulderStrength + 1e-4));

    float3 inToe = step(x, x0);
    float3 inShoulder = step(x1, x);
    float3 curved = lerp(linVal, toeVal, inToe);
    curved = lerp(curved, shVal, inShoulder);
    return saturate(pow(max(curved, 0.0), rcp(gamma)));
}

float3 ApplyTonemap(float3 c, int baseMode)
{
    float3 result = max(c, 0.0);
    if (IsolationFlags2.y > 0.5)
    {
        if (baseMode == 1)
            result = TonemapNeutral(result);
        else if (baseMode == 2)
            result = TonemapAces(result);
        else if (baseMode == 3)
            result = TonemapCustom(result);
        else if (baseMode == 4)
            result = saturate(ApplyExternalTonemapLut(result, CustomToneParams1.z));
    }
    return result;
}

float4 PostFxColorGradingTonemapPs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float4 src = SourceTex.SampleLevel(LinearClamp, uv, 0);
    float3 c = max(SanitizeFinite(src.rgb), 0.0);

    float outAlpha = BloomDirtParams.w > 0.5 ? saturate(src.a) : 1.0;
    bool captureHdr = IsolationFlags2.w > 0.5;
    float2 warped = WarpLens(uv, LensP1, LensP2);
    float2 dirtUv = warped * DirtScaleOffset.xy + DirtScaleOffset.zw;
    float rawMode = CameraColor.w;
    int modeInt = (int)round(rawMode);
    bool hdrGrading = (modeInt >= 4 && modeInt <= 6) || modeInt == 9 || modeInt == 10;
    int baseMode = 0;
    if (modeInt == 2 || modeInt == 5) baseMode = 1;
    else if (modeInt == 3 || modeInt == 6) baseMode = 2;
    else if (modeInt == 7 || modeInt == 9) baseMode = 3;
    else if (modeInt == 8 || modeInt == 10) baseMode = 4;

    if (BloomDirtParams.y > 0.5)
    {
        float expRatio = AutoExpTex.Load(int3(0, 0, 0)).z;
        if (expRatio >= 0.0 && expRatio <= 3.402823e38)
            c *= expRatio;
    }

    if (IsolationFlags0.x > 0.5 && BloomTintAndIntensity.w > 0.0)
    {
        float3 bloomSample = max(SanitizeFinite(BloomTex.SampleLevel(LinearClamp, warped, 0).rgb), 0.0);
        if (BloomDirtParams.z > 0.5)
        {
            float3 bloom = bloomSample * BloomTintAndIntensity.rgb * BloomTintAndIntensity.w;
            if (BloomDirtParams.x > 0.0)
            {
                float3 dirt = max(SanitizeFinite(BloomDirtTex.SampleLevel(LinearClamp, dirtUv, 0).rgb), 0.0);
                bloom += bloom * dirt * BloomDirtParams.x;
            }
            c += bloom;
        }
        else
        {
            float3 bloomColor = bloomSample * BloomTintAndIntensity.rgb;
            float brightness = max(c.r, max(c.g, c.b));
            float knee = clamp(brightness - BloomThreshold.y, 0.0, BloomThreshold.z);
            float contribution = max(knee * knee * BloomThreshold.w, brightness - BloomThreshold.x);
            float3 prefiltered = c * (contribution / max(brightness, 1e-5));
            c += (bloomColor - prefiltered) * BloomTintAndIntensity.w;
            if (BloomDirtParams.x > 0.0)
            {
                float3 dirt = max(SanitizeFinite(BloomDirtTex.SampleLevel(LinearClamp, dirtUv, 0).rgb), 0.0);
                c += bloomSample * dirt * BloomDirtParams.x;
            }
        }
    }

    if (VignetteColor.w > 0.5)
    {
        float factor;
        if (VignetteParams1.w > 0.5)
        {
            float maskAlpha = saturate(VignetteMask.SampleLevel(LinearClamp, warped, 0).a);
            float maskLinear = SrgbToLinear(maskAlpha.xxx).x;
            factor = lerp(1.0, maskLinear, VignetteParams1.z);
        }
        else
        {
            float2 d = abs(warped - VignetteParams0.xy) * VignetteParams0.z;
            d.x *= VignetteParams1.y;
            d = pow(saturate(d), VignetteParams1.x);
            factor = pow(saturate(1.0 - dot(d, d)), VignetteParams0.w);
        }
        c *= lerp(VignetteColor.rgb, 1.0, factor);
    }

    if (IsolationFlags0.z > 0.5 && modeInt != 0)
    {
        c *= CameraColor.x;
    }

    if (captureHdr && !hdrGrading)
        return float4(c, outAlpha);
    if (modeInt != 0)
    {
        bool lutEnabled = IsolationFlags2.x > 0.5 && CurvesAndLutParams.z > 0.5;
        bool lutLogHdr = CurvesAndLutParams.w > 0.5;
        if (!hdrGrading)
        {
            c = saturate(ApplyTonemap(c, baseMode));
        }
        if (IsolationFlags0.y > 0.5 && WhiteBalanceCoeffs.w > 0.5)
            c = ApplyWhiteBalance(c);
        if (IsolationFlags0.z > 0.5)
            c = ApplyColorAdjustments(c, hdrGrading);
        if (IsolationFlags0.w > 0.5 && ChannelMixerR.w > 0.5)
            c = ApplyChannelMixer(c);
        if (IsolationFlags1.x > 0.5 && SplitToningHighlights.w > 0.5)
            c = ApplySplitToning(c);
        if (IsolationFlags1.y > 0.5 && LggLift.w > 0.5)
            c = ApplyLiftGammaGain(c);
        if (IsolationFlags1.z > 0.5 && SmhShadows.w > 0.5)
            c = ApplyShadowsMidtonesHighlights(c);
        if (IsolationFlags1.w > 0.5 && CurvesAndLutParams.x > 0.5)
            c = ApplyColorCurves(c, hdrGrading);
        if (hdrGrading && !lutLogHdr)
        {
            if (captureHdr)
                return float4(c, outAlpha);
            c = ApplyTonemap(c, baseMode);
        }
        if (lutEnabled)
        {
            c = ApplyColorLookupLut(c, lutLogHdr, CurvesAndLutParams.y);
        }
        if (hdrGrading && lutLogHdr)
        {
            if (captureHdr)
                return float4(c, outAlpha);
            c = ApplyTonemap(c, baseMode);
        }
    }
    else
    {
        c = IsolationFlags2.y > 0.5 ? TonemapAces(c) : max(c, 0.0);
    }

    if (IsolationFlags2.z > 0.5)
    {
        return float4(baseMode != 0 ? saturate(c) : max(c, 0.0), outAlpha);
    }
    if (CustomToneParams1.w > 0.5)
    {
        return float4(saturate(c), outAlpha);
    }
    return float4(saturate(LinearToSrgb(c)), outAlpha);
}
