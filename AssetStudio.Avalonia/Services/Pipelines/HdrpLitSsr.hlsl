cbuffer Reflections : register(b0)
{
    row_major float4x4 InvViewProj;
    row_major float4x4 ViewProj;
    float4 Camera;
    float4 Screen;
    float4 Trace;
    float4 Limits;
    float4 Clip;
    float4 Flags;
    float4 AmbientFallback;
};

Texture2D<float4> SceneColor : register(t0);
Texture2D<float> SceneDepth : register(t1);
Texture2D<float4> NormalSmoothness : register(t2);
Texture2D<float3> Response : register(t3);
Texture2D<float3> Environment : register(t4);
Texture2D<float> DepthHalf : register(t5);
Texture2D<float> DepthQuarter : register(t6);
Texture2D<float> DepthEighth : register(t7);
Texture2D<float> DepthSixteenth : register(t8);
TextureCube<float4> SkyCube : register(t9);
SamplerState LinearClamp : register(s0);

float4 PlanarDepth(float4 pos : SV_Position) : SV_Target
{
    uint w, h;
    SceneDepth.GetDimensions(w, h);
    int2 maxCoord = max(int2((int)w - 1, (int)h - 1), int2(0, 0));
    int2 coord = clamp((int2)pos.xy, int2(0, 0), maxCoord);
    return SceneDepth.Load(int3(coord, 0)).xxxx;
}

float ReduceDepth(float4 pos : SV_Position) : SV_Target
{
    uint w, h;
    SceneDepth.GetDimensions(w, h);
    int2 maxCoord = max(int2((int)w - 1, (int)h - 1), int2(0, 0));
    int2 p = (int2)pos.xy * 2;
    float a = SceneDepth.Load(int3(clamp(p, int2(0, 0), maxCoord), 0));
    float b = SceneDepth.Load(int3(clamp(p + int2(1, 0), int2(0, 0), maxCoord), 0));
    float c = SceneDepth.Load(int3(clamp(p + int2(0, 1), int2(0, 0), maxCoord), 0));
    float d = SceneDepth.Load(int3(clamp(p + int2(1, 1), int2(0, 0), maxCoord), 0));
    bool reversedZ = Flags.x >= 0.0;
    return reversedZ ? max(max(a, b), max(c, d)) : min(min(a, b), min(c, d));
}

int2 ClampDepthCoord(int2 cell, int level)
{
    uint w = 1, h = 1;
    if (level == 0) SceneDepth.GetDimensions(w, h);
    else if (level == 1) DepthHalf.GetDimensions(w, h);
    else if (level == 2) DepthQuarter.GetDimensions(w, h);
    else if (level == 3) DepthEighth.GetDimensions(w, h);
    else DepthSixteenth.GetDimensions(w, h);
    int2 maxCoord = max(int2((int)w - 1, (int)h - 1), int2(0, 0));
    return clamp(cell, int2(0, 0), maxCoord);
}

float ReadDepth(int2 cell, int level)
{
    int2 clamped = ClampDepthCoord(cell, level);
    float d = 0.0;
    if (level == 0) d = SceneDepth.Load(int3(clamped, 0));
    else if (level == 1) d = DepthHalf.Load(int3(clamped, 0));
    else if (level == 2) d = DepthQuarter.Load(int3(clamped, 0));
    else if (level == 3) d = DepthEighth.Load(int3(clamped, 0));
    else d = DepthSixteenth.Load(int3(clamped, 0));
    return d;
}

bool IsValidSceneDepth(float d, bool reversedZ)
{
    if (!isfinite(d)) return false;
    return reversedZ ? (d > 0.0 && d <= 1.0) : (d >= 0.0 && d < 1.0);
}

bool IsSkyDepth(float d, bool reversedZ)
{
    if (!isfinite(d)) return true;
    return reversedZ ? (d <= 0.0) : (d >= 1.0);
}

