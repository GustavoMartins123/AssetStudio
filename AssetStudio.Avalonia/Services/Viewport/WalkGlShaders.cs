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
uniform sampler2D uBonePalette;
uniform int uBoneCount;
uniform int uBoneTexRowBones;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 vWorldPos;
out vec3 vWorldNormal;
out vec3 vWorldSmoothNormal;
out vec3 vAvatarForward;
out float vDetSign;
out vec2 vUv;
mat4 fetchBoneMatrix(int idx)
{
    if (uBoneCount <= 0 || uBoneTexRowBones <= 0)
    {
        return mat4(1.0);
    }
    int safeIdx = clamp(idx, 0, uBoneCount - 1);
    int row = safeIdx / uBoneTexRowBones;
    int col = (safeIdx - row * uBoneTexRowBones) * 4;
    return mat4(
        texelFetch(uBonePalette, ivec2(col + 0, row), 0),
        texelFetch(uBonePalette, ivec2(col + 1, row), 0),
        texelFetch(uBonePalette, ivec2(col + 2, row), 0),
        texelFetch(uBonePalette, ivec2(col + 3, row), 0));
}
void main()
{
    ivec4 j = ivec4(aJoints + 0.5);
    mat4 skinMat = uBoneCount > 0
        ? (fetchBoneMatrix(j.x) * aWeights.x +
           fetchBoneMatrix(j.y) * aWeights.y +
           fetchBoneMatrix(j.z) * aWeights.z +
           fetchBoneMatrix(j.w) * aWeights.w)
        : mat4(1.0);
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
uniform sampler2D uBonePalette;
uniform int uBoneCount;
uniform int uBoneTexRowBones;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
uniform vec3 uCameraPos;
uniform float uOutlineWidth;
uniform int uMaterialRegion;
out vec3 vWorldPos;
out vec2 vUv;
mat4 fetchBoneMatrix(int idx)
{
    if (uBoneCount <= 0 || uBoneTexRowBones <= 0)
    {
        return mat4(1.0);
    }
    int safeIdx = clamp(idx, 0, uBoneCount - 1);
    int row = safeIdx / uBoneTexRowBones;
    int col = (safeIdx - row * uBoneTexRowBones) * 4;
    return mat4(
        texelFetch(uBonePalette, ivec2(col + 0, row), 0),
        texelFetch(uBonePalette, ivec2(col + 1, row), 0),
        texelFetch(uBonePalette, ivec2(col + 2, row), 0),
        texelFetch(uBonePalette, ivec2(col + 3, row), 0));
}
void main()
{
    ivec4 j = ivec4(aJoints + 0.5);
    mat4 skinMat = uBoneCount > 0
        ? (fetchBoneMatrix(j.x) * aWeights.x +
           fetchBoneMatrix(j.y) * aWeights.y +
           fetchBoneMatrix(j.z) * aWeights.z +
           fetchBoneMatrix(j.w) * aWeights.w)
        : mat4(1.0);
    mat3 m3 = mat3(modelMatrix) * mat3(skinMat);
    float det = determinant(m3);
    float detSign = det < 0.0 ? -1.0 : 1.0;
    mat3 normalMat = abs(det) > 1e-8 ? transpose(inverse(m3)) : m3;
    vec4 skinnedPos = skinMat * vec4(aPos, 1.0);
    vec4 worldPos = modelMatrix * skinnedPos;
    vec3 worldN = (normalMat * aSmoothNormal) * detSign;
    float nLen = length(worldN);
    worldN = nLen > 1e-5 ? (worldN / nLen) : vec3(0.0, 1.0, 0.0);
    float camDist = length(uCameraPos - worldPos.xyz);
    float regionScale = (uMaterialRegion == 1 || uMaterialRegion == 2) ? 0.55 : 1.0;
    float adaptiveWidth = max(uOutlineWidth, 0.0) * regionScale * max(camDist * 0.26, 0.0);
    worldPos.xyz += worldN * adaptiveWidth;
    gl_Position = projMatrix * viewMatrix * worldPos;
    vWorldPos = worldPos.xyz;
    vUv = aUv;
}";

    internal const string fsSceneWalkCharacterOutlineSource = @"
in vec3 vWorldPos;
in vec2 vUv;
uniform vec3 uCameraPos;
uniform vec3 uCameraForward;
uniform vec4 uBaseColorFactor;
uniform int uHasBaseColorMap;
uniform sampler2D uBaseColorMap;
uniform int uAlphaMode;
uniform float uAlphaCutoff;
uniform int uFogMode;
uniform vec4 uFogParams;
uniform vec4 uFogColor;
layout(location = 0) out vec4 outputColor;
vec3 applyFog(vec3 color, vec3 worldPos)
{
    if (uFogMode <= 0)
    {
        return color;
    }
    vec3 rel = worldPos - uCameraPos;
    float dist = uFogColor.w > 0.5 ? length(rel) : max(0.0, dot(rel, uCameraForward));
    float f = 1.0;
    if (uFogMode == 1)
    {
        f = clamp(dist * uFogParams.z + uFogParams.w, 0.0, 1.0);
    }
    else if (uFogMode == 2)
    {
        f = clamp(exp2(-max(0.0, uFogParams.y * dist)), 0.0, 1.0);
    }
    else
    {
        float x = max(0.0, uFogParams.x * dist);
        f = clamp(exp2(-(x * x)), 0.0, 1.0);
    }
    return mix(max(uFogColor.rgb, vec3(0.0)), color, f);
}
void main()
{
    vec4 texSample = vec4(1.0);
    if (uHasBaseColorMap != 0)
    {
        texSample = texture(uBaseColorMap, vUv);
        vec3 texSrgb = max(texSample.rgb, vec3(0.0));
        texSample.rgb = mix(texSrgb / 12.92, pow(max((texSrgb + 0.055) / 1.055, vec3(0.0)), vec3(2.4)), step(vec3(0.04045), texSrgb));
    }

    float alpha = clamp(uBaseColorFactor.a * texSample.a, 0.0, 1.0);
    if (uAlphaMode == 1 && alpha < uAlphaCutoff)
    {
        discard;
    }

    vec3 baseColor = max(uBaseColorFactor.rgb * texSample.rgb, vec3(0.0));
    float luma = dot(baseColor, vec3(0.2126, 0.7152, 0.0722));
    vec3 saturated = max(mix(vec3(luma), baseColor, 1.35), vec3(0.0));
    vec3 inkLinear = max(saturated * vec3(0.095, 0.095, 0.125) + vec3(0.002, 0.0025, 0.0045), vec3(0.0));
    inkLinear = applyFog(inkLinear, vWorldPos);
    vec3 ink = clamp(inkLinear, 0.0, 1.0);
    ink = mix(ink * 12.92, 1.055 * pow(max(ink, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), ink));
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
    float alpha = clamp(radial * uOpacity + soleContact * (uOpacity * 0.62), 0.0, 1.0);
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
uniform vec3 uCameraForward;
uniform vec4 uBaseColorFactor;
uniform vec2 uMetallicRoughness;
uniform int uHasBaseColorMap;
uniform int uHasMetallicRoughnessMap;
uniform int uHasNormalMap;
uniform int uAlphaMode;
uniform float uAlphaCutoff;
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
uniform int uLocalLightTexRowLights;
uniform sampler2D uLocalLights;
uniform int uFogMode;
uniform vec4 uFogParams;
uniform vec4 uFogColor;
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
    float maxLenSq = max(dot(T, T), dot(B, B));
    if (maxLenSq <= 1e-10)
    {
        return N;
    }
    float invMax = inversesqrt(maxLenSq);
    mat3 tbn = mat3(T * invMax, B * invMax, N);
    return normalize(tbn * mapN);
}

float computeLocalLightAtten(float distSq, float dist, float range)
{
    if (range <= 1e-4 || dist >= range)
    {
        return 0.0;
    }
    float ratio = dist / range;
    float r2 = ratio * ratio;
    float win = clamp(1.0 - r2 * r2, 0.0, 1.0);
    return (win * win) / max(distSq, 0.01);
}

vec3 applyFog(vec3 color, vec3 worldPos)
{
    if (uFogMode <= 0)
    {
        return color;
    }
    vec3 rel = worldPos - uCameraPos;
    float dist = uFogColor.w > 0.5 ? length(rel) : max(0.0, dot(rel, uCameraForward));
    float f = 1.0;
    if (uFogMode == 1)
    {
        f = clamp(dist * uFogParams.z + uFogParams.w, 0.0, 1.0);
    }
    else if (uFogMode == 2)
    {
        f = clamp(exp2(-max(0.0, uFogParams.y * dist)), 0.0, 1.0);
    }
    else
    {
        float x = max(0.0, uFogParams.x * dist);
        f = clamp(exp2(-(x * x)), 0.0, 1.0);
    }
    return mix(max(uFogColor.rgb, vec3(0.0)), color, f);
}

vec3 evalCookTorrancePbr(vec3 N, vec3 V, vec3 L, vec3 radiance, vec3 baseColor, float metallic, float roughness, vec3 F0)
{
    float NdotL = max(dot(N, L), 0.0);
    if (NdotL <= 1e-5)
    {
        return vec3(0.0);
    }

    vec3 H = normalize(V + L);
    float NdotV = max(dot(N, V), 1e-3);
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

    vec3 F = F0 + (vec3(1.0) - F0) * pow(max(1.0 - HdotV, 0.0), 5.0);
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

    vec4 texSample = vec4(1.0);
    if (uHasBaseColorMap != 0)
    {
        texSample = texture(uBaseColorMap, vUv);
        vec3 texSrgb = max(texSample.rgb, vec3(0.0));
        texSample.rgb = mix(texSrgb / 12.92, pow(max((texSrgb + 0.055) / 1.055, vec3(0.0)), vec3(2.4)), step(vec3(0.04045), texSrgb));
    }

    float outAlpha = clamp(uBaseColorFactor.a * texSample.a, 0.0, 1.0);
    if (uAlphaMode == 1 && outAlpha < uAlphaCutoff)
    {
        discard;
    }
    if (uAlphaMode == 0)
    {
        outAlpha = 1.0;
    }

    vec3 baseColor = max(uBaseColorFactor.rgb * texSample.rgb, vec3(0.0));
    float metallic = clamp(uMetallicRoughness.x, 0.0, 1.0);
    float roughness = clamp(uMetallicRoughness.y, 0.04, 1.0);
    if (uHasMetallicRoughnessMap != 0)
    {
        vec3 mr = texture(uMetallicRoughnessMap, vUv).rgb;
        roughness = clamp(roughness * mr.g, 0.04, 1.0);
        metallic = clamp(metallic * mr.b, 0.0, 1.0);
    }

    vec3 V = normalize(uCameraPos - vWorldPos);
    vec3 L = normalize(uLightDir);
    vec3 mainLight = max(uLightColor, vec3(0.0));
    vec3 skyAmb = max(uAmbientSky, vec3(0.0));
    vec3 groundAmb = max(uAmbientGround, vec3(0.0));

    if (uShadingMode == 1)
    {
        vec3 pbrN = normalize(mix(rawN, smoothN, 0.14));
        if (uHasNormalMap != 0)
        {
            pbrN = perturbNormal(pbrN, vWorldPos, vUv, 1.0);
        }

        vec3 F0 = mix(vec3(0.04), baseColor, metallic);
        vec3 pbrColor = evalCookTorrancePbr(pbrN, V, L, mainLight, baseColor, metallic, roughness, F0);

        if (uLocalLightTexRowLights > 0)
        {
            for (int li = 0; li < uLocalLightCount; li++)
            {
                int row = li / uLocalLightTexRowLights;
                int col = (li - row * uLocalLightTexRowLights) * 4;
                vec4 posRange = texelFetch(uLocalLights, ivec2(col + 0, row), 0);
                vec4 colorType = texelFetch(uLocalLights, ivec2(col + 1, row), 0);
                vec4 spotDirCos = texelFetch(uLocalLights, ivec2(col + 2, row), 0);
                vec4 spotParams = texelFetch(uLocalLights, ivec2(col + 3, row), 0);
                vec3 toLight = posRange.xyz - vWorldPos;
                float distSq = dot(toLight, toLight);
                float dist = sqrt(max(distSq, 1e-8));
                float atten = computeLocalLightAtten(distSq, dist, posRange.w);
                if (atten > 1e-6)
                {
                    vec3 lDir = toLight / dist;
                    float spot = 1.0;
                    if (colorType.w > 1.5)
                    {
                        float cosTheta = dot(lDir, spotDirCos.xyz);
                        spot = spotParams.x > 0.0
                            ? clamp((cosTheta - spotDirCos.w) * spotParams.x, 0.0, 1.0)
                            : (cosTheta >= spotDirCos.w ? 1.0 : 0.0);
                    }
                    if (spot > 1e-5)
                    {
                        pbrColor += evalCookTorrancePbr(pbrN, V, lDir, max(colorType.rgb, vec3(0.0)) * (atten * spot), baseColor, metallic, roughness, F0);
                    }
                }
            }
        }

        float pbrHemi = pbrN.y * 0.5 + 0.5;
        vec3 envAmb = mix(groundAmb, skyAmb, pbrHemi);
        float pbrNdotV = max(dot(pbrN, V), 0.0);
        vec3 ambF = F0 + (max(vec3(1.0 - roughness), F0) - F0) * pow(max(1.0 - pbrNdotV, 0.0), 5.0);
        vec3 ambKd = (vec3(1.0) - ambF) * (1.0 - metallic);
        pbrColor += ambKd * baseColor * envAmb + ambF * envAmb * (1.0 - roughness * 0.65);

        pbrColor = applyFog(max(pbrColor, vec3(0.0)), vWorldPos);
        pbrColor = pbrColor / (vec3(1.0) + max(pbrColor - vec3(0.85), vec3(0.0)) * 0.55);
        vec3 pbrClamped = clamp(pbrColor, 0.0, 1.0);
        pbrColor = mix(pbrClamped * 12.92, 1.055 * pow(max(pbrClamped, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), pbrClamped));
        outputColor = vec4(pbrColor, outAlpha);
        return;
    }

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
    float baseLuma = dot(baseColor, vec3(0.2126, 0.7152, 0.0722));

    vec3 shadeN = N;
    float celLit;
    float celMid;
    float celBright;
    float terminatorBand;

    if (uMaterialRegion == 1)
    {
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
        float eyeShade = mix(0.80, 1.03, smoothstep(0.18, 0.65, halfLambert));
        float eyeCatchlight = smoothstep(0.91, 0.97, NdotH) * smoothstep(0.03, 0.14, baseLuma) * 0.36;
        color = baseColor * max(mainLight, skyAmb) * eyeShade + vec3(1.0, 0.99, 0.98) * eyeCatchlight;
    }
    else
    {
        vec3 warmTerminatorShift = baseColor * vec3(1.12, 0.56, 0.38) * terminatorBand * ((uMaterialRegion == 1 ? 0.11 : 0.14) * (1.0 - metallic));
        float shadowSat = (uMaterialRegion == 3) ? 1.32 : (uMaterialRegion == 1 ? 1.18 : 1.24);
        vec3 shadowAlbedo = max(mix(vec3(baseLuma), baseColor, shadowSat), vec3(0.0));
        vec3 deepShadowColor;
        vec3 midShadowColor;
        if (uMaterialRegion == 1)
        {
            deepShadowColor = shadowAlbedo * mix(groundAmb, skyAmb, 0.45);
            midShadowColor = shadowAlbedo * mix(groundAmb, skyAmb, 0.78);
        }
        else
        {
            deepShadowColor = shadowAlbedo * mix(groundAmb, skyAmb, 0.35);
            midShadowColor = shadowAlbedo * mix(groundAmb, skyAmb, 0.72);
        }
        vec3 shadowColor = mix(deepShadowColor, midShadowColor, celMid);
        vec3 litColor = baseColor * (mainLight * (0.95 + 0.07 * celBright) + skyAmb * 0.18);
        float darkMask = 1.0 - smoothstep(0.02, 0.18, baseLuma);
        vec3 darkFoldLift = baseColor * darkMask * (0.08 * celLit + 0.04 * celMid);
        color = mix(shadowColor, litColor, celLit) + warmTerminatorShift + darkFoldLift;

        if (uMaterialRegion == 3)
        {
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
            color += hairHighlightTint * mainLight * hairSheen;
        }
        else if (uMaterialRegion != 1)
        {
            float specPow = mix(64.0, 18.0, roughness);
            float specVal = pow(NdotH, specPow);
            float specCore = smoothstep(0.52, 0.64, specVal);
            float specBand = specCore * (1.0 - roughness * 0.80) * (0.14 + metallic * 0.38) * celLit;
            vec3 specTint = mix(vec3(1.0, 0.99, 0.97), baseColor + vec3(0.18), metallic * 0.60);
            color += specTint * mainLight * specBand;
        }

        float fresnel = pow(max(1.0 - NdotV, 0.0), 3.6);
        float rimStrength = (uMaterialRegion == 1) ? 0.12 : 0.22;
        float rim = smoothstep(0.54, 0.82, fresnel) * (0.20 + 0.80 * celLit) * (0.60 + 0.40 * hemiUp);
        color += mix(skyAmb, mainLight, 0.50) * rim * rimStrength;
    }

    if (uLocalLightTexRowLights > 0)
    {
        for (int li = 0; li < uLocalLightCount; li++)
        {
            int row = li / uLocalLightTexRowLights;
            int col = (li - row * uLocalLightTexRowLights) * 4;
            vec4 posRange = texelFetch(uLocalLights, ivec2(col + 0, row), 0);
            vec4 colorType = texelFetch(uLocalLights, ivec2(col + 1, row), 0);
            vec4 spotDirCos = texelFetch(uLocalLights, ivec2(col + 2, row), 0);
            vec4 spotParams = texelFetch(uLocalLights, ivec2(col + 3, row), 0);
            vec3 toLight = posRange.xyz - vWorldPos;
            float distSq = dot(toLight, toLight);
            float dist = sqrt(max(distSq, 1e-8));
            float atten = computeLocalLightAtten(distSq, dist, posRange.w);
            if (atten > 1e-6)
            {
                vec3 lDir = toLight / dist;
                float spot = 1.0;
                if (colorType.w > 1.5)
                {
                    float cosTheta = dot(lDir, spotDirCos.xyz);
                    spot = spotParams.x > 0.0
                        ? clamp((cosTheta - spotDirCos.w) * spotParams.x, 0.0, 1.0)
                        : (cosTheta >= spotDirCos.w ? 1.0 : 0.0);
                }
                if (spot > 1e-5)
                {
                    float lHl = dot(shadeN, lDir) * 0.5 + 0.5;
                    float localCel = (uMaterialRegion == 2)
                        ? mix(0.68, 1.0, smoothstep(0.20, 0.60, lHl))
                        : (uMaterialRegion == 1
                            ? smoothstep(0.32, 0.56, lHl)
                            : smoothstep(0.42, 0.56, lHl));
                    color += baseColor * max(colorType.rgb, vec3(0.0)) * (atten * spot * localCel);
                }
            }
        }
    }

    color = applyFog(max(color, vec3(0.0)), vWorldPos);
    color = color / (vec3(1.0) + max(color - vec3(0.88), vec3(0.0)) * 0.45);
    vec3 colorClamped = clamp(color, 0.0, 1.0);
    color = mix(colorClamped * 12.92, 1.055 * pow(max(colorClamped, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), colorClamped));
    outputColor = vec4(color, outAlpha);
}";
}
