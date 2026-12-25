#nullable enable
using System;

namespace AssetStudio.Avalonia.Services.Viewport;

internal static class WalkGlShaders
{
    internal const string vsSceneWalkCharacterSource = @"
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aUv;
layout(location = 3) in vec4 aJoints;
layout(location = 4) in vec4 aWeights;
layout(location = 5) in vec3 aSmoothNormal;
uniform mat4 uBones[128];
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 vWorldPos;
out vec3 vWorldNormal;
out vec3 vWorldSmoothNormal;
out vec3 vAvatarForward;
out float vDetSign;
out vec2 vUv;
void main()
{
    ivec4 j = clamp(ivec4(aJoints + 0.5), ivec4(0), ivec4(127));
    mat4 skinMat =
        uBones[j.x] * aWeights.x +
        uBones[j.y] * aWeights.y +
        uBones[j.z] * aWeights.z +
        uBones[j.w] * aWeights.w;
    mat3 m3 = mat3(modelMatrix) * mat3(skinMat);
    float det = determinant(m3);
    mat3 normalMat = abs(det) > 1e-8 ? transpose(inverse(m3)) : m3;
    vec4 skinnedPos = skinMat * vec4(aPos, 1.0);
    vec4 worldPos = modelMatrix * skinnedPos;
    gl_Position = projMatrix * viewMatrix * worldPos;
    vWorldPos = worldPos.xyz;
    vWorldNormal = normalMat * aNormal;
    vWorldSmoothNormal = normalMat * aSmoothNormal;
    vAvatarForward = mat3(modelMatrix) * vec3(0.0, 0.0, 1.0);
    vDetSign = det < 0.0 ? -1.0 : 1.0;
    vUv = aUv;
}";

    internal const string vsSceneWalkCharacterOutlineSource = @"
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aUv;
layout(location = 3) in vec4 aJoints;
layout(location = 4) in vec4 aWeights;
layout(location = 5) in vec3 aSmoothNormal;
uniform mat4 uBones[128];
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
uniform vec3 uCameraPos;
uniform float uOutlineWidth;
uniform int uMaterialRegion;
out vec2 vUv;
void main()
{
    ivec4 j = clamp(ivec4(aJoints + 0.5), ivec4(0), ivec4(127));
    mat4 skinMat =
        uBones[j.x] * aWeights.x +
        uBones[j.y] * aWeights.y +
        uBones[j.z] * aWeights.z +
        uBones[j.w] * aWeights.w;
    mat3 m3 = mat3(modelMatrix) * mat3(skinMat);
    float det = determinant(m3);
    mat3 normalMat = abs(det) > 1e-8 ? transpose(inverse(m3)) : m3;
    vec4 skinnedPos = skinMat * vec4(aPos, 1.0);
    vec4 worldPos = modelMatrix * skinnedPos;
    vec3 worldN = normalMat * aSmoothNormal;
    float nLen = length(worldN);
    worldN = nLen > 1e-5 ? (worldN / nLen) : vec3(0.0, 1.0, 0.0);
    float camDist = length(uCameraPos - worldPos.xyz);
    float regionScale = (uMaterialRegion == 1 || uMaterialRegion == 2) ? 0.55 : 1.0;
    float adaptiveWidth = uOutlineWidth * regionScale * clamp(camDist * 0.26, 0.55, 1.85);
    worldPos.xyz += worldN * adaptiveWidth;
    gl_Position = projMatrix * viewMatrix * worldPos;
    vUv = aUv;
}";

