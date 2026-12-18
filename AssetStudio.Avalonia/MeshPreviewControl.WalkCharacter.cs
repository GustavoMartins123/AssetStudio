#nullable enable
using System;
using System.Numerics;
using AssetStudio.Avalonia.Services;
using OpenTK.Graphics.OpenGL;
using SkiaSharp;

namespace AssetStudio.Avalonia
{
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public partial class MeshPreviewControl
    {
        private const string vsSceneWalkCharacterSource = @"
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
out vec2 vUv;
void main()
{
    ivec4 j = clamp(ivec4(aJoints + 0.5), ivec4(0), ivec4(127));
    mat4 skinMat =
        uBones[j.x] * aWeights.x +
        uBones[j.y] * aWeights.y +
        uBones[j.z] * aWeights.z +
        uBones[j.w] * aWeights.w;
    mat3 skinRot = mat3(skinMat);
    vec4 skinnedPos = skinMat * vec4(aPos, 1.0);
    vec3 skinnedNrm = skinRot * aNormal;
    vec3 skinnedSmoothNrm = skinRot * aSmoothNormal;
    vec4 worldPos = modelMatrix * skinnedPos;
    gl_Position = projMatrix * viewMatrix * worldPos;
    vWorldPos = worldPos.xyz;
    vWorldNormal = mat3(modelMatrix) * skinnedNrm;
    vWorldSmoothNormal = mat3(modelMatrix) * skinnedSmoothNrm;
    vUv = aUv;
}";

        internal const float WalkCharacterOutlineBaseWidth = 0.0033f;
        internal const float WalkDepthOcclusionCorridorRebuildThresholdMeters = 6.0f;

        private const string vsSceneWalkCharacterOutlineSource = @"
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
out vec2 vUv;
void main()
{
    ivec4 j = clamp(ivec4(aJoints + 0.5), ivec4(0), ivec4(127));
    mat4 skinMat =
        uBones[j.x] * aWeights.x +
        uBones[j.y] * aWeights.y +
        uBones[j.z] * aWeights.z +
        uBones[j.w] * aWeights.w;
    vec4 skinnedPos = skinMat * vec4(aPos, 1.0);
    vec3 skinnedSmoothNrm = mat3(skinMat) * aSmoothNormal;
    vec4 worldPos = modelMatrix * skinnedPos;
    vec3 worldN = mat3(modelMatrix) * skinnedSmoothNrm;
    float nLen = length(worldN);
    worldN = nLen > 1e-5 ? (worldN / nLen) : vec3(0.0, 1.0, 0.0);
    float camDist = length(uCameraPos - worldPos.xyz);
    float adaptiveWidth = uOutlineWidth * clamp(camDist * 0.26, 0.55, 1.85);
    worldPos.xyz += worldN * adaptiveWidth;
    gl_Position = projMatrix * viewMatrix * worldPos;
    vUv = aUv;
}";

        private const string fsSceneWalkCharacterOutlineSource = @"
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
        vec3 texSrgb = texture(uBaseColorMap, vUv).rgb;
        baseColor *= pow(max(texSrgb, vec3(0.0)), vec3(2.2));
    }

    // Material-tinted dark ink contour: preserve hue with rich saturation and crisp ink depth.
    float luma = dot(baseColor, vec3(0.2126, 0.7152, 0.0722));
    vec3 saturated = max(mix(vec3(luma), baseColor, 1.35), vec3(0.0));
    vec3 inkLinear = saturated * vec3(0.095, 0.095, 0.125) + vec3(0.002, 0.0025, 0.0045);
    inkLinear = clamp(inkLinear, vec3(0.0025, 0.0030, 0.0055), vec3(0.075, 0.070, 0.095));

    vec3 ink = pow(clamp(inkLinear, 0.0, 1.0), vec3(1.0 / 2.2));
    outputColor = vec4(ink, 1.0);
}";

        private const string vsSceneWalkDepthOnlySource = @"
layout(location = 0) in vec3 aPos;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
void main()
{
    gl_Position = projMatrix * viewMatrix * vec4(aPos, 1.0);
}";

        private const string vsSceneWalkGlMeshDepthOnlySource = @"
layout(location = 0) in vec3 aPos;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
void main()
{
    gl_Position = projMatrix * viewMatrix * modelMatrix * vec4(aPos, 1.0);
}";

        private const string fsSceneWalkDepthOnlySource = @"
void main()
{
}";

        private const string vsSceneWalkDepthBlitSource = @"
out vec2 vUv;
void main()
{
    vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    vUv = p;
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
}";

        private const string fsSceneWalkDepthBlitSource = @"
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

        private const string vsSceneWalkShadowSource = @"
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

        private const string fsSceneWalkShadowSource = @"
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

        private const string fsSceneWalkCharacterSource = @"
in vec3 vWorldPos;
in vec3 vWorldNormal;
in vec3 vWorldSmoothNormal;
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
layout(location = 0) out vec4 outputColor;