float3 SanitizeHdr(float3 c)
{
    return float3(
        isfinite(c.x) ? max(c.x, 0.0) : 0.0,
        isfinite(c.y) ? max(c.y, 0.0) : 0.0,
        isfinite(c.z) ? max(c.z, 0.0) : 0.0);
}

float3 DecodeNormal(float3 rgb)
{
    uint3 bytes = (uint3)(saturate(rgb) * 255.5);
    uint2 code = bytes.xy | (uint2(bytes.z & 15u, bytes.z >> 4u) << 8u);
    float2 oct = code * (2.0 / 4095.0) - 1.0;
    float3 n = float3(oct, 1.0 - abs(oct.x) - abs(oct.y));
    float fold = saturate(-n.z);
    n.xy += float2(n.x >= 0.0 ? -fold : fold, n.y >= 0.0 ? -fold : fold);
    float lenSq = dot(n, n);
    return lenSq > 1e-10 ? n * rsqrt(lenSq) : float3(0.0, 1.0, 0.0);
}

float3 WorldPosition(float2 ndc, float depth)
{
    float4 world = mul(float4(ndc, depth, 1.0), InvViewProj);
    float invW = abs(world.w) > 1e-7 ? rcp(world.w) : 0.0;
    return world.xyz * invW;
}

float3 ReconstructHitNormal(int2 cell, float centerDepth, bool reversedZ)
{
    float2 uvC = (cell + 0.5) * Screen.zw;
    float2 ndcC = uvC * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float3 pC = WorldPosition(ndcC, centerDepth);

    int2 cR = ClampDepthCoord(cell + int2(1, 0), 0);
    int2 cL = ClampDepthCoord(cell - int2(1, 0), 0);
    int2 cD = ClampDepthCoord(cell + int2(0, 1), 0);
    int2 cU = ClampDepthCoord(cell - int2(0, 1), 0);

    float dR = SceneDepth.Load(int3(cR, 0));
    float dL = SceneDepth.Load(int3(cL, 0));
    float dD = SceneDepth.Load(int3(cD, 0));
    float dU = SceneDepth.Load(int3(cU, 0));

    float3 dx;
    if (IsValidSceneDepth(dR, reversedZ) && (!IsValidSceneDepth(dL, reversedZ) || abs(dR - centerDepth) < abs(dL - centerDepth)))
    {
        float2 ndcR = ((cR + 0.5) * Screen.zw) * float2(2.0, -2.0) + float2(-1.0, 1.0);
        dx = WorldPosition(ndcR, dR) - pC;
    }
    else if (IsValidSceneDepth(dL, reversedZ))
    {
        float2 ndcL = ((cL + 0.5) * Screen.zw) * float2(2.0, -2.0) + float2(-1.0, 1.0);
        dx = pC - WorldPosition(ndcL, dL);
    }
    else
    {
        return float3(0.0, 0.0, 0.0);
    }

    float3 dy;
    if (IsValidSceneDepth(dD, reversedZ) && (!IsValidSceneDepth(dU, reversedZ) || abs(dD - centerDepth) < abs(dU - centerDepth)))
    {
        float2 ndcD = ((cD + 0.5) * Screen.zw) * float2(2.0, -2.0) + float2(-1.0, 1.0);
        dy = WorldPosition(ndcD, dD) - pC;
    }
    else if (IsValidSceneDepth(dU, reversedZ))
    {
        float2 ndcU = ((cU + 0.5) * Screen.zw) * float2(2.0, -2.0) + float2(-1.0, 1.0);
        dy = pC - WorldPosition(ndcU, dU);
    }
    else
    {
        return float3(0.0, 0.0, 0.0);
    }

    float3 n = cross(dx, dy);
    float lenSq = dot(n, n);
    if (!isfinite(lenSq) || lenSq <= 1e-12)
        return float3(0.0, 0.0, 0.0);
    return n * rsqrt(lenSq);
}

