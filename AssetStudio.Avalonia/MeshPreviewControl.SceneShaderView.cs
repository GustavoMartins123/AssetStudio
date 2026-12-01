#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    public sealed record Scene3DShaderViewItem(Scene3DRenderItem Item, System.Numerics.Matrix4x4 WorldRightHanded, float ViewDepth);

    public sealed record Scene3DShaderViewRequest(
        System.Numerics.Matrix4x4 ViewRightHanded,
        System.Numerics.Matrix4x4 ProjectionOpenGl,
        System.Numerics.Vector3 EyeRightHanded,
        int PixelWidth,
        int PixelHeight,
        Scene3DPreviewSnapshot Snapshot,
        IReadOnlyList<Scene3DShaderViewItem> Items,
        int OverrideVersion = 0,
        IReadOnlySet<int>? LiveEditedItemIndices = null,
        IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>? SessionMeshOverrides = null,
        IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame>? AnimatedMeshes = null);

    public partial class MeshPreviewControl
    {
        private const string vsSceneShaderComposite = @"
out vec2 vUv;
void main()
{
    vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    vUv = p;
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
}";

        private const string fsSceneShaderComposite = @"
in vec2 vUv;
uniform sampler2D uColor;
uniform sampler2D uDepth;
out vec4 fragColor;
void main()
{
    vec2 uv = vec2(vUv.x, 1.0 - vUv.y);
    float depth = texture(uDepth, uv).r;
    if (depth >= 1.0)
    {
        discard;
    }
    vec4 color = texture(uColor, uv);
    fragColor = vec4(color.rgb, 1.0);
    gl_FragDepth = depth;
}";

        private const string fsSceneShaderTransparentComposite = @"
in vec2 vUv;
uniform sampler2D uColor;
uniform sampler2D uDepth;
out vec4 fragColor;
void main()
{
    vec2 uv = vec2(vUv.x, 1.0 - vUv.y);
    float depth = texture(uDepth, uv).r;
    vec4 color = texture(uColor, uv);
    if (depth >= 1.0 || (color.a <= 0.002 && max(max(color.r, color.g), color.b) <= 0.002))
    {
        discard;
    }
    fragColor = color;
    gl_FragDepth = depth;
}";

        private (System.Numerics.Matrix4x4 View, System.Numerics.Matrix4x4 Projection, System.Numerics.Vector3 Eye)? lastScene3DShaderCamera;
        private Scene3DShaderFrame? pendingScene3DShaderFrame;
        private Scene3DShaderFrame? uploadedScene3DShaderFrame;
        private int sceneShaderCompositeProgram;
        private int sceneShaderTransparentCompositeProgram;
        private int sceneShaderCompositeVao;
        private int sceneShaderColorTexture;
        private int sceneShaderDepthTexture;
        private int sceneShaderTransparentColorTexture;
        private int sceneShaderTransparentDepthTexture;
        private bool sceneShaderCompositeFailed;

        public void SetScene3DShaderFrame(Scene3DShaderFrame? frame)
        {
            lock (scene3DUploadLock)
            {
                pendingScene3DShaderFrame = frame;
            }

            RequestNextFrameRendering();
        }

        public Scene3DShaderViewRequest? CaptureScene3DShaderViewRequest()
        {
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            var camera = lastScene3DShaderCamera;
            if (snapshot == null || vm == null || camera == null || !isScene3DMode)
            {
                return null;
            }

            double scale = global::Avalonia.Controls.TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            int width = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scale));
            int height = Math.Max(1, (int)Math.Ceiling(Bounds.Height * scale));
            Scene3DLiveTransformOverride[] overrides;
            int sessionVersion;
            int animationVersion;
            MaterialLivePreviewOverride? liveMaterial;
            HashSet<Scene3DEditKey>? sessionMaterialKeys;
            HashSet<int>? sessionTextureIndices;
            Dictionary<int, Scene3DMeshGeometryPayload>? sessionMeshOverrides;
            IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame> animatedMeshes;
            lock (scene3DUploadLock)
            {
                overrides = EffectiveSceneTransformOverridesLocked();
                SnapshotSceneShaderSessionOverridesLocked(
                    out sessionVersion,
                    out liveMaterial,
                    out sessionMaterialKeys,
                    out sessionTextureIndices,
                    out sessionMeshOverrides);
                SnapshotSceneAnimationMeshesLocked(out animationVersion, out animatedMeshes);
            }

            int overrideVersion = HashCode.Combine(sessionVersion, animationVersion, liveMaterial);
            var (view, projection, eye) = camera.Value;
            var frustum = ViewFrustum.FromViewProjection(view * projection);
            var filters = vm.CreateFilterOptions();
            var visible = new List<Scene3DShaderViewItem>();
            HashSet<int>? liveEditedItems = null;
            foreach (var item in snapshot.Items)
            {
                if (item == null || item.IsCollider)
                {
                    continue;
                }

                var transformOverride = overrides.Length > 0 ? FindTransformOverrideForItem(item, overrides) : null;
                var world = item.WorldMatrix;
                var min = item.WorldMin;
                var max = item.WorldMax;
                bool active = item.IsActive;
                if (transformOverride != null)
                {
                    ComputeEffectiveWorldBounds(item, snapshot, transformOverride, out world, out min, out max, out active);
                }

                bool passes = transformOverride != null
                    ? PassesFilterWithOverride(item, filters, active)
                    : Scene3DSceneBuilder.PassesFilter(item, filters);
                bool hasAnimatedMesh = animatedMeshes.ContainsKey(item.Index);
                if (!passes || !active || (!hasAnimatedMesh && !frustum.IntersectsAabb(min, max)))
                {
                    continue;
                }

                if (IsItemLiveEditedForShaderView(item, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                {
                    liveEditedItems ??= new HashSet<int>();
                    liveEditedItems.Add(item.Index);
                }

                var center = System.Numerics.Vector3.Transform((min + max) * 0.5f, view);
                visible.Add(new Scene3DShaderViewItem(item, world, -center.Z));
            }

            return new Scene3DShaderViewRequest(
                view,
                projection,
                eye,
                width,
                height,
                snapshot,
                visible,
                overrideVersion,
                liveEditedItems,
                sessionMeshOverrides,
                animatedMeshes.Count > 0 ? animatedMeshes : null);
        }

        private static bool IsItemLiveEditedForShaderView(
            Scene3DRenderItem item,
            MaterialLivePreviewOverride? liveMaterial,
            HashSet<Scene3DEditKey>? sessionMaterialKeys,
            HashSet<int>? sessionTextureIndices)
        {
            if (liveMaterial != null && MaterialLivePreviewService.MatchesSceneItem(item, liveMaterial))
            {
                return true;
            }

            if (sessionMaterialKeys != null && item.MaterialPathId != 0
                && sessionMaterialKeys.Contains(Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId)))
            {
                return true;
            }

            if (sessionTextureIndices != null && (
                sessionTextureIndices.Contains(item.TextureIndex)
                || sessionTextureIndices.Contains(item.NormalTextureIndex)
                || sessionTextureIndices.Contains(item.MaskTextureIndex)
                || sessionTextureIndices.Contains(item.EmissionTextureIndex)))
            {
                return true;
            }

            return false;
        }

        private Scene3DShaderFrame? CompositeScene3DShaderFrame(
            System.Numerics.Matrix4x4 view,
            System.Numerics.Matrix4x4 projection,
            System.Numerics.Vector3 eye)
        {
            lastScene3DShaderCamera = (view, projection, eye);
            Scene3DShaderFrame? frame;
            lock (scene3DUploadLock)
            {
                frame = pendingScene3DShaderFrame;
            }

            if (frame == null || frame.RenderedItemIndices.Count == 0 || sceneShaderCompositeFailed || !EnsureSceneShaderCompositeProgram())
            {
                return null;
            }

            if (!ReferenceEquals(uploadedScene3DShaderFrame, frame))
            {
                UploadSceneShaderTexture(ref sceneShaderColorTexture, frame.Width, frame.Height, PixelInternalFormat.Rgba8, PixelFormat.Rgba, PixelType.UnsignedByte, frame.RgbaPixels);
                UploadSceneShaderTexture(ref sceneShaderDepthTexture, frame.Width, frame.Height, PixelInternalFormat.R32f, PixelFormat.Red, PixelType.Float, frame.Depth);
                if (frame.TransparentRgbaPixels != null && frame.TransparentDepth != null)
                {
                    UploadSceneShaderTexture(ref sceneShaderTransparentColorTexture, frame.Width, frame.Height, PixelInternalFormat.Rgba8, PixelFormat.Rgba, PixelType.UnsignedByte, frame.TransparentRgbaPixels);
                    UploadSceneShaderTexture(ref sceneShaderTransparentDepthTexture, frame.Width, frame.Height, PixelInternalFormat.R32f, PixelFormat.Red, PixelType.Float, frame.TransparentDepth);
                }
                uploadedScene3DShaderFrame = frame;
            }

            GL.UseProgram(sceneShaderCompositeProgram);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, sceneShaderColorTexture);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, sceneShaderDepthTexture);
            GL.Uniform1(GL.GetUniformLocation(sceneShaderCompositeProgram, "uColor"), 0);
            GL.Uniform1(GL.GetUniformLocation(sceneShaderCompositeProgram, "uDepth"), 1);
            GL.Disable(EnableCap.Blend);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.DepthMask(true);
            GL.Disable(EnableCap.CullFace);
            GL.BindVertexArray(sceneShaderCompositeVao);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            GL.BindVertexArray(0);
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, 0);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, 0);
            GL.UseProgram(0);
            return frame;
        }

        private void CompositeScene3DShaderTransparentFrame(Scene3DShaderFrame? frame)
        {
            if (frame == null
                || frame.TransparentRgbaPixels == null
                || frame.TransparentDepth == null
                || sceneShaderCompositeFailed
                || sceneShaderTransparentCompositeProgram == 0
                || sceneShaderTransparentColorTexture == 0
                || sceneShaderTransparentDepthTexture == 0)
            {
                return;
            }

            GL.UseProgram(sceneShaderTransparentCompositeProgram);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, sceneShaderTransparentColorTexture);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, sceneShaderTransparentDepthTexture);
            GL.Uniform1(GL.GetUniformLocation(sceneShaderTransparentCompositeProgram, "uColor"), 0);
            GL.Uniform1(GL.GetUniformLocation(sceneShaderTransparentCompositeProgram, "uDepth"), 1);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Lequal);
            GL.DepthMask(false);
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
            GL.Disable(EnableCap.CullFace);
            GL.BindVertexArray(sceneShaderCompositeVao);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            GL.BindVertexArray(0);
            GL.DepthMask(true);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, 0);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, 0);
            GL.UseProgram(0);
        }

        private bool EnsureSceneShaderCompositeProgram()
        {
            if (sceneShaderCompositeProgram != 0 && sceneShaderTransparentCompositeProgram != 0)
            {
                return true;
            }

            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision highp float;" : string.Empty;
                sceneShaderCompositeProgram = CreateShaderProgram(glslVersion, precision, vsSceneShaderComposite, fsSceneShaderComposite, nameof(sceneShaderCompositeProgram));
                sceneShaderTransparentCompositeProgram = CreateShaderProgram(glslVersion, precision, vsSceneShaderComposite, fsSceneShaderTransparentComposite, nameof(sceneShaderTransparentCompositeProgram));
                sceneShaderCompositeVao = GL.GenVertexArray();
                return true;
            }
            catch (Exception ex)
            {
                sceneShaderCompositeFailed = true;
                if (sceneShaderCompositeProgram != 0)
                {
                    GL.DeleteProgram(sceneShaderCompositeProgram);
                    sceneShaderCompositeProgram = 0;
                }
                if (sceneShaderTransparentCompositeProgram != 0)
                {
                    GL.DeleteProgram(sceneShaderTransparentCompositeProgram);
                    sceneShaderTransparentCompositeProgram = 0;
                }
                GpuErrorOccurred?.Invoke($"Scene shader view could not start: {ex.Message}");
                return false;
            }
        }

        private static void UploadSceneShaderTexture<T>(ref int texture, int width, int height, PixelInternalFormat internalFormat, PixelFormat format, PixelType type, T[] pixels)
            where T : struct
        {
            if (texture == 0)
            {
                texture = GL.GenTexture();
                GL.BindTexture(TextureTarget.Texture2D, texture);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            }

            GL.BindTexture(TextureTarget.Texture2D, texture);
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
            GL.TexImage2D(TextureTarget.Texture2D, 0, internalFormat, width, height, 0, format, type, pixels);
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
        }

        private void CleanupSceneShaderComposite()
        {
            if (sceneShaderCompositeProgram != 0)
            {
                GL.DeleteProgram(sceneShaderCompositeProgram);
                sceneShaderCompositeProgram = 0;
            }

            if (sceneShaderTransparentCompositeProgram != 0)
            {
                GL.DeleteProgram(sceneShaderTransparentCompositeProgram);
                sceneShaderTransparentCompositeProgram = 0;
            }

            if (sceneShaderCompositeVao != 0)
            {
                GL.DeleteVertexArray(sceneShaderCompositeVao);
                sceneShaderCompositeVao = 0;
            }

            DeleteTextureIfCreated(ref sceneShaderColorTexture);
            DeleteTextureIfCreated(ref sceneShaderDepthTexture);
            DeleteTextureIfCreated(ref sceneShaderTransparentColorTexture);
            DeleteTextureIfCreated(ref sceneShaderTransparentDepthTexture);
            uploadedScene3DShaderFrame = null;
            sceneShaderCompositeFailed = false;
        }
    }
}
