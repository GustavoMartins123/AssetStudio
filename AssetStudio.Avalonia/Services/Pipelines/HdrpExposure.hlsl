// ps_4_0. Define the upper-case entry point name for each shader.
Texture2D<float4> Input : register(t0);
SamplerState LinearClamp : register(s0);

#ifdef HDRPAUTOEXPDOWN128PS
Texture2D<float4> Exposure : register(t1);
Texture2D<float4> WeightMask : register(t2);
cbuffer Meter : register(b0)
{
    float4 MeterParams;    // mode (0=Avg, 1=Center, 2=Spot, 3=Procedural, 4=WeightMask), calibration, histogram, mask softness
    float4 SourceParams;   // texel size, EV limits
    float4 Mask;           // procedural center, radii
    float4 ExtraParams;    // hasWeightMask, luminanceSource (0=Rec709, 1=MaxChannel), centerAroundExposureTarget, histogramUseCurveRemapping
};

float Weight(float2 uv, float2 size)
{
    float w = 1.0;
    float distance = length((uv - 0.5) * size);
    float diagonal = 0.5 * (size.x + size.y);
    if (MeterParams.x == 1.0)
        w = saturate(1.0 + 0.075 * diagonal - distance);
    else if (MeterParams.x == 2.0)
        w = saturate(1.0 - distance / max(diagonal, 1e-5));
    else if (MeterParams.x == 3.0)
        w = saturate(1.0 - pow(max(length((uv - Mask.xy) / max(Mask.zw, 1e-5)), 0.0), max(MeterParams.w, 1e-4)));

    if (ExtraParams.x > 0.5 || MeterParams.x >= 3.5)
    {
        float maskW = saturate(WeightMask.SampleLevel(LinearClamp, uv, 0).r);
        w = (MeterParams.x >= 3.5) ? maskW : (w * maskW);
    }
    return w;
}

float MeterEV(float2 uv, float scale, float minLuminance)
{
    float3 color = Input.SampleLevel(LinearClamp, uv, 0).rgb;
    bool3 ok = (color >= -3.402823e38) && (color <= 3.402823e38);
    color = max(ok ? color : 0.0, 0.0);
    float safeScale = (scale > 0.0 && scale <= 3.402823e38) ? scale : 1.0;
    float rawLum = ExtraParams.y > 0.5
        ? max(color.r, max(color.g, color.b))
        : dot(color, float3(0.2126, 0.7152, 0.0722));
    float luminance = max(rawLum * safeScale, minLuminance);
    float ev = log2(luminance * (100.0 / max(MeterParams.y, 1e-5)));
    if (ExtraParams.z > 0.5)
    {
        float prevEv = Exposure.Load(int3(0, 0, 0)).w;
        float safePrev = (prevEv >= -3.402823e38 && prevEv <= 3.402823e38) ? prevEv : 0.0;
        ev = safePrev + (ev - safePrev);
    }
    return ev;
}

float4 HdrpAutoExpDown128Ps(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float scale = Exposure.Load(int3(0, 0, 0)).y;
    float2 srcSize = rcp(max(SourceParams.xy, 1e-6));
    if (MeterParams.z > 0.0)
    {
        float ev = MeterEV(uv, scale, 1e-10);
        float lo = SourceParams.z;
        float hi = SourceParams.w;
        if (ExtraParams.z > 0.5)
        {
            float prevEv = Exposure.Load(int3(0, 0, 0)).w;
            float safePrev = (prevEv >= -3.402823e38 && prevEv <= 3.402823e38) ? prevEv : 0.0;
            float halfRange = 0.5 * max(hi - lo, 1e-5);
            lo = safePrev - halfRange;
            hi = safePrev + halfRange;
        }
        float range = max(hi - lo, 1e-5);
        float bin = floor(127.0 * saturate((ev - lo) / range));
        return float4(bin, Weight(uv, srcSize), 0.0, 0.0);
    }
    float2 offset = 0.25 / 128.0;
    float ev = 0.25 * (MeterEV(uv - offset, scale, 1e-6) + MeterEV(uv + offset, scale, 1e-6)
        + MeterEV(uv + float2(offset.x, -offset.y), scale, 1e-6)
        + MeterEV(uv + float2(-offset.x, offset.y), scale, 1e-6));
    float weight = Weight(uv, srcSize);
    return float4(ev * weight, weight, 0.0, 0.0);
}
#endif

