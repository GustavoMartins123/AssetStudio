#nullable enable
using System;
using static AssetStudio.Avalonia.Services.Viewport.SceneGlProgramFactory;
using AssetStudio.Avalonia.Services.Viewport;
using static AssetStudio.Avalonia.Services.Viewport.WalkGlShaders;
using System.Numerics;
using AssetStudio.Avalonia.Services;
using OpenTK.Graphics.OpenGL;
using SkiaSharp;

namespace AssetStudio.Avalonia
{
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public partial class MeshPreviewControl
    {
        internal const float WalkCharacterOutlineBaseWidth = 0.0033f;
        internal const float WalkDepthOcclusionCorridorRebuildThresholdMeters = 6.0f;
        internal const int MaxWalkCharacterLocalLights = WalkLighting.MaxWalkCharacterLocalLights;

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
        private int uniformWalkCharMaterialRegion = -1;
        private int uniformWalkCharShadingMode = -1;
        private int uniformWalkCharLocalLightCount = -1;
        private int uniformWalkCharLocalLightPosRange = -1;
        private int uniformWalkCharLocalLightColor = -1;
        private readonly float[] walkLocalLightPosRangeFloats = new float[MaxWalkCharacterLocalLights * 4];
        private readonly float[] walkLocalLightColorFloats = new float[MaxWalkCharacterLocalLights * 3];

        private int pgmSceneWalkCharacterOutlineID;
        private bool sceneWalkCharacterOutlineCompileAttempted;
        private int uniformWalkOutlineBones = -1;
        private int uniformWalkOutlineModel = -1;
        private int uniformWalkOutlineView = -1;
        private int uniformWalkOutlineProj = -1;
        private int uniformWalkOutlineCamPos = -1;
        private int uniformWalkOutlineWidth = -1;
        private int uniformWalkOutlineMaterialRegion = -1;
        private int uniformWalkOutlineBaseColorFactor = -1;
        private int uniformWalkOutlineHasBaseColorMap = -1;
        private int uniformWalkOutlineBaseColorMap = -1;

        private Scene3DWalkCharacterAsset? sceneWalkCharacterAsset;
        private Scene3DWalkCharacterAnimator? sceneWalkCharacterAnimator;
        private bool sceneWalkCharacterLoadAttempted;
        private bool sceneWalkCharacterLoadFailed;
        private string? sceneWalkCharacterLoadError;
        private Scene3DWalkAvatarMode sceneWalkCharacterLoadedMode = Scene3DWalkAvatarMode.Character;
        private string? sceneWalkCharacterLoadedCustomPath;
        private int sceneWalkCharacterInstanceId;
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

        internal bool UsesNativeWalkAvatar
        {
            get
            {
                if (!IsWalkModeActive
                    || !sceneWalkController.IsThirdPerson
                    || activeSceneViewModel?.IsShaderViewEnabled != true)
                {
                    return false;
                }

                return ShaderPreviewRendererFactory.Default.PreferredBackend is
                    ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Vulkan;
            }
        }

        internal bool WalkAvatarLoadFailed => sceneWalkCharacterLoadFailed;
        internal string? WalkAvatarLoadError => sceneWalkCharacterLoadError;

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
                sceneWalkCharacterLoadFailed = false;
                sceneWalkCharacterLoadError = null;
                return;
            }