    internal const string fsSceneWalkCharacterOutlineSource = @"
in vec2 vUv;
uniform vec4 uBaseColorFactor;
uniform int uHasBaseColorMap;
uniform sampler2D uBaseColorMap;
layout(location = 0) out vec4 outputColor;
void main()
{
    vec3 baseColor = uBaseColorFactor.rgb;
    if (uHasBaseColorMap != 0)
    {
        vec3 texSrgb = max(texture(uBaseColorMap, vUv).rgb, vec3(0.0));
        vec3 texLin = mix(texSrgb / 12.92, pow(max((texSrgb + 0.055) / 1.055, vec3(0.0)), vec3(2.4)), step(vec3(0.04045), texSrgb));
        baseColor *= texLin;
    }

    // Material-tinted dark ink contour: preserve hue with rich saturation and crisp ink depth.
    float luma = dot(baseColor, vec3(0.2126, 0.7152, 0.0722));
    vec3 saturated = max(mix(vec3(luma), baseColor, 1.35), vec3(0.0));
    vec3 inkLinear = saturated * vec3(0.095, 0.095, 0.125) + vec3(0.002, 0.0025, 0.0045);
    inkLinear = clamp(inkLinear, vec3(0.0025, 0.0030, 0.0055), vec3(0.075, 0.070, 0.095));

    vec3 ink = mix(inkLinear * 12.92, 1.055 * pow(max(inkLinear, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), inkLinear));
    outputColor = vec4(ink, 1.0);
}";

    internal const string vsSceneWalkDepthOnlySource = @"
layout(location = 0) in vec3 aPos;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
void main()
{
    gl_Position = projMatrix * viewMatrix * vec4(aPos, 1.0);
}";

    internal const string vsSceneWalkGlMeshDepthOnlySource = @"
layout(location = 0) in vec3 aPos;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
void main()
{
    gl_Position = projMatrix * viewMatrix * modelMatrix * vec4(aPos, 1.0);
}";

    internal const string fsSceneWalkDepthOnlySource = @"
void main()
{
}";

    internal const string vsSceneWalkDepthBlitSource = @"
out vec2 vUv;
void main()
{
    vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    vUv = p;
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
}";

    internal const string fsSceneWalkDepthBlitSource = @"
in vec2 vUv;
uniform sampler2D uDepth;
void main()
{
    vec2 uv = vec2(vUv.x, 1.0 - vUv.y);
    float d = texture(uDepth, uv).r;
    if (!(d >= 0.0 && d < 1.0))
    {
        discard;
    }
    gl_FragDepth = d;
}";

    internal const string vsSceneWalkShadowSource = @"
layout(location = 0) in vec2 aLocalXZ;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec2 vLocalXZ;
void main()
{
    vec4 worldPos = modelMatrix * vec4(aLocalXZ.x, 0.0, aLocalXZ.y, 1.0);
    gl_Position = projMatrix * viewMatrix * worldPos;
    vLocalXZ = aLocalXZ;
}";

    internal const string fsSceneWalkShadowSource = @"
in vec2 vLocalXZ;
uniform float uOpacity;
uniform vec2 uLeftFootXZ;
uniform vec2 uRightFootXZ;
uniform vec2 uFootStrengths;
layout(location = 0) out vec4 outputColor;
void main()
{
    float r2 = dot(vLocalXZ, vLocalXZ);
    float dist = sqrt(r2);
    if (dist > 1.0)
    {
        discard;
    }
    float radial = exp(-r2 * 2.85) * smoothstep(1.0, 0.08, dist);
    vec2 dl = (vLocalXZ - uLeftFootXZ) * vec2(3.6, 2.5);
    vec2 dr = (vLocalXZ - uRightFootXZ) * vec2(3.6, 2.5);
    float leftSole = exp(-dot(dl, dl) * 2.5) * uFootStrengths.x;
    float rightSole = exp(-dot(dr, dr) * 2.5) * uFootStrengths.y;
    float soleContact = clamp(max(leftSole, rightSole), 0.0, 1.0);
    float alpha = clamp(radial * uOpacity + soleContact * (uOpacity * 0.62), 0.0, 0.84);
    if (alpha < 0.004)
    {
        discard;
    }
    outputColor = vec4(0.025, 0.030, 0.045, alpha);
}";