bool FindHit(
    float2 pixel,
    float depth,
    float3 N,
    bool reversedZ,
    out float2 hitUv,
    out float hitDistance,
    out float hitConfidence,
    out bool hitIsSky,
    out float3 reflectDir)
{
    hitUv = 0.0;
    hitDistance = 0.0;
    hitConfidence = 0.0;
    hitIsSky = false;
    reflectDir = float3(0.0, 1.0, 0.0);

    int maxSteps = (int)max(Trace.x, 0.0);
    if (maxSteps <= 0 || Limits.y <= 0.0)
        return false;

    float2 ndc = pixel * Screen.zw * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float3 p = WorldPosition(ndc, depth);
    float3 V = Camera.w == 0.0
        ? normalize(Camera.xyz - p)
        : normalize(WorldPosition(ndc, reversedZ ? 1.0 : 0.0) - WorldPosition(ndc, reversedZ ? 0.0 : 1.0));
    float ndv = dot(N, V);
    if (!isfinite(ndv) || ndv <= 0.0)
        return false;

    float3 R = reflect(-V, N);
    reflectDir = R;
    float camDist = length(Camera.xyz - p);
    p += V * (0.001 * camDist / max(ndv, 0.001));

    float4 start = mul(float4(p, 1.0), ViewProj);
    if (!isfinite(start.w) || abs(start.w) < 1e-6)
        return false;
    float4 ray = mul(float4(R, 0.0), ViewProj);
    float3 origin = float3(pixel, start.z / start.w);
    float3 direction = (ray.xyz - float3(ndc, origin.z) * ray.w) * float3(Screen.xy * float2(0.5, -0.5), 1.0);
    if (max(abs(direction.x), abs(direction.y)) < 1e-5)
        return false;

    float3 orientation = float3(
        direction.x < 0.0 ? -1.0 : 1.0,
        direction.y < 0.0 ? -1.0 : 1.0,
        direction.z < 0.0 ? -1.0 : 1.0);
    float3 inverse = orientation / max(abs(direction), 1e-10);
    float3 bound = float3(
        direction.x < 0.0 ? 0.5 : Screen.x - 0.5,
        direction.y < 0.0 ? 0.5 : Screen.y - 0.5,
        reversedZ
            ? (direction.z < 0.0 ? -0.00000024 : 1.0)
            : (direction.z < 0.0 ? 0.0 : 1.00000024));
    float3 exitT = (bound - origin) * inverse;
    float maxWorldT = Limits.y / max(start.w + ray.w * Limits.y, 1e-5);
    float maxT = min(min(exitT.x, exitT.y), min(exitT.z, maxWorldT));
    if (!isfinite(maxT) || maxT <= 0.0)
        return false;

    float t = 0.5 * min(abs(inverse.x), abs(inverse.y));
    int level = 0;
    bool passedSurface = false;

    [loop]
    for (int step = 0; step < maxSteps && t <= maxT; ++step)
    {
        float3 samplePosition = origin + direction * t;
        float2 lookup = samplePosition.xy + orientation.xy * 0.00049;
        int2 cell = (int2)floor(lookup) >> level;
        float z = ReadDepth(cell, level);
        float2 wall = (cell + (orientation.xy + 1.0) * 0.5) * (1 << level);
        float2 next = (wall - origin.xy) * inverse.xy;
        float wallT = min(next.x, next.y);
        float surfaceT = (z - origin.z) * inverse.z;
        bool crossing = surfaceT >= t && surfaceT <= wallT;
        float revSample = reversedZ ? samplePosition.z : (1.0 - samplePosition.z);
        float revZ = reversedZ ? z : (1.0 - z);
        bool behind = revSample < revZ;
        bool inside = behind && revSample >= revZ * Trace.y + Limits.z;

        if (level == 0 && (crossing || inside))
        {
            if (IsSkyDepth(z, reversedZ))
            {
                if (Clip.x <= 0.0)
                    return false;
                hitUv = saturate((cell + 0.5) * Screen.zw);
                hitDistance = Limits.y;
                hitConfidence = 1.0;
                hitIsSky = true;
                return true;
            }

            if (inside && passedSurface)
                return false;

            int2 hitCell = ClampDepthCoord(cell, 0);
            float2 candidateUv = saturate((hitCell + 0.5) * Screen.zw);
            float2 hitNdc = candidateUv * float2(2.0, -2.0) + float2(-1.0, 1.0);
            float3 hitPos = WorldPosition(hitNdc, z);
            float dist = length(hitPos - p);
            if (!isfinite(dist) || dist <= 1e-4)
                return false;

            // Reject back-facing thin foreground silhouettes when the camera-facing hit normal faces away from the incoming ray.
            float3 hitNormal = ReconstructHitNormal(hitCell, z, reversedZ);
            float backFaceWeight = 1.0;
            if (dot(hitNormal, hitNormal) > 0.5)
            {
                float3 hitToCam = Camera.w == 0.0
                    ? (Camera.xyz - hitPos)
                    : (WorldPosition(hitNdc, reversedZ ? 1.0 : 0.0) - WorldPosition(hitNdc, reversedZ ? 0.0 : 1.0));
                if (dot(hitNormal, hitToCam) < 0.0)
                    hitNormal = -hitNormal;
                float facing = dot(hitNormal, -R);
                if (facing < -0.15)
                    return false;
                backFaceWeight = smoothstep(-0.15, 0.1, facing);
            }

            float distFade = 1.0 - smoothstep(Limits.y * 0.75, Limits.y, dist);

            hitUv = candidateUv;
            hitDistance = dist;
            hitConfidence = saturate(backFaceWeight * distFade);
            hitIsSky = false;
            return hitConfidence > 1e-4;
        }

        passedSurface = level == 0 && behind;
        if (crossing)
            t = surfaceT;
        else if (level == 0 || !behind)
            t = wallT;
        bool moveTowardCamera = reversedZ ? (direction.z >= 0.0) : (direction.z <= 0.0);
        level = clamp(level + (crossing || behind || moveTowardCamera ? -1 : 1), 0, 4);
    }

    return false;
}