            bool sourceChanged = sceneWalkCharacterLoadedMode != desiredMode
                || !string.Equals(sceneWalkCharacterLoadedCustomPath, desiredPath, StringComparison.OrdinalIgnoreCase);
            if (sourceChanged)
            {
                ReleaseSceneWalkCharacterCpuResources();
                pendingReleaseWalkCharacterGlOnly = true;
                sceneWalkCharacterLoadFailed = false;
                sceneWalkCharacterLoadError = null;
                sceneWalkCharacterLoadedMode = desiredMode;
                sceneWalkCharacterLoadedCustomPath = desiredPath;
            }
            else if (desiredMode == Scene3DWalkAvatarMode.CustomGlb && sceneWalkCharacterAsset != null && !sceneWalkCharacterAsset.IsDisposed)
            {
                sceneWalkCharacterAsset.NormalizeToHeight(sceneWalkController.Config.SafeHeight());
            }
        }

        private void EnsureWalkCharacterCpuLoadedIfNeeded(bool notify = true)
        {
            if (UsesNativeWalkAvatar
                && sceneWalkCharacterAsset is { IsDisposed: false, HasCpuGeometry: false }
                && _nativeWalkAvatarVertices == null)
            {
                // Walk Mode originally ran in OpenGL which released CPU geometry/images after upload;
                // reload once now that native DX11/Vulkan Walk Avatar rendering is active.
                ReleaseSceneWalkCharacterCpuResources();
            }
            else if (sceneWalkCharacterAsset != null || sceneWalkCharacterLoadAttempted || !ShouldUseRiggedWalkCharacter())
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
                    MarkWalkCharacterLoadFailure("Walk avatar asset was not found.", vm, mode, notify);
                    return;
                }

                float? targetHeight = mode == Scene3DWalkAvatarMode.CustomGlb
                    ? sceneWalkController.Config.SafeHeight()
                    : null;
                var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(glbPath, targetHeight);
                var animator = new Scene3DWalkCharacterAnimator(asset);
                sceneWalkCharacterAsset = asset;
                sceneWalkCharacterAnimator = animator;
                sceneWalkCharacterInstanceId++;
                ClearNativeWalkAvatarCache();
                sceneWalkCharacterUploadedToGpu = false;
                sceneWalkCharacterLoadFailed = false;
                sceneWalkCharacterLoadError = null;
                if (notify)
                {
                    NotifyWalkAvatarFrameChanged();
                }
            }
            catch (Exception ex)
            {
                MarkWalkCharacterLoadFailure(ex.Message, vm, mode, notify);
            }
        }

        private void MarkWalkCharacterLoadFailure(
            string message,
            AssetStudio.Avalonia.ViewModels.Scene3DPreviewViewModel? vm,
            Scene3DWalkAvatarMode mode,
            bool notify = true)
        {
            sceneWalkCharacterLoadFailed = true;
            sceneWalkCharacterLoadError = string.IsNullOrWhiteSpace(message)
                ? "Walk avatar could not be loaded."
                : message.Trim();
            ReleaseSceneWalkCharacterCpuResources();
            sceneWalkCharacterLoadAttempted = true;
            if (mode == Scene3DWalkAvatarMode.CustomGlb)
            {
                vm?.ReportCustomWalkAvatarLoadFailed(sceneWalkCharacterLoadError);
            }
            else if (vm?.IsWalkModeEnabled == true)
            {
                vm.UpdateWalkStatus($"Walk avatar failed ({sceneWalkCharacterLoadError})");
            }
            if (notify)
            {
                NotifyWalkAvatarFrameChanged();
            }
        }

        internal bool TryGetNativeWalkAvatarState(
            out Scene3DWalkCharacterAsset asset,
            out Scene3DWalkCharacterAnimator animator)
        {
            EnsureWalkCharacterCpuLoadedIfNeeded(notify: false);
            if (!UsesNativeWalkAvatar
                || sceneWalkCharacterLoadFailed
                || sceneWalkCharacterAsset is not { HasCpuGeometry: true, IsDisposed: false }
                || sceneWalkCharacterAnimator == null)
            {
                asset = null!;
                animator = null!;
                return false;
            }

            asset = sceneWalkCharacterAsset;
            animator = sceneWalkCharacterAnimator;
            return true;
        }

        private void NotifyWalkAvatarFrameChanged()
        {
            if (!IsWalkModeActive || scene3DSuspendedByHiddenTab)
            {
                return;
            }

            MarkSceneShaderDirty();
            RequestOpenGlFrameIfNeeded();
            SceneShaderLiveUpdateRequested?.Invoke();
        }

        private void UpdateWalkCharacterAnimationAndFootIk(float dt, bool notify = true)
        {
            if (!IsWalkModeActive || !sceneWalkController.IsThirdPerson || !ShouldUseRiggedWalkCharacter())
            {
                return;
            }

            EnsureWalkCharacterCpuLoadedIfNeeded(notify);
            if (sceneWalkCharacterAnimator == null)
            {
                return;
            }

            var motion = sceneWalkController.CreateMotionInput();
            var filter = GetActiveWalkColliderFilter();
            float effectiveDt = (walkTeleportPending || sceneWalkController.IsGravityGated) ? 0f : dt;
            sceneWalkCharacterAnimator.Update(effectiveDt, in motion, sceneColliderIndex, filter);
            if (notify)
            {
                NotifyWalkAvatarFrameChanged();
            }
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
                uniformWalkCharMaterialRegion = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uMaterialRegion");
                uniformWalkCharShadingMode = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uShadingMode");
                uniformWalkCharLocalLightCount = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uLocalLightCount");
                uniformWalkCharLocalLightPosRange = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uLocalLightPosRange");
                if (uniformWalkCharLocalLightPosRange < 0)
                {
                    uniformWalkCharLocalLightPosRange = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uLocalLightPosRange[0]");
                }
                uniformWalkCharLocalLightColor = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uLocalLightColor");
                if (uniformWalkCharLocalLightColor < 0)
                {
                    uniformWalkCharLocalLightColor = GL.GetUniformLocation(pgmSceneWalkCharacterID, "uLocalLightColor[0]");
                }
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
                    uniformWalkOutlineMaterialRegion = GL.GetUniformLocation(pgmSceneWalkCharacterOutlineID, "uMaterialRegion");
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

            if (!UsesNativeWalkAvatar)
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
            var shadingMode = activeSceneViewModel?.WalkAvatarShaderMode ?? WalkCharacterShadingMode.Toon;
            float outlineWidth = activeSceneViewModel != null
                ? Math.Clamp((float)activeSceneViewModel.WalkAvatarOutlineWidth, 0f, 0.008f)
                : WalkCharacterOutlineBaseWidth;

            // Pass 1: seamless material-tinted inverted-hull Toon outline (skipped in PBR mode or when width == 0)
            if (shadingMode == WalkCharacterShadingMode.Toon && outlineWidth > 1e-5f && pgmSceneWalkCharacterOutlineID != 0 && batches.Length > 0)
            {
                GL.UseProgram(pgmSceneWalkCharacterOutlineID);
                if (uniformWalkOutlineModel >= 0) GL.UniformMatrix4(uniformWalkOutlineModel, false, ref glModel);
                if (uniformWalkOutlineView >= 0) GL.UniformMatrix4(uniformWalkOutlineView, false, ref glView);
                if (uniformWalkOutlineProj >= 0) GL.UniformMatrix4(uniformWalkOutlineProj, false, ref glProj);
                if (uniformWalkOutlineCamPos >= 0) GL.Uniform3(uniformWalkOutlineCamPos, cameraPos.X, cameraPos.Y, cameraPos.Z);
                if (uniformWalkOutlineWidth >= 0) GL.Uniform1(uniformWalkOutlineWidth, outlineWidth);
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
                        if (uniformWalkOutlineMaterialRegion >= 0)
                        {
                            GL.Uniform1(uniformWalkOutlineMaterialRegion, (int)mat.Region);
                        }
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

            // Pass 2: stylized Cel-Toon / Cook-Torrance PBR character surface with local scene lights
            GL.UseProgram(pgmSceneWalkCharacterID);
            if (uniformWalkCharModel >= 0) GL.UniformMatrix4(uniformWalkCharModel, false, ref glModel);
            if (uniformWalkCharView >= 0) GL.UniformMatrix4(uniformWalkCharView, false, ref glView);
            if (uniformWalkCharProj >= 0) GL.UniformMatrix4(uniformWalkCharProj, false, ref glProj);
            if (uniformWalkCharCamPos >= 0) GL.Uniform3(uniformWalkCharCamPos, cameraPos.X, cameraPos.Y, cameraPos.Z);
            if (uniformWalkCharShadingMode >= 0) GL.Uniform1(uniformWalkCharShadingMode, (int)shadingMode);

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

            var torsoSamplePos = sceneWalkController.FeetPosition + new System.Numerics.Vector3(0f, 1.0f, 0f);
            bool allowSceneLights = activeSceneViewModel?.UseSceneLights != false;
            int localLightCount = allowSceneLights
                ? CollectWalkCharacterLocalLights(
                    activeSceneSnapshot?.SceneLights,
                    torsoSamplePos,
                    walkLocalLightPosRangeFloats,
                    walkLocalLightColorFloats)
                : 0;
            if (uniformWalkCharLocalLightCount >= 0) GL.Uniform1(uniformWalkCharLocalLightCount, localLightCount);
            if (localLightCount > 0)
            {
                if (uniformWalkCharLocalLightPosRange >= 0) GL.Uniform4(uniformWalkCharLocalLightPosRange, localLightCount, walkLocalLightPosRangeFloats);
                if (uniformWalkCharLocalLightColor >= 0) GL.Uniform3(uniformWalkCharLocalLightColor, localLightCount, walkLocalLightColorFloats);
            }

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
                    if (uniformWalkCharMaterialRegion >= 0)
                    {
                        GL.Uniform1(uniformWalkCharMaterialRegion, (int)mat.Region);
                    }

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

        internal static int CollectWalkCharacterLocalLights(
            System.Collections.Generic.IReadOnlyList<Scene3DLightInfo>? lights,
            System.Numerics.Vector3 sampleWorldPos,
            Span<float> outPosRange4,
            Span<float> outColor3)
            => WalkLighting.CollectWalkCharacterLocalLights(lights, sampleWorldPos, outPosRange4, outColor3);

        private void ResolveWalkCharacterLighting(
            out System.Numerics.Vector3 lightDir,
            out System.Numerics.Vector3 lightColor,
            out System.Numerics.Vector3 ambientSky,
            out System.Numerics.Vector3 ambientGround)
            => WalkLighting.ResolveWalkCharacterLighting(activeSceneSnapshot, activeSceneViewModel?.UseSceneLights != false,
                out lightDir, out lightColor, out ambientSky, out ambientGround);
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
            => WalkLighting.ComputeDepthOcclusionCorridor(avatarFeet, cameraPos, out corridorCenter, out corridorRadius);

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
                && _sceneMeshes.Meshes != null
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
                var gpuMeshes = _sceneMeshes.Meshes!;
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
            ClearNativeWalkAvatarCache();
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
