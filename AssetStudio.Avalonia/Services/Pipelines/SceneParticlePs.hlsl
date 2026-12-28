cbuffer SceneParticleCb : register(b0)
{
    row_major float4x4 ViewProj;
    row_major float4x4 View;
    row_major float4x4 InvViewProj;
    float4 CameraPosAndNear;
    float4 ScreenSizeAndFar;
    float4 DepthAndFeatureFlags;
    float4 LightDirAndStrength;
    float4 LightColorAndBlend;
    float4 AmbientSkyAndBump;
    float4 AmbientGroundAndMode;
    float4 FogColorAndDensity;
};

Texture2D<float4> MainTex : register(t0);
Texture2D<float> SceneDepth : register(t1);
Texture2D<float4> SceneColor : register(t2);
Texture2D<float4> BumpMap : register(t3);
SamplerState LinearClamp : register(s0);
SamplerState LinearWrap : register(s1);

struct PsInput
{
    float4 Position : SV_Position;
    float3 WorldPos : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float4 Color : COLOR;
    float2 Uv0 : TEXCOORD2;
    float2 Uv1 : TEXCOORD3;
    float4 Params : TEXCOORD4;
    float ViewZ : TEXCOORD5;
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

float3 SafeNormalize(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    if (!isfinite(lenSq) || lenSq <= 1e-6)
    {
        return fallback;
    }
    return v * rsqrt(max(lenSq, 1e-6));
}

bool IsBackgroundDepth(float d, bool reversedZ)
{
    if (!isfinite(d))
    {
        return true;
    }
    return reversedZ ? (d <= 1e-6) : (d >= 1.0 - 1e-6);
}

float LinearDepthFromScene(float2 screenUv, float rawDepth)
{
    float2 ndc = screenUv * float2(2.0, -2.0) + float2(-1.0, 1.0);
    float4 world = mul(float4(ndc, rawDepth, 1.0), InvViewProj);
    float absW = abs(world.w);
    if (!isfinite(absW) || absW <= 1e-6)
    {
        return ScreenSizeAndFar.w;
    }
    float invW = rcp(max(absW, 1e-6));
    float3 worldPos = world.xyz * (world.w >= 0.0 ? invW : -invW);
    float4 viewPos = mul(float4(worldPos, 1.0), View);
    return isfinite(viewPos.z) ? abs(viewPos.z) : ScreenSizeAndFar.w;
}

int2 ClampPixel(int2 p)
{
    uint w = 1u;
    uint h = 1u;
    SceneDepth.GetDimensions(w, h);
    int2 maxCoord = max(int2((int)w - 1, (int)h - 1), int2(0, 0));
    return clamp(p, int2(0, 0), maxCoord);
}

float4 main(PsInput input) : SV_Target
{
    float frameBlend = saturate(isfinite(input.Params.x) ? input.Params.x : 0.0);
    float softInvFade = isfinite(input.Params.y) ? max(input.Params.y, 0.0) : 0.0;
    float vertDistortion = isfinite(input.Params.z) ? max(input.Params.z, 0.0) : 0.0;
    float litWeight = saturate(isfinite(input.Params.w) ? input.Params.w : 0.0);

    float4 texSample = SanitizeRgba(MainTex.Sample(LinearWrap, input.Uv0));
    if (frameBlend > 1e-4)
    {
        float4 nextSample = SanitizeRgba(MainTex.Sample(LinearWrap, input.Uv1));
        texSample = lerp(texSample, nextSample, frameBlend);
    }

    float4 color = texSample * SanitizeRgba(input.Color);

    if (DepthAndFeatureFlags.w > 0.5 && litWeight > 1e-4)
    {
        float3 N = SafeNormalize(input.Normal, float3(0.0, 1.0, 0.0));
        float3 L = SafeNormalize(LightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
        float ndl = saturate(dot(N, L) * 0.5 + 0.5);
        float hemi = saturate(N.y * 0.5 + 0.5);
        float3 ambient = lerp(SanitizeRgb(AmbientGroundAndMode.rgb), SanitizeRgb(AmbientSkyAndBump.rgb), hemi);
        float3 lighting = ambient + SanitizeRgb(LightColorAndBlend.rgb) * ndl;
        color.rgb = lerp(color.rgb, color.rgb * lighting, litWeight);
    }

    float2 invScreenSize = rcp(max(ScreenSizeAndFar.xy, float2(1.0, 1.0)));
    float2 screenUv = saturate(input.Position.xy * invScreenSize);
    float softFade = 1.0;
    if (DepthAndFeatureFlags.y > 0.5 && softInvFade > 1e-4)
    {
        bool reversedZ = DepthAndFeatureFlags.x > 0.5;
        int2 px = ClampPixel((int2)input.Position.xy);
        float rawSceneDepth = SceneDepth.Load(int3(px, 0));
        if (!IsBackgroundDepth(rawSceneDepth, reversedZ))
        {
            float sceneLinear = LinearDepthFromScene((px + 0.5) * invScreenSize, rawSceneDepth);
            float partLinear = isfinite(input.ViewZ) ? max(input.ViewZ, 0.0) : 0.0;
            softFade = saturate((sceneLinear - partLinear) * softInvFade);
        }
    }

    float distortionStrength = max(LightDirAndStrength.w, vertDistortion);
    if (DepthAndFeatureFlags.z > 0.5 && distortionStrength > 1e-5)
    {
        float4 bump = BumpMap.Sample(LinearWrap, input.Uv0);
        if (frameBlend > 1e-4)
        {
            float4 bumpNext = BumpMap.Sample(LinearWrap, input.Uv1);
            bump = lerp(bump, bumpNext, frameBlend);
        }
        float bx = isfinite(bump.x) ? bump.x : 0.5;
        float by = isfinite(bump.y) ? bump.y : 0.5;
        float2 bumpXy = (float2(bx, by) * 2.0 - 1.0) * max(AmbientSkyAndBump.w, 0.0);
        float weight = distortionStrength * color.a * softFade;
        float2 rawOffsetUv = screenUv + bumpXy * weight;
        float2 edgeFadeXY = smoothstep(0.0, 0.05, 1.0 - abs(saturate(rawOffsetUv) * 2.0 - 1.0));
        float edgeWeight = saturate(edgeFadeXY.x * edgeFadeXY.y);
        float2 sampleUv = saturate(lerp(screenUv, rawOffsetUv, edgeWeight));
        float3 refracted = SanitizeRgb(SceneColor.SampleLevel(LinearClamp, sampleUv, 0.0).rgb);
        float distBlend = saturate(LightColorAndBlend.w);
        color.rgb = lerp(refracted, color.rgb, distBlend);
        color.a = saturate(max(color.a * softFade, weight * (1.0 - distBlend)));
    }
    else
    {
        float blendMode = AmbientGroundAndMode.w;
        if (blendMode > 0.5 && blendMode < 1.5)
        {
            color.rgb *= softFade;
            color.a *= softFade;
        }
        else if (blendMode >= 1.5 && blendMode < 2.5)
        {
            color.rgb = lerp(float3(1.0, 1.0, 1.0), color.rgb, color.a * softFade);
            color.a *= softFade;
        }
        else if (blendMode >= 2.5)
        {
            color.rgb *= softFade;
            color.a *= softFade;
        }
        else
        {
            color.a *= softFade;
        }
    }

    float fogDensity = isfinite(FogColorAndDensity.w) ? max(FogColorAndDensity.w, 0.0) : 0.0;
    if (fogDensity > 1e-6)
    {
        float fogDist = isfinite(input.ViewZ) ? max(input.ViewZ, 0.0) : 0.0;
        float fogFactor = saturate(1.0 - exp(-fogDensity * fogDist));
        float blendMode = AmbientGroundAndMode.w;
        if (blendMode > 0.5 && blendMode < 1.5)
        {
            color.rgb *= (1.0 - fogFactor);
        }
        else if (blendMode >= 1.5 && blendMode < 2.5)
        {
            color.rgb = lerp(color.rgb, float3(1.0, 1.0, 1.0), fogFactor);
        }
        else if (blendMode >= 2.5)
        {
            color.rgb = lerp(color.rgb, SanitizeRgb(FogColorAndDensity.rgb) * color.a, fogFactor);
        }
        else
        {
            color.rgb = lerp(color.rgb, SanitizeRgb(FogColorAndDensity.rgb), fogFactor);
        }
    }

    return float4(SanitizeRgb(color.rgb), saturate(color.a));
}