float3 SampleColorPyramid(float2 uv, float roughness, float hitDistance, float maxMip)
{
    float r = saturate(roughness);
    float3 result = 0.0.xxx;
    if (maxMip >= 1.0)
    {
        float r2 = r * r;
        float coneSpread = hitDistance * tan(r * 1.15);
        float screenFootprint = coneSpread * max(Screen.x, Screen.y) / max(hitDistance + Clip.y, 0.05);
        float coneMip = log2(max(1.0 + screenFootprint * r, 1.0));
        float roughMip = max(r2 * maxMip, min(coneMip, maxMip));
        float mip = clamp(roughMip, 0.0, maxMip);
        float3 center = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, uv, mip).rgb);
        if (r <= 0.04)
        {
            result = center;
        }
        else
        {
            float2 mipTexel = Screen.zw * exp2(mip) * (0.5 + 0.5 * r);
            float3 s0 = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + float2(mipTexel.x, mipTexel.y)), mip).rgb);
            float3 s1 = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + float2(-mipTexel.x, mipTexel.y)), mip).rgb);
            float3 s2 = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + float2(mipTexel.x, -mipTexel.y)), mip).rgb);
            float3 s3 = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + float2(-mipTexel.x, -mipTexel.y)), mip).rgb);
            result = center * 0.4 + (s0 + s1 + s2 + s3) * 0.15;
        }
    }
    else
    {
        float3 centerSingle = SanitizeHdr(SceneColor.SampleLevel(LinearClamp, uv, 0.0).rgb);
        if (r <= 0.02)
        {
            result = centerSingle;
        }
        else
        {
            // Compact local fallback filter when only a single color mip is bound.
            float radiusPx = r * r * 6.0;
            float2 delta = Screen.zw * radiusPx;
            float3 accum = centerSingle * 0.25;
            accum += SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + delta), 0.0).rgb) * 0.1875;
            accum += SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv - delta), 0.0).rgb) * 0.1875;
            delta.x = -delta.x;
            accum += SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv + delta), 0.0).rgb) * 0.1875;
            accum += SanitizeHdr(SceneColor.SampleLevel(LinearClamp, saturate(uv - delta), 0.0).rgb) * 0.1875;
            result = accum;
        }
    }
    return result;
}

