// ps_4_0. Define HDRPSSAO for HdrpSsao.dxbc or HDRPSSAOBLUR for HdrpSsaoBlur.dxbc.
cbuffer AmbientOcclusion : register(b0)
{
    row_major float4x4 InverseViewProjection;
    float4 ScreenSize;
    float4 Projection;
    float4 Filter;
    float4 ModeParams;     // x=stepCount, y=useNormalsTex, z=useGtao, w=isReversedZ
    float4 WeightParams;   // x=directWeight, y=indirectWeight, z=specularOcclusion, w=normalsMode (0=signed, 1=unorm, 2=oct)
    row_major float4x4 ViewMatrix;
};

Texture2D<float4> Source : register(t0);
#ifdef HDRPSSAO
Texture2D<float4> NormalsTex : register(t1);
#endif
SamplerState PointClamp : register(s0);

static const float HALF_PI = 1.57079632679;
static const float PI = 3.14159265359;
static const float TWO_PI = 6.28318530718;

bool IsValidDepth(float depth)
{
    if (!(depth >= -3.402823e38 && depth <= 3.402823e38))
        return false;
    return ModeParams.w > 0.5 ? (depth > 0.0 && depth <= 1.0) : (depth >= 0.0 && depth < 1.0);
}

float3 Reconstruct(float2 pixel, float depth)
{
    float2 clamped = clamp(pixel, float2(0.0, 0.0), max(ScreenSize.xy - 1.0, float2(0.0, 0.0)));
    float2 ndc = (clamped + 0.5) * ScreenSize.zw * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 p = mul(float4(ndc, depth, 1.0), InverseViewProjection);
    return p.xyz / max(abs(p.w), 1e-8);
}

float ComputeLinearViewDepth(float3 relWorldPos)
{
    float4 viewP = mul(float4(relWorldPos, 0.0), ViewMatrix);
    float d = abs(viewP.z);
    if (!(d >= 0.0 && d <= 65504.0))
        d = length(relWorldPos);
    return clamp(d, 1e-4, 65504.0);
}

#ifdef HDRPSSAO
float3 UnpackOctNormal888(float3 packed)
{
    float bx = floor(saturate(packed.x) * 255.0 + 0.5);
    float by = floor(saturate(packed.y) * 255.0 + 0.5);
    float bz = floor(saturate(packed.z) * 255.0 + 0.5);
    float hi = floor(bz * 0.0625);
    float lo = bz - hi * 16.0;
    float fx = ((bx + lo * 256.0) / 4095.0) * 2.0 - 1.0;
    float fy = ((by + hi * 256.0) / 4095.0) * 2.0 - 1.0;
    float fz = 1.0 - abs(fx) - abs(fy);
    float t = max(-fz, 0.0);
    fx += (fx >= 0.0) ? -t : t;
    fy += (fy >= 0.0) ? -t : t;
    float3 n = float3(fx, fy, fz);
    return n * rsqrt(max(dot(n, n), 1e-12));
}

float3 Tangent(float2 pixel, float2 step, float depth, float3 center)
{
    float2 maxPx = max(ScreenSize.xy - 1.0, float2(0.0, 0.0));
    float2 pLow = clamp(pixel - step, float2(0.0, 0.0), maxPx);
    float2 pHigh = clamp(pixel + step, float2(0.0, 0.0), maxPx);
    float low = Source.SampleLevel(PointClamp, (pLow + 0.5) * ScreenSize.zw, 0).r;
    float high = Source.SampleLevel(PointClamp, (pHigh + 0.5) * ScreenSize.zw, 0).r;
    bool lowValid = IsValidDepth(low);
    bool highValid = IsValidDepth(high);
    bool forward = highValid && (!lowValid || abs(high - depth) < abs(low - depth));
    if (!forward && !lowValid)
        return float3(0.0, 0.0, 0.0);
    float orientation = forward ? 1.0 : -1.0;
    return (Reconstruct(forward ? pHigh : pLow, forward ? high : low) - center) * orientation;
}

