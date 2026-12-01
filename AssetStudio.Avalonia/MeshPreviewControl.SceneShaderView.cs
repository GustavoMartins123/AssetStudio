#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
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
        IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame>? AnimatedMeshes = null,
        bool IsInteractiveQuality = false);

    public partial class MeshPreviewControl
    {
        public const int SceneCameraSettleDelayMs = 150;
        internal const int SceneShaderMaxSettledLongEdge = 1920;
        internal const int SceneShaderMaxInteractiveLongEdge = 960;
        internal const double SceneShaderInteractiveScale = 0.5;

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

        private readonly struct SceneShaderCaptureCandidate
        {
            public SceneShaderCaptureCandidate(
                Scene3DRenderItem item,
                System.Numerics.Matrix4x4 world,
                System.Numerics.Vector3 boundsCenter,
                bool hasTransformOverride,
                bool hasAnimatedMesh)
            {
                Item = item;
                World = world;
                BoundsCenter = boundsCenter;
                HasTransformOverride = hasTransformOverride;
                HasAnimatedMesh = hasAnimatedMesh;
            }

            public Scene3DRenderItem Item { get; }
            public System.Numerics.Matrix4x4 World { get; }
            public System.Numerics.Vector3 BoundsCenter { get; }
            public bool HasTransformOverride { get; }
            public bool HasAnimatedMesh { get; }
        }

        private (System.Numerics.Matrix4x4 View, System.Numerics.Matrix4x4 Projection, System.Numerics.Vector3 Eye)? lastScene3DShaderCamera;
        private Scene3DShaderFrame? pendingScene3DShaderFrame;
        private Scene3DShaderFrame? uploadedScene3DShaderFrame;
        private bool pendingReleaseSceneShaderTextures;
        private int sceneShaderCompositeProgram;
        private int sceneShaderTransparentCompositeProgram;
        private int uniformSceneShaderColor = -1;
        private int uniformSceneShaderDepth = -1;
        private int uniformSceneShaderTransparentColor = -1;
        private int uniformSceneShaderTransparentDepth = -1;
        private int sceneShaderCompositeVao;
        private int sceneShaderColorTexture;
        private int sceneShaderColorTexWidth;
        private int sceneShaderColorTexHeight;
        private int sceneShaderDepthTexture;
        private int sceneShaderDepthTexWidth;
        private int sceneShaderDepthTexHeight;
        private int sceneShaderTransparentColorTexture;
        private int sceneShaderTransparentColorTexWidth;
        private int sceneShaderTransparentColorTexHeight;
        private int sceneShaderTransparentDepthTexture;
        private int sceneShaderTransparentDepthTexWidth;
        private int sceneShaderTransparentDepthTexHeight;
        private bool sceneShaderCompositeFailed;

        private long sceneShaderDirtyVersion;
        private int lastObservedSessionOverridesVersion;
        private int lastObservedAnimationMeshVersion;
        private Scene3DLiveTransformOverride[]? lastObservedLiveTransformOverrides;
        private Scene3DLiveTransformOverride[]? lastObservedAnimationTransformOverrides;
        private long lastSceneCameraMoveTimestamp;
        private volatile bool isSceneCameraPointerDragging;

        public long SceneShaderDirtyVersion
        {
            get
            {
                SyncExternalSceneShaderDirtyState();
                return Volatile.Read(ref sceneShaderDirtyVersion);
            }
        }

        public long LastSceneCameraMoveTimestamp => Volatile.Read(ref lastSceneCameraMoveTimestamp);

        public bool IsSceneCameraMoving
        {
            get
            {
                if (!isScene3DMode)
                {
                    return false;
                }

                if (isSceneCameraPointerDragging || (IsFreeCameraActive && pressedFlyKeys.Count > 0))
                {
                    return true;
                }

                return IsWithinSceneCameraSettleWindow(Volatile.Read(ref lastSceneCameraMoveTimestamp));
            }
        }

        public bool IsScene3DRenderingPaused =>
            !isScene3DMode || scene3DSuspendedByHiddenTab || !IsVisible;

        internal void MarkSceneShaderDirty()
        {
            Interlocked.Increment(ref sceneShaderDirtyVersion);
        }

        private void NotifySceneCameraMoved(bool pointerDrag = false)
        {
            if (!isScene3DMode)
            {
                return;
            }

            if (pointerDrag)
            {
                isSceneCameraPointerDragging = true;
            }

            Volatile.Write(ref lastSceneCameraMoveTimestamp, Stopwatch.GetTimestamp());
            MarkSceneShaderDirty();
        }

        private void ResetSceneCameraMoveTimestamp()
        {
            Volatile.Write(ref lastSceneCameraMoveTimestamp, 0);
        }

        private void SyncExternalSceneShaderDirtyState()
        {
            bool changed = false;
            lock (scene3DUploadLock)
            {
                if (sessionOverridesVersion != lastObservedSessionOverridesVersion)
                {
                    lastObservedSessionOverridesVersion = sessionOverridesVersion;
                    changed = true;
                }

                if (sceneAnimationMeshVersion != lastObservedAnimationMeshVersion)
                {
                    lastObservedAnimationMeshVersion = sceneAnimationMeshVersion;
                    changed = true;
                }

                if (!ReferenceEquals(activeSceneLiveTransformOverrides, lastObservedLiveTransformOverrides))
                {
                    lastObservedLiveTransformOverrides = activeSceneLiveTransformOverrides;
                    changed = true;
                }

                if (!ReferenceEquals(activeSceneAnimationTransformOverrides, lastObservedAnimationTransformOverrides))
                {
                    lastObservedAnimationTransformOverrides = activeSceneAnimationTransformOverrides;
                    changed = true;
                }
            }

            if (changed)
            {
                Interlocked.Increment(ref sceneShaderDirtyVersion);
            }
        }

        internal static bool IsWithinSceneCameraSettleWindow(long lastMoveTimestamp, long nowTimestamp = 0)
        {
            if (lastMoveTimestamp <= 0)
            {
                return false;
            }

            long now = nowTimestamp > 0 ? nowTimestamp : Stopwatch.GetTimestamp();
            long elapsedTicks = now - lastMoveTimestamp;
            if (elapsedTicks < 0)
            {
                return false;
            }

            return elapsedTicks * 1000.0 / Stopwatch.Frequency < SceneCameraSettleDelayMs;
        }

        internal static (int Width, int Height) ComputeSceneShaderTargetSize(
            double logicalWidth,
            double logicalHeight,
            double renderScaling,
            bool isInteractiveQuality)
        {
            double safeLogicalW = double.IsFinite(logicalWidth) && logicalWidth > 0 ? logicalWidth : 1.0;
            double safeLogicalH = double.IsFinite(logicalHeight) && logicalHeight > 0 ? logicalHeight : 1.0;
            double baseScale = double.IsFinite(renderScaling) && renderScaling > 0
                ? Math.Min(1.0, renderScaling)
                : 1.0;

            double targetW = safeLogicalW * baseScale;
            double targetH = safeLogicalH * baseScale;

            if (isInteractiveQuality)
            {
                targetW *= SceneShaderInteractiveScale;
                targetH *= SceneShaderInteractiveScale;
            }

            int maxLongEdge = isInteractiveQuality
                ? SceneShaderMaxInteractiveLongEdge
                : SceneShaderMaxSettledLongEdge;

            double longEdge = Math.Max(targetW, targetH);
            if (longEdge > maxLongEdge)
            {
                double clampFactor = maxLongEdge / longEdge;
                targetW *= clampFactor;
                targetH *= clampFactor;
            }

            int width = Math.Max(1, (int)Math.Round(targetW, MidpointRounding.AwayFromZero));
            int height = Math.Max(1, (int)Math.Round(targetH, MidpointRounding.AwayFromZero));
            return (width, height);
        }

        public void SetScene3DShaderFrame(Scene3DShaderFrame? frame)
        {
            lock (scene3DUploadLock)
            {
                pendingScene3DShaderFrame = frame;
                pendingReleaseSceneShaderTextures = frame == null;
            }

            RequestNextFrameRendering();
        }

        public Scene3DShaderViewRequest? CaptureScene3DShaderViewRequest()
        {
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            var camera = lastScene3DShaderCamera;
            if (snapshot == null || vm == null || camera == null || IsScene3DRenderingPaused)
            {
                return null;
            }

            double scale = global::Avalonia.Controls.TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            bool isInteractiveQuality = IsSceneCameraMoving;
            var (width, height) = ComputeSceneShaderTargetSize(Bounds.Width, Bounds.Height, scale, isInteractiveQuality);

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
            var viewProj = view * projection;
            var frustum = ViewFrustum.FromViewProjection(viewProj);
            var filters = vm.CreateFilterOptions();

            bool useOcclusion = filters.EnableOcclusionCulling;
            var candidates = new List<SceneShaderCaptureCandidate>();
            List<Scene3DRenderItem>? occluderCandidates = useOcclusion ? new List<Scene3DRenderItem>() : null;

            foreach (var item in snapshot.Items)
            {
                if (item == null || item.IsCollider)
                {
                    continue;
                }

                var transformOverride = overrides.Length > 0 ? FindTransformOverrideForItem(item, overrides) : null;
                bool hasTransformOverride = transformOverride != null;
                var world = item.WorldMatrix;
                var min = item.WorldMin;
                var max = item.WorldMax;
                bool active = item.IsActive;
                if (hasTransformOverride)
                {
                    ComputeEffectiveWorldBounds(item, snapshot, transformOverride, out world, out min, out max, out active);
                }

                bool passes = hasTransformOverride
                    ? PassesFilterWithOverride(item, filters, active)
                    : Scene3DSceneBuilder.PassesFilter(item, filters);
                bool hasAnimatedMesh = animatedMeshes.ContainsKey(item.Index);
                if (!passes || !active || (!hasAnimatedMesh && filters.EnableFrustumCulling && !frustum.IntersectsAabb(min, max)))
                {
                    continue;
                }

                candidates.Add(new SceneShaderCaptureCandidate(
                    item,
                    world,
                    (min + max) * 0.5f,
                    hasTransformOverride,
                    hasAnimatedMesh));
                occluderCandidates?.Add(item);
            }

            var visible = new List<Scene3DShaderViewItem>(candidates.Count);
            HashSet<int>? liveEditedItems = null;

            if (useOcclusion && candidates.Count > 0)
            {
                float viewportW = (float)Math.Max(1.0, Bounds.Width);
                float viewportH = (float)Math.Max(1.0, Bounds.Height);
                int currentMeshVersion = Volatile.Read(ref sceneOccluderMeshVersion);
                var occluders = sceneOccluderMeshes;
                var texAlpha = sceneGpuTextureHasAlpha;

                lock (sceneOcclusionCullerLock)
                {
                    bool cullerMatches = sceneOcclusionCullerValid
                        && ReferenceEquals(sceneOcclusionCullerSnapshot, snapshot)
                        && sceneOcclusionCullerViewProj == viewProj
                        && MathF.Abs(sceneOcclusionCullerViewportWidth - viewportW) <= 0.5f
                        && MathF.Abs(sceneOcclusionCullerViewportHeight - viewportH) <= 0.5f
                        && sceneOcclusionCullerMeshVersion == currentMeshVersion;

                    if (!cullerMatches)
                    {
                        sceneOcclusionCuller.BeginFrame(viewProj, eye, sceneFreeCamera.NearPlane, viewportW, viewportH);
                        if (occluders != null && occluderCandidates != null)
                        {
                            sceneOcclusionCuller.RasterizeOccluders(occluderCandidates, occluders, texAlpha);
                        }

                        sceneOcclusionCullerSnapshot = snapshot;
                        sceneOcclusionCullerViewProj = viewProj;
                        sceneOcclusionCullerViewportWidth = viewportW;
                        sceneOcclusionCullerViewportHeight = viewportH;
                        sceneOcclusionCullerMeshVersion = currentMeshVersion;
                        sceneOcclusionCullerValid = true;
                    }

                    for (int i = 0; i < candidates.Count; i++)
                    {
                        var candidate = candidates[i];
                        if (!candidate.HasTransformOverride
                            && !candidate.HasAnimatedMesh
                            && sceneOcclusionCuller.IsOccluded(candidate.Item, enableSmallFeatureCulling: true))
                        {
                            continue;
                        }

                        if (IsItemLiveEditedForShaderView(candidate.Item, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                        {
                            liveEditedItems ??= new HashSet<int>();
                            liveEditedItems.Add(candidate.Item.Index);
                        }

                        var center = System.Numerics.Vector3.Transform(candidate.BoundsCenter, view);
                        visible.Add(new Scene3DShaderViewItem(candidate.Item, candidate.World, -center.Z));
                    }
                }
            }
            else
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    var candidate = candidates[i];
                    if (IsItemLiveEditedForShaderView(candidate.Item, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                    {
                        liveEditedItems ??= new HashSet<int>();
                        liveEditedItems.Add(candidate.Item.Index);
                    }

                    var center = System.Numerics.Vector3.Transform(candidate.BoundsCenter, view);
                    visible.Add(new Scene3DShaderViewItem(candidate.Item, candidate.World, -center.Z));
                }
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
                animatedMeshes.Count > 0 ? animatedMeshes : null,
                isInteractiveQuality);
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
            bool cameraChanged = !lastScene3DShaderCamera.HasValue
                || lastScene3DShaderCamera.Value.View != view
                || lastScene3DShaderCamera.Value.Projection != projection
                || lastScene3DShaderCamera.Value.Eye != eye;
            if (cameraChanged)
            {
                lastScene3DShaderCamera = (view, projection, eye);
                MarkSceneShaderDirty();
            }

            TryReleasePendingSceneShaderTextures();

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
                UploadSceneShaderTexture(
                    ref sceneShaderColorTexture,
                    ref sceneShaderColorTexWidth,
                    ref sceneShaderColorTexHeight,
                    frame.Width,
                    frame.Height,
                    PixelInternalFormat.Rgba8,
                    PixelFormat.Rgba,
                    PixelType.UnsignedByte,
                    linearFilter: true,
                    frame.RgbaPixels);
                UploadSceneShaderTexture(
                    ref sceneShaderDepthTexture,
                    ref sceneShaderDepthTexWidth,
                    ref sceneShaderDepthTexHeight,
                    frame.Width,
                    frame.Height,
                    PixelInternalFormat.R32f,
                    PixelFormat.Red,
                    PixelType.Float,
                    linearFilter: false,
                    frame.Depth);
                if (frame.TransparentRgbaPixels != null && frame.TransparentDepth != null)
                {
                    UploadSceneShaderTexture(
                        ref sceneShaderTransparentColorTexture,
                        ref sceneShaderTransparentColorTexWidth,
                        ref sceneShaderTransparentColorTexHeight,
                        frame.Width,
                        frame.Height,
                        PixelInternalFormat.Rgba8,
                        PixelFormat.Rgba,
                        PixelType.UnsignedByte,
                        linearFilter: true,
                        frame.TransparentRgbaPixels);
                    UploadSceneShaderTexture(
                        ref sceneShaderTransparentDepthTexture,
                        ref sceneShaderTransparentDepthTexWidth,
                        ref sceneShaderTransparentDepthTexHeight,
                        frame.Width,
                        frame.Height,
                        PixelInternalFormat.R32f,
                        PixelFormat.Red,
                        PixelType.Float,
                        linearFilter: false,
                        frame.TransparentDepth);
                }
                uploadedScene3DShaderFrame = frame;
            }

            GL.UseProgram(sceneShaderCompositeProgram);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, sceneShaderColorTexture);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, sceneShaderDepthTexture);
            if (uniformSceneShaderColor >= 0) GL.Uniform1(uniformSceneShaderColor, 0);
            if (uniformSceneShaderDepth >= 0) GL.Uniform1(uniformSceneShaderDepth, 1);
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
            if (uniformSceneShaderTransparentColor >= 0) GL.Uniform1(uniformSceneShaderTransparentColor, 0);
            if (uniformSceneShaderTransparentDepth >= 0) GL.Uniform1(uniformSceneShaderTransparentDepth, 1);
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
                uniformSceneShaderColor = GL.GetUniformLocation(sceneShaderCompositeProgram, "uColor");
                uniformSceneShaderDepth = GL.GetUniformLocation(sceneShaderCompositeProgram, "uDepth");
                sceneShaderTransparentCompositeProgram = CreateShaderProgram(glslVersion, precision, vsSceneShaderComposite, fsSceneShaderTransparentComposite, nameof(sceneShaderTransparentCompositeProgram));
                uniformSceneShaderTransparentColor = GL.GetUniformLocation(sceneShaderTransparentCompositeProgram, "uColor");
                uniformSceneShaderTransparentDepth = GL.GetUniformLocation(sceneShaderTransparentCompositeProgram, "uDepth");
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
                uniformSceneShaderColor = -1;
                uniformSceneShaderDepth = -1;
                uniformSceneShaderTransparentColor = -1;
                uniformSceneShaderTransparentDepth = -1;
                GpuErrorOccurred?.Invoke($"Scene shader view could not start: {ex.Message}");
                return false;
            }
        }

        private static void UploadSceneShaderTexture<T>(
            ref int texture,
            ref int allocatedWidth,
            ref int allocatedHeight,
            int width,
            int height,
            PixelInternalFormat internalFormat,
            PixelFormat format,
            PixelType type,
            bool linearFilter,
            T[] pixels)
            where T : struct
        {
            bool needsAllocation = texture == 0 || allocatedWidth != width || allocatedHeight != height;
            if (texture == 0)
            {
                texture = GL.GenTexture();
                GL.BindTexture(TextureTarget.Texture2D, texture);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)(linearFilter ? TextureMinFilter.Linear : TextureMinFilter.Nearest));
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)(linearFilter ? TextureMagFilter.Linear : TextureMagFilter.Nearest));
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            }
            else
            {
                GL.BindTexture(TextureTarget.Texture2D, texture);
            }

            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
            if (needsAllocation)
            {
                GL.TexImage2D(TextureTarget.Texture2D, 0, internalFormat, width, height, 0, format, type, pixels);
                allocatedWidth = width;
                allocatedHeight = height;
            }
            else
            {
                GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, width, height, format, type, pixels);
            }
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
        }

        private void TryReleasePendingSceneShaderTextures()
        {
            bool shouldRelease;
            lock (scene3DUploadLock)
            {
                shouldRelease = pendingReleaseSceneShaderTextures && pendingScene3DShaderFrame == null;
                if (shouldRelease)
                {
                    pendingReleaseSceneShaderTextures = false;
                }
            }

            if (shouldRelease)
            {
                ReleaseSceneShaderCompositeTextures();
            }
        }

        private void ReleaseSceneShaderCompositeTextures()
        {
            DeleteTextureIfCreated(ref sceneShaderColorTexture);
            DeleteTextureIfCreated(ref sceneShaderDepthTexture);
            DeleteTextureIfCreated(ref sceneShaderTransparentColorTexture);
            DeleteTextureIfCreated(ref sceneShaderTransparentDepthTexture);
            sceneShaderColorTexWidth = 0;
            sceneShaderColorTexHeight = 0;
            sceneShaderDepthTexWidth = 0;
            sceneShaderDepthTexHeight = 0;
            sceneShaderTransparentColorTexWidth = 0;
            sceneShaderTransparentColorTexHeight = 0;
            sceneShaderTransparentDepthTexWidth = 0;
            sceneShaderTransparentDepthTexHeight = 0;
            uploadedScene3DShaderFrame = null;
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

            uniformSceneShaderColor = -1;
            uniformSceneShaderDepth = -1;
            uniformSceneShaderTransparentColor = -1;
            uniformSceneShaderTransparentDepth = -1;

            if (sceneShaderCompositeVao != 0)
            {
                GL.DeleteVertexArray(sceneShaderCompositeVao);
                sceneShaderCompositeVao = 0;
            }

            ReleaseSceneShaderCompositeTextures();
            sceneShaderCompositeFailed = false;
        }
    }
}