vec3 perturbNormal(vec3 N, vec3 pos, vec2 uv)
{
    vec3 mapN = texture(uNormalMap, uv).xyz * 2.0 - 1.0;
    mapN.xy *= 0.45;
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

void main()
{
    vec3 rawN = length(vWorldNormal) > 1e-5 ? normalize(vWorldNormal) : vec3(0.0, 1.0, 0.0);
    vec3 smoothN = length(vWorldSmoothNormal) > 1e-5 ? normalize(vWorldSmoothNormal) : rawN;
    if (!gl_FrontFacing)
    {
        rawN = -rawN;
        smoothN = -smoothN;
    }

    // Soften hard low-poly facet creases by blending welded smooth normal into stylized cel lighting.
    vec3 N = normalize(mix(rawN, smoothN, 0.38));
    if (uHasNormalMap != 0)
    {
        N = perturbNormal(N, vWorldPos, vUv);
    }

    vec3 baseColor = uBaseColorFactor.rgb;
    if (uHasBaseColorMap != 0)
    {
        vec3 texSrgb = texture(uBaseColorMap, vUv).rgb;
        baseColor *= pow(max(texSrgb, vec3(0.0)), vec3(2.2));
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
    vec3 H = normalize(V + L);

    float halfLambert = dot(N, L) * 0.5 + 0.5;
    float hemiUp = N.y * 0.5 + 0.5;
    float NdotV = max(dot(N, V), 0.0);
    float NdotH = max(dot(N, H), 0.0);

    // Stylized 3-stop cel lighting ramp (deep shadow -> midtone -> lit + crisp top highlight plateau)
    float celLit = smoothstep(0.48, 0.55, halfLambert);
    float celMid = smoothstep(0.24, 0.35, halfLambert);
    float celBright = smoothstep(0.78, 0.90, halfLambert);

    // Subtle warm shadow-terminator accent right along the lit-to-shadow boundary without blowing out skin
    float terminatorBand = smoothstep(0.39, 0.50, halfLambert) * (1.0 - smoothstep(0.50, 0.61, halfLambert));
    float baseLuma = dot(baseColor, vec3(0.2126, 0.7152, 0.0722));
    vec3 warmTerminatorShift = baseColor * vec3(1.12, 0.56, 0.38) * terminatorBand * (0.14 * (1.0 - metallic));

    // Keep light intensity anchored near 1.0 so authored skin, dark cloth, and hair retain full contrast and chroma
    vec3 normalizedLight = clamp(uLightColor, vec3(0.76), vec3(1.12));
    vec3 lightTint = mix(vec3(1.0), normalizedLight, 0.45);
    vec3 skyTint = mix(vec3(0.55, 0.62, 0.78), clamp(uAmbientSky, vec3(0.25), vec3(0.95)), 0.40);
    vec3 groundTint = mix(vec3(0.30, 0.28, 0.35), clamp(uAmbientGround, vec3(0.15), vec3(0.60)), 0.40);

    // Rich saturated cel shadow bands (zero additive grey veil on blacks or dark hair)
    vec3 shadowAlbedo = max(mix(vec3(baseLuma), baseColor, 1.24), vec3(0.0));
    vec3 deepShadowColor = shadowAlbedo * mix(vec3(0.30, 0.32, 0.42), groundTint * 0.62, 0.28);
    vec3 midShadowColor = shadowAlbedo * mix(vec3(0.48, 0.50, 0.62), skyTint * 0.74, 0.28);
    vec3 shadowColor = mix(deepShadowColor, midShadowColor, celMid);
    vec3 litColor = baseColor * lightTint * (0.95 + 0.07 * celBright);

    // Strictly multiplicative fold sheen on dark fabrics (preserves deep black levels with zero washout)
    float darkMask = 1.0 - smoothstep(0.02, 0.18, baseLuma);
    vec3 darkFoldLift = baseColor * darkMask * (0.08 * celLit + 0.04 * celMid);
    vec3 color = mix(shadowColor, litColor, celLit) + warmTerminatorShift + darkFoldLift;

    // Tight crisp stylized specular band (keeps matte cloth deep while catching hair and metal highlights)
    float specPow = mix(64.0, 18.0, roughness);
    float specVal = pow(NdotH, specPow);
    float specCore = smoothstep(0.52, 0.64, specVal);
    float specBand = specCore * (1.0 - roughness * 0.80) * (0.14 + metallic * 0.38) * celLit;
    vec3 specTint = mix(vec3(1.0, 0.99, 0.97), baseColor + vec3(0.18), metallic * 0.60);
    color += specTint * lightTint * specBand;

    // Edge-only Fresnel rim highlight separating silhouette cleanly without greying out front faces
    float fresnel = pow(1.0 - NdotV, 3.6);
    float rim = smoothstep(0.54, 0.82, fresnel) * (0.20 + 0.80 * celLit) * (0.60 + 0.40 * hemiUp);
    color += mix(skyTint, lightTint, 0.50) * rim * 0.22;

    // Saturation-preserving highlight rolloff + sRGB encode (avoids ACES chalky skin blowout)
    color = color / (vec3(1.0) + max(color - vec3(0.88), vec3(0.0)) * 0.45);
    color = pow(clamp(color, 0.0, 1.0), vec3(1.0 / 2.2));
    outputColor = vec4(color, 1.0);
}";

        internal static string WalkCharacterOutlineVertexShaderSource => vsSceneWalkCharacterOutlineSource;
        internal static string WalkCharacterOutlineFragmentShaderSource => fsSceneWalkCharacterOutlineSource;
        internal static string WalkCharacterSurfaceFragmentShaderSource => fsSceneWalkCharacterSource;

        private int pgmSceneWalkCharacterID;
        private bool sceneWalkCharacterCompileAttempted;
        private int uniformWalkCharBones = -1;
        private int uniformWalkCharModel = -1;
        private int uniformWalkCharView = -1;
        private int uniformWalkCharProj = -1;
        private int uniformWalkCharCamPos = -1;
        private int uniformWalkCharBaseColorFactor = -1;
        private int uniformWalkCharMetallicRoughness = -1;
        private int uniformWalkCharHasBaseColorMap = -1;
        private int uniformWalkCharHasMrMap = -1;
        private int uniformWalkCharHasNormalMap = -1;
        private int uniformWalkCharBaseColorMap = -1;
        private int uniformWalkCharMrMap = -1;
        private int uniformWalkCharNormalMap = -1;
        private int uniformWalkCharLightDir = -1;
        private int uniformWalkCharLightColor = -1;
        private int uniformWalkCharAmbientSky = -1;
        private int uniformWalkCharAmbientGround = -1;

        private int pgmSceneWalkCharacterOutlineID;
        private bool sceneWalkCharacterOutlineCompileAttempted;
        private int uniformWalkOutlineBones = -1;
        private int uniformWalkOutlineModel = -1;
        private int uniformWalkOutlineView = -1;
        private int uniformWalkOutlineProj = -1;
        private int uniformWalkOutlineCamPos = -1;
        private int uniformWalkOutlineWidth = -1;
        private int uniformWalkOutlineBaseColorFactor = -1;
        private int uniformWalkOutlineHasBaseColorMap = -1;
        private int uniformWalkOutlineBaseColorMap = -1;

        private Scene3DWalkCharacterAsset? sceneWalkCharacterAsset;
        private Scene3DWalkCharacterAnimator? sceneWalkCharacterAnimator;
        private bool sceneWalkCharacterLoadAttempted;
        private Scene3DWalkAvatarMode sceneWalkCharacterLoadedMode = Scene3DWalkAvatarMode.Character;
        private string? sceneWalkCharacterLoadedCustomPath;
        private bool pendingReleaseWalkCharacterGlOnly;
        private int sceneWalkCharacterVao;
        private int sceneWalkCharacterVbo;
        private int sceneWalkCharacterEbo;
        private int[]? sceneWalkCharacterGlTextures;
        private bool sceneWalkCharacterUploadedToGpu;

        // Depth-occlusion pre-pass GL state (0 bytes VRAM when Walk Mode is OFF)
        private int pgmSceneWalkDepthOnlyID;
        private bool sceneWalkDepthOnlyCompileAttempted;
        private int uniformWalkDepthView = -1;
        private int uniformWalkDepthProj = -1;
        private int pgmSceneWalkGlMeshDepthOnlyID;
        private bool sceneWalkGlMeshDepthOnlyCompileAttempted;
        private int uniformWalkGlMeshDepthModel = -1;
        private int uniformWalkGlMeshDepthView = -1;
        private int uniformWalkGlMeshDepthProj = -1;
        private int pgmSceneWalkDepthBlitID;
        private bool sceneWalkDepthBlitCompileAttempted;
        private int uniformWalkDepthBlitTex = -1;
        private int sceneWalkDepthBlitVao;
        private int sceneWalkShaderDepthTexture;
        private int sceneWalkShaderDepthWidth;
        private int sceneWalkShaderDepthHeight;
        private Scene3DShaderFrame? sceneWalkUploadedDepthFrame;
        private int sceneWalkDepthVao;
        private int sceneWalkDepthVbo;
        private int sceneWalkDepthVertexCount;
        private Scene3DColliderIndex? sceneWalkDepthUploadedIndex;
        private int sceneWalkDepthUploadedBubbleVersion = -1;
        private int sceneWalkDepthUploadedFilterHash;
        private System.Numerics.Vector3 sceneWalkDepthUploadedCenter;
        private System.Numerics.Vector3 sceneWalkDepthUploadedCorridorCenter;
        private float sceneWalkDepthUploadedCorridorRadius;

        // Contact shadow GL state (0 bytes VRAM when Walk Mode is OFF)
        private int pgmSceneWalkShadowID;
        private bool sceneWalkShadowCompileAttempted;
        private int uniformWalkShadowModel = -1;
        private int uniformWalkShadowView = -1;
        private int uniformWalkShadowProj = -1;
        private int uniformWalkShadowOpacity = -1;
        private int uniformWalkShadowLeftFoot = -1;
        private int uniformWalkShadowRightFoot = -1;
        private int uniformWalkShadowFootStrengths = -1;
        private int sceneWalkShadowVao;
        private int sceneWalkShadowVbo;

        internal bool HasActiveAnimatedWalkCharacter =>
            sceneWalkCharacterAnimator != null
            && sceneWalkCharacterAsset != null
            && !sceneWalkCharacterAsset.IsDisposed;

        private bool ShouldUseRiggedWalkCharacter()
        {
            if (sceneWalkController.AvatarVisual is not ProceduralCapsuleAvatarDescriptor)
            {
                return false;
            }

            var mode = activeSceneViewModel?.WalkAvatarMode ?? Scene3DWalkAvatarMode.Character;
            if (mode == Scene3DWalkAvatarMode.Capsule)
            {
                return false;
            }
            if (mode == Scene3DWalkAvatarMode.CustomGlb
                && string.IsNullOrWhiteSpace(activeSceneViewModel?.CustomWalkAvatarPath))
            {
                return false;
            }
            return true;
        }

        private void SyncWalkAvatarModeFromViewModel(AssetStudio.Avalonia.ViewModels.Scene3DPreviewViewModel vm)
        {
            var desiredMode = vm.WalkAvatarMode;
            string? desiredPath = desiredMode == Scene3DWalkAvatarMode.CustomGlb ? vm.CustomWalkAvatarPath : null;

            if (desiredMode == Scene3DWalkAvatarMode.Capsule)
            {
                if (sceneWalkCharacterAsset != null || sceneWalkCharacterLoadAttempted || sceneWalkCharacterVao != 0 || sceneWalkCharacterGlTextures != null)
                {
                    ReleaseSceneWalkCharacterCpuResources();
                    pendingReleaseWalkCharacterGlOnly = true;
                }
                sceneWalkCharacterLoadedMode = Scene3DWalkAvatarMode.Capsule;
                sceneWalkCharacterLoadedCustomPath = null;
                return;
            }

            bool sourceChanged = sceneWalkCharacterLoadedMode != desiredMode
                || !string.Equals(sceneWalkCharacterLoadedCustomPath, desiredPath, StringComparison.OrdinalIgnoreCase);
            if (sourceChanged)
            {
                ReleaseSceneWalkCharacterCpuResources();
                pendingReleaseWalkCharacterGlOnly = true;
                sceneWalkCharacterLoadedMode = desiredMode;
                sceneWalkCharacterLoadedCustomPath = desiredPath;
            }
            else if (desiredMode == Scene3DWalkAvatarMode.CustomGlb && sceneWalkCharacterAsset != null && !sceneWalkCharacterAsset.IsDisposed)
            {
                sceneWalkCharacterAsset.NormalizeToHeight(sceneWalkController.Config.SafeHeight());
            }
        }

        private void EnsureWalkCharacterCpuLoadedIfNeeded()
        {
            if (sceneWalkCharacterAsset != null || sceneWalkCharacterLoadAttempted || !ShouldUseRiggedWalkCharacter())
            {
                return;
            }

            sceneWalkCharacterLoadAttempted = true;
            var vm = activeSceneViewModel;
            var mode = vm?.WalkAvatarMode ?? Scene3DWalkAvatarMode.Character;
            string? customPath = mode == Scene3DWalkAvatarMode.CustomGlb ? vm?.CustomWalkAvatarPath : null;
            sceneWalkCharacterLoadedMode = mode;
            sceneWalkCharacterLoadedCustomPath = customPath;

            try
            {
                string? glbPath = mode == Scene3DWalkAvatarMode.CustomGlb
                    ? customPath
                    : Scene3DWalkCharacterAsset.TryResolveDefaultAssetPath();
                if (string.IsNullOrWhiteSpace(glbPath))
                {
                    return;
                }

                float? targetHeight = mode == Scene3DWalkAvatarMode.CustomGlb
                    ? sceneWalkController.Config.SafeHeight()
                    : null;
                var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(glbPath, targetHeight);
                var animator = new Scene3DWalkCharacterAnimator(asset);
                sceneWalkCharacterAsset = asset;
                sceneWalkCharacterAnimator = animator;
                sceneWalkCharacterUploadedToGpu = false;
            }
            catch (Exception ex)
            {
                AssetStudio.Logger.Warning($"Walk Mode character asset unavailable, falling back to procedural capsule: {ex.Message}");
                ReleaseSceneWalkCharacterCpuResources();
                sceneWalkCharacterLoadAttempted = true;
                if (mode == Scene3DWalkAvatarMode.CustomGlb)
                {
                    vm?.ReportCustomWalkAvatarLoadFailed(ex.Message);
                }
            }
        }

        private void UpdateWalkCharacterAnimationAndFootIk(float dt)
        {
            if (!IsWalkModeActive || !sceneWalkController.IsThirdPerson || !ShouldUseRiggedWalkCharacter())
            {
                return;
            }

            EnsureWalkCharacterCpuLoadedIfNeeded();
            if (sceneWalkCharacterAnimator == null)
            {
                return;
            }

            var motion = sceneWalkController.CreateMotionInput();
            var filter = GetActiveWalkColliderFilter();
            sceneWalkCharacterAnimator.Update(dt, in motion, sceneColliderIndex, filter);
        }

        private void EnsureSceneWalkCharacterShaderReady()
        {
            if (pgmSceneWalkCharacterID != 0 || sceneWalkCharacterCompileAttempted)
            {
                return;
            }

            sceneWalkCharacterCompileAttempted = true;
            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision highp float;" : "";
                pgmSceneWalkCharacterID = CreateShaderProgram(
                    glslVersion,
                    precision,
                    vsSceneWalkCharacterSource,
                    fsSceneWalkCharacterSource,
                    nameof(pgmSceneWalkCharacterID));

                uniformWalkCharBones = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uBones");
                uniformWalkCharModel = GL.GetUniformLocation(pgmSceneWalkCharacterID, "modelMatrix");
                uniformWalkCharView = GL.GetUniformLocation(pgmSceneWalkCharacterID, "viewMatrix");
                uniformWalkCharProj = GL.GetUniformLocation(pgmSceneWalkCharacterID, "projMatrix");
                uniformWalkCharCamPos = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uCameraPos");
                uniformWalkCharBaseColorFactor = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uBaseColorFactor");
                uniformWalkCharMetallicRoughness = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uMetallicRoughness");
                uniformWalkCharHasBaseColorMap = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uHasBaseColorMap");
                uniformWalkCharHasMrMap = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uHasMetallicRoughnessMap");
                uniformWalkCharHasNormalMap = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uHasNormalMap");
                uniformWalkCharBaseColorMap = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uBaseColorMap");
                uniformWalkCharMrMap = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uMetallicRoughnessMap");
                uniformWalkCharNormalMap = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uNormalMap");
                uniformWalkCharLightDir = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uLightDir");
                uniformWalkCharLightColor = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uLightColor");
                uniformWalkCharAmbientSky = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uAmbientSky");
                uniformWalkCharAmbientGround = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uAmbientGround");
            }
            catch (Exception ex)
            {
                AssetStudio.Logger.Warning($"Walk Mode character shader compile failed, falling back to procedural capsule: {ex.Message}");
                pgmSceneWalkCharacterID = 0;
            }

            if (pgmSceneWalkCharacterOutlineID == 0 && !sceneWalkCharacterOutlineCompileAttempted)
            {
                sceneWalkCharacterOutlineCompileAttempted = true;
                try
                {
                    string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                    string precision = isGles ? "precision highp float;" : "";
                    pgmSceneWalkCharacterOutlineID = CreateShaderProgram(
                        glslVersion,
                        precision,
                        vsSceneWalkCharacterOutlineSource,
                        fsSceneWalkCharacterOutlineSource,
                        nameof(pgmSceneWalkCharacterOutlineID));
                    uniformWalkOutlineBones = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "uBones");
                    uniformWalkOutlineModel = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "modelMatrix");
                    uniformWalkOutlineView = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "viewMatrix");
                    uniformWalkOutlineProj = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "projMatrix");
                    uniformWalkOutlineCamPos = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "uCameraPos");
                    uniformWalkOutlineWidth = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "uOutlineWidth");
                    uniformWalkOutlineBaseColorFactor = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "uBaseColorFactor");
                    uniformWalkOutlineHasBaseColorMap = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "uHasBaseColorMap");
                    uniformWalkOutlineBaseColorMap = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "uBaseColorMap");
                }
                catch
                {
                    pgmSceneWalkCharacterOutlineID = 0;
                }
            }
        }

        private bool EnsureSceneWalkCharacterGpuUploaded()
        {
            if (sceneWalkCharacterUploadedToGpu && sceneWalkCharacterVao != 0 && sceneWalkCharacterAsset != null && !sceneWalkCharacterAsset.IsDisposed)
            {
                return true;
            }

            EnsureWalkCharacterCpuLoadedIfNeeded();
            var asset = sceneWalkCharacterAsset;
            if (asset == null || asset.IsDisposed || !asset.HasCpuGeometry)
            {
                return false;
            }

            if (sceneWalkCharacterVao == 0)
            {
                sceneWalkCharacterVao = GL.GenVertexArray();
                sceneWalkCharacterVbo = GL.GenBuffer();
                sceneWalkCharacterEbo = GL.GenBuffer();
            }

            GL.BindVertexArray(sceneWalkCharacterVao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneWalkCharacterVbo);
            var verts = asset.InterleavedVertices;
            unsafe
            {
                fixed (float* vPtr = verts)
                {
                    GL.BufferData(
                        BufferTarget.ArrayBuffer,
                        (IntPtr)(verts.Length * sizeof(float)),
                        (IntPtr)vPtr,
                        BufferUsageHint.StaticDraw);
                }
            }

            int strideBytes = Scene3DWalkCharacterAsset.VertexFloatStride * sizeof(float);
            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, strideBytes, 0);
            GL.EnableVertexAttribArray(1);
            GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, strideBytes, 3 * sizeof(float));
            GL.EnableVertexAttribArray(2);
            GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, strideBytes, 6 * sizeof(float));
            GL.EnableVertexAttribArray(3);
            GL.VertexAttribPointer(3, 4, VertexAttribPointerType.Float, false, strideBytes, 8 * sizeof(float));
            GL.EnableVertexAttribArray(4);
            GL.VertexAttribPointer(4, 4, VertexAttribPointerType.Float, false, strideBytes, 12 * sizeof(float));
            GL.EnableVertexAttribArray(5);
            GL.VertexAttribPointer(5, 3, VertexAttribPointerType.Float, false, strideBytes, 16 * sizeof(float));

            GL.BindBuffer(BufferTarget.ElementArrayBuffer, sceneWalkCharacterEbo);
            var indices = asset.Indices;
            unsafe
            {
                fixed (uint* iPtr = indices)
                {
                    GL.BufferData(
                        BufferTarget.ElementArrayBuffer,
                        (IntPtr)(indices.Length * sizeof(uint)),
                        (IntPtr)iPtr,
                        BufferUsageHint.StaticDraw);
                }
            }

            GL.BindVertexArray(0);

            // Upload all PBR textures lazily and release CPU image bytes immediately after upload
            DeleteSceneWalkCharacterGlTextures();
            int imgCount = asset.Images.Count;
            var glTex = new int[imgCount];
            for (int i = 0; i < imgCount; i++)
            {
                var img = asset.Images[i];
                if (img.EncodedBytes.Length == 0)
                {
                    continue;
                }

                try
                {
                    using var decoded = SKBitmap.Decode(img.EncodedBytes);
                    if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
                    {
                        continue;
                    }

                    using var rgbaBmp = decoded.ColorType == SKColorType.Rgba8888
                        ? null
                        : decoded.Copy(SKColorType.Rgba8888);
                    var src = rgbaBmp ?? decoded;
                    IntPtr pixels = src.GetPixels();
                    if (pixels == IntPtr.Zero)
                    {
                        continue;
                    }

                    int texId = GL.GenTexture();
                    GL.BindTexture(TextureTarget.Texture2D, texId);
                    GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
                    GL.TexImage2D(
                        TextureTarget.Texture2D,
                        0,
                        PixelInternalFormat.Rgba8,
                        src.Width,
                        src.Height,
                        0,
                        PixelFormat.Rgba,
                        PixelType.UnsignedByte,
                        pixels);
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
                    glTex[i] = texId;
                }
                catch
                {
                    // Skip broken texture gracefully and let material baseColorFactor shade the batch.
                }
            }

            GL.BindTexture(TextureTarget.Texture2D, 0);
            sceneWalkCharacterGlTextures = glTex;

            // Memory-less: free CPU vertex, index, and PNG/JPEG arrays right after GPU upload!
            asset.ReleaseCpuGeometryAndImageData();
            sceneWalkCharacterUploadedToGpu = true;
            return true;
        }

        private bool TryRenderScene3DWalkCharacter(
            ref Matrix4 glView,
            ref Matrix4 glProj,
            System.Numerics.Vector3 cameraPos)
        {
            if (!ShouldUseRiggedWalkCharacter())
            {
                return false;
            }

            EnsureSceneWalkCharacterShaderReady();
            if (pgmSceneWalkCharacterID == 0 || !EnsureSceneWalkCharacterGpuUploaded())
            {
                return false;
            }

            var asset = sceneWalkCharacterAsset;
            var animator = sceneWalkCharacterAnimator;
            if (asset == null || animator == null || asset.IsDisposed || sceneWalkCharacterVao == 0)
            {
                return false;
            }

            var glModel = ToOpenTkMatrix(asset.LocalNormalizationMatrix * sceneWalkController.ComputeAvatarWorldMatrix());
            var skinFloats = animator.GlSkinMatrixFloats;
            int uploadJoints = Math.Min(animator.JointCount, Scene3DWalkCharacterAsset.MaxGpuUniformJoints);
            var batches = asset.DrawBatches;

            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.DepthMask(true);
            GL.Disable(EnableCap.Blend);
            GL.BindVertexArray(sceneWalkCharacterVao);

            var materials = asset.Materials;
            var textures = sceneWalkCharacterGlTextures;

            // Pass 1: seamless material-tinted inverted-hull Toon outline extruded along welded smooth normals
            if (pgmSceneWalkCharacterOutlineID != 0 && batches.Length > 0)
            {
                GL.UseProgram(pgmSceneWalkCharacterOutlineID);
                if (uniformWalkOutlineModel >= 0) GL.UniformMatrix4(uniformWalkOutlineModel, false, ref glModel);
                if (uniformWalkOutlineView >= 0) GL.UniformMatrix4(uniformWalkOutlineView, false, ref glView);
                if (uniformWalkOutlineProj >= 0) GL.UniformMatrix4(uniformWalkOutlineProj, false, ref glProj);
                if (uniformWalkOutlineCamPos >= 0) GL.Uniform3(uniformWalkOutlineCamPos, cameraPos.X, cameraPos.Y, cameraPos.Z);
                if (uniformWalkOutlineWidth >= 0) GL.Uniform1(uniformWalkOutlineWidth, WalkCharacterOutlineBaseWidth);
                if (uniformWalkOutlineBaseColorMap >= 0) GL.Uniform1(uniformWalkOutlineBaseColorMap, 0);
                if (uniformWalkOutlineBones >= 0 && uploadJoints > 0 && skinFloats.Length >= uploadJoints * 16)
                {
                    unsafe
                    {
                        fixed (float* bonePtr = skinFloats)
                        {
                            GL.UniformMatrix4(uniformWalkOutlineBones, uploadJoints, false, bonePtr);
                        }
                    }
                }

                GL.Enable(EnableCap.CullFace);
                GL.CullFace(CullFaceMode.Front);
                GL.FrontFace(FrontFaceDirection.Ccw);
                GL.ActiveTexture(TextureUnit.Texture0);
                int lastOutlineMatIndex = -1;
                for (int b = 0; b < batches.Length; b++)
                {
                    ref readonly var batch = ref batches[b];
                    if (batch.IndexCount <= 0) continue;

                    if (batch.MaterialIndex != lastOutlineMatIndex)
                    {
                        lastOutlineMatIndex = batch.MaterialIndex;
                        ref readonly var mat = ref materials[batch.MaterialIndex];
                        if (uniformWalkOutlineBaseColorFactor >= 0)
                        {
                            GL.Uniform4(
                                uniformWalkOutlineBaseColorFactor,
                                mat.BaseColorFactor.X,
                                mat.BaseColorFactor.Y,
                                mat.BaseColorFactor.Z,
                                mat.BaseColorFactor.W);
                        }

                        int bcTex = (textures != null && (uint)mat.BaseColorImageIndex < (uint)textures.Length)
                            ? textures[mat.BaseColorImageIndex]
                            : 0;
                        if (uniformWalkOutlineHasBaseColorMap >= 0)
                        {
                            GL.Uniform1(uniformWalkOutlineHasBaseColorMap, bcTex != 0 ? 1 : 0);
                        }
                        GL.BindTexture(TextureTarget.Texture2D, bcTex);
                    }

                    GL.DrawElements(
                        PrimitiveType.Triangles,
                        batch.IndexCount,
                        DrawElementsType.UnsignedInt,
                        (IntPtr)(batch.IndexOffset * sizeof(uint)));
                }
                GL.BindTexture(TextureTarget.Texture2D, 0);
                GL.CullFace(CullFaceMode.Back);
                GL.Disable(EnableCap.CullFace);
            }

            // Pass 2: stylized Cel-Toon shaded character surface
            GL.UseProgram(pgmSceneWalkCharacterID);
            if (uniformWalkCharModel >= 0) GL.UniformMatrix4(uniformWalkCharModel, false, ref glModel);
            if (uniformWalkCharView >= 0) GL.UniformMatrix4(uniformWalkCharView, false, ref glView);
            if (uniformWalkCharProj >= 0) GL.UniformMatrix4(uniformWalkCharProj, false, ref glProj);
            if (uniformWalkCharCamPos >= 0) GL.Uniform3(uniformWalkCharCamPos, cameraPos.X, cameraPos.Y, cameraPos.Z);

            // Upload active GPU skinning palette (zero heap allocations)
            if (uniformWalkCharBones >= 0 && uploadJoints > 0 && skinFloats.Length >= uploadJoints * 16)
            {
                unsafe
                {
                    fixed (float* bonePtr = skinFloats)
                    {
                        GL.UniformMatrix4(uniformWalkCharBones, uploadJoints, false, bonePtr);
                    }
                }
            }

            ResolveWalkCharacterLighting(out var lightDir, out var lightColor, out var ambientSky, out var ambientGround);
            if (uniformWalkCharLightDir >= 0) GL.Uniform3(uniformWalkCharLightDir, lightDir.X, lightDir.Y, lightDir.Z);
            if (uniformWalkCharLightColor >= 0) GL.Uniform3(uniformWalkCharLightColor, lightColor.X, lightColor.Y, lightColor.Z);
            if (uniformWalkCharAmbientSky >= 0) GL.Uniform3(uniformWalkCharAmbientSky, ambientSky.X, ambientSky.Y, ambientSky.Z);
            if (uniformWalkCharAmbientGround >= 0) GL.Uniform3(uniformWalkCharAmbientGround, ambientGround.X, ambientGround.Y, ambientGround.Z);

            if (uniformWalkCharBaseColorMap >= 0) GL.Uniform1(uniformWalkCharBaseColorMap, 0);
            if (uniformWalkCharMrMap >= 0) GL.Uniform1(uniformWalkCharMrMap, 1);
            if (uniformWalkCharNormalMap >= 0) GL.Uniform1(uniformWalkCharNormalMap, 2);

            int lastMatIndex = -1;
            bool cullEnabled = false;
            GL.Disable(EnableCap.CullFace);

            for (int b = 0; b < batches.Length; b++)
            {
                ref readonly var batch = ref batches[b];
                if (batch.IndexCount <= 0) continue;

                if (batch.MaterialIndex != lastMatIndex)
                {
                    lastMatIndex = batch.MaterialIndex;
                    ref readonly var mat = ref materials[batch.MaterialIndex];

                    bool wantCull = !mat.DoubleSided;
                    if (wantCull != cullEnabled)
                    {
                        cullEnabled = wantCull;
                        if (wantCull)
                        {
                            GL.Enable(EnableCap.CullFace);
                            GL.CullFace(CullFaceMode.Back);
                            GL.FrontFace(FrontFaceDirection.Ccw);
                        }
                        else
                        {
                            GL.Disable(EnableCap.CullFace);
                        }
                    }

                    if (uniformWalkCharBaseColorFactor >= 0)
                    {
                        GL.Uniform4(
                            uniformWalkCharBaseColorFactor,
                            mat.BaseColorFactor.X,
                            mat.BaseColorFactor.Y,
                            mat.BaseColorFactor.Z,
                            mat.BaseColorFactor.W);
                    }

                    if (uniformWalkCharMetallicRoughness >= 0)
                    {
                        GL.Uniform2(uniformWalkCharMetallicRoughness, mat.MetallicFactor, mat.RoughnessFactor);
                    }

                    int bcTex = (textures != null && (uint)mat.BaseColorImageIndex < (uint)textures.Length)
                        ? textures[mat.BaseColorImageIndex]
                        : 0;
                    int mrTex = (textures != null && (uint)mat.MetallicRoughnessImageIndex < (uint)textures.Length)
                        ? textures[mat.MetallicRoughnessImageIndex]
                        : 0;
                    int nrmTex = (textures != null && (uint)mat.NormalImageIndex < (uint)textures.Length)
                        ? textures[mat.NormalImageIndex]
                        : 0;

                    if (uniformWalkCharHasBaseColorMap >= 0) GL.Uniform1(uniformWalkCharHasBaseColorMap, bcTex != 0 ? 1 : 0);
                    if (uniformWalkCharHasMrMap >= 0) GL.Uniform1(uniformWalkCharHasMrMap, mrTex != 0 ? 1 : 0);
                    if (uniformWalkCharHasNormalMap >= 0) GL.Uniform1(uniformWalkCharHasNormalMap, nrmTex != 0 ? 1 : 0);

                    GL.ActiveTexture(TextureUnit.Texture0);
                    GL.BindTexture(TextureTarget.Texture2D, bcTex);
                    GL.ActiveTexture(TextureUnit.Texture1);
                    GL.BindTexture(TextureTarget.Texture2D, mrTex);
                    GL.ActiveTexture(TextureUnit.Texture2);
                    GL.BindTexture(TextureTarget.Texture2D, nrmTex);
                }

                GL.DrawElements(
                    PrimitiveType.Triangles,
                    batch.IndexCount,
                    DrawElementsType.UnsignedInt,
                    (IntPtr)(batch.IndexOffset * sizeof(uint)));
            }

            GL.ActiveTexture(TextureUnit.Texture2);
            GL.BindTexture(TextureTarget.Texture2D, 0);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, 0);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, 0);
            GL.Disable(EnableCap.CullFace);
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            GL.BindVertexArray(0);
            return true;
        }

        private void ResolveWalkCharacterLighting(
            out System.Numerics.Vector3 lightDir,
            out System.Numerics.Vector3 lightColor,
            out System.Numerics.Vector3 ambientSky,
            out System.Numerics.Vector3 ambientGround)
        {
            lightDir = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0.45f, 0.80f, 0.40f));
            lightColor = new System.Numerics.Vector3(1.55f, 1.50f, 1.42f);
            ambientSky = new System.Numerics.Vector3(0.52f, 0.58f, 0.68f);
            ambientGround = new System.Numerics.Vector3(0.24f, 0.22f, 0.20f);

            var snapshot = activeSceneSnapshot;
            if (snapshot == null)
            {
                return;
            }

            var lights = snapshot.SceneLights;
            for (int i = 0; i < lights.Count; i++)
            {
                var l = lights[i];
                if (!l.IsEnabled || l.Kind != LightType.Directional) continue;

                var d = -l.EffectiveDirectionRH;
                if (d.LengthSquared() > 1e-6f)
                {
                    lightDir = System.Numerics.Vector3.Normalize(d);
                }

                float intensity = float.IsFinite(l.Intensity) ? Math.Clamp(l.Intensity, 0.4f, 3.0f) : 1.2f;
                var c = l.ColorRgb;
                if (float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z) && (c.X + c.Y + c.Z) > 0.05f)
                {
                    lightColor = new System.Numerics.Vector3(
                        Math.Clamp(c.X * intensity, 0.25f, 3.2f),
                        Math.Clamp(c.Y * intensity, 0.25f, 3.2f),
                        Math.Clamp(c.Z * intensity, 0.25f, 3.2f));
                }
                break;
            }

            var env = snapshot.Environment;
            if (env == null)
            {
                return;
            }

            float ambScale = float.IsFinite(env.AmbientIntensity) ? Math.Clamp(env.AmbientIntensity, 0.4f, 2.5f) : 1f;
            var sky = env.AmbientSkyColor * ambScale;
            if (float.IsFinite(sky.X) && float.IsFinite(sky.Y) && float.IsFinite(sky.Z) && (sky.X + sky.Y + sky.Z) > 0.05f)
            {
                ambientSky = new System.Numerics.Vector3(
                    Math.Clamp(sky.X, 0.22f, 1.3f),
                    Math.Clamp(sky.Y, 0.22f, 1.3f),
                    Math.Clamp(sky.Z, 0.22f, 1.3f));
            }

            var ground = env.AmbientGroundColor * ambScale;
            if (float.IsFinite(ground.X) && float.IsFinite(ground.Y) && float.IsFinite(ground.Z) && (ground.X + ground.Y + ground.Z) > 0.02f)
            {
                ambientGround = new System.Numerics.Vector3(
                    Math.Clamp(ground.X, 0.12f, 0.9f),
                    Math.Clamp(ground.Y, 0.12f, 0.9f),
                    Math.Clamp(ground.Z, 0.12f, 0.9f));
            }
        }

        private void EnsureSceneWalkDepthShadersReady()
        {
            string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
            string precision = isGles ? "precision highp float;" : "";

            if (pgmSceneWalkDepthOnlyID == 0 && !sceneWalkDepthOnlyCompileAttempted)
            {
                sceneWalkDepthOnlyCompileAttempted = true;
                try
                {
                    pgmSceneWalkDepthOnlyID = CreateShaderProgram(
                        glslVersion,
                        precision,
                        vsSceneWalkDepthOnlySource,
                        fsSceneWalkDepthOnlySource,
                        nameof(pgmSceneWalkDepthOnlyID));
                    uniformWalkDepthView = GL.GetUniformLocation(pgmSceneWalkDepthOnlyID, "viewMatrix");
                    uniformWalkDepthProj = GL.GetUniformLocation(pgmSceneWalkDepthOnlyID, "projMatrix");
                }
                catch
                {
                    pgmSceneWalkDepthOnlyID = 0;
                }
            }

            if (pgmSceneWalkGlMeshDepthOnlyID == 0 && !sceneWalkGlMeshDepthOnlyCompileAttempted)
            {
                sceneWalkGlMeshDepthOnlyCompileAttempted = true;
                try
                {
                    pgmSceneWalkGlMeshDepthOnlyID = CreateShaderProgram(
                        glslVersion,
                        precision,
                        vsSceneWalkGlMeshDepthOnlySource,
                        fsSceneWalkDepthOnlySource,
                        nameof(pgmSceneWalkGlMeshDepthOnlyID));
                    uniformWalkGlMeshDepthModel = GL.GetUniformLocation(pgmSceneWalkGlMeshDepthOnlyID, "modelMatrix");
                    uniformWalkGlMeshDepthView = GL.GetUniformLocation(pgmSceneWalkGlMeshDepthOnlyID, "viewMatrix");
                    uniformWalkGlMeshDepthProj = GL.GetUniformLocation(pgmSceneWalkGlMeshDepthOnlyID, "projMatrix");
                }
                catch
                {
                    pgmSceneWalkGlMeshDepthOnlyID = 0;
                }
            }

            if (pgmSceneWalkDepthBlitID == 0 && !sceneWalkDepthBlitCompileAttempted)
            {
                sceneWalkDepthBlitCompileAttempted = true;
                try
                {
                    string blitPrecision = isGles ? "precision highp float;\nprecision highp sampler2D;" : "";
                    pgmSceneWalkDepthBlitID = CreateShaderProgram(
                        glslVersion,
                        blitPrecision,
                        vsSceneWalkDepthBlitSource,
                        fsSceneWalkDepthBlitSource,
                        nameof(pgmSceneWalkDepthBlitID));
                    uniformWalkDepthBlitTex = GL.GetUniformLocation(pgmSceneWalkDepthBlitID, "uDepth");
                }
                catch
                {
                    pgmSceneWalkDepthBlitID = 0;
                }
            }
        }

        private void EnsureSceneWalkShadowShaderReady()
        {
            if (pgmSceneWalkShadowID != 0 || sceneWalkShadowCompileAttempted)
            {
                return;
            }

            sceneWalkShadowCompileAttempted = true;
            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision mediump float;" : "";
                pgmSceneWalkShadowID = CreateShaderProgram(
                    glslVersion,
                    precision,
                    vsSceneWalkShadowSource,
                    fsSceneWalkShadowSource,
                    nameof(pgmSceneWalkShadowID));
                uniformWalkShadowModel = GL.GetUniformLocation(pgmSceneWalkShadowID, "modelMatrix");
                uniformWalkShadowView = GL.GetUniformLocation(pgmSceneWalkShadowID, "viewMatrix");
                uniformWalkShadowProj = GL.GetUniformLocation(pgmSceneWalkShadowID, "projMatrix");
                uniformWalkShadowOpacity = GL.GetUniformLocation(pgmSceneWalkShadowID, "uOpacity");
                uniformWalkShadowLeftFoot = GL.GetUniformLocation(pgmSceneWalkShadowID, "uLeftFootXZ");
                uniformWalkShadowRightFoot = GL.GetUniformLocation(pgmSceneWalkShadowID, "uRightFootXZ");
                uniformWalkShadowFootStrengths = GL.GetUniformLocation(pgmSceneWalkShadowID, "uFootStrengths");
            }
            catch
            {
                pgmSceneWalkShadowID = 0;
            }
        }

        private void RenderWalkDepthOcclusionPrePass(
            Scene3DShaderFrame? sceneShaderFrame,
            bool unifiedPresented,
            ref Matrix4 glView,
            ref Matrix4 glProj,
            System.Numerics.Vector3 cameraPos)
        {
            if (!unifiedPresented)
            {
                return;
            }

            EnsureSceneWalkDepthShadersReady();

            // Path A: pixel-exact depth blit when the shader frame carries float depth values
            if (sceneShaderFrame != null
                && sceneShaderFrame.Depth != null
                && sceneShaderFrame.Width > 0
                && sceneShaderFrame.Height > 0
                && sceneShaderFrame.Depth.Length >= (long)sceneShaderFrame.Width * sceneShaderFrame.Height
                && pgmSceneWalkDepthBlitID != 0)
            {
                if (TryRenderWalkShaderDepthTextureBlit(sceneShaderFrame))
                {
                    return;
                }
            }

            // Path B: zero-CPU-readback depth-only pre-pass from cached proximity bubble / collider triangles
            // plus any loaded GL scene meshes intersecting the camera-to-avatar volume
            RenderWalkGeometryDepthOcclusionPass(ref glView, ref glProj, cameraPos);
        }

        private bool TryRenderWalkShaderDepthTextureBlit(Scene3DShaderFrame frame)
        {
            int w = frame.Width;
            int h = frame.Height;
            var depth = frame.Depth;
            if (depth == null || w <= 0 || h <= 0 || depth.Length < (long)w * h)
            {
                return false;
            }

            if (!ReferenceEquals(sceneWalkUploadedDepthFrame, frame) || sceneWalkShaderDepthTexture == 0)
            {
                bool needsAlloc = sceneWalkShaderDepthTexture == 0
                    || sceneWalkShaderDepthWidth != w
                    || sceneWalkShaderDepthHeight != h;

                GL.ActiveTexture(TextureUnit.Texture0);
                if (sceneWalkShaderDepthTexture == 0)
                {
                    sceneWalkShaderDepthTexture = GL.GenTexture();
                    GL.BindTexture(TextureTarget.Texture2D, sceneWalkShaderDepthTexture);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, 0);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, 0);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                }
                else
                {
                    GL.BindTexture(TextureTarget.Texture2D, sceneWalkShaderDepthTexture);
                }

                GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
                try
                {
                    if (needsAlloc)
                    {
                        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R32f, w, h, 0, PixelFormat.Red, PixelType.Float, depth);
                        sceneWalkShaderDepthWidth = w;
                        sceneWalkShaderDepthHeight = h;
                    }
                    else
                    {
                        GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, w, h, PixelFormat.Red, PixelType.Float, depth);
                    }
                }
                finally
                {
                    GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
                }

                sceneWalkUploadedDepthFrame = frame;
            }

            if (sceneWalkDepthBlitVao == 0)
            {
                sceneWalkDepthBlitVao = GL.GenVertexArray();
            }

            GL.ColorMask(false, false, false, false);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Always);
            GL.DepthMask(true);
            GL.Disable(EnableCap.Blend);
            GL.Disable(EnableCap.CullFace);

            GL.UseProgram(pgmSceneWalkDepthBlitID);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, sceneWalkShaderDepthTexture);
            if (uniformWalkDepthBlitTex >= 0) GL.Uniform1(uniformWalkDepthBlitTex, 0);
            GL.BindVertexArray(sceneWalkDepthBlitVao);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            GL.BindVertexArray(0);
            GL.BindTexture(TextureTarget.Texture2D, 0);

            GL.DepthFunc(DepthFunction.Lequal);
            GL.ColorMask(true, true, true, true);
            return true;
        }

        internal static void ComputeDepthOcclusionCorridor(
            System.Numerics.Vector3 avatarFeet,
            System.Numerics.Vector3 cameraPos,
            out System.Numerics.Vector3 corridorCenter,
            out float corridorRadius)
        {
            var avatarCenter = avatarFeet + new System.Numerics.Vector3(0f, 0.85f, 0f);
            corridorCenter = (avatarCenter + cameraPos) * 0.5f;
            float halfCamToAvatarDist = System.Numerics.Vector3.Distance(avatarCenter, cameraPos) * 0.5f;
            corridorRadius = MathF.Max(10f, halfCamToAvatarDist + 6f);
        }

        private void RenderWalkGeometryDepthOcclusionPass(
            ref Matrix4 glView,
            ref Matrix4 glProj,
            System.Numerics.Vector3 cameraPos)
        {
            var index = sceneColliderIndex;
            var filter = GetActiveWalkColliderFilter();
            int filterHash = HashCode.Combine(
                filter.LayerMask,
                filter.IncludeInactive,
                filter.IncludeVisualFallback,
                filter.OnlyVisualFallback,
                filter.RejectAllLayers);

            bool hasColliderDepth = false;
            if (index != null && !index.IsDisposed && index.HasAnyColliders && pgmSceneWalkDepthOnlyID != 0)
            {
                var avatarFeet = sceneWalkController.FeetPosition;
                ComputeDepthOcclusionCorridor(avatarFeet, cameraPos, out var corridorCenter, out float corridorRadius);
                const float rebuildThreshSq = WalkDepthOcclusionCorridorRebuildThresholdMeters * WalkDepthOcclusionCorridorRebuildThresholdMeters;
                bool needsRebuild = sceneWalkDepthVao == 0
                    || !ReferenceEquals(sceneWalkDepthUploadedIndex, index)
                    || sceneWalkDepthUploadedBubbleVersion != index.VisualMeshBubbleVersion
                    || sceneWalkDepthUploadedFilterHash != filterHash
                    || System.Numerics.Vector3.DistanceSquared(avatarFeet, sceneWalkDepthUploadedCenter) > rebuildThreshSq
                    || System.Numerics.Vector3.DistanceSquared(corridorCenter, sceneWalkDepthUploadedCorridorCenter) > rebuildThreshSq
                    || corridorRadius > sceneWalkDepthUploadedCorridorRadius + 1.5f;

                if (needsRebuild)
                {
                    using var triBuf = new Scene3DDepthOcclusionTriangleBuffer();
                    index.ExportDepthOcclusionTriangles(
                        triBuf,
                        filter,
                        regionCenter: corridorCenter,
                        regionRadius: corridorRadius);

                    if (sceneWalkDepthVao == 0)
                    {
                        sceneWalkDepthVao = GL.GenVertexArray();
                        sceneWalkDepthVbo = GL.GenBuffer();
                        GL.BindVertexArray(sceneWalkDepthVao);
                        GL.BindBuffer(BufferTarget.ArrayBuffer, sceneWalkDepthVbo);
                        GL.EnableVertexAttribArray(0);
                        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);
                    }
                    else
                    {
                        GL.BindVertexArray(sceneWalkDepthVao);
                        GL.BindBuffer(BufferTarget.ArrayBuffer, sceneWalkDepthVbo);
                    }

                    var verts = triBuf.WorldTrianglePositions;
                    if (verts.Length >= 9)
                    {
                        unsafe
                        {
                            fixed (float* ptr = verts)
                            {
                                GL.BufferData(
                                    BufferTarget.ArrayBuffer,
                                    (IntPtr)(verts.Length * sizeof(float)),
                                    (IntPtr)ptr,
                                    BufferUsageHint.StaticDraw);
                            }
                        }
                        sceneWalkDepthVertexCount = triBuf.VertexCount;
                    }
                    else
                    {
                        GL.BufferData(BufferTarget.ArrayBuffer, IntPtr.Zero, IntPtr.Zero, BufferUsageHint.StaticDraw);
                        sceneWalkDepthVertexCount = 0;
                    }

                    GL.BindVertexArray(0);
                    sceneWalkDepthUploadedIndex = index;
                    sceneWalkDepthUploadedBubbleVersion = index.VisualMeshBubbleVersion;
                    sceneWalkDepthUploadedFilterHash = filterHash;
                    sceneWalkDepthUploadedCenter = avatarFeet;
                    sceneWalkDepthUploadedCorridorCenter = corridorCenter;
                    sceneWalkDepthUploadedCorridorRadius = corridorRadius;
                }

                hasColliderDepth = sceneWalkDepthVao != 0 && sceneWalkDepthVertexCount >= 3;
            }

            bool drawLoadedGlMeshes = (index == null || !index.HasVisualMeshProximityBubble)
                && sceneUniqueGpuMeshes != null
                && activeSceneSnapshot != null
                && pgmSceneWalkGlMeshDepthOnlyID != 0;

            if (!hasColliderDepth && !drawLoadedGlMeshes)
            {
                return;
            }

            GL.ColorMask(false, false, false, false);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Less);
            GL.DepthMask(true);
            GL.Disable(EnableCap.Blend);
            GL.Disable(EnableCap.CullFace);

            if (hasColliderDepth)
            {
                GL.UseProgram(pgmSceneWalkDepthOnlyID);
                if (uniformWalkDepthView >= 0) GL.UniformMatrix4(uniformWalkDepthView, false, ref glView);
                if (uniformWalkDepthProj >= 0) GL.UniformMatrix4(uniformWalkDepthProj, false, ref glProj);
                GL.BindVertexArray(sceneWalkDepthVao);
                GL.DrawArrays(PrimitiveType.Triangles, 0, sceneWalkDepthVertexCount);
            }

            if (drawLoadedGlMeshes)
            {
                var snapshot = activeSceneSnapshot!;
                var gpuMeshes = sceneUniqueGpuMeshes!;
                var items = snapshot.Items;
                var feet = sceneWalkController.FeetPosition;
                var head = feet + new System.Numerics.Vector3(0f, sceneWalkController.Config.SafeHeight(), 0f);
                var pad = new System.Numerics.Vector3(2.0f, 2.0f, 2.0f);
                var segMin = System.Numerics.Vector3.Min(cameraPos, System.Numerics.Vector3.Min(feet, head)) - pad;
                var segMax = System.Numerics.Vector3.Max(cameraPos, System.Numerics.Vector3.Max(feet, head)) + pad;
                bool includeInactive = activeSceneViewModel?.ShowInactiveObjects == true;
                uint layerMask = activeSceneViewModel?.VisibleLayerMask ?? uint.MaxValue;
                bool rejectAll = activeSceneViewModel?.HasAllLayersHidden == true;

                if (!rejectAll)
                {
                    GL.UseProgram(pgmSceneWalkGlMeshDepthOnlyID);
                    if (uniformWalkGlMeshDepthView >= 0) GL.UniformMatrix4(uniformWalkGlMeshDepthView, false, ref glView);
                    if (uniformWalkGlMeshDepthProj >= 0) GL.UniformMatrix4(uniformWalkGlMeshDepthProj, false, ref glProj);

                    for (int i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        if (item == null || item.IsCollider || item.IsShadowsOnly || item.AlphaMode == 2)
                            continue;
                        if (!includeInactive && !item.IsActive)
                            continue;
                        if ((layerMask & (1u << (item.Layer & 31))) == 0)
                            continue;
                        if (item.WorldMax.X < segMin.X || item.WorldMin.X > segMax.X
                            || item.WorldMax.Y < segMin.Y || item.WorldMin.Y > segMax.Y
                            || item.WorldMax.Z < segMin.Z || item.WorldMin.Z > segMax.Z)
                            continue;
                        if ((uint)item.MeshIndex >= (uint)gpuMeshes.Length)
                            continue;
                        var gm = gpuMeshes[item.MeshIndex];
                        if (gm == null || gm.Vao == 0 || gm.IndexCount <= 0)
                            continue;

                        var glModel = ToOpenTkMatrix(item.WorldMatrix);
                        if (uniformWalkGlMeshDepthModel >= 0) GL.UniformMatrix4(uniformWalkGlMeshDepthModel, false, ref glModel);
                        GL.BindVertexArray(gm.Vao);
                        GL.DrawElements(PrimitiveType.Triangles, gm.IndexCount, DrawElementsType.UnsignedInt, IntPtr.Zero);
                    }
                }
            }

            GL.BindVertexArray(0);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.ColorMask(true, true, true, true);
        }

        private void RenderScene3DWalkContactShadow(
            ref Matrix4 glView,
            ref Matrix4 glProj)
        {
            EnsureSceneWalkShadowShaderReady();
            if (pgmSceneWalkShadowID == 0)
            {
                return;
            }

            ResolveWalkCharacterLighting(out var lightDir, out _, out _, out _);

            WalkFootIkTelemetry ikTelemetry = default;
            System.Numerics.Vector3? leftFootWorld = null;
            System.Numerics.Vector3? rightFootWorld = null;
            bool includeFootContacts = false;

            if (HasActiveAnimatedWalkCharacter && sceneWalkController.IsGrounded && sceneWalkCharacterAnimator != null)
            {
                ikTelemetry = sceneWalkCharacterAnimator.LastIkTelemetry;
                var avatarWorld = sceneWalkController.ComputeAvatarWorldMatrix();
                sceneWalkCharacterAnimator.GetSolvedFootWorldPositions(in avatarWorld, out leftFootWorld, out rightFootWorld);
                includeFootContacts = leftFootWorld.HasValue || rightFootWorld.HasValue;
            }

            var shadow = sceneWalkController.ComputeContactShadow(
                lightDir,
                in ikTelemetry,
                leftFootWorld,
                rightFootWorld,
                includeFootContacts);
            if (!shadow.IsVisible)
            {
                return;
            }

            if (sceneWalkShadowVao == 0)
            {
                ReadOnlySpan<float> quadVerts =
                [
                    -1f, -1f,
                     1f, -1f,
                     1f,  1f,
                    -1f, -1f,
                     1f,  1f,
                    -1f,  1f
                ];
                sceneWalkShadowVao = GL.GenVertexArray();
                sceneWalkShadowVbo = GL.GenBuffer();
                GL.BindVertexArray(sceneWalkShadowVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneWalkShadowVbo);
                unsafe
                {
                    fixed (float* ptr = quadVerts)
                    {
                        GL.BufferData(
                            BufferTarget.ArrayBuffer,
                            (IntPtr)(quadVerts.Length * sizeof(float)),
                            (IntPtr)ptr,
                            BufferUsageHint.StaticDraw);
                    }
                }
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 2 * sizeof(float), 0);
            }
            else
            {
                GL.BindVertexArray(sceneWalkShadowVao);
            }

            var glModel = ToOpenTkMatrix(shadow.WorldMatrix);
            GL.UseProgram(pgmSceneWalkShadowID);
            if (uniformWalkShadowModel >= 0) GL.UniformMatrix4(uniformWalkShadowModel, false, ref glModel);
            if (uniformWalkShadowView >= 0) GL.UniformMatrix4(uniformWalkShadowView, false, ref glView);
            if (uniformWalkShadowProj >= 0) GL.UniformMatrix4(uniformWalkShadowProj, false, ref glProj);
            if (uniformWalkShadowOpacity >= 0) GL.Uniform1(uniformWalkShadowOpacity, shadow.Opacity);
            if (uniformWalkShadowLeftFoot >= 0) GL.Uniform2(uniformWalkShadowLeftFoot, shadow.LeftFootLocalXZ.X, shadow.LeftFootLocalXZ.Y);
            if (uniformWalkShadowRightFoot >= 0) GL.Uniform2(uniformWalkShadowRightFoot, shadow.RightFootLocalXZ.X, shadow.RightFootLocalXZ.Y);
            if (uniformWalkShadowFootStrengths >= 0) GL.Uniform2(uniformWalkShadowFootStrengths, shadow.LeftFootContactStrength, shadow.RightFootContactStrength);

            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.DepthMask(false);
            GL.Enable(EnableCap.PolygonOffsetFill);
            GL.PolygonOffset(-2.0f, -2.0f);
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            GL.Disable(EnableCap.CullFace);

            GL.DrawArrays(PrimitiveType.Triangles, 0, 6);

            GL.Disable(EnableCap.PolygonOffsetFill);
            GL.DepthMask(true);
            GL.BindVertexArray(0);
        }

        private void DeleteSceneWalkCharacterGlTextures()
        {
            var textures = sceneWalkCharacterGlTextures;
            sceneWalkCharacterGlTextures = null;
            if (textures == null)
            {
                return;
            }

            for (int i = 0; i < textures.Length; i++)
            {
                if (textures[i] != 0)
                {
                    GL.DeleteTexture(textures[i]);
                }
            }
        }

        private void ReleaseSceneWalkCharacterCpuResources()
        {
            sceneWalkCharacterAnimator = null;
            if (sceneWalkCharacterAsset != null)
            {
                sceneWalkCharacterAsset.Dispose();
                sceneWalkCharacterAsset = null;
            }
            sceneWalkCharacterLoadAttempted = false;
            sceneWalkCharacterUploadedToGpu = false;
        }

        private void ReleaseSceneWalkCharacterGlOnly()
        {
            DeleteSceneWalkCharacterGlTextures();
            if (sceneWalkCharacterVao != 0)
            {
                GL.DeleteVertexArray(sceneWalkCharacterVao);
                sceneWalkCharacterVao = 0;
            }
            if (sceneWalkCharacterVbo != 0)
            {
                GL.DeleteBuffer(sceneWalkCharacterVbo);
                sceneWalkCharacterVbo = 0;
            }
            if (sceneWalkCharacterEbo != 0)
            {
                GL.DeleteBuffer(sceneWalkCharacterEbo);
                sceneWalkCharacterEbo = 0;
            }
            sceneWalkCharacterUploadedToGpu = false;
        }

        private void ReleaseSceneWalkDepthAndShadowGlBuffers()
        {
            if (sceneWalkDepthVao != 0)
            {
                GL.DeleteVertexArray(sceneWalkDepthVao);
                sceneWalkDepthVao = 0;
            }
            if (sceneWalkDepthVbo != 0)
            {
                GL.DeleteBuffer(sceneWalkDepthVbo);
                sceneWalkDepthVbo = 0;
            }
            sceneWalkDepthVertexCount = 0;
            sceneWalkDepthUploadedIndex = null;
            sceneWalkDepthUploadedBubbleVersion = -1;
            sceneWalkDepthUploadedFilterHash = 0;
            sceneWalkDepthUploadedCenter = default;
            sceneWalkDepthUploadedCorridorCenter = default;
            sceneWalkDepthUploadedCorridorRadius = 0f;

            if (sceneWalkDepthBlitVao != 0)
            {
                GL.DeleteVertexArray(sceneWalkDepthBlitVao);
                sceneWalkDepthBlitVao = 0;
            }
            if (sceneWalkShaderDepthTexture != 0)
            {
                GL.DeleteTexture(sceneWalkShaderDepthTexture);
                sceneWalkShaderDepthTexture = 0;
            }
            sceneWalkShaderDepthWidth = 0;
            sceneWalkShaderDepthHeight = 0;
            sceneWalkUploadedDepthFrame = null;

            if (sceneWalkShadowVao != 0)
            {
                GL.DeleteVertexArray(sceneWalkShadowVao);
                sceneWalkShadowVao = 0;
            }
            if (sceneWalkShadowVbo != 0)
            {
                GL.DeleteBuffer(sceneWalkShadowVbo);
                sceneWalkShadowVbo = 0;
            }
        }

        private void ReleaseSceneWalkCharacterGlResources()
        {
            ReleaseSceneWalkCharacterGlOnly();
            ReleaseSceneWalkDepthAndShadowGlBuffers();
            ReleaseSceneWalkCharacterCpuResources();
        }

        private void CleanupSceneWalkCharacterAndDepthPrograms()
        {
            DeleteProgramIfCreated(ref pgmSceneWalkCharacterID);
            sceneWalkCharacterCompileAttempted = false;
            DeleteProgramIfCreated(ref pgmSceneWalkCharacterOutlineID);
            sceneWalkCharacterOutlineCompileAttempted = false;
            DeleteProgramIfCreated(ref pgmSceneWalkDepthOnlyID);
            sceneWalkDepthOnlyCompileAttempted = false;
            DeleteProgramIfCreated(ref pgmSceneWalkGlMeshDepthOnlyID);
            sceneWalkGlMeshDepthOnlyCompileAttempted = false;
            DeleteProgramIfCreated(ref pgmSceneWalkDepthBlitID);
            sceneWalkDepthBlitCompileAttempted = false;
            DeleteProgramIfCreated(ref pgmSceneWalkShadowID);
            sceneWalkShadowCompileAttempted = false;
        }
    }
}