#ifdef HDRPAUTOEXPREDUCEPS
cbuffer Reduction : register(b0)
{
    float4 Step;
};

float4 HdrpAutoExpReducePs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    if (Step.z == 1.0)
    {
        int2 pixel = clamp(int2(uv * 32.0), int2(0, 0), int2(31, 31));
        float4 bins = pixel.x * 4 + float4(0.0, 1.0, 2.0, 3.0);
        float4 weights = 0.0;
        [loop] for (int i = 0; i < 512; i++)
        {
            int2 coord = clamp(int2(i & 127, pixel.y * 4 + (i >> 7)), int2(0, 0), int2(127, 127));
            float2 metered = Input.Load(int3(coord, 0)).xy;
            weights += (bins == metered.x) * metered.y;
        }
        return weights;
    }
    if (Step.z == 2.0)
    {
        int2 pixel = clamp(int2(uv * 8.0), int2(0, 0), int2(7, 7));
        int column = pixel.x + pixel.y * 8;
        float4 sum = 0.0;
        if (column < 32)
        {
            [loop] for (int y = 0; y < 32; y++)
                sum += Input.Load(int3(column, y, 0));
        }
        return sum;
    }
    float2 d = Step.xy;
    return 0.25 * (Input.SampleLevel(LinearClamp, uv - d, 0) + Input.SampleLevel(LinearClamp, uv + d, 0)
        + Input.SampleLevel(LinearClamp, uv + float2(d.x, -d.y), 0)
        + Input.SampleLevel(LinearClamp, uv + float2(-d.x, d.y), 0));
}
#endif

#ifdef HDRPAUTOEXPRESOLVEPS
Texture2D<float4> Previous : register(t1);
Texture2D<float4> Exposure : register(t2);
Texture2D<float4> Curves : register(t3);
cbuffer Resolve : register(b0)
{
    float4 Limits;        // histogram, minimum EV, maximum EV, compensation
    float4 Meter;         // calibration, lens, low and high percentiles
    float4 Adaptation;    // snapImmediate, seconds, dark to light, light to dark
    float4 CurveParams;   // curveCount, minCurveCount, maxCurveCount, isCurveMapping
    float4 ExtraResolve;  // centerAroundExposureTarget, histogramUseCurveRemapping, reserved, reserved
};

float SampleCurveRow(int row, int count, float x)
{
    float result = x;
    if (count == 1)
    {
        result = Curves.Load(int3(0, row, 0)).y;
    }
    else if (count > 1)
    {
        float2 p0 = Curves.Load(int3(0, row, 0)).xy;
        int lastIdx = count - 1;
        float2 pLast = Curves.Load(int3(lastIdx, row, 0)).xy;
        if (x <= p0.x)
        {
            result = p0.y;
        }
        else if (x >= pLast.x)
        {
            result = pLast.y;
        }
        else
        {
            result = pLast.y;
            float2 prev = p0;
            [loop] for (int i = 1; i < count; i++)
            {
                float2 curr = Curves.Load(int3(i, row, 0)).xy;
                if (x <= curr.x)
                {
                    float span = curr.x - prev.x;
                    float t = span > 1e-6 ? ((x - prev.x) / span) : 1.0;
                    result = lerp(prev.y, curr.y, t);
                    break;
                }
                prev = curr;
            }
        }
    }
    return result;
}

