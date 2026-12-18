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
uniform mat4 uBones[65];
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 vWorldPos;
out vec3 vWorldNormal;
out vec2 vUv;
void main()
{
    ivec4 j = clamp(ivec4(aJoints + 0.5), ivec4(0), ivec4(64));
    mat4 skinMat =
        uBones[j.x] * aWeights.x +
        uBones[j.y] * aWeights.y +
        uBones[j.z] * aWeights.z +
        uBones[j.w] * aWeights.w;
    vec4 skinnedPos = skinMat * vec4(aPos, 1.0);
    vec3 skinnedNrm = mat3(skinMat) * aNormal;
    vec4 worldPos = modelMatrix * skinnedPos;
    gl_Position = projMatrix * viewMatrix * worldPos;
    vWorldPos = worldPos.xyz;
    vWorldNormal = mat3(modelMatrix) * skinnedNrm;
    vUv = aUv;
}";

        private const string fsSceneWalkCharacterSource = @"
in vec3 vWorldPos;
in vec3 vWorldNormal;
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
    vec3 N = length(vWorldNormal) > 1e-5 ? normalize(vWorldNormal) : vec3(0.0, 1.0, 0.0);
    if (!gl_FrontFacing) N = -N;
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
    float roughness = clamp(uMetallicRoughness.y, 0.04, 1.0);
    if (uHasMetallicRoughnessMap != 0)
    {
        vec3 mr = texture(uMetallicRoughnessMap, vUv).rgb;
        roughness = clamp(roughness * mr.g, 0.04, 1.0);
        metallic = clamp(metallic * mr.b, 0.0, 1.0);
    }

    vec3 V = normalize(uCameraPos - vWorldPos);
    vec3 L = normalize(uLightDir);
    vec3 H = normalize(V + L);

    float NdotL = max(dot(N, L), 0.0);
    float NdotV = max(dot(N, V), 1e-4);
    float NdotH = max(dot(N, H), 0.0);
    float HdotV = max(dot(H, V), 0.0);

    vec3 F0 = mix(vec3(0.04), baseColor, metallic);
    float a = roughness * roughness;
    float a2 = a * a;
    float denom = NdotH * NdotH * (a2 - 1.0) + 1.0;
    float D = a2 / (3.14159265 * denom * denom + 1e-5);
    float k = (roughness + 1.0);
    k = (k * k) * 0.125;
    float Gv = NdotV / (NdotV * (1.0 - k) + k);
    float Gl = NdotL / (NdotL * (1.0 - k) + k);
    vec3 F = F0 + (1.0 - F0) * pow(1.0 - HdotV, 5.0);

    vec3 spec = (D * Gv * Gl) * F / max(4.0 * NdotV * NdotL, 1e-4);
    vec3 kD = (1.0 - F) * (1.0 - metallic);
    vec3 direct = (kD * baseColor / 3.14159265 + spec) * uLightColor * NdotL;

    // Gentle cool fill + subtle grazing rim light so character contours read cleanly in shadowed scenes
    vec3 fillDir = normalize(vec3(-L.x, 0.45, -L.z));
    float fillNdotL = max(dot(N, fillDir), 0.0);
    vec3 fill = (kD * baseColor / 3.14159265) * (uAmbientSky * 0.45) * fillNdotL;

    float hemi = N.y * 0.5 + 0.5;
    vec3 ambientColor = mix(uAmbientGround, uAmbientSky, hemi);
    vec3 diffuseIbl = kD * baseColor * ambientColor * 0.85;
    vec3 specIbl = mix(F0, vec3(1.0), pow(1.0 - NdotV, 4.0) * (1.0 - roughness)) * ambientColor * (1.0 - roughness * 0.75) * 0.35;

    vec3 color = direct + fill + diffuseIbl + specIbl;
    // ACES filmic tone map + linear -> sRGB
    color = (color * (2.51 * color + 0.03)) / (color * (2.43 * color + 0.59) + 0.14);
    color = pow(clamp(color, 0.0, 1.0), vec3(1.0 / 2.2));
    outputColor = vec4(color, 1.0);
}";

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

        private Scene3DWalkCharacterAsset? sceneWalkCharacterAsset;
        private Scene3DWalkCharacterAnimator? sceneWalkCharacterAnimator;
        private bool sceneWalkCharacterLoadAttempted;
        private int sceneWalkCharacterVao;
        private int sceneWalkCharacterVbo;
        private int sceneWalkCharacterEbo;
        private int[]? sceneWalkCharacterGlTextures;
        private bool sceneWalkCharacterUploadedToGpu;

        internal bool HasActiveAnimatedWalkCharacter =>
            sceneWalkCharacterAnimator != null
            && sceneWalkCharacterAsset != null
            && !sceneWalkCharacterAsset.IsDisposed;

        private bool ShouldUseRiggedWalkCharacter()
        {
            // Keep custom IAvatarVisualDescriptor pluggability intact while defaulting to the real character
            // whenever the controller uses the default built-in placeholder descriptor.
            return sceneWalkController.AvatarVisual is ProceduralCapsuleAvatarDescriptor;
        }

        private void EnsureWalkCharacterCpuLoadedIfNeeded()
        {
            if (sceneWalkCharacterAsset != null || sceneWalkCharacterLoadAttempted || !ShouldUseRiggedWalkCharacter())
            {
                return;
            }

            sceneWalkCharacterLoadAttempted = true;
            try
            {
                string? glbPath = Scene3DWalkCharacterAsset.TryResolveDefaultAssetPath();
                if (string.IsNullOrWhiteSpace(glbPath))
                {
                    return;
                }

                var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(glbPath);
                var animator = new Scene3DWalkCharacterAnimator(asset);
                sceneWalkCharacterAsset = asset;
                sceneWalkCharacterAnimator = animator;
                sceneWalkCharacterUploadedToGpu = false;
            }
            catch (Exception ex)
            {
                AssetStudio.Logger.Warning($"Walk Mode character asset unavailable, falling back to procedural capsule: {ex.Message}");
                ReleaseSceneWalkCharacterCpuResources();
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

            var glModel = ToOpenTkMatrix(sceneWalkController.ComputeAvatarWorldMatrix());
            GL.UseProgram(pgmSceneWalkCharacterID);
            if (uniformWalkCharModel >= 0) GL.UniformMatrix4(uniformWalkCharModel, false, ref glModel);
            if (uniformWalkCharView >= 0) GL.UniformMatrix4(uniformWalkCharView, false, ref glView);
            if (uniformWalkCharProj >= 0) GL.UniformMatrix4(uniformWalkCharProj, false, ref glProj);
            if (uniformWalkCharCamPos >= 0) GL.Uniform3(uniformWalkCharCamPos, cameraPos.X, cameraPos.Y, cameraPos.Z);

            // Upload active GPU skinning palette (65 mat4 uniforms = 4.1 KB, zero heap allocations)
            var skinFloats = animator.GlSkinMatrixFloats;
            if (uniformWalkCharBones >= 0 && animator.JointCount > 0 && skinFloats.Length >= animator.JointCount * 16)
            {
                unsafe
                {
                    fixed (float* bonePtr = skinFloats)
                    {
                        GL.UniformMatrix4(uniformWalkCharBones, animator.JointCount, false, bonePtr);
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

            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.DepthMask(true);
            GL.Disable(EnableCap.Blend);
            GL.BindVertexArray(sceneWalkCharacterVao);

            var batches = asset.DrawBatches;
            var materials = asset.Materials;
            var textures = sceneWalkCharacterGlTextures;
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

        private void ReleaseSceneWalkCharacterGlResources()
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
            ReleaseSceneWalkCharacterCpuResources();
        }
    }
}