    internal const string fsSceneWalkCharacterSource = @"
in vec3 vWorldPos;
in vec3 vWorldNormal;
in vec3 vWorldSmoothNormal;
in vec3 vAvatarForward;
in float vDetSign;
in vec2 vUv;
uniform vec3 uCameraPos;
uniform vec4 uBaseColorFactor;
uniform vec2 uMetallicRoughness;
uniform int uHasBaseColorMap;
uniform int uHasMetallicRoughnessMap;
uniform int uHasNormalMap;
uniform sampler2D uBaseColorMap;
uniform sampler2D uMetallicRoughnessMap;
uniform sampler2D uNormalMap;
uniform vec3 uLightDir;
uniform vec3 uLightColor;
uniform vec3 uAmbientSky;
uniform vec3 uAmbientGround;
uniform int uMaterialRegion;
uniform int uShadingMode;
uniform int uLocalLightCount;
uniform vec4 uLocalLightPosRange[4];
uniform vec3 uLocalLightColor[4];
layout(location = 0) out vec4 outputColor;

vec3 perturbNormal(vec3 N, vec3 pos, vec2 uv, float strength)
{
    vec3 mapN = texture(uNormalMap, uv).xyz * 2.0 - 1.0;
    mapN.xy *= strength;
    vec3 dp1 = dFdx(pos);
    vec3 dp2 = dFdy(pos);
    vec2 duv1 = dFdx(uv);
    vec2 duv2 = dFdy(uv);
    vec3 dp2perp = cross(dp2, N);
    vec3 dp1perp = cross(N, dp1);
    vec3 T = dp2perp * duv1.x + dp1perp * duv2.x;
    vec3 B = dp2perp * duv1.y + dp1perp * duv2.y;
    float invMax = inversesqrt(max(dot(T, T), dot(B, B)) + 1e-8);
    mat3 tbn = mat3(T * invMax, B * invMax, N);
    return normalize(tbn * mapN);
}

float computeLocalLightAtten(float distSq, float dist, float range)
{
    float safeRange = max(range, 0.1);
    if (dist >= safeRange)
    {
        return 0.0;
    }
    float ratio = dist / safeRange;
    float r2 = ratio * ratio;
    float win = clamp(1.0 - r2 * r2, 0.0, 1.0);
    return (win * win) / (1.0 + distSq * 0.25);
}

vec3 evalCookTorrancePbr(vec3 N, vec3 V, vec3 L, vec3 radiance, vec3 baseColor, float metallic, float roughness, vec3 F0)
{
    float NdotL = max(dot(N, L), 0.0);
    if (NdotL <= 1e-4)
    {
        return vec3(0.0);
    }

    vec3 H = normalize(V + L);
    float NdotV = max(dot(N, V), 0.001);
    float NdotH = max(dot(N, H), 0.0);
    float HdotV = max(dot(H, V), 0.0);

    float a = roughness * roughness;
    float a2 = max(a * a, 1e-4);
    float denom = NdotH * NdotH * (a2 - 1.0) + 1.0;
    float D = a2 / max(3.14159265 * denom * denom, 1e-5);

    float k = (roughness + 1.0);
    k = (k * k) * 0.125;
    float gV = NdotV / (NdotV * (1.0 - k) + k);
    float gL = NdotL / (NdotL * (1.0 - k) + k);
    float G = gV * gL;

    vec3 F = F0 + (vec3(1.0) - F0) * pow(1.0 - HdotV, 5.0);
    vec3 specular = (D * G * F) / max(4.0 * NdotV * NdotL, 1e-4);
    vec3 kD = (vec3(1.0) - F) * (1.0 - metallic);
    vec3 diffuse = kD * baseColor * 0.31830989;
    return (diffuse + specular) * radiance * NdotL;
}

void main()
{
    vec3 rawN = length(vWorldNormal) > 1e-5 ? normalize(vWorldNormal) : vec3(0.0, 1.0, 0.0);
    vec3 smoothN = length(vWorldSmoothNormal) > 1e-5 ? normalize(vWorldSmoothNormal) : rawN;
    float facingSign = (gl_FrontFacing ? 1.0 : -1.0) * vDetSign;
    if (facingSign < 0.0)
    {
        rawN = -rawN;
        smoothN = -smoothN;
    }

    vec3 baseColor = uBaseColorFactor.rgb;
    if (uHasBaseColorMap != 0)
    {
        vec3 texSrgb = max(texture(uBaseColorMap, vUv).rgb, vec3(0.0));
        baseColor *= mix(texSrgb / 12.92, pow(max((texSrgb + 0.055) / 1.055, vec3(0.0)), vec3(2.4)), step(vec3(0.04045), texSrgb));
    }

    float metallic = clamp(uMetallicRoughness.x, 0.0, 1.0);
    float roughness = clamp(uMetallicRoughness.y, 0.08, 1.0);
    if (uHasMetallicRoughnessMap != 0)
    {
        vec3 mr = texture(uMetallicRoughnessMap, vUv).rgb;
        roughness = clamp(roughness * mr.g, 0.08, 1.0);
        metallic = clamp(metallic * mr.b, 0.0, 1.0);
    }

    vec3 V = normalize(uCameraPos - vWorldPos);
    vec3 L = normalize(uLightDir);

    // PBR shading branch (uShadingMode == 1): Cook-Torrance GGX + scene directional & local lights
    if (uShadingMode == 1)
    {
        vec3 pbrN = normalize(mix(rawN, smoothN, 0.14));
        if (uHasNormalMap != 0)
        {
            pbrN = perturbNormal(pbrN, vWorldPos, vUv, 0.85);
        }

        vec3 F0 = mix(vec3(0.04), baseColor, metallic);
        vec3 pbrLight = clamp(uLightColor, vec3(0.35), vec3(2.8));
        vec3 pbrColor = evalCookTorrancePbr(pbrN, V, L, pbrLight, baseColor, metallic, roughness, F0);

        for (int li = 0; li < 4; li++)
        {
            if (li >= uLocalLightCount)
            {
                break;
            }
            vec3 toLight = uLocalLightPosRange[li].xyz - vWorldPos;
            float distSq = dot(toLight, toLight);
            float dist = sqrt(max(distSq, 1e-6));
            float atten = computeLocalLightAtten(distSq, dist, uLocalLightPosRange[li].w);
            if (atten > 1e-4)
            {
                pbrColor += evalCookTorrancePbr(pbrN, V, toLight / dist, uLocalLightColor[li] * atten, baseColor, metallic, roughness, F0);
            }
        }

        float pbrHemi = pbrN.y * 0.5 + 0.5;
        vec3 envAmb = mix(uAmbientGround, uAmbientSky, pbrHemi);
        float pbrNdotV = max(dot(pbrN, V), 0.0);
        vec3 ambF = F0 + (max(vec3(1.0 - roughness), F0) - F0) * pow(1.0 - pbrNdotV, 5.0);
        vec3 ambKd = (vec3(1.0) - ambF) * (1.0 - metallic);
        pbrColor += ambKd * baseColor * envAmb * 0.72 + ambF * envAmb * (0.28 * (1.0 - roughness * 0.65));

        pbrColor = pbrColor / (vec3(1.0) + max(pbrColor - vec3(0.85), vec3(0.0)) * 0.55);
        vec3 pbrClamped = clamp(pbrColor, 0.0, 1.0);
        pbrColor = mix(pbrClamped * 12.92, 1.055 * pow(max(pbrClamped, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), pbrClamped));
        outputColor = vec4(pbrColor, 1.0);
        return;
    }

    // Stylized Cel-Toon shading branch (uShadingMode == 0, default)
    // Soften hard low-poly facet creases by blending welded smooth normal into stylized cel lighting.
    float smoothBlend = (uMaterialRegion == 1) ? 0.72 : 0.38;
    float normStrength = (uMaterialRegion == 1) ? 0.22 : 0.45;
    vec3 N = normalize(mix(rawN, smoothN, smoothBlend));
    if (uHasNormalMap != 0)
    {
        N = perturbNormal(N, vWorldPos, vUv, normStrength);
    }

    vec3 H = normalize(V + L);
    float halfLambert = dot(N, L) * 0.5 + 0.5;
    float hemiUp = N.y * 0.5 + 0.5;
    float NdotV = max(dot(N, V), 0.0);
    float NdotH = max(dot(N, H), 0.0);

    // Keep light intensity anchored near 1.0 so authored skin, dark cloth, and hair retain full contrast and chroma
    vec3 normalizedLight = clamp(uLightColor, vec3(0.76), vec3(1.12));
    vec3 lightTint = mix(vec3(1.0), normalizedLight, 0.45);
    vec3 skyTint = mix(vec3(0.55, 0.62, 0.78), clamp(uAmbientSky, vec3(0.25), vec3(0.95)), 0.40);
    vec3 groundTint = mix(vec3(0.30, 0.28, 0.35), clamp(uAmbientGround, vec3(0.15), vec3(0.60)), 0.40);
    float baseLuma = dot(baseColor, vec3(0.2126, 0.7152, 0.0722));

    // Stylized 3-stop cel lighting ramp (deep shadow -> midtone -> lit + crisp top highlight plateau)
    vec3 shadeN = N;
    float celLit;
    float celMid;
    float celBright;
    float terminatorBand;

    if (uMaterialRegion == 1)
    {
        // FaceSkin: gently bias normal upward + toward view/forward to eliminate harsh nose/cheek shadows
        vec3 avatarFwd = length(vAvatarForward) > 1e-4 ? normalize(vAvatarForward) : vec3(0.0, 0.0, 1.0);
        vec3 faceBiasDir = normalize(V * 0.50 + avatarFwd * 0.30 + vec3(0.0, 0.42, 0.0));
        vec3 faceN = normalize(mix(N, faceBiasDir, 0.34));
        shadeN = faceN;
        float faceHalfLambert = dot(faceN, L) * 0.5 + 0.5;
        celLit = smoothstep(0.32, 0.56, faceHalfLambert);
        celMid = smoothstep(0.16, 0.34, faceHalfLambert);
        celBright = smoothstep(0.76, 0.90, faceHalfLambert);
        terminatorBand = smoothstep(0.28, 0.44, faceHalfLambert) * (1.0 - smoothstep(0.44, 0.60, faceHalfLambert));
    }
    else
    {
        celLit = smoothstep(0.48, 0.55, halfLambert);
        celMid = smoothstep(0.24, 0.35, halfLambert);
        celBright = smoothstep(0.78, 0.90, halfLambert);
        terminatorBand = smoothstep(0.39, 0.50, halfLambert) * (1.0 - smoothstep(0.50, 0.61, halfLambert));
    }

    vec3 color;
    if (uMaterialRegion == 2)
    {
        // Eyes: keep crisp bright iris & sclera with minimal dark shadow occlusion (>= 0.80) and subtle catchlight
        float eyeShade = mix(0.80, 1.03, smoothstep(0.18, 0.65, halfLambert));
        float eyeCatchlight = smoothstep(0.91, 0.97, NdotH) * smoothstep(0.03, 0.14, baseLuma) * 0.36;
        color = baseColor * lightTint * eyeShade + vec3(1.0, 0.99, 0.98) * eyeCatchlight;
    }
    else
    {
        // Subtle warm shadow-terminator accent right along the lit-to-shadow boundary without blowing out skin
        vec3 warmTerminatorShift = baseColor * vec3(1.12, 0.56, 0.38) * terminatorBand * ((uMaterialRegion == 1 ? 0.11 : 0.14) * (1.0 - metallic));

        // Rich saturated cel shadow bands (zero additive grey veil on blacks or dark hair)
        float shadowSat = (uMaterialRegion == 3) ? 1.32 : (uMaterialRegion == 1 ? 1.18 : 1.24);
        vec3 shadowAlbedo = max(mix(vec3(baseLuma), baseColor, shadowSat), vec3(0.0));
        vec3 deepShadowColor;
        vec3 midShadowColor;
        if (uMaterialRegion == 1)
        {
            deepShadowColor = shadowAlbedo * mix(vec3(0.56, 0.45, 0.46), groundTint * 0.72, 0.22);
            midShadowColor = shadowAlbedo * mix(vec3(0.72, 0.57, 0.54), skyTint * 0.78, 0.22);
        }
        else
        {
            deepShadowColor = shadowAlbedo * mix(vec3(0.30, 0.32, 0.42), groundTint * 0.62, 0.28);
            midShadowColor = shadowAlbedo * mix(vec3(0.48, 0.50, 0.62), skyTint * 0.74, 0.28);
        }
        vec3 shadowColor = mix(deepShadowColor, midShadowColor, celMid);
        vec3 litColor = baseColor * lightTint * (0.95 + 0.07 * celBright);

        // Strictly multiplicative fold sheen on dark fabrics (preserves deep black levels with zero washout)
        float darkMask = 1.0 - smoothstep(0.02, 0.18, baseLuma);
        vec3 darkFoldLift = baseColor * darkMask * (0.08 * celLit + 0.04 * celMid);
        color = mix(shadowColor, litColor, celLit) + warmTerminatorShift + darkFoldLift;

        if (uMaterialRegion == 3)
        {
            // Hair: stylized anime horizontal hair-sheen highlight band (angel ring)
            vec3 hairUp = vec3(0.0, 1.0, 0.0);
            vec3 hairBitangent = hairUp - N * dot(hairUp, N);
            float hbLen = length(hairBitangent);
            hairBitangent = hbLen > 1e-4 ? (hairBitangent / hbLen) : hairUp;
            vec3 shiftedB = normalize(hairBitangent + N * 0.24);
            float bDotH = dot(shiftedB, H);
            float sinBH = sqrt(max(1.0 - bDotH * bDotH, 0.0));
            float angelRingBand = smoothstep(0.87, 0.945, sinBH) * smoothstep(-0.05, 0.45, N.y);
            float angelRingSoft = pow(sinBH, 14.0) * 0.18 * smoothstep(-0.15, 0.35, N.y);
            float hairSheen = (angelRingBand * 0.34 + angelRingSoft) * (0.35 + 0.65 * celLit);
            vec3 hairHighlightTint = mix(baseColor * 1.40 + vec3(0.15), vec3(0.96, 0.98, 1.0), 0.38);
            color += hairHighlightTint * lightTint * hairSheen;
        }
        else if (uMaterialRegion != 1)
        {
            // Tight crisp stylized specular band (keeps matte cloth deep while catching metal highlights)
            float specPow = mix(64.0, 18.0, roughness);
            float specVal = pow(NdotH, specPow);
            float specCore = smoothstep(0.52, 0.64, specVal);
            float specBand = specCore * (1.0 - roughness * 0.80) * (0.14 + metallic * 0.38) * celLit;
            vec3 specTint = mix(vec3(1.0, 0.99, 0.97), baseColor + vec3(0.18), metallic * 0.60);
            color += specTint * lightTint * specBand;
        }

        // Edge-only Fresnel rim highlight separating silhouette cleanly without greying out front faces
        float fresnel = pow(1.0 - NdotV, 3.6);
        float rimStrength = (uMaterialRegion == 1) ? 0.12 : 0.22;
        float rim = smoothstep(0.54, 0.82, fresnel) * (0.20 + 0.80 * celLit) * (0.60 + 0.40 * hemiUp);
        color += mix(skyTint, lightTint, 0.50) * rim * rimStrength;
    }

    // Subtle cel-stepped local Point/Spot scene lights around the character
    for (int li = 0; li < 4; li++)
    {
        if (li >= uLocalLightCount)
        {
            break;
        }
        vec3 toLight = uLocalLightPosRange[li].xyz - vWorldPos;
        float distSq = dot(toLight, toLight);
        float dist = sqrt(max(distSq, 1e-6));
        float atten = computeLocalLightAtten(distSq, dist, uLocalLightPosRange[li].w);
        if (atten > 1e-4)
        {
            vec3 lDir = toLight / dist;
            float lHl = dot(shadeN, lDir) * 0.5 + 0.5;
            float localCel = (uMaterialRegion == 2)
                ? mix(0.68, 1.0, smoothstep(0.20, 0.60, lHl))
                : (uMaterialRegion == 1
                    ? smoothstep(0.32, 0.56, lHl)
                    : smoothstep(0.42, 0.56, lHl));
            vec3 localRad = min(uLocalLightColor[li] * atten, vec3(1.4));
            color += baseColor * localRad * (localCel * 0.68);
        }
    }

    // Saturation-preserving highlight rolloff + sRGB encode (avoids ACES chalky skin blowout)
    color = color / (vec3(1.0) + max(color - vec3(0.88), vec3(0.0)) * 0.45);
    vec3 colorClamped = clamp(color, 0.0, 1.0);
    color = mix(colorClamped * 12.92, 1.055 * pow(max(colorClamped, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), colorClamped));
    outputColor = vec4(color, 1.0);
}";

}