float HistogramEV(float lo, float hi)
{
    float4 total = 0.0;
    [loop] for (int row = 0; row < 32; row++)
        total += Input.Load(int3(row & 7, row >> 3, 0));
    float2 window = Meter.zw * dot(total, 1.0);
    float current = 0.0;
    float weighted = 0.0;
    float count = 0.0;
    [loop] for (int index = 0; index < 32; index++)
    {
        float4 weights = Input.Load(int3(index & 7, index >> 3, 0));
        float4 lower = current + float4(0.0, weights.x, weights.x + weights.y, weights.x + weights.y + weights.z);
        float4 selected = max(0.0, min(lower + weights, window.y) - max(lower, window.x));
        float4 bins = (index * 4 + float4(0.0, 1.0, 2.0, 3.0)) / 127.0;
        weighted += dot(selected, lerp(lo, hi, bins));
        count += dot(selected, 1.0);
        current += dot(weights, 1.0);
    }
    return weighted / max(count, 1e-6);
}

float AverageEV()
{
    float2 total = 0.0;
    [loop] for (int i = 0; i < 64; i++)
        total += Input.Load(int3(i & 7, i >> 3, 0)).xy;
    return total.x / max(total.y, 1e-6);
}

float4 HdrpAutoExpResolvePs(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float histLo = Limits.y;
    float histHi = Limits.z;
    if (ExtraResolve.x > 0.5)
    {
        float prevEv = Previous.Load(int3(0, 0, 0)).w;
        float safePrev = (prevEv >= -3.402823e38 && prevEv <= 3.402823e38) ? prevEv : 0.0;
        float halfRange = 0.5 * max(histHi - histLo, 1e-5);
        histLo = safePrev - halfRange;
        histHi = safePrev + halfRange;
    }

    float measuredEv = Limits.x > 0.0 ? HistogramEV(histLo, histHi) : AverageEV();
    float ev = measuredEv;
    float lo = Limits.y;
    float hi = Limits.z;

    bool applyCurves = CurveParams.w > 0.5 || (Limits.x > 0.0 && ExtraResolve.y > 0.5);
    if (applyCurves)
    {
        int mainCount = (int)CurveParams.x;
        int minCount = (int)CurveParams.y;
        int maxCount = (int)CurveParams.z;
        if (mainCount > 0)
            ev = SampleCurveRow(0, mainCount, measuredEv);
        if (minCount > 0)
            lo = SampleCurveRow(1, minCount, measuredEv);
        if (maxCount > 0)
            hi = SampleCurveRow(2, maxCount, measuredEv);
        float minEv = min(lo, hi);
        float maxEv = max(lo, hi);
        lo = minEv;
        hi = maxEv;
    }

    bool evFinite = isfinite(ev);
    float previous = Previous.Load(int3(0, 0, 0)).w;
    bool prevFinite = isfinite(previous);
    if (evFinite)
    {
        ev = clamp(ev, lo, hi) - Limits.w;
        evFinite = isfinite(ev);
    }
    if (!evFinite)
    {
        ev = prevFinite ? previous : 0.0;
    }

    if (Adaptation.x == 0.0 && prevFinite)
    {
        float speed = ev > previous ? Adaptation.z : Adaptation.w;
        if (Adaptation.y > 0.0 && speed > 0.0)
        {
            ev = lerp(previous, ev, 1.0 - exp2(-speed * Adaptation.y));
        }
        else
        {
            ev = previous;
        }
    }

    float minBound = min(lo - Limits.w, hi - Limits.w);
    float maxBound = max(lo - Limits.w, hi - Limits.w);
    if (isfinite(minBound) && isfinite(maxBound))
    {
        ev = clamp(ev, minBound, maxBound);
    }
    if (!isfinite(ev))
    {
        ev = prevFinite ? previous : 0.0;
    }
    float denom = max(Meter.y * exp2(ev), 1e-20);
    float multiplier = rcp(denom);
    bool multOk = (multiplier > 0.0) && (multiplier <= 3.402823e38);
    multiplier = multOk ? multiplier : 1.0;
    float invMultiplier = rcp(max(multiplier, 1e-20));
    float prevInv = Exposure.Load(int3(0, 0, 0)).y;
    float safePrevInv = (prevInv > 0.0 && prevInv <= 3.402823e38) ? prevInv : 1.0;
    return float4(multiplier, invMultiplier, multiplier * safePrevInv, ev);
}
#endif