float3 LoadOrReconstructNormal(float2 pixel, float depth, float3 center)
{
    float3 result = float3(0.0, 0.0, -1.0);
    bool resolved = false;
    if (ModeParams.y > 0.5)
    {
        float2 uv = (pixel + 0.5) * ScreenSize.zw;
        float4 rawN = NormalsTex.SampleLevel(PointClamp, uv, 0);
        float3 n;
        if (WeightParams.w > 1.5)
            n = UnpackOctNormal888(rawN.xyz);
        else if (WeightParams.w > 0.5)
            n = rawN.xyz * 2.0 - 1.0;
        else
            n = rawN.xyz;
        float lenSq = dot(n, n);
        if (lenSq > 1e-8 && (lenSq <= 3.402823e38))
        {
            n *= rsqrt(max(lenSq, 1e-8));
            if (Filter.w <= 0.5 && dot(n, center) > 0.0)
                n = -n;
            result = n;
            resolved = true;
        }
    }

    if (!resolved)
    {
        float3 dx = Tangent(pixel, float2(1.0, 0.0), depth, center);
        float3 dy = Tangent(pixel, float2(0.0, 1.0), depth, center);
        float3 n = cross(dx, dy);
        float lenSq = dot(n, n);
        if (lenSq > 1e-20)
        {
            n *= rsqrt(max(lenSq, 1e-20));
            if (dot(n, center) > 0.0)
                n = -n;
            result = n;
        }
    }
    return result;
}

float SafeAcos(float x)
{
    float a = clamp(x, -1.0, 1.0);
    float absA = abs(a);
    float root = sqrt(max(0.0, 1.0 - absA));
    float poly = ((-0.0187293 * absA + 0.0742610) * absA - 0.2121144) * absA + 1.5707288;
    float res = poly * root;
    return a < 0.0 ? (PI - res) : res;
}

float IntegrateGtaoArc(float h, float gamma)
{
    return -cos(2.0 * h - gamma) + cos(gamma) + 2.0 * h * sin(gamma);
}

