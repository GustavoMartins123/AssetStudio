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

        private readonly struct PendingScene3DMeshUpload
        {
            public PendingScene3DMeshUpload(int loadId, int meshIndex, Scene3DMeshGeometryPayload payload)
            {
                LoadId = loadId;
                MeshIndex = meshIndex;
                Payload = payload;
            }

            public int LoadId { get; }
            public int MeshIndex { get; }
            public Scene3DMeshGeometryPayload Payload { get; }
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
        private volatile bool hasPendingScene3DMeshBatches;
        private bool pendingResetSceneMeshes;
        private bool pendingResetSceneTextures;
        private bool pendingCleanupScene3DGpuResources;
        private int uploadedSceneMeshLoadId;
        private int uploadedSceneTextureLoadId;
        private PreparedUniqueMeshCpu[]? pendingScene3DCpuMeshes;
        private readonly List<PendingScene3DMeshUpload> pendingScene3DMeshUploads = new();
        private long pendingScene3DMeshUploadBytes;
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
                pendingCleanupScene3DGpuResources = false;
                pendingScene3DMeshUploads.Clear();
                System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, 0);
                hasPendingScene3DMeshBatches = false;
                pendingResetSceneMeshes = false;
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
                    // Drop any pre-built CPU geometry on the snapshot once copied into the staging batch.
                    uniqueList[u].PreparedGeometry = null;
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
        /// Enters full-scene 3D preview mode immediately without waiting for every bundle's meshes to be in RAM.
        /// Any inline/collider geometry is queued right away; remaining meshes stream in progressively via
        /// <see cref="ApplyScene3DMeshBatch"/> and CPU staging buffers are discarded immediately after GL upload.
        /// </summary>
        public void LoadFullScene3DStreaming(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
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

            List<PendingScene3DMeshUpload>? initialInlineMeshes = null;
            long initialBytes = 0;
            var uniqueList = snapshot.UniqueMeshes;
            for (int u = 0; u < uniqueList.Count; u++)
            {
                var um = uniqueList[u];
                if (um.PreparedGeometry is { IsValid: true } prebuilt)
                {
                    initialInlineMeshes ??= new List<PendingScene3DMeshUpload>(16);
                    initialInlineMeshes.Add(new PendingScene3DMeshUpload(loadId, um.MeshIndex, prebuilt));
                    initialBytes += prebuilt.EstimatedCpuBytes;
                    um.PreparedGeometry = null;
                }
                else if (um.ColliderGeometry != null)
                {
                    var colPayload = Scene3DMeshGeometryBuilder.BuildFromCollider(um.ColliderGeometry);
                    if (colPayload.IsValid)
                    {
                        initialInlineMeshes ??= new List<PendingScene3DMeshUpload>(16);
                        initialInlineMeshes.Add(new PendingScene3DMeshUpload(loadId, um.MeshIndex, colPayload));
                        initialBytes += colPayload.EstimatedCpuBytes;
                    }
                }
            }

            lock (scene3DUploadLock)
            {
                pendingCleanupScene3DGpuResources = false;
                pendingScene3DCpuMeshes = null;
                hasPendingScene3DUpload = false;
                pendingScene3DMeshUploads.Clear();
                pendingScene3DTextureUploads.Clear();
                pendingResetSceneMeshes = true;
                pendingResetSceneTextures = true;

                if (initialInlineMeshes != null && initialInlineMeshes.Count > 0)
                {
                    pendingScene3DMeshUploads.AddRange(initialInlineMeshes);
                    System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, initialBytes);
                    hasPendingScene3DMeshBatches = true;
                }
                else
                {
                    System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, 0);
                    hasPendingScene3DMeshBatches = false;
                }
            }

            RequestNextFrameRendering();
            MeshGeometryLoaded?.Invoke(false);
        }

        /// <summary>
        /// Streams compact right-handed GPU-ready mesh payloads from an ephemeral bundle reader directly
        /// to OpenGL VRAM while the user navigates the scene; CPU arrays are released right after upload.
        /// </summary>
        public void ApplyScene3DMeshBatch(
            Scene3DPreviewSnapshot expectedSnapshot,
            IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch)
        {
            if (expectedSnapshot == null || batch == null || batch.Count == 0)
            {
                return;
            }

            bool addedAny = false;
            lock (scene3DUploadLock)
            {
                if (!isScene3DMode || !ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                {
                    return;
                }

                int currentLoadId = scene3DLoadCounter;
                long addedBytes = 0;
                for (int i = 0; i < batch.Count; i++)
                {
                    var item = batch[i];
                    if (item.MeshIndex >= 0 && item.Payload != null && item.Payload.IsValid)
                    {
                        pendingScene3DMeshUploads.Add(new PendingScene3DMeshUpload(currentLoadId, item.MeshIndex, item.Payload));
                        addedBytes += item.Payload.EstimatedCpuBytes;
                        addedAny = true;
                    }
                }

                if (addedAny)
                {
                    System.Threading.Interlocked.Add(ref pendingScene3DMeshUploadBytes, addedBytes);
                    hasPendingScene3DMeshBatches = true;
                }
            }

            if (addedAny)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (isScene3DMode && ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                    {
                        RequestNextFrameRendering();
                    }
                }, DispatcherPriority.Render);
            }
        }

        public long GetPendingScene3DMeshUploadBytes()
            => System.Threading.Interlocked.Read(ref pendingScene3DMeshUploadBytes);

        public int GetPendingScene3DTextureUploadCount()
        {
            lock (scene3DUploadLock)
            {
                return pendingScene3DTextureUploads.Count;
            }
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
            activeSceneSnapshot?.ReleaseRetainedUnityAssets();
            activeSceneSnapshot?.ReleasePreparedMeshGeometries();
            activeSceneSnapshot = null;
            activeSceneViewModel = null;
            ++scene3DLoadCounter;
            lock (scene3DUploadLock)
            {
                pendingScene3DCpuMeshes = null;
                hasPendingScene3DUpload = false;
                pendingScene3DMeshUploads.Clear();
                System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, 0);
                hasPendingScene3DMeshBatches = false;
                pendingResetSceneMeshes = false;
                pendingResetSceneTextures = false;
                pendingScene3DTextureUploads.Clear();
                pendingCleanupScene3DGpuResources = true;
            }

            sceneOccluderMeshes = null;
            sceneFrustumVisibleScratch.Clear();
            sceneOpaqueCullableBuckets.Clear();
            sceneOpaqueDoubleSidedBuckets.Clear();
            sceneOverlayBuckets.Clear();
            sceneOpaqueCullableSpansScratch.Clear();
            sceneOpaqueDoubleSidedSpansScratch.Clear();
            sceneOverlaySpansScratch.Clear();
            sceneInstanceScratch = Array.Empty<float>();
            RequestNextFrameRendering();
        }

        private void TryCleanupPendingScene3DGpuResources()
        {
            bool shouldCleanup = false;
            lock (scene3DUploadLock)
            {
                if (pendingCleanupScene3DGpuResources && !isScene3DMode)
                {
                    pendingCleanupScene3DGpuResources = false;
                    shouldCleanup = true;
                }
            }

            if (shouldCleanup)
            {
                CleanupScene3DGpuResources();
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
            List<PendingScene3DMeshUpload>? meshBatch = null;
            List<PendingScene3DTextureUpload>? texBatch = null;
            bool uploadFullMeshes = false;
            bool resetMeshes = false;
            bool resetTextures = false;
            int currentLoadId = scene3DLoadCounter;
            int expectedMeshSlots = activeSceneSnapshot?.UniqueMeshCount ?? 0;
            int expectedTextureSlots = activeSceneSnapshot?.UniqueTextureCount ?? 0;

            lock (scene3DUploadLock)
            {
                if (pendingResetSceneMeshes)
                {
                    resetMeshes = true;
                    pendingResetSceneMeshes = false;
                }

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
                    uploadFullMeshes = true;
                }

                if (pendingScene3DMeshUploads.Count > 0)
                {
                    meshBatch = new List<PendingScene3DMeshUpload>(pendingScene3DMeshUploads);
                    pendingScene3DMeshUploads.Clear();
                    System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, 0);
                    hasPendingScene3DMeshBatches = false;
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

            // Reset GPU mesh buffers ONLY once per scene snapshot when streaming meshes incrementally.
            if (resetMeshes && uploadedSceneMeshLoadId != currentLoadId)
            {
                CleanupScene3DMeshResources();
                uploadedSceneMeshLoadId = currentLoadId;
                EnsureSceneInstanceVboAllocated();
                if (expectedMeshSlots > 0)
                {
                    sceneUniqueGpuMeshes = new SceneUniqueGpuMesh[expectedMeshSlots];
                    sceneOccluderMeshes = new Scene3DOccluderMesh?[expectedMeshSlots];
                }
            }

            if (uploadFullMeshes)
            {
                CleanupScene3DMeshResources();
                uploadedSceneMeshLoadId = currentLoadId;
                if (cpuMeshes != null && cpuMeshes.Length > 0)
                {
                    EnsureSceneInstanceVboAllocated();
                    sceneUniqueGpuMeshes = new SceneUniqueGpuMesh[cpuMeshes.Length];
                    sceneOccluderMeshes = new Scene3DOccluderMesh?[cpuMeshes.Length];
                    for (int i = 0; i < cpuMeshes.Length; i++)
                    {
                        var cpu = cpuMeshes[i];
                        if (cpu == null || cpu.InterleavedPosNormUv.Length == 0 || cpu.Indices.Length < 3)
                        {
                            continue;
                        }

                        UploadSingleSceneGpuMesh(i, cpu.InterleavedPosNormUv, cpu.Indices, cpu.OccluderMesh);
                    }

                    GL.BindVertexArray(0);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                }
            }

            if (meshBatch != null && meshBatch.Count > 0)
            {
                int maxIdx = expectedMeshSlots;
                for (int i = 0; i < meshBatch.Count; i++)
                {
                    if (meshBatch[i].LoadId == currentLoadId && meshBatch[i].MeshIndex + 1 > maxIdx)
                    {
                        maxIdx = meshBatch[i].MeshIndex + 1;
                    }
                }

                if (maxIdx > 0)
                {
                    EnsureSceneInstanceVboAllocated();
                    if (sceneUniqueGpuMeshes == null || sceneUniqueGpuMeshes.Length < maxIdx)
                    {
                        var oldMeshes = sceneUniqueGpuMeshes;
                        var oldOccluders = sceneOccluderMeshes;
                        sceneUniqueGpuMeshes = new SceneUniqueGpuMesh[maxIdx];
                        sceneOccluderMeshes = new Scene3DOccluderMesh?[maxIdx];
                        if (oldMeshes != null) Array.Copy(oldMeshes, sceneUniqueGpuMeshes, oldMeshes.Length);
                        if (oldOccluders != null) Array.Copy(oldOccluders, sceneOccluderMeshes, oldOccluders.Length);
                    }

                    for (int i = 0; i < meshBatch.Count; i++)
                    {
                        var item = meshBatch[i];
                        if (item.LoadId != currentLoadId || (uint)item.MeshIndex >= (uint)sceneUniqueGpuMeshes.Length)
                        {
                            continue;
                        }

                        var payload = item.Payload;
                        if (payload == null || !payload.IsValid)
                        {
                            continue;
                        }

                        UploadSingleSceneGpuMesh(item.MeshIndex, payload.InterleavedPosNormUv, payload.Indices, payload.OccluderMesh);
                    }

                    GL.BindVertexArray(0);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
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

        private void EnsureSceneInstanceVboAllocated()
        {
            if (sceneInstanceVbo != 0)
            {
                return;
            }

            const int initialInstanceCapacity = 1024;
            GL.GenBuffers(1, out sceneInstanceVbo);
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(initialInstanceCapacity * InstanceByteStride), IntPtr.Zero, BufferUsageHint.StreamDraw);
            sceneInstanceVboCapacityInstances = initialInstanceCapacity;
        }

        private void UploadSingleSceneGpuMesh(
            int meshIndex,
            float[] interleavedPosNormUv,
            int[] indices,
            Scene3DOccluderMesh? occluderMesh)
        {
            var existing = sceneUniqueGpuMeshes![meshIndex];
            if (existing != null)
            {
                if (existing.Vao != 0) GL.DeleteVertexArray(existing.Vao);
                if (existing.VertexVbo != 0) GL.DeleteBuffer(existing.VertexVbo);
                if (existing.ElementEbo != 0) GL.DeleteBuffer(existing.ElementEbo);
            }

            sceneOccluderMeshes![meshIndex] = occluderMesh;

            int meshVao = GL.GenVertexArray();
            GL.BindVertexArray(meshVao);

            int vbo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(interleavedPosNormUv.Length * sizeof(float)), interleavedPosNormUv, BufferUsageHint.StaticDraw);
            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 0);
            GL.EnableVertexAttribArray(1);
            GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 3 * sizeof(float));
            GL.EnableVertexAttribArray(2);
            GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, SceneVertexByteStride, 6 * sizeof(float));

            int ebo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
            GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(indices.Length * sizeof(int)), indices, BufferUsageHint.StaticDraw);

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

            sceneUniqueGpuMeshes[meshIndex] = new SceneUniqueGpuMesh
            {
                Vao = meshVao,
                VertexVbo = vbo,
                ElementEbo = ebo,
                IndexCount = indices.Length
            };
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
            var payload = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(unique);
            return new PreparedUniqueMeshCpu
            {
                InterleavedPosNormUv = payload.InterleavedPosNormUv,
                Indices = payload.Indices,
                OccluderMesh = payload.OccluderMesh
            };
        }

        private static Matrix4 ToOpenTkMatrix(System.Numerics.Matrix4x4 m) => new(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);
    }
}