float4 RenderSsr(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    int2 maxPixel = max(int2((int)Screen.x - 1, (int)Screen.y - 1), int2(0, 0));
    int2 pixel = clamp((int2)(uv * Screen.xy), int2(0, 0), maxPixel);
    float4 scene = SceneColor.Load(int3(pixel, 0));
    scene.rgb = SanitizeHdr(scene.rgb);

    float4 surface = NormalSmoothness.Load(int3(pixel, 0));
    float smoothness = surface.a;
    if (!isfinite(smoothness) || smoothness <= 0.0 || smoothness < Trace.z)
        return scene;

    bool reversedZ = Flags.x > 0.5 || Flags.x == 0.0;
    if (Flags.x < 0.0)
        reversedZ = false;

    float depth = SceneDepth.Load(int3(pixel, 0));
    if (!IsValidSceneDepth(depth, reversedZ))
        return scene;

    float3 N = DecodeNormal(surface.xyz);
    float2 hitUv;
    float hitDistance;
    float hitConfidence;
    bool hitIsSky;
    float3 reflectDir;
    bool found = FindHit(pixel + 0.5, depth, N, reversedZ, hitUv, hitDistance, hitConfidence, hitIsSky, reflectDir);

    float3 response = SanitizeHdr(Response.Load(int3(pixel, 0)));
    float3 existing = SanitizeHdr(Environment.Load(int3(pixel, 0)));
    float roughness = saturate(1.0 - smoothness);
    float maxMip = max(Clip.w - 1.0, 0.0);

    float2 ndc = (pixel + 0.5) * Screen.zw * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float3 worldPos = WorldPosition(ndc, depth);
    float3 V = Camera.w == 0.0
        ? normalize(Camera.xyz - worldPos)
        : normalize(WorldPosition(ndc, reversedZ ? 1.0 : 0.0) - WorldPosition(ndc, reversedZ ? 0.0 : 1.0));
    float ndv = saturate(dot(N, V));
    // Gentle grazing attenuation stabilizes thin silhouette reflections without double-applying BRDF Fresnel already inside Response.
    float grazingStability = lerp(1.0, saturate(1.0 - roughness * 0.5), pow(1.0 - ndv, 5.0));

    float smoothWeight = Trace.w > Trace.z ? smoothstep(Trace.z, Trace.w, smoothness) : 1.0;

    if (!found)
    {
        if (Clip.x > 0.0 && Flags.y > 0.5)
        {
            float skyMip = clamp(roughness * max(Flags.z, 0.0), 0.0, max(Flags.z, 0.0));
            float3 skySample = SanitizeHdr(SkyCube.SampleLevel(LinearClamp, reflectDir, skyMip).rgb) * max(Flags.w, 0.0);
            float probeLuma = dot(existing, float3(0.2126729, 0.7151522, 0.0721750));
            if (probeLuma <= 1e-5)
            {
                float3 fallbackSpec = skySample * response * max(Limits.w, 0.0);
                scene.rgb = max(0.0, scene.rgb + smoothWeight * grazingStability * fallbackSpec);
            }
        }
        return scene;
    }

    float edge = 1.0;
    if (Limits.x > 0.0)
    {
        float2 edgeXY = smoothstep(0.0, Limits.x, 1.0 - abs(hitUv * 2.0 - 1.0));
        edge = edgeXY.x * edgeXY.y;
    }

    float weight = saturate(edge * smoothWeight * hitConfidence * grazingStability);
    float sampleRoughness = hitIsSky ? roughness * 0.5 : roughness;
    float3 tracedColor = SampleColorPyramid(hitUv, sampleRoughness, hitDistance, maxMip);
    float3 specular = tracedColor * response * max(Limits.w, 0.0);
    scene.rgb = max(0.0, scene.rgb + weight * (specular - existing));
    return scene;
}