float4 HdrpSsao(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float2 maxPx = max(ScreenSize.xy - 1.0, float2(0.0, 0.0));
    float2 pixel = clamp(floor(uv * ScreenSize.xy + 0.001), float2(0.0, 0.0), maxPx);
    float depth = Source.SampleLevel(PointClamp, (pixel + 0.5) * ScreenSize.zw, 0).r;
    if (!IsValidDepth(depth))
        return float4(0.0, 0.0, 0.0, 1.0);

    float3 center = Reconstruct(pixel, depth);
    float linearDepth = ComputeLinearViewDepth(center);
    float3 n = LoadOrReconstructNormal(pixel, depth, center);

    float projected = Projection.x * max(Projection.y, 1e-5);
    float worldRadius = max(Projection.y, 1e-5);
    float pxRadius = Filter.w > 0.5 ? projected : (projected / max(linearDepth, 1e-3));
    if (Projection.z > 0.0)
        pxRadius = min(pxRadius, Projection.z);
    pxRadius = max(pxRadius, 1.0);
    float invRadiusSq = rcp(worldRadius * worldRadius);

    float2 cell = fmod(floor(position.xy), 4.0);
    float phase = frac(cell.x * 0.5 + cell.y * 0.25 + floor(cell.x * 0.5) * 0.125 + floor(cell.y * 0.5) * 0.0625);
    float2 dir;
    sincos(phase * TWO_PI, dir.y, dir.x);

    int steps = max(1, (int)round(ModeParams.x));
    float directW = saturate(WeightParams.x);
    float indirectW = max(WeightParams.y, 0.0);
    float specOcc = saturate(WeightParams.z);
    float weightScale = max(indirectW, directW * 0.5);
    float obscurance = 0.0;

    if (ModeParams.z > 0.5)
    {
        float3 viewDir = -center * rsqrt(max(dot(center, center), 1e-8));
        float3 nV = mul(float4(n, 0.0), ViewMatrix).xyz;
        float nVLen = sqrt(max(dot(nV, nV), 0.0));
        nV = nVLen > 1e-6 ? (nV / max(nVLen, 1e-6)) : float3(0.0, 0.0, -1.0);
        float3 viewDirV = mul(float4(viewDir, 0.0), ViewMatrix).xyz;
        float vVLen = sqrt(max(dot(viewDirV, viewDirV), 0.0));
        viewDirV = vVLen > 1e-6 ? (viewDirV / max(vVLen, 1e-6)) : float3(0.0, 0.0, -1.0);

        int slices = max(1, (int)(((uint)steps + 1u) >> 1));
        float visSum = 0.0;
        float projWeightSum = 0.0;

        [loop] for (int s = 0; s < slices; s++)
        {
            float angle = phase * PI + (float)s * (PI / (float)slices);
            float2 sliceDir;
            sincos(angle, sliceDir.y, sliceDir.x);

            float3 sliceDirRaw = float3(sliceDir.x, -sliceDir.y, 0.0);
            float sliceDirLen = sqrt(max(dot(sliceDirRaw, sliceDirRaw), 0.0));
            float3 sliceDirV = sliceDirRaw / max(sliceDirLen, 1e-6);
            float3 orthoDirV = sliceDirV - viewDirV * dot(sliceDirV, viewDirV);
            float orthoLen = sqrt(max(dot(orthoDirV, orthoDirV), 0.0));
            orthoDirV = orthoLen > 1e-6 ? (orthoDirV / max(orthoLen, 1e-6)) : sliceDirV;
            float3 sliceBitangent = cross(viewDirV, orthoDirV);
            float btLen = sqrt(max(dot(sliceBitangent, sliceBitangent), 0.0));
            sliceBitangent = btLen > 1e-6 ? (sliceBitangent / max(btLen, 1e-6)) : float3(0.0, 1.0, 0.0);

            float3 projN = nV - sliceBitangent * dot(nV, sliceBitangent);
            float projNLen = sqrt(max(dot(projN, projN), 0.0));
            if (projNLen > 1e-5)
            {
                float3 projNUnit = projN / max(projNLen, 1e-5);

                float cosGamma = clamp(dot(projNUnit, viewDirV), -1.0, 1.0);
                float signGamma = dot(projNUnit, orthoDirV) >= 0.0 ? 1.0 : -1.0;
                float gamma = signGamma * SafeAcos(cosGamma);

                float hPos = -1.0;
                float hNeg = -1.0;
                [loop] for (int j = 1; j <= steps; j++)
                {
                    float dist = ((float)j / (float)steps) * pxRadius;

                    float2 pPos = clamp(pixel + round(sliceDir * dist), float2(0.0, 0.0), maxPx);
                    float zPos = Source.SampleLevel(PointClamp, (pPos + 0.5) * ScreenSize.zw, 0).r;
                    if (IsValidDepth(zPos))
                    {
                        float3 delta = Reconstruct(pPos, zPos) - center;
                        float distSq = dot(delta, delta);
                        if (distSq > 1e-8)
                        {
                            float r2 = distSq * invRadiusSq;
                            float falloff = saturate(1.0 - r2 * r2);
                            float c = clamp(dot(delta * rsqrt(max(distSq, 1e-8)), viewDir), -1.0, 1.0);
                            hPos = max(hPos, lerp(-1.0, c, falloff));
                        }
                    }

                    float2 pNeg = clamp(pixel - round(sliceDir * dist), float2(0.0, 0.0), maxPx);
                    float zNeg = Source.SampleLevel(PointClamp, (pNeg + 0.5) * ScreenSize.zw, 0).r;
                    if (IsValidDepth(zNeg))
                    {
                        float3 delta = Reconstruct(pNeg, zNeg) - center;
                        float distSq = dot(delta, delta);
                        if (distSq > 1e-8)
                        {
                            float r2 = distSq * invRadiusSq;
                            float falloff = saturate(1.0 - r2 * r2);
                            float c = clamp(dot(delta * rsqrt(max(distSq, 1e-8)), viewDir), -1.0, 1.0);
                            hNeg = max(hNeg, lerp(-1.0, c, falloff));
                        }
                    }
                }

                float h1 = -SafeAcos(hNeg);
                float h2 = SafeAcos(hPos);
                h1 = gamma + max(h1 - gamma, -HALF_PI);
                h2 = gamma + min(h2 - gamma, HALF_PI);

                float norm = max(cos(gamma) + gamma * sin(gamma), 1e-4);
                float sliceVis = saturate(0.25 * (IntegrateGtaoArc(h1, gamma) + IntegrateGtaoArc(h2, gamma)) / norm);
                visSum += projNLen * sliceVis;
                projWeightSum += projNLen;
            }
        }

        float avgVis = projWeightSum > 1e-5 ? saturate(visSum / max(projWeightSum, 1e-5)) : 1.0;
        float baseObs = 1.0 - avgVis;
        float specBias = lerp(1.0, saturate(dot(n, viewDir)), 1.0 - specOcc);
        obscurance = saturate(baseObs * Projection.w * weightScale * lerp(1.0, specBias, 0.15));
    }
    else
    {
        float sum = 0.0;
        float invSteps = rcp((float)steps);
        [loop] for (int i = 0; i < steps; i++)
        {
            float fracStep = ((float)i + 0.5) * invSteps;
            float dist = (0.25 + 0.75 * fracStep) * pxRadius;
            float2 p = clamp(pixel + round(dir * dist), float2(0.0, 0.0), maxPx);
            float z = Source.SampleLevel(PointClamp, (p + 0.5) * ScreenSize.zw, 0).r;
            if (IsValidDepth(z))
            {
                float3 delta = Reconstruct(p, z) - center;
                float distSq = dot(delta, delta);
                float cosine = saturate((dot(n, delta) * rsqrt(max(distSq, 1e-8)) - 0.05) / 0.95);
                float falloff = saturate(1.0 - distSq * invRadiusSq);
                sum += cosine * falloff * falloff;
            }
            dir = float2(-0.7373689 * dir.x - 0.6754903 * dir.y, 0.6754903 * dir.x - 0.7373689 * dir.y);
        }
        obscurance = saturate((sum * invSteps) * Projection.w * 1.68 * weightScale);
    }

    if (!(obscurance >= 0.0 && obscurance <= 1.0))
        obscurance = 0.0;
    return float4(obscurance, linearDepth, 0.0, 1.0);
}
#endif

