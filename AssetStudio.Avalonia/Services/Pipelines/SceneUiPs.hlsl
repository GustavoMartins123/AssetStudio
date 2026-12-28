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

Texture2D<float4> MainTex : register(t0);
SamplerState LinearClamp : register(s0);

struct PsInput
{
    float4 Position : SV_Position;
    float2 Uv0 : TEXCOORD0;
    float2 ClipPos : TEXCOORD1;
    float4 Color : COLOR;
    float4 Extra : TEXCOORD2;
};

float3 SanitizeRgb(float3 c)
{
    return float3(
        isfinite(c.x) ? max(c.x, 0.0) : 0.0,
        isfinite(c.y) ? max(c.y, 0.0) : 0.0,
        isfinite(c.z) ? max(c.z, 0.0) : 0.0);
}

float4 SanitizeRgba(float4 c)
{
    return float4(
        SanitizeRgb(c.rgb),
        isfinite(c.a) ? saturate(c.a) : 0.0);
}

float SampleSdfDistance(float2 uv, float useRedChannel)
{
    float4 s = MainTex.Sample(LinearClamp, uv);
    float d = useRedChannel > 0.5 ? s.r : s.a;
    return isfinite(d) ? saturate(d) : 0.0;
}

float EvaluateClipMask(float2 clipPos)
{
    if (MaskSoftness.z <= 0.5)
    {
        return 1.0;
    }

    float2 insideMin = clipPos - ClipRect.xy;
    float2 insideMax = ClipRect.zw - clipPos;
    float2 edgeDist = min(insideMin, insideMax);

    float sx = isfinite(MaskSoftness.x) ? max(MaskSoftness.x, 0.0) : 0.0;
    float sy = isfinite(MaskSoftness.y) ? max(MaskSoftness.y, 0.0) : 0.0;

    float mx = sx > 1e-4
        ? saturate(edgeDist.x / max(sx, 1e-6))
        : (edgeDist.x >= 0.0 ? 1.0 : 0.0);
    float my = sy > 1e-4
        ? saturate(edgeDist.y / max(sy, 1e-6))
        : (edgeDist.y >= 0.0 ? 1.0 : 0.0);

    return mx * my;
}

float4 EvaluateSdfText(PsInput input)
{
    float useRed = ElementRect.z;
    float d = SampleSdfDistance(input.Uv0, useRed);
    float scaleRatioA = isfinite(SdfParams1.z) && SdfParams1.z > 1e-4 ? SdfParams1.z : 1.0;
    float scaleRatioC = isfinite(SdfParams1.w) && SdfParams1.w > 1e-4 ? SdfParams1.w : 1.0;
    float gradScale = isfinite(SdfParams0.w) ? max(SdfParams0.w, 1e-4) : 5.0;
    float2 texSize = max(SdfParams1.xy, float2(1.0, 1.0));

    float fw = max(fwidth(d), 1e-5);
    float weightBias = isfinite(input.Extra.x) ? input.Extra.x : 0.0;
    float faceDilate = isfinite(SdfParams0.x) ? SdfParams0.x : 0.0;
    float outlineWidth = isfinite(SdfParams0.y) ? max(SdfParams0.y, 0.0) : 0.0;
    float outlineSoftness = isfinite(SdfParams0.z) ? max(SdfParams0.z, 0.0) : 0.0;

    float faceEdge = 0.5 - 0.5 * faceDilate * scaleRatioA - weightBias;
    float softness = max(outlineSoftness * 0.5 * scaleRatioA, fw);

    float4 faceBase = SanitizeRgba(input.Color * UiColor);
    float faceCoverage = smoothstep(faceEdge - softness, faceEdge + softness, d);

    float outlineHalf = outlineWidth * 0.5 * scaleRatioA;
    float4 outColor = float4(faceBase.rgb, faceBase.a * faceCoverage);

    if (outlineHalf > 1e-5 && SdfOutlineColor.a > 1e-5)
    {
        float outerEdge = faceEdge - outlineHalf;
        float outerCoverage = smoothstep(outerEdge - softness, outerEdge + softness, d);
        float4 ol = SanitizeRgba(SdfOutlineColor);
        ol.a *= faceBase.a;
        float3 premulFace = faceBase.rgb * (faceBase.a * faceCoverage);
        float3 premulOutline = ol.rgb * (ol.a * outerCoverage);
        float outA = saturate(faceBase.a * faceCoverage + ol.a * outerCoverage * (1.0 - faceCoverage));
        float3 outPremul = premulFace + premulOutline * (1.0 - faceCoverage);
        outColor = float4(outPremul / max(outA, 1e-6), outA);
    }

    if (SdfUnderlayColor.a > 1e-5)
    {
        float2 uvOffset = float2(SdfParams2.x, -SdfParams2.y) * (gradScale / max(texSize, float2(1.0, 1.0)));
        float dUnder = SampleSdfDistance(input.Uv0 - uvOffset, useRed);
        float underDilate = isfinite(SdfParams2.z) ? SdfParams2.z : 0.0;
        float underSoft = max((isfinite(SdfParams2.w) ? max(SdfParams2.w, 0.0) : 0.0) * 0.5 * scaleRatioC, fw);
        float underEdge = 0.5 - 0.5 * underDilate * scaleRatioC - weightBias;
        float underCov = smoothstep(underEdge - underSoft, underEdge + underSoft, dUnder);
        float4 under = SanitizeRgba(SdfUnderlayColor);
        float underAlpha = saturate(under.a * underCov * faceBase.a);
        float outA = saturate(outColor.a + underAlpha * (1.0 - outColor.a));
        float3 outPremul = outColor.rgb * outColor.a + under.rgb * underAlpha * (1.0 - outColor.a);
        outColor = float4(outPremul / max(outA, 1e-6), outA);
    }

    return outColor;
}

