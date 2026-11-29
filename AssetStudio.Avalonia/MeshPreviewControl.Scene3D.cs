#nullable enable
using System;
using System.Collections.Generic;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public partial class MeshPreviewControl
    {
        private const int SceneVertexFloatStride = 8; // 3 pos + 3 normal + 2 uv
        private const int SceneVertexByteStride = SceneVertexFloatStride * sizeof(float); // 32 bytes
        private const int InstanceFloatStride = 32; // 16 mat4 + 4 tint + 4 uvScaleOffset + 4 pbrParams + 4 emissionAndMode
        private const int InstanceByteStride = InstanceFloatStride * sizeof(float); // 128 bytes

        internal sealed class PreparedUniqueMeshCpu
        {
            public float[] InterleavedPosNormUv = Array.Empty<float>(); // [px,py,pz, nx,ny,nz, u,v] * vCount
            public int[] Indices = Array.Empty<int>();
            public Scene3DOccluderMesh? OccluderMesh;
        }

        private readonly struct SceneDrawSpan
        {
            public SceneDrawSpan(int meshIndex, int texIndex, int baseInstance, int count, float minDistSq)
            {
                MeshIndex = meshIndex;
                TexIndex = texIndex;
                BaseInstance = baseInstance;
                Count = count;
                MinDistSq = minDistSq;
            }

            public int MeshIndex { get; }
            public int TexIndex { get; }
            public int BaseInstance { get; }
            public int Count { get; }
            public float MinDistSq { get; }
        }

        private sealed class SceneUniqueGpuMesh
        {
            public int Vao;
            public int VertexVbo;
            public int ElementEbo;
            public int IndexCount;
        }

        private readonly struct PendingScene3DTextureUpload
        {
            public PendingScene3DTextureUpload(int loadId, int textureIndex, byte[] rgba, int width, int height, bool preserveAlpha)
            {
                LoadId = loadId;
                TextureIndex = textureIndex;
                Rgba = rgba;
                Width = width;
                Height = height;
                PreserveAlpha = preserveAlpha;
            }

            public int LoadId { get; }
            public int TextureIndex { get; }
            public byte[] Rgba { get; }
            public int Width { get; }
            public int Height { get; }
            public bool PreserveAlpha { get; }
        }

        private static readonly Comparison<SceneDrawSpan> CompareSpanFrontToBack =
            static (a, b) => a.MinDistSq.CompareTo(b.MinDistSq);

        private static readonly Comparison<SceneDrawSpan> CompareSpanBackToFront =
            static (a, b) => b.MinDistSq.CompareTo(a.MinDistSq);

        private readonly object scene3DUploadLock = new();
        private bool isScene3DMode;
        private bool hasPendingScene3DUpload;
        private bool pendingResetSceneTextures;
        private int uploadedSceneTextureLoadId;
        private PreparedUniqueMeshCpu[]? pendingScene3DCpuMeshes;
        private readonly List<PendingScene3DTextureUpload> pendingScene3DTextureUploads = new();
        private SceneUniqueGpuMesh[]? sceneUniqueGpuMeshes;
        private Scene3DOccluderMesh?[]? sceneOccluderMeshes;
        private readonly Scene3DOcclusionCuller sceneOcclusionCuller = new();
        private int[]? sceneGpuTextureIds;
        private bool[]? sceneGpuTextureHasAlpha;
        private int sceneInstanceVbo;
        private int sceneInstanceVboCapacityInstances;
        private float[] sceneInstanceScratch = Array.Empty<float>();
        private readonly List<Scene3DRenderItem> sceneFrustumVisibleScratch = new(1024);
        private readonly Dictionary<(int MeshIndex, int TexIndex), List<Scene3DRenderItem>> sceneOpaqueCullableBuckets = new();
        private readonly Dictionary<(int MeshIndex, int TexIndex), List<Scene3DRenderItem>> sceneOpaqueDoubleSidedBuckets = new();
        private readonly Dictionary<(int MeshIndex, int TexIndex), List<Scene3DRenderItem>> sceneOverlayBuckets = new();
        private readonly List<SceneDrawSpan> sceneOpaqueCullableSpansScratch = new();
        private readonly List<SceneDrawSpan> sceneOpaqueDoubleSidedSpansScratch = new();
        private readonly List<SceneDrawSpan> sceneOverlaySpansScratch = new();

        private Scene3DPreviewSnapshot? activeSceneSnapshot;
        private Scene3DPreviewViewModel? activeSceneViewModel;
        private readonly FreeFlyCameraState sceneFreeCamera = new();
        private int lastReportedVisible = -1;
        private int lastReportedFrustumCulled = -1;
        private int lastReportedOcclusionCulled = -1;
        private int lastReportedFilterCulled = -1;
        private int scene3DLoadCounter;

        // Orbit-mode angles when Free Cam checkbox is unchecked
        private float sceneOrbitYaw = 0.65f;
        private float sceneOrbitPitch = 0.42f;
        private float sceneOrbitDistance = 25f;
        private System.Numerics.Vector3 sceneOrbitTarget = System.Numerics.Vector3.Zero;

        internal bool IsFreeCameraActive => isScene3DMode && (activeSceneViewModel?.IsFreeCameraEnabled ?? true);

        public void LoadFullScene3D(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(viewModel);

            StopSceneFlyTimer();
            ClearAvatarPreviewState();
            ClearMeshPreviewSource();
            ApplyMaterialResetState(resetMaterialOverrides: true);

            activeSceneSnapshot = snapshot;
            activeSceneViewModel = viewModel;
            isScene3DMode = true;
            lastReportedVisible = -1;
            lastReportedFrustumCulled = -1;
            lastReportedOcclusionCulled = -1;
            lastReportedFilterCulled = -1;

            ApplySceneCameraFocus(snapshot, viewModel);

            int loadId = ++scene3DLoadCounter;
            ++meshLoadCounter;

            lock (scene3DUploadLock)
            {
                pendingScene3DTextureUploads.Clear();
                pendingResetSceneTextures = true;
            }

            // Prepare ONLY unique meshes (deduplicated ~100-1,200 instead of 6,000+ instances!) on background thread
            System.Threading.Tasks.Task.Run(() =>
            {
                var uniqueList = snapshot.UniqueMeshes;
                var prepared = new PreparedUniqueMeshCpu[uniqueList.Count];

                for (int u = 0; u < uniqueList.Count; u++)
                {
                    if (loadId != scene3DLoadCounter) return;
                    prepared[u] = BuildUniqueMeshCpuPayload(uniqueList[u]);
                }

                if (loadId != scene3DLoadCounter) return;

                lock (scene3DUploadLock)
                {
                    pendingScene3DCpuMeshes = prepared;
                    hasPendingScene3DUpload = true;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (loadId != scene3DLoadCounter || !isScene3DMode) return;
                    RequestNextFrameRendering();
                    MeshGeometryLoaded?.Invoke(false);
                });
            });
        }

        /// <summary>
        /// Streams decoded RGBA textures from the existing preview texture pipeline onto the GPU
        /// incrementally while the user is already navigating the 3D scene.
        /// </summary>
        public void ApplyScene3DTextureBatch(
            Scene3DPreviewSnapshot expectedSnapshot,
            IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch)
        {
            if (expectedSnapshot == null || batch == null || batch.Count == 0)
            {
                return;
            }

            lock (scene3DUploadLock)
            {
                if (!isScene3DMode || !ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                {
                    return;
                }

                int currentLoadId = scene3DLoadCounter;
                for (int i = 0; i < batch.Count; i++)
                {
                    var item = batch[i];
                    if (item.TextureIndex >= 0 && item.Rgba is { Length: > 0 } && item.Width > 0 && item.Height > 0)
                    {
                        pendingScene3DTextureUploads.Add(new PendingScene3DTextureUpload(
                            currentLoadId, item.TextureIndex, item.Rgba, item.Width, item.Height, item.PreserveAlpha));
                    }
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (isScene3DMode && ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                {
                    RequestNextFrameRendering();
                }
            }, DispatcherPriority.Render);
        }

        private void ApplySceneCameraFocus(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
        {
            var fMin = snapshot.FocusBoundsMin;
            var fMax = snapshot.FocusBoundsMax;
            if ((fMax - fMin).LengthSquared() < 1e-6f)
            {
                fMin = snapshot.BoundsMin;
                fMax = snapshot.BoundsMax;
            }

            sceneFreeCamera.FocusBounds(fMin, fMax, snapshot.BoundsMin, snapshot.BoundsMax);
            sceneOrbitTarget = (fMin + fMax) * 0.5f;
            float radius = MathF.Max(1f, (fMax - fMin).Length() * 0.5f);
            sceneOrbitDistance = Math.Clamp(radius * 1.5f, 3f, 400f);
            sceneOrbitYaw = 0.65f;
            sceneOrbitPitch = 0.42f;

            viewModel.CameraMoveSpeed = sceneFreeCamera.MoveSpeed;
            viewModel.UpdateCameraReadout(sceneFreeCamera.Position);
        }

        public void ResetSceneFreeCamera()
        {
            if (activeSceneSnapshot != null && activeSceneViewModel != null)
            {
                ApplySceneCameraFocus(activeSceneSnapshot, activeSceneViewModel);
                RequestNextFrameRendering();
            }
        }

        public void SyncScene3DSettingsFromViewModel()
        {
            if (!isScene3DMode || activeSceneViewModel == null) return;
            sceneFreeCamera.MoveSpeed = (float)activeSceneViewModel.CameraMoveSpeed;
            RequestNextFrameRendering();
        }

        internal void ClearScene3DMode()
        {
            StopSceneFlyTimer();
            isScene3DMode = false;
            activeSceneSnapshot = null;
            activeSceneViewModel = null;
            ++scene3DLoadCounter;
            lock (scene3DUploadLock)
            {
                pendingScene3DCpuMeshes = null;
                hasPendingScene3DUpload = false;
                pendingScene3DTextureUploads.Clear();
            }
        }

        private void CleanupScene3DMeshResources()
        {
            if (sceneUniqueGpuMeshes != null)
            {
                for (int i = 0; i < sceneUniqueGpuMeshes.Length; i++)
                {
                    var m = sceneUniqueGpuMeshes[i];
                    if (m == null) continue;
                    if (m.Vao != 0) GL.DeleteVertexArray(m.Vao);
                    if (m.VertexVbo != 0) GL.DeleteBuffer(m.VertexVbo);
                    if (m.ElementEbo != 0) GL.DeleteBuffer(m.ElementEbo);
                }
                sceneUniqueGpuMeshes = null;
            }

            sceneOccluderMeshes = null;

            if (sceneInstanceVbo != 0)
            {
                GL.DeleteBuffer(sceneInstanceVbo);
                sceneInstanceVbo = 0;
            }
            sceneInstanceVboCapacityInstances = 0;
        }

        private void CleanupScene3DTextureResources()
        {
            if (sceneGpuTextureIds != null)
            {
                for (int i = 0; i < sceneGpuTextureIds.Length; i++)
                {
                    if (sceneGpuTextureIds[i] != 0)
                    {
                        GL.DeleteTexture(sceneGpuTextureIds[i]);
                    }
                }
                sceneGpuTextureIds = null;
                sceneGpuTextureHasAlpha = null;
            }
            uploadedSceneTextureLoadId = 0;
        }

        private void CleanupScene3DGpuResources()
        {
            CleanupScene3DMeshResources();
            CleanupScene3DTextureResources();
        }

        private void TryUploadPendingScene3DMeshes()
        {
            PreparedUniqueMeshCpu[]? cpuMeshes = null;
            List<PendingScene3DTextureUpload>? texBatch = null;
            bool uploadMeshes = false;
            bool resetTextures = false;
            int currentLoadId = scene3DLoadCounter;
            int expectedTextureSlots = activeSceneSnapshot?.UniqueTextureCount ?? 0;

            lock (scene3DUploadLock)
            {
                if (pendingResetSceneTextures)
                {
                    resetTextures = true;
                    pendingResetSceneTextures = false;
                }

                if (hasPendingScene3DUpload)
                {
                    cpuMeshes = pendingScene3DCpuMeshes;
                    pendingScene3DCpuMeshes = null;
                    hasPendingScene3DUpload = false;
                    uploadMeshes = true;
                }

                if (pendingScene3DTextureUploads.Count > 0)
                {
                    texBatch = new List<PendingScene3DTextureUpload>(pendingScene3DTextureUploads);
                    pendingScene3DTextureUploads.Clear();
                }
            }

            // Reset GPU textures ONLY once when switching to a brand-new scene snapshot —
            // NEVER wipe textures that already streamed in for the current snapshot while meshes were building!
            if (resetTextures && uploadedSceneTextureLoadId != currentLoadId)
            {
                CleanupScene3DTextureResources();
                uploadedSceneTextureLoadId = currentLoadId;
                if (expectedTextureSlots > 0)
                {
                    sceneGpuTextureIds = new int[expectedTextureSlots];
                    sceneGpuTextureHasAlpha = new bool[expectedTextureSlots];
                }
            }

            if (uploadMeshes)
            {
                CleanupScene3DMeshResources();
                if (cpuMeshes != null && cpuMeshes.Length > 0)
                {
                    const int initialInstanceCapacity = 1024;
                    GL.GenBuffers(1, out sceneInstanceVbo);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
                    GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(initialInstanceCapacity * InstanceByteStride), IntPtr.Zero, BufferUsageHint.StreamDraw);
                    sceneInstanceVboCapacityInstances = initialInstanceCapacity;

                    var gpuMeshes = new SceneUniqueGpuMesh[cpuMeshes.Length];
                    var occluderMeshes = new Scene3DOccluderMesh?[cpuMeshes.Length];
                    for (int i = 0; i < cpuMeshes.Length; i++)
                    {
                        var cpu = cpuMeshes[i];
                        if (cpu.InterleavedPosNormUv.Length == 0 || cpu.Indices.Length < 3)
                        {
                            continue;
                        }

                        occluderMeshes[i] = cpu.OccluderMesh;

                        int meshVao = GL.GenVertexArray();
                        GL.BindVertexArray(meshVao);

                        int vbo = GL.GenBuffer();
                        GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
                        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(cpu.InterleavedPosNormUv.Length * sizeof(float)), cpu.InterleavedPosNormUv, BufferUsageHint.StaticDraw);
                        GL.EnableVertexAttribArray(0);
                        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 0);
                        GL.EnableVertexAttribArray(1);
                        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 3 * sizeof(float));
                        GL.EnableVertexAttribArray(2);
                        GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, SceneVertexByteStride, 6 * sizeof(float));

                        int ebo = GL.GenBuffer();
                        GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
                        GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(cpu.Indices.Length * sizeof(int)), cpu.Indices, BufferUsageHint.StaticDraw);

                        // Enable per-instance attribute slots (4..11) on this VAO with divisor = 1
                        GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
                        for (int col = 0; col < 4; col++)
                        {
                            int loc = 4 + col;
                            GL.EnableVertexAttribArray(loc);
                            GL.VertexAttribPointer(loc, 4, VertexAttribPointerType.Float, false, InstanceByteStride, col * 16);
                            GL.VertexAttribDivisor(loc, 1);
                        }
                        GL.EnableVertexAttribArray(8);
                        GL.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 64);
                        GL.VertexAttribDivisor(8, 1);
                        GL.EnableVertexAttribArray(9);
                        GL.VertexAttribPointer(9, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 80);
                        GL.VertexAttribDivisor(9, 1);
                        GL.EnableVertexAttribArray(10);
                        GL.VertexAttribPointer(10, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 96);
                        GL.VertexAttribDivisor(10, 1);
                        GL.EnableVertexAttribArray(11);
                        GL.VertexAttribPointer(11, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 112);
                        GL.VertexAttribDivisor(11, 1);

                        gpuMeshes[i] = new SceneUniqueGpuMesh
                        {
                            Vao = meshVao,
                            VertexVbo = vbo,
                            ElementEbo = ebo,
                            IndexCount = cpu.Indices.Length
                        };
                    }

                    GL.BindVertexArray(0);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                    sceneUniqueGpuMeshes = gpuMeshes;
                    sceneOccluderMeshes = occluderMeshes;
                }
            }

            if (texBatch != null && texBatch.Count > 0)
            {
                int maxIdx = expectedTextureSlots;
                for (int i = 0; i < texBatch.Count; i++)
                {
                    if (texBatch[i].LoadId == currentLoadId && texBatch[i].TextureIndex + 1 > maxIdx)
                    {
                        maxIdx = texBatch[i].TextureIndex + 1;
                    }
                }

                if (sceneGpuTextureIds == null || sceneGpuTextureIds.Length < maxIdx)
                {
                    var oldIds = sceneGpuTextureIds;
                    var oldAlpha = sceneGpuTextureHasAlpha;
                    sceneGpuTextureIds = new int[maxIdx];
                    sceneGpuTextureHasAlpha = new bool[maxIdx];
                    if (oldIds != null) Array.Copy(oldIds, sceneGpuTextureIds, oldIds.Length);
                    if (oldAlpha != null) Array.Copy(oldAlpha, sceneGpuTextureHasAlpha, oldAlpha.Length);
                }

                for (int i = 0; i < texBatch.Count; i++)
                {
                    var item = texBatch[i];
                    if (item.LoadId != currentLoadId || (uint)item.TextureIndex >= (uint)sceneGpuTextureIds.Length)
                    {
                        continue;
                    }

                    if (sceneGpuTextureIds[item.TextureIndex] != 0)
                    {
                        GL.DeleteTexture(sceneGpuTextureIds[item.TextureIndex]);
                    }

                    int texId = GL.GenTexture();
                    GL.BindTexture(TextureTarget.Texture2D, texId);
                    GL.TexImage2D(
                        TextureTarget.Texture2D,
                        0,
                        PixelInternalFormat.Rgba8,
                        item.Width,
                        item.Height,
                        0,
                        PixelFormat.Rgba,
                        PixelType.UnsignedByte,
                        item.Rgba);
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);

                    sceneGpuTextureIds[item.TextureIndex] = texId;
                    sceneGpuTextureHasAlpha![item.TextureIndex] = item.PreserveAlpha && HasTransparentPixels(item.Rgba);
                }

                GL.BindTexture(TextureTarget.Texture2D, 0);
            }
        }

        private void RenderFullScene3DInstancedPass()
        {
            var gpuMeshes = sceneUniqueGpuMeshes;
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            if (gpuMeshes == null || snapshot == null || vm == null || pgmSceneInstancedID == 0 || sceneInstanceVbo == 0)
            {
                return;
            }

            float width = (float)Math.Max(1.0, Bounds.Width);
            float height = (float)Math.Max(1.0, Bounds.Height);
            float aspect = width / height;

            System.Numerics.Matrix4x4 sysView;
            System.Numerics.Matrix4x4 sysProj;
            System.Numerics.Vector3 activeCamPos;

            if (vm.IsFreeCameraEnabled)
            {
                sceneFreeCamera.MoveSpeed = (float)vm.CameraMoveSpeed;
                sysView = sceneFreeCamera.ComputeViewMatrix();
                sysProj = sceneFreeCamera.ComputeProjectionMatrix(aspect);
                activeCamPos = sceneFreeCamera.Position;
            }
            else
            {
                float cosP = MathF.Cos(sceneOrbitPitch);
                var eye = sceneOrbitTarget + new System.Numerics.Vector3(
                    MathF.Sin(sceneOrbitYaw) * cosP * sceneOrbitDistance,
                    MathF.Sin(sceneOrbitPitch) * sceneOrbitDistance,
                    MathF.Cos(sceneOrbitYaw) * cosP * sceneOrbitDistance);
                sysView = System.Numerics.Matrix4x4.CreateLookAt(eye, sceneOrbitTarget, System.Numerics.Vector3.UnitY);
                sysProj = sceneFreeCamera.ComputeProjectionMatrix(aspect);
                activeCamPos = eye;
            }

            var sysViewProj = sysView * sysProj;
            ViewFrustum? frustum = vm.EnableFrustumCulling
                ? ViewFrustum.FromViewProjection(sysViewProj)
                : null;

            foreach (var list in sceneOpaqueCullableBuckets.Values) list.Clear();
            foreach (var list in sceneOpaqueDoubleSidedBuckets.Values) list.Clear();
            foreach (var list in sceneOverlayBuckets.Values) list.Clear();
            sceneFrustumVisibleScratch.Clear();

            var filters = vm.CreateFilterOptions();
            var items = snapshot.Items;
            int meshCount = gpuMeshes.Length;
            var gpuTextures = sceneGpuTextureIds;
            var gpuTexAlpha = sceneGpuTextureHasAlpha;
            int visibleOpaque = 0;
            int visibleOverlay = 0;
            int culledFrustum = 0;
            int culledOcclusion = 0;
            int culledFilter = 0;

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                int meshIdx = item.MeshIndex;
                if ((uint)meshIdx >= (uint)meshCount || gpuMeshes[meshIdx] == null)
                {
                    continue;
                }

                if (!Scene3DSceneBuilder.PassesFilter(item, filters))
                {
                    culledFilter++;
                    continue;
                }

                if (frustum.HasValue && !frustum.Value.IntersectsAabb(item.WorldMin, item.WorldMax))
                {
                    culledFrustum++;
                    continue;
                }

                sceneFrustumVisibleScratch.Add(item);
            }

            bool runOcclusion = vm.EnableOcclusionCulling && sceneFrustumVisibleScratch.Count > 0;
            if (runOcclusion)
            {
                sceneOcclusionCuller.BeginFrame(sysViewProj, activeCamPos, sceneFreeCamera.NearPlane, width, height);
                if (sceneOccluderMeshes != null)
                {
                    sceneOcclusionCuller.RasterizeOccluders(sceneFrustumVisibleScratch, sceneOccluderMeshes, gpuTexAlpha);
                }
            }

            for (int i = 0; i < sceneFrustumVisibleScratch.Count; i++)
            {
                var item = sceneFrustumVisibleScratch[i];
                if (runOcclusion && sceneOcclusionCuller.IsOccluded(item, enableSmallFeatureCulling: true))
                {
                    culledOcclusion++;
                    continue;
                }

                int effectiveTexIdx = (gpuTextures != null
                    && (uint)item.TextureIndex < (uint)gpuTextures.Length
                    && gpuTextures[item.TextureIndex] != 0)
                    ? item.TextureIndex
                    : -1;

                var bucketKey = (item.MeshIndex, effectiveTexIdx);
                bool texHasAlpha = effectiveTexIdx >= 0
                    && gpuTexAlpha != null
                    && effectiveTexIdx < gpuTexAlpha.Length
                    && gpuTexAlpha[effectiveTexIdx];
                bool isOverlay = item.IsCollider || !item.IsActive || item.AlphaMode == 2 || item.Tint.W < 0.95f;

                Dictionary<(int MeshIndex, int TexIndex), List<Scene3DRenderItem>> targetMap;
                if (isOverlay)
                {
                    targetMap = sceneOverlayBuckets;
                    visibleOverlay++;
                }
                else
                {
                    bool canBackfaceCull = item.AlphaMode == 0
                        && !item.PreserveAlpha
                        && !texHasAlpha
                        && Scene3DOcclusionCuller.ComputeUpper3x3Determinant(item.WorldMatrix) >= 0f;
                    targetMap = canBackfaceCull ? sceneOpaqueCullableBuckets : sceneOpaqueDoubleSidedBuckets;
                    visibleOpaque++;
                }

                if (!targetMap.TryGetValue(bucketKey, out var bucket))
                {
                    bucket = new List<Scene3DRenderItem>(4);
                    targetMap[bucketKey] = bucket;
                }
                bucket.Add(item);
            }

            int visibleTotal = visibleOpaque + visibleOverlay;
            if (visibleTotal != lastReportedVisible
                || culledFrustum != lastReportedFrustumCulled
                || culledOcclusion != lastReportedOcclusionCulled
                || culledFilter != lastReportedFilterCulled)
            {
                lastReportedVisible = visibleTotal;
                lastReportedFrustumCulled = culledFrustum;
                lastReportedOcclusionCulled = culledOcclusion;
                lastReportedFilterCulled = culledFilter;
                var camPosCopy = activeCamPos;
                Dispatcher.UIThread.Post(() =>
                {
                    vm.UpdateTelemetry(visibleTotal, culledFrustum, culledFilter, culledOcclusion);
                    vm.UpdateCameraReadout(camPosCopy);
                }, DispatcherPriority.Background);
            }

            if (visibleTotal == 0)
            {
                return;
            }

            // Pack ALL visible instance matrices + tints + UV scale/offset into a single contiguous buffer -> 1 GPU upload!
            int requiredFloats = visibleTotal * InstanceFloatStride;
            if (sceneInstanceScratch.Length < requiredFloats)
            {
                sceneInstanceScratch = new float[Math.Max(requiredFloats, sceneInstanceScratch.Length * 2)];
            }

            int writeCursor = 0;
            PackBucketsToSpans(sceneOpaqueCullableBuckets, sceneOpaqueCullableSpansScratch, activeCamPos, ref writeCursor);
            PackBucketsToSpans(sceneOpaqueDoubleSidedBuckets, sceneOpaqueDoubleSidedSpansScratch, activeCamPos, ref writeCursor);
            PackBucketsToSpans(sceneOverlayBuckets, sceneOverlaySpansScratch, activeCamPos, ref writeCursor);

            // Sort opaque spans front-to-back to maximize GPU Early-Z rejection, overlays back-to-front for blending
            if (sceneOpaqueCullableSpansScratch.Count > 1)
            {
                sceneOpaqueCullableSpansScratch.Sort(CompareSpanFrontToBack);
            }
            if (sceneOpaqueDoubleSidedSpansScratch.Count > 1)
            {
                sceneOpaqueDoubleSidedSpansScratch.Sort(CompareSpanFrontToBack);
            }
            if (sceneOverlaySpansScratch.Count > 1)
            {
                sceneOverlaySpansScratch.Sort(CompareSpanBackToFront);
            }

            // Reuse persistent VBO capacity with BufferSubData instead of reallocating BufferData every frame
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            if (writeCursor > sceneInstanceVboCapacityInstances)
            {
                int newCapacity = Math.Max(writeCursor, Math.Max(1024, sceneInstanceVboCapacityInstances * 2));
                sceneInstanceVboCapacityInstances = newCapacity;
                GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(newCapacity * InstanceByteStride), IntPtr.Zero, BufferUsageHint.StreamDraw);
            }
            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(writeCursor * InstanceByteStride), sceneInstanceScratch);

            GL.UseProgram(pgmSceneInstancedID);

            var glView = ToOpenTkMatrix(sysView);
            var glProj = ToOpenTkMatrix(sysProj);
            GL.UniformMatrix4(uniformViewMatrixSceneInstanced, false, ref glView);
            GL.UniformMatrix4(uniformProjMatrixSceneInstanced, false, ref glProj);
            if (uniformSceneInstancedCameraPos >= 0)
            {
                GL.Uniform3(uniformSceneInstancedCameraPos, activeCamPos.X, activeCamPos.Y, activeCamPos.Z);
            }
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.Uniform1(uniformSceneInstancedMainTex, 0);

            int boundTexId = -1;
            int boundHasTex = -1;
            int boundAlphaTest = -1;

            void BindTextureState(int texIdx)
            {
                int texId = (texIdx >= 0 && gpuTextures != null && texIdx < gpuTextures.Length) ? gpuTextures[texIdx] : 0;
                int hasTex = texId != 0 ? 1 : 0;
                int alphaTest = (texId != 0 && gpuTexAlpha != null && texIdx < gpuTexAlpha.Length && gpuTexAlpha[texIdx]) ? 1 : 0;

                if (hasTex != boundHasTex)
                {
                    GL.Uniform1(uniformSceneInstancedHasTexture, hasTex);
                    boundHasTex = hasTex;
                }
                if (alphaTest != boundAlphaTest)
                {
                    GL.Uniform1(uniformSceneInstancedAlphaTest, alphaTest);
                    boundAlphaTest = alphaTest;
                }
                if (texId != 0 && texId != boundTexId)
                {
                    GL.BindTexture(TextureTarget.Texture2D, texId);
                    boundTexId = texId;
                }
            }

            // 1) Solid single-sided positive-determinant opaque pass (front-to-back + hardware backface culling)
            GL.DepthMask(true);
            if (sceneOpaqueCullableSpansScratch.Count > 0)
            {
                GL.Enable(EnableCap.CullFace);
                GL.CullFace(CullFaceMode.Back);
                GL.FrontFace(FrontFaceDirection.Ccw);
                for (int i = 0; i < sceneOpaqueCullableSpansScratch.Count; i++)
                {
                    var span = sceneOpaqueCullableSpansScratch[i];
                    BindTextureState(span.TexIndex);
                    DrawInstancedMeshSpan(gpuMeshes[span.MeshIndex], span.BaseInstance, span.Count);
                }
            }

            // 2) Double-sided opaque / cutout / negative-determinant mirrored pass (CullFace disabled)
            GL.Disable(EnableCap.CullFace);
            if (sceneOpaqueDoubleSidedSpansScratch.Count > 0)
            {
                for (int i = 0; i < sceneOpaqueDoubleSidedSpansScratch.Count; i++)
                {
                    var span = sceneOpaqueDoubleSidedSpansScratch[i];
                    BindTextureState(span.TexIndex);
                    DrawInstancedMeshSpan(gpuMeshes[span.MeshIndex], span.BaseInstance, span.Count);
                }
            }

            // 3) Translucent colliders / inactive overlays pass
            if (sceneOverlaySpansScratch.Count > 0)
            {
                GL.DepthMask(false);
                GL.Enable(EnableCap.PolygonOffsetFill);
                GL.PolygonOffset(-1.5f, -1.5f);
                for (int i = 0; i < sceneOverlaySpansScratch.Count; i++)
                {
                    var span = sceneOverlaySpansScratch[i];
                    BindTextureState(span.TexIndex);
                    DrawInstancedMeshSpan(gpuMeshes[span.MeshIndex], span.BaseInstance, span.Count);
                }
                GL.Disable(EnableCap.PolygonOffsetFill);
                GL.DepthMask(true);
            }

            GL.Disable(EnableCap.CullFace);
            GL.BindTexture(TextureTarget.Texture2D, 0);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }

        private void PackBucketsToSpans(
            Dictionary<(int MeshIndex, int TexIndex), List<Scene3DRenderItem>> buckets,
            List<SceneDrawSpan> dstSpans,
            System.Numerics.Vector3 cameraPos,
            ref int writeCursor)
        {
            dstSpans.Clear();
            foreach (var kvp in buckets)
            {
                var bucket = kvp.Value;
                if (bucket.Count == 0) continue;
                int baseInst = writeCursor;
                float minDistSq = float.PositiveInfinity;
                for (int k = 0; k < bucket.Count; k++)
                {
                    var item = bucket[k];
                    WriteInstanceToBuffer(item, sceneInstanceScratch, writeCursor * InstanceFloatStride);
                    writeCursor++;

                    var closest = System.Numerics.Vector3.Clamp(cameraPos, item.WorldMin, item.WorldMax);
                    float dSq = System.Numerics.Vector3.DistanceSquared(cameraPos, closest);
                    if (dSq < minDistSq) minDistSq = dSq;
                }
                dstSpans.Add(new SceneDrawSpan(kvp.Key.MeshIndex, kvp.Key.TexIndex, baseInst, bucket.Count, minDistSq));
            }
        }

        private void DrawInstancedMeshSpan(SceneUniqueGpuMesh gpuMesh, int baseInstance, int instanceCount)
        {
            GL.BindVertexArray(gpuMesh.Vao);
            if (supportsBaseInstanceDraw)
            {
                GL.DrawElementsInstancedBaseInstance(
                    PrimitiveType.Triangles,
                    gpuMesh.IndexCount,
                    DrawElementsType.UnsignedInt,
                    IntPtr.Zero,
                    instanceCount,
                    baseInstance);
                return;
            }

            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            IntPtr baseByteOffset = (IntPtr)(baseInstance * InstanceByteStride);
            GL.VertexAttribPointer(4, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 0);
            GL.VertexAttribPointer(5, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 16);
            GL.VertexAttribPointer(6, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 32);
            GL.VertexAttribPointer(7, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 48);
            GL.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 64);
            GL.VertexAttribPointer(9, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 80);
            GL.VertexAttribPointer(10, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 96);
            GL.VertexAttribPointer(11, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 112);

            GL.DrawElementsInstanced(PrimitiveType.Triangles, gpuMesh.IndexCount, DrawElementsType.UnsignedInt, IntPtr.Zero, instanceCount);
        }

        private static void WriteInstanceToBuffer(Scene3DRenderItem item, float[] dst, int offset)
        {
            var m = item.WorldMatrix;
            // Row-vector System.Numerics.Matrix4x4 memory layout matches GLSL column-major mat4 directly
            dst[offset + 0] = m.M11; dst[offset + 1] = m.M12; dst[offset + 2] = m.M13; dst[offset + 3] = m.M14;
            dst[offset + 4] = m.M21; dst[offset + 5] = m.M22; dst[offset + 6] = m.M23; dst[offset + 7] = m.M24;
            dst[offset + 8] = m.M31; dst[offset + 9] = m.M32; dst[offset + 10] = m.M33; dst[offset + 11] = m.M34;
            dst[offset + 12] = m.M41; dst[offset + 13] = m.M42; dst[offset + 14] = m.M43; dst[offset + 15] = m.M44;

            var t = item.Tint;
            dst[offset + 16] = t.X;
            dst[offset + 17] = t.Y;
            dst[offset + 18] = t.Z;
            dst[offset + 19] = t.W;

            var uv = item.UvScaleOffset;
            dst[offset + 20] = uv.X;
            dst[offset + 21] = uv.Y;
            dst[offset + 22] = uv.Z;
            dst[offset + 23] = uv.W;

            dst[offset + 24] = item.Metallic;
            dst[offset + 25] = item.Roughness;
            dst[offset + 26] = item.AlphaCutoff;
            dst[offset + 27] = item.IsUnlit ? 1f : 0f;

            var em = item.EmissionColor;
            dst[offset + 28] = em.X;
            dst[offset + 29] = em.Y;
            dst[offset + 30] = em.Z;
            dst[offset + 31] = item.AlphaMode;
        }

        internal static PreparedUniqueMeshCpu BuildUniqueMeshCpuPayloadForTests(Scene3DUniqueMesh unique)
            => BuildUniqueMeshCpuPayload(unique);

        private static PreparedUniqueMeshCpu BuildUniqueMeshCpuPayload(Scene3DUniqueMesh unique)
        {
            if (unique.SourceMesh != null)
            {
                var mesh = unique.SourceMesh;
                mesh.EnsureProcessed();
                if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Indices == null || mesh.m_Indices.Count < 3)
                {
                    return new PreparedUniqueMeshCpu();
                }

                // Reuse the exact 3/4-component vertex and normal stride rules from MeshPreviewControl.MeshProcessing
                // and ModelConverter (Unity 6 SNorm16x4 / Float16x4 streams decode as 4-float elements!).
                int posStride = mesh.m_Vertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
                int vCount = Math.Min(mesh.m_VertexCount, mesh.m_Vertices.Length / posStride);
                if (vCount <= 0)
                {
                    return new PreparedUniqueMeshCpu();
                }

                int normStride = mesh.m_Normals != null && mesh.m_Normals.Length == mesh.m_VertexCount * 4 ? 4 : 3;
                bool hasNormals = mesh.m_Normals != null && mesh.m_Normals.Length >= vCount * normStride;
                var uvData = BuildPreviewUvData(mesh.m_UV0, vCount);
                bool hasUvs = uvData != null && uvData.Length >= vCount;

                int validNormalCount = 0;
                var verts = new float[vCount * SceneVertexFloatStride];
                for (int v = 0; v < vCount; v++)
                {
                    int o = v * SceneVertexFloatStride;
                    int po = v * posStride;
                    float vx = mesh.m_Vertices[po + 0];
                    float vy = mesh.m_Vertices[po + 1];
                    float vz = mesh.m_Vertices[po + 2];
                    // Convert Unity left-handed (+X right, +Y up, +Z forward) to right-handed OpenGL
                    // matching ModelConverter.cs (-X, Y, Z) so signs, buildings, and text are never mirrored.
                    verts[o + 0] = float.IsFinite(vx) ? -vx : 0f;
                    verts[o + 1] = float.IsFinite(vy) ? vy : 0f;
                    verts[o + 2] = float.IsFinite(vz) ? vz : 0f;
                    if (hasNormals)
                    {
                        int no = v * normStride;
                        float nx = mesh.m_Normals![no + 0];
                        float ny = mesh.m_Normals[no + 1];
                        float nz = mesh.m_Normals[no + 2];
                        if (float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz))
                        {
                            float lenSq = nx * nx + ny * ny + nz * nz;
                            if (lenSq > 1e-8f)
                            {
                                float invLen = 1f / MathF.Sqrt(lenSq);
                                verts[o + 3] = -nx * invLen;
                                verts[o + 4] = ny * invLen;
                                verts[o + 5] = nz * invLen;
                                validNormalCount++;
                            }
                            else
                            {
                                verts[o + 3] = 0f;
                                verts[o + 4] = 1f;
                                verts[o + 5] = 0f;
                            }
                        }
                        else
                        {
                            verts[o + 3] = 0f;
                            verts[o + 4] = 1f;
                            verts[o + 5] = 0f;
                        }
                    }
                    else
                    {
                        verts[o + 3] = 0f;
                        verts[o + 4] = 1f;
                        verts[o + 5] = 0f;
                    }

                    if (hasUvs)
                    {
                        verts[o + 6] = uvData![v].X;
                        verts[o + 7] = uvData[v].Y;
                    }
                }

                int[] indices = ExtractMeshSubMeshIndices(mesh, unique.FirstSubMesh, unique.SubMeshCount, vCount);
                if ((!hasNormals || validNormalCount == 0) && indices.Length >= 3)
                {
                    ComputeSmoothNormalsInPlace(verts, indices);
                }

                var occluderMesh = indices.Length >= 3
                    ? Scene3DOccluderMesh.FromInterleavedPosNormUv(verts, indices, SceneVertexFloatStride)
                    : null;

                return new PreparedUniqueMeshCpu
                {
                    InterleavedPosNormUv = verts,
                    Indices = indices,
                    OccluderMesh = occluderMesh != null && occluderMesh.IsValid ? occluderMesh : null
                };
            }

            if (unique.ColliderGeometry != null)
            {
                var geom = unique.ColliderGeometry;
                int vCount = geom.Positions.Length;
                if (vCount == 0 || geom.TriangleIndices.Length < 3)
                {
                    return new PreparedUniqueMeshCpu();
                }

                var verts = new float[vCount * SceneVertexFloatStride];
                for (int v = 0; v < vCount; v++)
                {
                    int o = v * SceneVertexFloatStride;
                    verts[o + 0] = -geom.Positions[v].X;
                    verts[o + 1] = geom.Positions[v].Y;
                    verts[o + 2] = geom.Positions[v].Z;
                    if (v < geom.Normals.Length)
                    {
                        verts[o + 3] = -geom.Normals[v].X;
                        verts[o + 4] = geom.Normals[v].Y;
                        verts[o + 5] = geom.Normals[v].Z;
                    }
                    else
                    {
                        verts[o + 3] = 0f;
                        verts[o + 4] = 1f;
                        verts[o + 5] = 0f;
                    }
                }

                var validIndices = new List<int>(geom.TriangleIndices.Length);
                for (int i = 0; i + 2 < geom.TriangleIndices.Length; i += 3)
                {
                    int i0 = geom.TriangleIndices[i + 0];
                    int i1 = geom.TriangleIndices[i + 1];
                    int i2 = geom.TriangleIndices[i + 2];
                    if ((uint)i0 < (uint)vCount && (uint)i1 < (uint)vCount && (uint)i2 < (uint)vCount)
                    {
                        // Reverse winding to match X-reflection into right-handed OpenGL space
                        validIndices.Add(i0);
                        validIndices.Add(i2);
                        validIndices.Add(i1);
                    }
                }

                return new PreparedUniqueMeshCpu
                {
                    InterleavedPosNormUv = verts,
                    Indices = validIndices.ToArray()
                };
            }

            return new PreparedUniqueMeshCpu();
        }

        private static int[] ExtractMeshSubMeshIndices(Mesh mesh, int firstSubMesh, int subMeshCount, int vertexCount)
        {
            var src = mesh.m_Indices;
            if (src == null || src.Count < 3) return Array.Empty<int>();

            if (subMeshCount > 0 && mesh.m_SubMeshes != null && firstSubMesh < mesh.m_SubMeshes.Length)
            {
                // Sum exact submesh indexCounts matching Mesh.GetTriangles() / BuildSubMeshIndexCounts
                int indexCursor = 0;
                int endSub = Math.Min(mesh.m_SubMeshes.Length, firstSubMesh + subMeshCount);
                var sliced = new List<int>();
                for (int s = 0; s < endSub; s++)
                {
                    int count = (int)mesh.m_SubMeshes[s].indexCount;
                    if (s >= firstSubMesh)
                    {
                        int limit = Math.Min(src.Count, indexCursor + count);
                        for (int i = indexCursor; i + 2 < limit; i += 3)
                        {
                            uint i0 = src[i + 0];
                            uint i1 = src[i + 1];
                            uint i2 = src[i + 2];
                            if (i0 < (uint)vertexCount && i1 < (uint)vertexCount && i2 < (uint)vertexCount)
                            {
                                // Reverse triangle winding (i0, i2, i1) to match X-reflection into right-handed space
                                sliced.Add((int)i0);
                                sliced.Add((int)i2);
                                sliced.Add((int)i1);
                            }
                        }
                    }
                    indexCursor += count;
                }
                if (sliced.Count >= 3) return sliced.ToArray();
            }

            var all = new List<int>(src.Count);
            for (int i = 0; i + 2 < src.Count; i += 3)
            {
                uint i0 = src[i + 0];
                uint i1 = src[i + 1];
                uint i2 = src[i + 2];
                if (i0 < (uint)vertexCount && i1 < (uint)vertexCount && i2 < (uint)vertexCount)
                {
                    all.Add((int)i0);
                    all.Add((int)i2);
                    all.Add((int)i1);
                }
            }
            return all.ToArray();
        }

        private static void ComputeSmoothNormalsInPlace(float[] interleaved, int[] indices)
        {
            int vCount = interleaved.Length / SceneVertexFloatStride;
            for (int v = 0; v < vCount; v++)
            {
                int o = v * SceneVertexFloatStride;
                interleaved[o + 3] = 0f;
                interleaved[o + 4] = 0f;
                interleaved[o + 5] = 0f;
            }

            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int a = indices[i] * SceneVertexFloatStride;
                int b = indices[i + 1] * SceneVertexFloatStride;
                int c = indices[i + 2] * SceneVertexFloatStride;

                float e1x = interleaved[b] - interleaved[a];
                float e1y = interleaved[b + 1] - interleaved[a + 1];
                float e1z = interleaved[b + 2] - interleaved[a + 2];
                float e2x = interleaved[c] - interleaved[a];
                float e2y = interleaved[c + 1] - interleaved[a + 1];
                float e2z = interleaved[c + 2] - interleaved[a + 2];

                float nx = e1y * e2z - e1z * e2y;
                float ny = e1z * e2x - e1x * e2z;
                float nz = e1x * e2y - e1y * e2x;

                interleaved[a + 3] += nx; interleaved[a + 4] += ny; interleaved[a + 5] += nz;
                interleaved[b + 3] += nx; interleaved[b + 4] += ny; interleaved[b + 5] += nz;
                interleaved[c + 3] += nx; interleaved[c + 4] += ny; interleaved[c + 5] += nz;
            }

            for (int v = 0; v < vCount; v++)
            {
                int o = v * SceneVertexFloatStride + 3;
                float x = interleaved[o], y = interleaved[o + 1], z = interleaved[o + 2];
                float len = MathF.Sqrt(x * x + y * y + z * z);
                if (len > 1e-6f)
                {
                    interleaved[o] = x / len;
                    interleaved[o + 1] = y / len;
                    interleaved[o + 2] = z / len;
                }
                else
                {
                    interleaved[o] = 0f;
                    interleaved[o + 1] = 1f;
                    interleaved[o + 2] = 0f;
                }
            }
        }

        private static Matrix4 ToOpenTkMatrix(System.Numerics.Matrix4x4 m) => new(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);
    }
}