#ifdef HDRPSSAOBLUR
float4 HdrpSsaoBlur(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    bool directAo = Filter.z < 0.0;
    float2 center = Source.SampleLevel(PointClamp, uv, 0).rg;
    if (center.g <= 0.0 || !(center.g <= 65504.0))
        return float4(directAo ? 1.0 : 0.0, 0.0, 0.0, 1.0);

    float depth = center.g;
    float sharpness = abs(Filter.z) / max(depth, 1e-4);
    float2 accum = float2(center.r, 1.0);
    [unroll] for (int y = -2; y <= 2; y++)
    [unroll] for (int x = -2; x <= 2; x++)
    {
        int d = x * x + y * y;
        if (d > 0 && d <= 5)
        {
            float2 sampleAO = Source.SampleLevel(PointClamp, uv + float2(x, y) * Filter.xy, 0).rg;
            if (sampleAO.g > 0.0)
            {
                float difference = (sampleAO.g - depth) * sharpness;
                float weight = saturate(1.0 - 0.5 * abs(difference)) * (1.0 - d * 0.1);
                accum += float2(sampleAO.r, 1.0) * weight;
            }
        }
    }
    float filtered = saturate(accum.x / max(accum.y, 1e-6));
    float outAo = directAo ? (1.0 - filtered) : filtered;
    return float4(outAo, depth, 0.0, 1.0);
}
#endif
