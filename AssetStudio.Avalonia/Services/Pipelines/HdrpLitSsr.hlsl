cbuffer Reflections : register(b0)
{
    row_major float4x4 InvViewProj;
    row_major float4x4 ViewProj;
    float4 Camera;
    float4 Screen;
    float4 Trace;     // Step count, thickness scale, minimum smoothness, fade end.
    float4 Limits;    // Edge fade, maximum distance, thickness bias, intensity.
    float4 Clip;      // Reflect sky, near plane, far plane.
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
SamplerState LinearClamp : register(s0);

float4 PlanarDepth(float4 pos : SV_Position) : SV_Target
{
    return SceneDepth.Load(int3((int2)pos.xy, 0)).xxxx;
}

float ReduceDepth(float4 pos : SV_Position) : SV_Target
{
    int2 p = (int2)pos.xy * 2;
    float a = SceneDepth.Load(int3(p, 0));
    float b = SceneDepth.Load(int3(p + int2(1, 0), 0));
    float c = SceneDepth.Load(int3(p + int2(0, 1), 0));
    float d = SceneDepth.Load(int3(p + int2(1, 1), 0));
    return max(max(a, b), max(c, d));
}

float ReadDepth(int2 cell, int level)
{
    float depth;
    if (level == 0) depth = SceneDepth.Load(int3(cell, 0));
    else if (level == 1) depth = DepthHalf.Load(int3(cell, 0));
    else if (level == 2) depth = DepthQuarter.Load(int3(cell, 0));
    else if (level == 3) depth = DepthEighth.Load(int3(cell, 0));
    else depth = DepthSixteenth.Load(int3(cell, 0));
    return depth;
}

float3 DecodeNormal(float3 rgb)
{
    uint3 bytes = (uint3)round(rgb * 255.0);
    uint2 upper = uint2(bytes.z & 15, bytes.z >> 4);
    float2 oct = (float2(bytes.xy | (upper << 8)) - 2048.0) / 2047.0;
    float3 n = float3(oct, 1.0 - abs(oct.x) - abs(oct.y));
    float fold = saturate(-n.z);
    n.xy += float2(n.x < 0.0 ? fold : -fold, n.y < 0.0 ? fold : -fold);
    return normalize(n);
}

float3 WorldPosition(float2 ndc, float depth)
{
    float4 world = mul(float4(ndc, depth, 1.0), InvViewProj);
    return world.xyz / world.w;
}

// Traverse the projected ray in pixel coordinates. Depth is reversed, so a ray
// above the nearest surface can skip the entire cell.
bool FindHit(float2 pixel, float depth, float3 N, out float2 hitUv)
{
    hitUv = 0.0;
    float2 ndc = pixel * Screen.zw * float2(2.0, -2.0) + float2(-1, 1);
    float3 p = WorldPosition(ndc, depth);
    float3 V = Camera.w == 0.0 ? normalize(Camera.xyz - p) : normalize(WorldPosition(ndc, 1.0) - WorldPosition(ndc, 0.0));
    float ndv = dot(N, V);
    if (ndv <= 0.0) return false;
    float3 R = reflect(-V, N);
    p += V * (0.001 * length(Camera.xyz - p) / max(ndv, 0.001));
    float4 start = mul(float4(p, 1.0), ViewProj);
    float4 ray = mul(float4(R, 0.0), ViewProj);
    float3 origin = float3(pixel, start.z / start.w);
    float3 direction = (ray.xyz - float3(ndc, origin.z) * ray.w) * float3(Screen.xy * float2(0.5, -0.5), 1.0);
    if (max(abs(direction.x), abs(direction.y)) < 1e-5) return false;
    float3 orientation = float3(direction.x < 0.0 ? -1.0 : 1.0, direction.y < 0.0 ? -1.0 : 1.0, direction.z < 0.0 ? -1.0 : 1.0);
    float3 inverse = orientation / max(abs(direction), 1e-10);
    float3 bound = float3(direction.x < 0.0 ? 0.5 : Screen.x - 0.5, direction.y < 0.0 ? 0.5 : Screen.y - 0.5,
        direction.z < 0.0 ? -0.00000024 : 1.0);
    float3 exitT = (bound - origin) * inverse;
    float maxT = min(min(exitT.x, exitT.y), min(exitT.z, Limits.y / max(start.w + ray.w * Limits.y, 1e-5)));
    float t = 0.5 * min(abs(inverse.x), abs(inverse.y));
    int level = 0;
    bool passedSurface = false;
    [loop] for (int step = 0; step < (int)Trace.x && t <= maxT; ++step)
    {
        float3 samplePosition = origin + direction * t;
        float2 lookup = samplePosition.xy + orientation.xy * 0.00049;
        int2 cell = (int2)lookup >> level;
        float z = ReadDepth(cell, level);
        float2 wall = (cell + (orientation.xy + 1.0) * 0.5) * (1 << level);
        float2 next = (wall - origin.xy) * inverse.xy;
        float wallT = min(next.x, next.y);
        float surfaceT = (z - origin.z) * inverse.z;
        bool crossing = surfaceT >= t && surfaceT <= wallT;
        bool behind = samplePosition.z < z;
        bool inside = behind && samplePosition.z >= z * Trace.y + Limits.z;
        if (level == 0 && (crossing || inside))
        {
            if ((inside && passedSurface) || (z == 0.0 && Clip.x == 0.0)) return false;
            hitUv = (cell + 0.5) * Screen.zw;
            return true;
        }
        passedSurface = level == 0 && behind;
        if (crossing) t = surfaceT;
        else if (level == 0 || !behind) t = wallT;
        level = clamp(level + (crossing || behind || direction.z >= 0.0 ? -1 : 1), 0, 4);
    }
    return false;
}

float3 HitColor(float2 uv, float roughness)
{
    float3 center = SceneColor.SampleLevel(LinearClamp, uv, 0.0).rgb;
    if (roughness <= 0.0) return center;
    float radius = exp2(roughness * floor(log2(max(Screen.x, Screen.y)))) - 1.0;
    float2 delta = Screen.zw * radius;
    float3 sum = SceneColor.SampleLevel(LinearClamp, uv + delta, 0.0).rgb;
    sum += SceneColor.SampleLevel(LinearClamp, uv - delta, 0.0).rgb;
    delta.x = -delta.x;
    sum += SceneColor.SampleLevel(LinearClamp, uv + delta, 0.0).rgb;
    sum += SceneColor.SampleLevel(LinearClamp, uv - delta, 0.0).rgb;
    return 0.25 * center + 0.1875 * sum;
}

float4 RenderSsr(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    int2 pixel = (int2)(uv * Screen.xy);
    float4 scene = SceneColor.Load(int3(pixel, 0));
    float4 surface = NormalSmoothness.Load(int3(pixel, 0));
    if (surface.a <= 0.0 || surface.a < Trace.z) return scene;
    float depth = SceneDepth.Load(int3(pixel, 0));
    if (depth <= 0.0) return scene;
    float2 hit;
    if (!FindHit(pixel + 0.5, depth, DecodeNormal(surface.xyz), hit)) return scene;
    float2 edge = smoothstep(0.0, Limits.x, 1.0 - abs(hit * 2.0 - 1.0));
    float weight = edge.x * edge.y;
    if (Trace.w > Trace.z) weight *= smoothstep(Trace.z, Trace.w, surface.a);
    float3 specular = HitColor(hit, 1.0 - surface.a) * Response.Load(int3(pixel, 0)) * Limits.w;
    float3 existing = Environment.Load(int3(pixel, 0));
    scene.rgb = max(0.0, scene.rgb + weight * (specular - existing));
    return scene;
}