float4 EvaluateRoundedRect(PsInput input)
{
    float2 elemSize = max(
        (isfinite(input.Extra.x) && input.Extra.x > 0.0 && isfinite(input.Extra.y) && input.Extra.y > 0.0)
            ? input.Extra.xy
            : ElementRect.xy,
        float2(1.0, 1.0));
    float2 halfSize = elemSize * 0.5;
    float2 p = (input.Uv0 - 0.5) * elemSize;

    float r = 0.0;
    if (p.x < 0.0)
    {
        r = p.y < 0.0 ? CornerRadii.x : CornerRadii.w;
    }
    else
    {
        r = p.y < 0.0 ? CornerRadii.y : CornerRadii.z;
    }

    float maxR = max(min(halfSize.x, halfSize.y), 0.0);
    r = clamp(isfinite(r) ? r : max(ModeAndRounding.y, 0.0), 0.0, maxR);

    float2 q = abs(p) - halfSize + r;
    float2 qPos = max(q, float2(0.0, 0.0));
    float qLenSq = dot(qPos, qPos);
    float qLen = qLenSq > 1e-6 ? sqrt(max(qLenSq, 1e-6)) : 0.0;
    float dist = min(max(q.x, q.y), 0.0) + qLen - r;

    float aa = max(fwidth(dist), 0.5);
    float outerAlpha = 1.0 - smoothstep(-aa, aa, dist);

    float4 texSample = SanitizeRgba(MainTex.Sample(LinearClamp, input.Uv0));
    float4 fillCol = SanitizeRgba(texSample * input.Color * UiColor);

    float borderW = isfinite(input.Extra.w) && input.Extra.w > 0.0
        ? input.Extra.w
        : max(ModeAndRounding.z, 0.0);

    float4 result = float4(fillCol.rgb, fillCol.a * outerAlpha);
    if (borderW > 1e-4 && BorderColor.a > 1e-5)
    {
        float innerAlpha = 1.0 - smoothstep(-aa, aa, dist + borderW);
        float borderBand = saturate(outerAlpha - innerAlpha);
        float4 bCol = SanitizeRgba(BorderColor);
        float fillA = fillCol.a * innerAlpha;
        float borderA = bCol.a * borderBand;
        float outA = saturate(borderA + fillA * (1.0 - borderA));
        float3 outPremul = bCol.rgb * borderA + fillCol.rgb * fillA * (1.0 - borderA);
        result = float4(outPremul / max(outA, 1e-6), outA);
    }

    return result;
}

float4 main(PsInput input) : SV_Target
{
    float clipAlpha = EvaluateClipMask(input.ClipPos);
    if (clipAlpha <= 1e-5)
    {
        discard;
    }

    float mode = ModeAndRounding.x;
    float4 color;
    if (mode > 0.5 && mode < 1.5)
    {
        color = EvaluateSdfText(input);
    }
    else if (mode >= 1.5)
    {
        color = EvaluateRoundedRect(input);
    }
    else
    {
        float4 texSample = SanitizeRgba(MainTex.Sample(LinearClamp, input.Uv0));
        color = SanitizeRgba(texSample * input.Color * UiColor);
    }

    if (MaskSoftness.w > 0.0 && color.a < MaskSoftness.w)
    {
        discard;
    }

    float opacity = isfinite(ElementRect.w) ? saturate(ElementRect.w) : 1.0;
    color.a = saturate(color.a * clipAlpha * opacity);
    return float4(SanitizeRgb(color.rgb), color.a);
}
