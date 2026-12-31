#nullable enable
using System;
using static AssetStudio.Avalonia.Services.Viewport.SceneGlProgramFactory;
using static AssetStudio.Avalonia.Services.Viewport.SceneGlShaders;
using AssetStudio.Avalonia.Services.Viewport;
using System.Collections.Generic;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public sealed record Scene3DLiveTransformOverride(
        string SourceFileName,
        long GameObjectPathId,
        System.Numerics.Matrix4x4 WorldMatrix,
        bool IsActive);

    public partial class MeshPreviewControl
    {
        private readonly SceneDrawPlanner _drawPlan = new();
        private readonly SceneGlMeshStore _sceneMeshes = new();
        private const double Scene3DClickDragThresholdPx = 5.0;
        internal static string Scene3DPbrFragmentShaderSource => fsScenePbrInstancedSource;

        private sealed class SceneOccluderArrayDictionary : IReadOnlyDictionary<int, Scene3DOccluderMesh>
        {
            private readonly Scene3DOccluderMesh?[] _meshes;

            public SceneOccluderArrayDictionary(Scene3DOccluderMesh?[] meshes)
            {
                _meshes = meshes;
            }

            public Scene3DOccluderMesh this[int key] => _meshes[key] ?? throw new KeyNotFoundException();
            public IEnumerable<int> Keys
            {
                get
                {
                    for (int i = 0; i < _meshes.Length; i++)
                    {
                        if (_meshes[i] != null) yield return i;
                    }
                }
            }
            public IEnumerable<Scene3DOccluderMesh> Values
            {
                get
                {
                    for (int i = 0; i < _meshes.Length; i++)
                    {
                        if (_meshes[i] is { } m) yield return m;
                    }
                }
            }
            public int Count
            {
                get
                {
                    int c = 0;
                    for (int i = 0; i < _meshes.Length; i++)
                    {
                        if (_meshes[i] != null) c++;
                    }
                    return c;
                }
            }
            public bool ContainsKey(int key) => (uint)key < (uint)_meshes.Length && _meshes[key] != null;
            public bool TryGetValue(int key, out Scene3DOccluderMesh value)
            {
                if ((uint)key < (uint)_meshes.Length && _meshes[key] is { } found)
                {
                    value = found;
                    return true;
                }
                value = null!;
                return false;
            }
            public IEnumerator<KeyValuePair<int, Scene3DOccluderMesh>> GetEnumerator()
            {
                for (int i = 0; i < _meshes.Length; i++)
                {
                    if (_meshes[i] is { } m)
                    {
                        yield return new KeyValuePair<int, Scene3DOccluderMesh>(i, m);
                    }
                }
            }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        internal sealed class PreparedUniqueMeshCpu
        {
            public float[] InterleavedPosNormUv = Array.Empty<float>(); // [px,py,pz, nx,ny,nz, u,v] * vCount
            public int[] Indices = Array.Empty<int>();
            public Scene3DOccluderMesh? OccluderMesh;
        }

        internal static int[] BuildTriangleEdgeLineIndices(int[]? triangleIndices)
            => SceneGlMeshStore.BuildTriangleEdgeLineIndices(triangleIndices);

        private readonly SceneUploadQueue _uploads = new();
        private object scene3DUploadLock => _uploads.SyncRoot;
        private bool isScene3DMode;
        private bool isScene3DStreamingLoad;
        private bool isUnifiedAssetPreviewMode;
        private readonly SceneViewportCamera _camera = new();
        private bool pendingCleanupScene3DGpuResources;
        private int uploadedSceneMeshLoadId;
        private int uploadedSceneTextureLoadId;
        private volatile Scene3DOccluderMesh?[]? sceneOccluderMeshes;
        private int sceneOccluderLoadId = -1;
        private volatile bool sceneShaderGpuHiZActive;
        private readonly SceneVisibilityPipeline _visibility = new();
        private readonly SceneVisibilityScratch _shaderVisibility = new();
        private SceneOcclusionVisibilitySnapshot? latestSceneOcclusionSnapshot;
        private int sceneOccluderMeshVersion;
        private readonly SceneGlTextureStore _sceneTextures = new();
        private MaterialLivePreviewOverride? activeSceneLiveMaterialOverride;
        private MaterialLiveTexturePayload? uploadedLiveBasePayload;
        private MaterialLiveTexturePayload? uploadedLiveNormalPayload;
        private MaterialLiveTexturePayload? uploadedLiveMaskPayload;
        private MaterialLiveTexturePayload? uploadedLiveEmissionPayload;
        private MaterialLiveTexturePayload? uploadedLiveDetailAlbedoPayload;
        private MaterialLiveTexturePayload? uploadedLiveDetailNormalPayload;
        private MaterialLiveTexturePayload? uploadedLiveHeightPayload;
        private MaterialSamplerSettings? uploadedLiveBaseSampler;
        private MaterialSamplerSettings? uploadedLiveNormalSampler;
        private MaterialSamplerSettings? uploadedLiveMaskSampler;
        private MaterialSamplerSettings? uploadedLiveEmissionSampler;
        private MaterialSamplerSettings? uploadedLiveDetailAlbedoSampler;
        private MaterialSamplerSettings? uploadedLiveDetailNormalSampler;
        private MaterialSamplerSettings? uploadedLiveHeightSampler;
        private bool uploadedLiveBaseHasMipmaps;
        private bool uploadedLiveNormalHasMipmaps;
        private bool uploadedLiveMaskHasMipmaps;
        private bool uploadedLiveEmissionHasMipmaps;
        private bool uploadedLiveDetailAlbedoHasMipmaps;
        private bool uploadedLiveDetailNormalHasMipmaps;
        private bool uploadedLiveHeightHasMipmaps;
        private int liveOverrideBaseTexId;
        private int liveOverrideNormalTexId;
        private int liveOverrideMaskTexId;
        private int liveOverrideEmissionTexId;
        private int liveOverrideDetailAlbedoTexId;
        private int liveOverrideDetailNormalTexId;
        private int liveOverrideHeightTexId;
        private bool liveOverrideBaseHasAlpha;
        private bool pendingLiveOverrideGpuSync;

        private readonly SceneGlDrawPass _scenePass = new();

        // Lazy spatial overlays & 3rd-person avatar GL resources (0 allocated when OFF)
        private int pgmSceneOverlayLinesID;
        private bool sceneOverlayLinesCompileAttempted;
        private int uniformViewMatrixSceneOverlay = -1;
        private int uniformProjMatrixSceneOverlay = -1;
        private int sceneOverlayLinesVao;
        private int sceneOverlayLinesVbo;
        private int sceneOverlayLinesVboCapacityFloats;
        private int sceneOverlayLinesUploadedVertexCount;

        private int pgmSceneWalkAvatarID;
        private bool sceneWalkAvatarCompileAttempted;
        private int uniformModelMatrixWalkAvatar = -1;
        private int uniformViewMatrixWalkAvatar = -1;
        private int uniformProjMatrixWalkAvatar = -1;
        private int uniformColorWalkAvatar = -1;
        private int sceneWalkAvatarVao;
        private int sceneWalkAvatarVbo;
        private int sceneWalkAvatarEbo;
        private int sceneWalkAvatarIndexCount;
        private int sceneWalkAvatarUploadedVersion = -1;

        // Memory-less Walk Controller, on-demand Collider Index, Spatial Overlay Buffer, & Mesh Debug state
        private readonly Scene3DWalkController sceneWalkController = new();
        private Scene3DColliderIndex? sceneColliderIndex;
        private Scene3DPreviewSnapshot? sceneColliderIndexSnapshot;
        private bool sceneColliderIndexUsedVisualFallback;
        private bool sceneColliderIndexSkippedNativeColliders;
        private readonly WalkCollisionJobs _walkJobs = new();
        private bool sceneResizeLiveUpdatePending;
        private bool walkModeWasActive;
        private int lastWalkColliderSettingsHash;
        private bool walkStatusInitialized;
        private bool walkStatusLastThirdPerson;
        private bool walkStatusLastGrounded;
        private bool walkStatusLastSteepSlope;
        private bool walkStatusLastVisualOnly;
        private bool walkStatusLastMouseLookLocked;
        private bool walkStatusLastMouseLookPaused;
        private int walkStatusLastColliderCount = -1;
        private int walkStatusLastVisualBubbleCount = -1;
        private WalkCollisionResidencyState walkStatusLastResidencyState;
        private bool walkStatusLastTeleportPending;
        private bool walkStatusLastGravityGated;
        private bool walkStatusLastBoundaryClamped;
        private bool walkTeleportPending;
        private int _walkTeleportGeneration;
        private System.Numerics.Vector3 walkTeleportTargetFeet;
        private System.Numerics.Vector3 walkTeleportTargetMin;
        private System.Numerics.Vector3 walkTeleportTargetMax;
        private System.Numerics.Vector3 walkTeleportBubbleCenter;
        private float walkTeleportBubbleRadius;
        private Scene3DPreviewSnapshot? walkTeleportSnapshot;
        private readonly object walkLiveFeetLock = new();
        private System.Numerics.Vector3 walkPublishedLiveFeet;
        private readonly HashSet<Scene3DRegionKey> protectedWalkRegionKeys = new();
        private readonly HashSet<string> protectedWalkBundlePaths = new(StringComparer.OrdinalIgnoreCase);
        private bool lastPublishedWalkProtectionActive;
        private int lastPublishedWalkRegionCount = -1;
        private int lastPublishedWalkRegionHash;
        private Scene3DPreviewSnapshot? lastPublishedWalkSnapshot;
        private sealed class CachedWalkSpatialIndex(Scene3DPreviewSnapshot snapshot, Scene3DSpatialIndex index)
        {
            public readonly Scene3DPreviewSnapshot Snapshot = snapshot;
            public readonly Scene3DSpatialIndex Index = index;
        }
        private CachedWalkSpatialIndex? cachedWalkSpatialIndex;
        private int walkSpatialIndexBuildInFlight;
        internal event Action<AssetStudio.Models.WalkCollisionEnvelope, IReadOnlyCollection<Scene3DRegionKey>, IReadOnlyCollection<string>>? WalkCollisionEnvelopeChanged;
        private Scene3DSpatialOverlayBuffer? sceneSpatialOverlayBuffer;
        private Scene3DSpatialOverlayFlags sceneSpatialOverlayBuiltFlags;
        private Scene3DPreviewSnapshot? sceneSpatialOverlayBuiltSnapshot;
        private bool sceneSpatialOverlayBuiltTriggers;
        private bool sceneSpatialOverlayBuiltInactive;
        private uint sceneSpatialOverlayBuiltLayerMask = uint.MaxValue;
        private bool sceneSpatialOverlayBuiltRejectAllLayers;
        private bool sceneSpatialOverlayDirty;
        private bool pendingReleaseOverlayGlBuffers;
        private bool pendingReleaseWalkAvatarGlBuffers;
        private Scene3DMeshDebugMode _scene3DMeshDebugMode = Scene3DMeshDebugMode.None;
        private Scene3DDiagnosticBufferMode _scene3DDiagnosticBufferMode = Scene3DDiagnosticBufferMode.None;
        private bool pendingReleaseMeshDebugVbos;

        internal sealed class Scene3DLazyResolveScope : IDisposable
        {
            private readonly IDisposable? _ownedScope;
            private int _disposed;

            public Scene3DLazyResolveScope(
                Func<Scene3DUniqueMesh, Mesh?>? resolveMesh,
                Func<string, long, TerrainData?>? resolveTerrainData,
                IDisposable? ownedScope = null,
                Func<string, string?, long, TerrainData?>? resolveTerrainDataWithPath = null)
            {
                ResolveMesh = resolveMesh;
                ResolveTerrainData = resolveTerrainData;
                if (resolveTerrainDataWithPath == null
                    && ownedScope is AssetStudio.Avalonia.Services.Scene3D.Scene3DScopedLazyResolveSession scopedSession)
                {
                    resolveTerrainDataWithPath = scopedSession.ResolveTerrainData;
                }
                ResolveTerrainDataWithPath = resolveTerrainDataWithPath;
                _ownedScope = ownedScope;
            }

            public Func<Scene3DUniqueMesh, Mesh?>? ResolveMesh { get; }
            public Func<string, long, TerrainData?>? ResolveTerrainData { get; }
            public Func<string, string?, long, TerrainData?>? ResolveTerrainDataWithPath { get; }

            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _ownedScope?.Dispose();
                }
            }
        }

        internal Func<string, long, TerrainData?>? Scene3DResolveTerrainData { get; set; }
        internal Func<string, string?, long, TerrainData?>? Scene3DResolveTerrainDataWithPath { get; set; }
        internal Func<Scene3DUniqueMesh, Mesh?>? Scene3DResolveMeshForDebug { get; set; }
        internal Func<System.Threading.CancellationToken, Scene3DLazyResolveScope>? Scene3DBeginLazyResolveScope { get; set; }

        private Scene3DDisplayMode _scene3DDisplayMode = Scene3DDisplayMode.LitPbr;
        private bool _scene3DUseSceneLights = true;
        private bool scene3DSuspendedByHiddenTab;

        private int sceneSelectionBoxVao;
        private int sceneSelectionBoxVbo;
        private readonly float[] sceneSelectionBoxVertsScratch = new float[24 * 3];
        private int scene3DSelectedItemIndex = -1;
        private bool scene3DPickingHandlersAttached;
        private bool scene3DPointerDownLeft;
        private global::Avalonia.Point scene3DPointerDownPos;
        private int scene3DPointerClickCount;

        public event Action<Scene3DPickHit?>? Scene3DObjectPicked;
        internal event Action<Scene3DPreviewSnapshot, IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>>? Scene3DMeshBatchReceived;
        internal event Action<Scene3DPreviewSnapshot, bool, bool>? Scene3DGlFallbackSyncRequested;

        private volatile bool scene3DGlMeshesDeferred;
        private volatile bool scene3DGlTexturesDeferred;
        private bool scene3DGlMeshSyncInFlight;
        private bool scene3DGlTextureSyncInFlight;
        private bool scene3DGlMeshDeferredWhileSyncing;
        private bool scene3DGlTextureDeferredWhileSyncing;

        private Scene3DPreviewSnapshot? activeSceneSnapshot;
        private Scene3DPreviewViewModel? activeSceneViewModel;
        private bool IsInspectingIn3D => !isUnifiedAssetPreviewMode && activeSceneViewModel is { ForcePerspective: true, IsStudioCamera: false };
        private FreeFlyCameraState NavigationCamera => IsInspectingIn3D ? _camera.Inspection : _camera.Studio;
        private int lastReportedVisible = -1;
        private readonly int[] _sceneViewportScratch = new int[4];
        private int lastReportedFrustumCulled = -1;
        private int lastReportedOcclusionCulled = -1;
        private int lastReportedFilterCulled = -1;
        private int lastReportedLodCulled = -1;

        private ViewportOrbit NavigationOrbit => IsInspectingIn3D ? _camera.InspectionOrbit : _camera.StudioOrbit;

        internal bool IsUnifiedSceneRendererActive => isScene3DMode || isUnifiedAssetPreviewMode;
        internal bool IsScene3DStreamingLoadActive => isScene3DMode && isScene3DStreamingLoad;
        public bool IsUnifiedAssetPreviewActive => isUnifiedAssetPreviewMode;
        private Scene3DCameraInfo? SelectedSceneCamera => isScene3DMode && !isUnifiedAssetPreviewMode ? activeSceneViewModel?.SelectedCamera.Camera : null;
        private Scene3DCameraInfo? TryGetActiveUnitySceneCamera() =>
            isScene3DMode
            && !isUnifiedAssetPreviewMode
            && activeSceneViewModel is { UsesPlanarNavigation: false, ForcePerspective: false } vm
                ? vm.SelectedCamera.Camera
                : null;
        private bool IsPlanarCameraActive => isScene3DMode && !isUnifiedAssetPreviewMode && activeSceneViewModel?.UsesPlanarNavigation == true;
        internal bool IsWalkModeActive => isScene3DMode && !isUnifiedAssetPreviewMode && activeSceneViewModel is { CanUseWalkMode: true, IsWalkModeEnabled: true };
        internal bool IsFreeCameraActive => isScene3DMode && !isUnifiedAssetPreviewMode && activeSceneViewModel is { CanUseFreeCamera: true, IsFreeCameraEnabled: true, IsWalkModeEnabled: false };
        internal Scene3DWalkController WalkController => sceneWalkController;
        internal Scene3DColliderIndex? ActiveSceneColliderIndex => sceneColliderIndex;
        internal Scene3DSpatialOverlayBuffer? ActiveSpatialOverlayBuffer => sceneSpatialOverlayBuffer;
        internal bool IsWalkTeleportPending => walkTeleportPending;
        internal AssetStudio.Models.WalkCollisionEnvelope CurrentWalkCollisionEnvelope
        {
            get
            {
                if (!IsWalkModeActive)
                {
                    return default;
                }

                sceneWalkController.BubbleLoadTimeEmaSeconds = _walkJobs.BubbleLoadTimeEmaSeconds;
                return sceneWalkController.ComputeCollisionEnvelope(isActive: true);
            }
        }

        internal IReadOnlyCollection<Scene3DRegionKey> ProtectedWalkRegionKeys => protectedWalkRegionKeys;
        internal IReadOnlyCollection<string> ProtectedWalkBundlePaths => protectedWalkBundlePaths;
        public Scene3DMeshDebugMode Scene3DMeshDebugMode => _scene3DMeshDebugMode;
        public Scene3DDiagnosticBufferMode Scene3DDiagnosticBufferMode => _scene3DDiagnosticBufferMode;
        private float SceneAspect => Bounds.Width > 0 && Bounds.Height > 0 ? (float)(Bounds.Width / Bounds.Height) : 1f;
        internal bool IsScene3DSuspendedByHiddenTab => scene3DSuspendedByHiddenTab;

        internal bool IsSceneShaderCompositeAllowedForCurrentModes(Scene3DDisplayMode displayMode)
            => IsSceneShaderCompositeAllowed(displayMode) && _scene3DMeshDebugMode == Scene3DMeshDebugMode.None;

        internal bool ShouldRenderUnifiedScene3DPass() =>
            IsUnifiedSceneRendererActive
            && (activeSceneSnapshot != null
                || _sceneMeshes.Meshes != null
                || _uploads.HasFullUpload
                || _uploads.HasMeshes
                || scene3DGlMeshesDeferred
                || HasPendingScene3DShaderFrame);

        public Scene3DDisplayMode Scene3DDisplayMode => _scene3DDisplayMode;
        public bool Scene3DUseSceneLights => _scene3DUseSceneLights;

        internal bool ShouldDeferOpenGlStreamingUploads(bool forceGlUpload = false) =>
            !forceGlUpload
            && isScene3DMode
            && !isUnifiedAssetPreviewMode
            && activeSceneViewModel?.IsShaderViewEnabled == true
            && IsSceneShaderCompositeAllowedForCurrentModes(ResolveCurrentScene3DDisplayMode());

        internal bool IsSceneShaderGpuHiZActive => sceneShaderGpuHiZActive;

        internal bool ShouldRetainCpuOccluderMeshes() =>
            !(sceneShaderGpuHiZActive
              && isScene3DMode
              && !isUnifiedAssetPreviewMode
              && activeSceneViewModel?.IsShaderViewEnabled == true
              && IsSceneShaderCompositeAllowedForCurrentModes(ResolveCurrentScene3DDisplayMode()));

        internal int RetainedCpuOccluderCount
        {
            get
            {
                var occluders = sceneOccluderMeshes;
                if (occluders == null)
                {
                    return 0;
                }
                int count = 0;
                for (int i = 0; i < occluders.Length; i++)
                {
                    if (occluders[i] != null)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        internal void SetSceneShaderGpuHiZActive(bool active)
        {
            bool changed = false;
            bool cleared = false;
            lock (scene3DUploadLock)
            {
                if (sceneShaderGpuHiZActive != active)
                {
                    sceneShaderGpuHiZActive = active;
                    changed = true;
                }

                if (active && !ShouldRetainCpuOccluderMeshes() && sceneOccluderMeshes != null)
                {
                    sceneOccluderMeshes = null;
                    sceneOccluderLoadId = -1;
                    cleared = true;
                }
            }

            if (cleared)
            {
                System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                InvalidateSceneOcclusionCuller();
            }

            if (changed && !active && isScene3DMode && activeSceneSnapshot != null)
            {
                EnsureDeferredGlMeshesWhenCpuOccludersNeeded();
                RequestDeferredGlFallbackSyncIfNeeded();
            }
        }

        private void ReleaseCpuOccludersIfShaderGpuHiZActive()
        {
            if (ShouldRetainCpuOccluderMeshes())
            {
                return;
            }

            bool cleared = false;
            lock (scene3DUploadLock)
            {
                if (sceneOccluderMeshes != null)
                {
                    sceneOccluderMeshes = null;
                    sceneOccluderLoadId = -1;
                    cleared = true;
                }
            }

            if (cleared)
            {
                System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                InvalidateSceneOcclusionCuller();
            }
        }

        private void EnsureDeferredGlMeshesWhenCpuOccludersNeeded()
        {
            if (!ShouldRetainCpuOccluderMeshes())
            {
                return;
            }

            lock (scene3DUploadLock)
            {
                if (isScene3DMode
                    && activeSceneSnapshot is { UniqueMeshCount: > 0 }
                    && sceneOccluderMeshes == null
                    && activeSceneViewModel?.EnableOcclusionCulling == true)
                {
                    scene3DGlMeshesDeferred = true;
                }
            }
        }

        internal static bool ShouldWaitForSceneShaderFrame(Scene3DPreviewViewModel vm, bool unifiedPresented) =>
            vm.IsShaderViewEnabled && !unifiedPresented;

        internal static bool ShouldRunCpuOcclusionCulling(
            bool isUnifiedSingle,
            bool isShaderViewEnabled,
            Scene3DDisplayMode displayMode,
            bool enableOcclusionCulling)
        {
            if (isUnifiedSingle || !enableOcclusionCulling)
            {
                return false;
            }

            if (isShaderViewEnabled && IsSceneShaderCompositeAllowed(displayMode))
            {
                return false;
            }

            return true;
        }

        private void ReleasePreviousSceneStateBeforeSwap(Scene3DPreviewSnapshot? nextSnapshot)
        {
            PickSession.Cancel();
            lastUnifiedOverlayOnlySnapshot = null;
            lastUnifiedOverlayOnlyValid = false;
            var previousSnapshot = activeSceneSnapshot;
            if (previousSnapshot != null && !ReferenceEquals(previousSnapshot, nextSnapshot))
            {
                previousSnapshot.ReleaseRetainedUnityAssets();
                previousSnapshot.ReleasePreparedMeshGeometries();
            }

            _visibility.Reset(releaseBuffer: false);
            _shaderVisibility.Reset(releaseBuffer: false);
            bool preserveWalkCharacter = nextSnapshot != null
                && activeSceneViewModel is { IsWalkModeEnabled: true, CanUseWalkMode: true } walkVm
                && ShouldPreserveWalkCharacterAcrossSceneSwap(walkVm);
            ClearSceneShaderViewCaches(clearNativeWalkAvatar: !preserveWalkCharacter);
            _drawPlan.Clear(releaseBuffer: false);
            ReleaseWalkAndOverlayCpuResources(preserveWalkCharacter);
            pendingReleaseOverlayGlBuffers = true;
            if (!preserveWalkCharacter)
            {
                pendingReleaseWalkAvatarGlBuffers = true;
            }
            pendingReleaseMeshDebugVbos = true;
            System.Threading.Volatile.Write(ref uploadedScene3DShaderFrame, null);
        }

        private bool ShouldPreserveWalkCharacterAcrossSceneSwap(Scene3DPreviewViewModel vm)
        {
            if (sceneWalkCharacterAsset == null || sceneWalkCharacterAsset.IsDisposed || sceneWalkCharacterAnimator == null)
            {
                return false;
            }

            var desiredMode = vm.WalkAvatarMode;
            if (desiredMode == Scene3DWalkAvatarMode.Capsule || desiredMode != sceneWalkCharacterLoadedMode)
            {
                return false;
            }

            if (desiredMode == Scene3DWalkAvatarMode.CustomGlb
                && !string.Equals(vm.CustomWalkAvatarPath, sceneWalkCharacterLoadedCustomPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        internal void RequestDeferredGlFallbackSyncIfNeeded()
        {
            Scene3DPreviewSnapshot? snapshot;
            bool needMeshes;
            bool needTextures;
            lock (scene3DUploadLock)
            {
                snapshot = activeSceneSnapshot;
                if (!isScene3DMode || snapshot == null)
                {
                    return;
                }

                needMeshes = scene3DGlMeshesDeferred && !scene3DGlMeshSyncInFlight;
                needTextures = scene3DGlTexturesDeferred && !scene3DGlTextureSyncInFlight;
                if (!needMeshes && !needTextures)
                {
                    return;
                }

                if (needMeshes)
                {
                    scene3DGlMeshSyncInFlight = true;
                    scene3DGlMeshesDeferred = false;
                    scene3DGlMeshDeferredWhileSyncing = false;
                }

                if (needTextures)
                {
                    scene3DGlTextureSyncInFlight = true;
                    scene3DGlTexturesDeferred = false;
                    scene3DGlTextureDeferredWhileSyncing = false;
                }
            }

            Scene3DGlFallbackSyncRequested?.Invoke(snapshot, needMeshes, needTextures);
        }

        internal (bool Meshes, bool Textures) DeferScene3DInspectionAssets(Scene3DPreviewSnapshot snapshot, bool streamMeshes)
        {
            lock (scene3DUploadLock)
            {
                if (!ReferenceEquals(activeSceneSnapshot, snapshot) || !ShouldDeferOpenGlStreamingUploads())
                    return default;
                bool meshes = streamMeshes && snapshot.UniqueMeshCount > 0;
                bool textures = snapshot.UniqueTextureCount > 0;
                scene3DGlMeshesDeferred |= meshes;
                scene3DGlTexturesDeferred |= textures;
                return (meshes, textures);
            }
        }

        internal void SetSceneShaderOccluder(Scene3DPreviewSnapshot snapshot, int meshIndex, Scene3DOccluderMesh occluder)
        {
            SetSceneShaderOccluders(snapshot, [(meshIndex, occluder)]);
        }

        internal void SetSceneShaderOccluders(
            Scene3DPreviewSnapshot snapshot,
            IReadOnlyList<(int MeshIndex, Scene3DOccluderMesh Occluder)> batch)
        {
            if (batch == null || batch.Count == 0 || !ShouldRetainCpuOccluderMeshes())
            {
                return;
            }

            lock (scene3DUploadLock)
            {
                if (!ReferenceEquals(activeSceneSnapshot, snapshot) || snapshot.UniqueMeshCount <= 0 || !ShouldRetainCpuOccluderMeshes())
                {
                    return;
                }

                var occluders = EnsureOccluderArrayCapacityLocked(_uploads.Generation, snapshot.UniqueMeshCount);
                bool anyUpdated = false;
                for (int i = 0; i < batch.Count; i++)
                {
                    var (meshIndex, occluder) = batch[i];
                    if ((uint)meshIndex < (uint)snapshot.UniqueMeshCount && occluder is { IsValid: true })
                    {
                        occluders[meshIndex] = occluder;
                        anyUpdated = true;
                    }
                }

                if (anyUpdated)
                {
                    System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                    InvalidateSceneOcclusionCuller();
                }
            }
        }

        internal void NotifyDeferredGlFallbackSyncCompleted(
            Scene3DPreviewSnapshot snapshot,
            bool syncedMeshes,
            bool syncedTextures,
            bool completedSuccessfully)
        {
            bool shouldRedispatch = false;
            lock (scene3DUploadLock)
            {
                if (!isScene3DMode || !ReferenceEquals(activeSceneSnapshot, snapshot))
                {
                    return;
                }

                if (syncedMeshes)
                {
                    scene3DGlMeshSyncInFlight = false;
                    if (!completedSuccessfully || scene3DGlMeshDeferredWhileSyncing)
                    {
                        scene3DGlMeshesDeferred = true;
                        scene3DGlMeshDeferredWhileSyncing = false;
                    }
                }

                if (syncedTextures)
                {
                    scene3DGlTextureSyncInFlight = false;
                    if (!completedSuccessfully || scene3DGlTextureDeferredWhileSyncing)
                    {
                        scene3DGlTexturesDeferred = true;
                        scene3DGlTextureDeferredWhileSyncing = false;
                    }
                }

                shouldRedispatch = completedSuccessfully
                    && !ShouldDeferOpenGlStreamingUploads()
                    && (scene3DGlMeshesDeferred || scene3DGlTexturesDeferred);
            }

            if (shouldRedispatch)
            {
                Dispatcher.UIThread.Post(RequestDeferredGlFallbackSyncIfNeeded, DispatcherPriority.Background);
            }
        }

        public void SetScene3DDisplayMode(Scene3DDisplayMode mode)
        {
            if (_scene3DDisplayMode == mode)
            {
                return;
            }

            PickSession.Cancel();
            _scene3DDisplayMode = mode;
            if (isScene3DMode)
            {
                MarkSceneShaderDirty();
                if (!IsSceneShaderCompositeAllowed(mode))
                {
                    EnsureDeferredGlMeshesWhenCpuOccludersNeeded();
                    RequestDeferredGlFallbackSyncIfNeeded();
                }
                else
                {
                    ReleaseCpuOccludersIfShaderGpuHiZActive();
                }
            }
            if (IsUnifiedSceneRendererActive)
            {
                RequestNextFrameRendering();
            }
        }

        public void SetScene3DUseSceneLights(bool useSceneLights)
        {
            if (_scene3DUseSceneLights == useSceneLights)
            {
                return;
            }

            _scene3DUseSceneLights = useSceneLights;
            if (isScene3DMode)
            {
                MarkSceneShaderDirty();
            }
            if (IsUnifiedSceneRendererActive)
            {
                RequestNextFrameRendering();
            }
        }

        private Scene3DPreviewSnapshot? lastUnifiedOverlayOnlySnapshot;
        private System.Numerics.Matrix4x4 lastUnifiedOverlayOnlyViewProj;
        private bool lastUnifiedOverlayOnlyValid;

        public void ApplyScene3DLiveMaterialOverride(MaterialLivePreviewOverride? liveOverride)
        {
            lock (scene3DUploadLock)
            {
                activeSceneLiveMaterialOverride = liveOverride;
                pendingLiveOverrideGpuSync = true;
            }

            if (HasDirect3D12MeshImage) RequestNativeMeshRender();
            NotifySceneShaderLiveEditChanged();
            RequestNextFrameRendering();
        }

        public void ClearScene3DLiveMaterialOverrides()
            => ApplyScene3DLiveMaterialOverride(null);

        public void ApplyScene3DLiveTransformOverride(Scene3DLiveTransformOverride? transformOverride)
        {
            lock (scene3DUploadLock)
            {
                if (transformOverride == null)
                {
                    activeSceneLiveTransformOverrides = Array.Empty<Scene3DLiveTransformOverride>();
                }
                else
                {
                    UpsertSceneLiveTransformOverrideLocked(transformOverride);
                }
            }

            NotifySceneShaderLiveEditChanged();
            RequestNextFrameRendering();
        }

        public void ClearScene3DLiveTransformOverrides()
            => ApplyScene3DLiveTransformOverride(null);

        internal static bool MatchesSceneItemTransformOverride(
            Scene3DRenderItem? item,
            Scene3DLiveTransformOverride? transformOverride)
            => SceneItemOverrides.MatchesSceneItemTransformOverride(item, transformOverride);

        internal static void ComputeEffectiveWorldBounds(
            Scene3DRenderItem item,
            Scene3DPreviewSnapshot? snapshot,
            Scene3DLiveTransformOverride? transformOverride,
            out System.Numerics.Matrix4x4 effectiveWorldMatrix,
            out System.Numerics.Vector3 effectiveWorldMin,
            out System.Numerics.Vector3 effectiveWorldMax,
            out bool effectiveIsActive)
            => SceneItemOverrides.ComputeEffectiveWorldBounds(item, snapshot, transformOverride, out effectiveWorldMatrix,
                out effectiveWorldMin, out effectiveWorldMax, out effectiveIsActive);

        private static string GetFileNameCrossPlatform(string path) => SceneItemOverrides.GetFileNameCrossPlatform(path);

        private bool colliderBuildCancelledByHiddenTab;

        internal bool IsColliderIndexBuildActive =>
            _walkJobs != null && (_walkJobs.IsBuildingIndex || _walkJobs.IsBuildingBubble);

        internal void SuspendScene3DForHiddenTab()
        {
            bool hadActiveColliderBuild = IsColliderIndexBuildActive;
            _walkJobs?.CancelIndex();
            _walkJobs?.CancelBubble();
            if (hadActiveColliderBuild)
            {
                colliderBuildCancelledByHiddenTab = true;
            }

            ReleaseWalkMouseLookLock(pauseHover: false);
            StopSceneFlyTimer();

            if (!isScene3DMode)
            {
                return;
            }

            PickSession?.Cancel();
            scene3DSuspendedByHiddenTab = true;
            scene3DPointerDownLeft = false;
            isSceneCameraPointerDragging = false;
        }

        internal void ResumeScene3DAfterHiddenTab()
        {
            bool wasSuspended = scene3DSuspendedByHiddenTab || _suspendedForHiddenTab;
            _suspendedForHiddenTab = false;
            scene3DSuspendedByHiddenTab = false;
            if (!isScene3DMode)
            {
                colliderBuildCancelledByHiddenTab = false;
                return;
            }

            if (wasSuspended && (colliderBuildCancelledByHiddenTab || _walkJobs?.HasIndex == true)
                && activeSceneSnapshot != null && activeSceneViewModel != null)
            {
                colliderBuildCancelledByHiddenTab = false;
                EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, activeSceneViewModel, allowAsync: true);
            }

            if (wasSuspended && IsWalkModeActive)
            {
                sceneWalkController.InvalidateGroundSupport();
                EnsureSceneFlyTimerRunning();
            }
            else if (wasSuspended && pressedFlyKeys.Count > 0 && IsFreeCameraActive)
            {
                EnsureSceneFlyTimerRunning();
            }

            // Debug modes can require GL even when the original shader backend is enabled.
            if (!ShouldDeferOpenGlStreamingUploads())
                RequestDeferredGlFallbackSyncIfNeeded();
            MarkSceneShaderDirty();
            RequestNextFrameRendering();
        }

        public void SetSelectedScene3DItemIndex(int itemIndex)
        {
            if (scene3DSelectedItemIndex == itemIndex)
            {
                return;
            }

            scene3DSelectedItemIndex = itemIndex;
            if (IsUnifiedSceneRendererActive)
            {
                RequestNextFrameRendering();
            }
        }

        public void FocusCameraOnScene3DItem(Scene3DRenderItem item)
        {
            if (item == null || !IsUnifiedSceneRendererActive)
            {
                return;
            }

            var itemMin = item.WorldMin;
            var itemMax = item.WorldMax;
            var fullMin = activeSceneSnapshot?.BoundsMin ?? itemMin;
            var fullMax = activeSceneSnapshot?.BoundsMax ?? itemMax;

            if (isUnifiedAssetPreviewMode)
            {
                NavigationOrbit.Target = (itemMin + itemMax) * 0.5f;
                float radius = MathF.Max(0.01f, (itemMax - itemMin).Length() * 0.5f);
                NavigationOrbit.Distance = Math.Clamp(
                    radius * 2.55f,
                    MathF.Max(0.05f, _camera.BaseRadius * 0.25f),
                    MathF.Max(500f, _camera.BaseRadius * 80f));
                RequestNextFrameRendering();
                return;
            }

            _camera.Studio.FocusBounds(itemMin, itemMax, fullMin, fullMax);
            if (activeSceneViewModel is { IsStudioCamera: false } vm)
                vm.SelectedCamera = Scene3DCameraChoice.Studio;
            _camera.Planar.Frame(itemMin, itemMax, fullMin, fullMax, SceneAspect, null);
            NavigationOrbit.Target = (itemMin + itemMax) * 0.5f;
            float sceneRadius = MathF.Max(0.5f, (itemMax - itemMin).Length() * 0.5f);
            NavigationOrbit.Distance = Math.Clamp(sceneRadius * 2.4f, 1.5f, 250f);

            if (activeSceneViewModel != null)
            {
                activeSceneViewModel.CameraMoveSpeed = _camera.Studio.MoveSpeed;
                activeSceneViewModel.UpdateCameraReadout(IsPlanarCameraActive ? _camera.Planar.Eye : _camera.Studio.Position);
            }

            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();
            RequestNextFrameRendering();
            SceneShaderLiveUpdateRequested?.Invoke();
        }

        private void PublishLiveWalkFeetForBackground(System.Numerics.Vector3 feet)
        {
            lock (walkLiveFeetLock)
            {
                walkPublishedLiveFeet = feet;
            }
        }

        private System.Numerics.Vector3 ReadPublishedLiveWalkFeet()
        {
            lock (walkLiveFeetLock)
            {
                return walkPublishedLiveFeet;
            }
        }

        public bool TeleportWalkAvatarToItem(Scene3DRenderItem item)
        {
            var vm = activeSceneViewModel;
            var snapshot = activeSceneSnapshot;
            if (item == null || !IsWalkModeActive || vm == null || snapshot == null)
            {
                return false;
            }

            var filter = GetActiveWalkColliderFilter();
            var itemCenter = (item.WorldMin + item.WorldMax) * 0.5f;
            if (!float.IsFinite(itemCenter.X) || !float.IsFinite(itemCenter.Y) || !float.IsFinite(itemCenter.Z))
            {
                return false;
            }
            float margin = MathF.Max(sceneWalkController.Config.SafeRadius() * 4f, 4.0f);
            bool needVisualBubble = vm.UseVisualMeshColliders && !vm.HasAllLayersHidden;
            bool indexReady = sceneColliderIndex != null
                && !sceneColliderIndex.IsDisposed
                && ReferenceEquals(sceneColliderIndexSnapshot, snapshot);

            var estimatedTargetFeet = sceneWalkController.ComputeSafeTeleportFeetPosition(
                item.WorldMin,
                item.WorldMax,
                sceneWalkController.FeetPosition,
                indexReady ? sceneColliderIndex : null,
                filter,
                out _);
            if (!float.IsFinite(estimatedTargetFeet.X) || !float.IsFinite(estimatedTargetFeet.Y) || !float.IsFinite(estimatedTargetFeet.Z))
            {
                estimatedTargetFeet = itemCenter;
            }

            bool destinationResident = indexReady
                && (!needVisualBubble
                    || (sceneColliderIndex!.IsPositionInsideVisualMeshBubbleMargin(itemCenter, margin)
                        && sceneColliderIndex.IsPositionInsideVisualMeshBubbleMargin(estimatedTargetFeet, margin)));

            if (!destinationResident && ShouldUseAsyncWalkColliderBuild(allowAsync: true))
            {
                // Non-blocking async teleport: cancel stale work, cover both item center and exterior targetFeet, then snap atomically.
                _walkJobs.CancelAllForTeleport();
                walkTeleportPending = true;
                walkTeleportSnapshot = snapshot;
                walkTeleportTargetMin = item.WorldMin;
                walkTeleportTargetMax = item.WorldMax;
                walkTeleportTargetFeet = estimatedTargetFeet;
                PublishLiveWalkFeetForBackground(estimatedTargetFeet);

                sceneWalkController.BubbleLoadTimeEmaSeconds = _walkJobs.BubbleLoadTimeEmaSeconds;
                float baseRadius = sceneWalkController.ComputeRecommendedBubbleRadius(Scene3DColliderIndex.DefaultVisualMeshBubbleRadius);
                var bubbleCenter = (itemCenter + estimatedTargetFeet) * 0.5f;
                float halfSpan = System.Numerics.Vector3.Distance(itemCenter, estimatedTargetFeet) * 0.5f;
                float bubbleRadius = MathF.Max(baseRadius, halfSpan + margin * 2f + 16f);
                walkTeleportBubbleCenter = bubbleCenter;
                walkTeleportBubbleRadius = bubbleRadius;
                var envPad = new System.Numerics.Vector3(bubbleRadius, MathF.Max(bubbleRadius, 96f), bubbleRadius);
                var envMin = System.Numerics.Vector3.Min(item.WorldMin, bubbleCenter - envPad);
                var envMax = System.Numerics.Vector3.Max(item.WorldMax, bubbleCenter + envPad);
                var liveOverrides = CaptureLiveTransformOverridesSnapshot();
                var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);

                if (!indexReady)
                {
                    bool skipNative = vm.UseVisualMeshColliders && (ResolveEffectiveSpatialOverlayFlags(vm) & Scene3DSpatialOverlayFlags.Colliders) == 0;
                    bool wantFallback = !vm.UseVisualMeshColliders && vm.WalkUseVisualMeshFallback;
                    _walkJobs.StartIndex(
                        CaptureWalkOccluders(),
                        CaptureWalkResolver(),
                        PostWalkIndexReady,
                        snapshot,
                        wantFallback,
                        skipNative,
                        wantInitialVisualBubble: needVisualBubble,
                        initialBubbleCenter: bubbleCenter,
                        vm.ShowInactiveObjects,
                        vm.VisibleLayerMask,
                        bubbleRadius: bubbleRadius,
                        envelopeBoundsMin: envMin,
                        envelopeBoundsMax: envMax,
                        cullingAccelerator: accelerator,
                        liveTransformOverrides: liveOverrides,
                        forceRetry: true);
                }
                else if (needVisualBubble)
                {
                    _walkJobs.StartBubble(
                        CaptureWalkOccluders(),
                        CaptureWalkResolver(),
                        PostWalkBubbleReady,
                        sceneColliderIndex!,
                        snapshot,
                        bubbleCenter,
                        vm.ShowInactiveObjects,
                        vm.VisibleLayerMask,
                        invalidatesGround: true,
                        bubbleRadius: bubbleRadius,
                        envelopeBoundsMin: envMin,
                        envelopeBoundsMax: envMax,
                        cullingAccelerator: accelerator,
                        liveTransformOverrides: liveOverrides,
                        getLiveFeetPosition: ReadPublishedLiveWalkFeet,
                        staleDistanceTolerance: bubbleRadius,
                        forceSupersede: true);
                }

                UpdateWalkStatusReadout(vm);
                EnsureSceneFlyTimerRunning();
                return true;
            }

            walkTeleportPending = false;
            walkTeleportSnapshot = null;
            EnsureWalkColliderIndexIfNeeded(snapshot, vm, allowAsync: false);
            var targetFeet = sceneWalkController.ComputeSafeTeleportFeetPosition(
                item.WorldMin,
                item.WorldMax,
                sceneWalkController.FeetPosition,
                sceneColliderIndex,
                filter,
                out float facingYawRadians);

            sceneWalkController.Teleport(targetFeet, yawRadians: facingYawRadians, pitchRadians: -0.18f);
            _walkTeleportGeneration++;
            PublishLiveWalkFeetForBackground(targetFeet);
            UpdateWalkVisualMeshBubbleIfNeeded(snapshot, vm, centerOverride: targetFeet, allowAsync: true);
            sceneWalkController.ReconcileAfterColliderSwap(sceneColliderIndex, filter);
            sceneWalkCharacterAnimator?.NotifyColliderTransition();
            UpdateWalkCharacterAnimationAndFootIk(0f, notify: false);
            sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var eye, out _, out _);
            vm.UpdateCameraReadout(eye);
            UpdateWalkStatusReadout(vm);
            PublishWalkCollisionProtection(snapshot, force: true);
            EnsureSceneFlyTimerRunning();
            InvalidateSceneOcclusionCuller();
            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();
            RequestNextFrameRendering();
            SceneShaderLiveUpdateRequested?.Invoke();
            return true;
        }

        private bool TryCompletePendingWalkTeleport(Scene3DPreviewViewModel vm)
        {
            if (!walkTeleportPending)
            {
                return false;
            }

            var snapshot = activeSceneSnapshot;
            if (!IsWalkModeActive || snapshot == null || !ReferenceEquals(walkTeleportSnapshot, snapshot))
            {
                walkTeleportPending = false;
                walkTeleportSnapshot = null;
                PublishLiveWalkFeetForBackground(sceneWalkController.FeetPosition);
                return false;
            }

            bool needVisualBubble = vm.UseVisualMeshColliders && !vm.HasAllLayersHidden;
            var index = sceneColliderIndex;
            bool indexReady = index != null && !index.IsDisposed && ReferenceEquals(sceneColliderIndexSnapshot, snapshot);

            if ((!indexReady && _walkJobs.IndexState == WalkCollisionResidencyState.Failed)
                || (indexReady && needVisualBubble && _walkJobs.BubbleState == WalkCollisionResidencyState.Failed))
            {
                string? err = _walkJobs.LastBubbleError ?? _walkJobs.LastIndexError;
                Logger.Warning($"Async Walk teleport aborted because destination collision failed to load: {err ?? "unknown error"}");
                walkTeleportPending = false;
                walkTeleportSnapshot = null;
                PublishLiveWalkFeetForBackground(sceneWalkController.FeetPosition);
                UpdateWalkStatusReadout(vm);
                return false;
            }

            if (!indexReady)
            {
                return false;
            }

            var itemCenter = (walkTeleportTargetMin + walkTeleportTargetMax) * 0.5f;
            if (needVisualBubble)
            {
                float margin = MathF.Max(sceneWalkController.Config.SafeRadius() * 4f, 4.0f);
                if (!index!.IsPositionInsideVisualMeshBubbleMargin(walkTeleportTargetFeet, margin)
                    || !index.IsPositionInsideVisualMeshBubbleMargin(itemCenter, margin))
                {
                    return false;
                }
            }

            walkTeleportPending = false;
            walkTeleportSnapshot = null;
            var filter = GetActiveWalkColliderFilter();
            var targetFeet = sceneWalkController.ComputeSafeTeleportFeetPosition(
                walkTeleportTargetMin,
                walkTeleportTargetMax,
                sceneWalkController.FeetPosition,
                index,
                filter,
                out float facingYawRadians);

            sceneWalkController.Teleport(targetFeet, yawRadians: facingYawRadians, pitchRadians: -0.18f);
            _walkTeleportGeneration++;
            PublishLiveWalkFeetForBackground(targetFeet);
            sceneWalkController.ReconcileAfterColliderSwap(index, filter);
            sceneWalkCharacterAnimator?.NotifyColliderTransition();
            UpdateWalkCharacterAnimationAndFootIk(0f, notify: false);
            sceneWalkController.ComputeCameraPose(index, filter, out var eye, out _, out _);
            vm.UpdateCameraReadout(eye);
            UpdateWalkStatusReadout(vm);
            PublishWalkCollisionProtection(snapshot, force: true);
            EnsureSceneFlyTimerRunning();
            InvalidateSceneOcclusionCuller();
            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();
            RequestNextFrameRendering();
            SceneShaderLiveUpdateRequested?.Invoke();
            return true;
        }

        private void EnsureScene3DPickingHandlersAttached()
        {
            if (scene3DPickingHandlersAttached)
            {
                return;
            }

            scene3DPickingHandlersAttached = true;
            AddHandler(InputElement.PointerPressedEvent, OnScene3DPointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(InputElement.PointerReleasedEvent, OnScene3DPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(InputElement.PointerCaptureLostEvent, OnScene3DPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
            PropertyChanged += OnScene3DControlPropertyChanged;
        }

        private void OnScene3DControlPropertyChanged(object? sender, global::Avalonia.AvaloniaPropertyChangedEventArgs e)
        {
            if (!isScene3DMode)
            {
                if (HasDirect3D12MeshImage && e.Property == BoundsProperty) RequestNativeMeshRender();
                return;
            }

            if (e.Property == BoundsProperty)
            {
                RefreshScene3DShaderCameraNow();
                MarkSceneShaderDirty();
                RequestOpenGlFrameIfNeeded();
                ScheduleCoalescedResizeLiveUpdate();
            }
            else if (e.Property == IsVisibleProperty && IsVisible)
            {
                RefreshScene3DShaderCameraNow();
                MarkSceneShaderDirty();
                RequestOpenGlFrameIfNeeded();
                SceneShaderLiveUpdateRequested?.Invoke();
            }
        }

        private void ScheduleCoalescedResizeLiveUpdate()
        {
            if (sceneResizeLiveUpdatePending)
            {
                return;
            }

            if (global::Avalonia.Controls.TopLevel.GetTopLevel(this) == null)
            {
                SceneShaderLiveUpdateRequested?.Invoke();
                return;
            }

            sceneResizeLiveUpdatePending = true;
            Dispatcher.UIThread.Post(() =>
            {
                sceneResizeLiveUpdatePending = false;
                if (isScene3DMode && !scene3DSuspendedByHiddenTab)
                {
                    SceneShaderLiveUpdateRequested?.Invoke();
                }
            }, DispatcherPriority.Render);
        }

        private void OnScene3DPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (!IsUnifiedSceneRendererActive || IsTransformGizmoDragging || IsWalkModeActive)
            {
                scene3DPointerDownLeft = false;
                return;
            }

            var props = e.GetCurrentPoint(this).Properties;
            if (props.IsLeftButtonPressed && !props.IsRightButtonPressed && !props.IsMiddleButtonPressed)
            {
                scene3DPointerDownLeft = true;
                scene3DPointerDownPos = e.GetPosition(this);
                scene3DPointerClickCount = e.ClickCount;
            }
            else
            {
                scene3DPointerDownLeft = false;
            }
        }

        private void OnScene3DPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            scene3DPointerDownLeft = false;
            bool wasCameraDragging = isSceneCameraPointerDragging;
            isSceneCameraPointerDragging = false;
            if (wasCameraDragging && isScene3DMode && !scene3DSuspendedByHiddenTab)
            {
                MarkSceneShaderDirty();
                RequestNextFrameRendering();
            }
        }

        internal ScenePickSession PickSession { get; } = new();

        public sealed record Scene3DGpuPickRequest(
            Scene3DPreviewSnapshot Snapshot,
            IReadOnlyList<Scene3DRayPicker.AabbCandidate> Candidates,
            float ClickX,
            float ClickY,
            float ViewportWidth,
            float ViewportHeight,
            System.Numerics.Matrix4x4 ViewRightHanded,
            System.Numerics.Matrix4x4 ProjectionOpenGl,
            System.Numerics.Vector3 EyeRightHanded,
            float NearPlane,
            float FarPlane,
            bool Uses2DRenderer);

        public sealed record Scene3DGpuPickOutcome(
            Scene3DPickHit? Hit,
            bool UsedGpuPick,
            HashSet<int>? UnresolvedCandidateIndices);

        public Func<Scene3DGpuPickRequest, System.Threading.CancellationToken, System.Threading.Tasks.Task<Scene3DGpuPickOutcome?>>? Scene3DGpuPickAsync { get; set; }

        private void ApplyScene3DPickResult(Scene3DPickHit? hit, int clickCount)
        {
            scene3DSelectedItemIndex = hit?.Item.Index ?? -1;
            if (clickCount >= 2 && hit != null)
            {
                FocusCameraOnScene3DItem(hit.Item);
            }

            RequestNextFrameRendering();
            Scene3DObjectPicked?.Invoke(hit);
        }

        private void OnScene3DPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (!IsUnifiedSceneRendererActive || !scene3DPointerDownLeft)
            {
                scene3DPointerDownLeft = false;
                return;
            }

            scene3DPointerDownLeft = false;
            if (e.InitialPressMouseButton != MouseButton.Left)
            {
                return;
            }

            var upPos = e.GetPosition(this);
            double dx = upPos.X - scene3DPointerDownPos.X;
            double dy = upPos.Y - scene3DPointerDownPos.Y;
            if (Math.Sqrt(dx * dx + dy * dy) >= Scene3DClickDragThresholdPx)
            {
                return;
            }

            PickSession.Cancel();
            int clickCount = scene3DPointerClickCount;
            if (TryStartAsyncGpuScene3DPick(upPos.X, upPos.Y, clickCount))
            {
                return;
            }

            var hit = TryPickScene3DAtViewportPoint(upPos.X, upPos.Y);
            ApplyScene3DPickResult(hit, clickCount);
        }

        private bool TryStartAsyncGpuScene3DPick(double x, double y, int clickCount)
        {
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            var gpuPick = Scene3DGpuPickAsync;
            bool isUnifiedSingle = isUnifiedAssetPreviewMode && !isScene3DMode;
            if (isUnifiedSingle
                || gpuPick == null
                || !IsUnifiedSceneRendererActive
                || snapshot == null
                || vm == null
                || !vm.IsShaderViewEnabled
                || !IsSceneShaderCompositeAllowed(ResolveCurrentScene3DDisplayMode())
                || Bounds.Width <= 1.0
                || Bounds.Height <= 1.0)
            {
                return false;
            }

            float width = (float)Bounds.Width;
            float height = (float)Bounds.Height;
            ComputeActiveScene3DMatrices(vm, width, height, out var sysView, out var sysProj, out var activeCamPos);
            GetEffectiveScene3DClipPlanes(out float nearPlane, out float farPlane);
            var sysViewProj = sysView * sysProj;
            if (!Scene3DRayPicker.CreateCameraRayFromViewportPoint((float)x, (float)y, width, height, sysViewProj, out var rayOrigin, out var rayDir))
            {
                return false;
            }

            var filters = vm.CreateFilterOptions();
            var pickLodMasks = ScenePickSession.CaptureLodMasks(snapshot, in sysProj, activeCamPos, filters.EnableLodGroups);

            Scene3DLiveTransformOverride[] transformOverrides;
            lock (scene3DUploadLock)
            {
                transformOverrides = EffectiveSceneTransformOverridesLocked();
            }

            Func<Scene3DRenderItem, System.Numerics.Matrix4x4?>? worldOverride = transformOverrides.Length > 0
                ? item => FindTransformOverrideForItem(item, transformOverrides)?.WorldMatrix
                : null;

            Func<Scene3DRenderItem, bool> visibilityFilter = item =>
            {
                var ov = transformOverrides.Length > 0 ? FindTransformOverrideForItem(item, transformOverrides) : null;
                bool effectiveActive = ov != null ? ov.IsActive : item.IsActive;
                return SceneItemOverrides.PassesFilterWithOverride(item, filters, effectiveActive)
                    && (pickLodMasks == null || Scene3DCullingAccelerator.PassesLodMask(item, pickLodMasks));
            };

            var candidates = Scene3DRayPicker.CollectRayAabbCandidates(
                rayOrigin,
                rayDir,
                snapshot,
                visibilityFilter,
                worldOverride);

            if (candidates.Count == 0)
            {
                ApplyScene3DPickResult(null, clickCount);
                return true;
            }

            var occludersSnapshot = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluders = occludersSnapshot != null
                ? new SceneOccluderArrayDictionary(occludersSnapshot)
                : null;
            var gpuMeshes = _sceneMeshes.Meshes;
            int meshCount = gpuMeshes?.Length ?? 0;

            var pickRequest = new Scene3DGpuPickRequest(
                Snapshot: snapshot,
                Candidates: candidates,
                ClickX: (float)x,
                ClickY: (float)y,
                ViewportWidth: width,
                ViewportHeight: height,
                ViewRightHanded: sysView,
                ProjectionOpenGl: sysProj,
                EyeRightHanded: activeCamPos,
                NearPlane: nearPlane,
                FarPlane: farPlane,
                Uses2DRenderer: vm.Uses2DRenderer);

            var lease = PickSession.Begin();
            var token = lease.Token;

            System.Threading.Tasks.Task<Scene3DGpuPickOutcome?> pickTask;
            try
            {
                pickTask = gpuPick(pickRequest, token);
            }
            catch
            {
                PickSession.Complete(lease);
                throw;
            }

            _ = pickTask.ContinueWith(task =>
            {
                if (task.IsFaulted && task.Exception != null)
                {
                    var flattened = task.Exception.Flatten();
                    for (int i = 0; i < flattened.InnerExceptions.Count; i++)
                    {
                        var inner = flattened.InnerExceptions[i];
                        if (inner is not OperationCanceledException and not ObjectDisposedException)
                        {
                            Logger.Warning($"Scene 3D GPU pick task failed: {inner.Message}");
                        }
                    }
                }

                if (token.IsCancellationRequested)
                {
                    PickSession.Complete(lease);
                    return;
                }

                Scene3DPickHit? finalHit = null;
                try
                {
                    Scene3DGpuPickOutcome? outcome = null;
                    if (task.IsCompletedSuccessfully)
                    {
                        outcome = task.Result;
                    }

                    if (outcome is { UsedGpuPick: true })
                    {
                        finalHit = outcome.Hit;

                        // Test any non-GPU candidates (e.g. wireframe colliders or still-streaming meshes) on CPU
                        // and keep whichever surface is closer along the camera-to-mouse ray.
                        var unresolved = outcome.UnresolvedCandidateIndices;
                        if (unresolved != null && unresolved.Count > 0)
                        {
                            var cpuFallbackHit = Scene3DRayPicker.PickClosestItem(
                                rayOrigin,
                                rayDir,
                                snapshot,
                                visibilityFilter: item =>
                                    unresolved.Contains(item.Index)
                                    && (gpuMeshes == null || scene3DGlMeshesDeferred || ((uint)item.MeshIndex < (uint)meshCount && gpuMeshes[item.MeshIndex] != null)),
                                occluderMeshesByMeshIndex: occluders,
                                worldMatrixOverride: worldOverride);
                            if (cpuFallbackHit != null)
                            {
                                if (finalHit == null)
                                {
                                    // Only allow an AABB-only fallback to replace an authoritative GPU miss if
                                    // the unresolved candidate is non-enclosing (or used real triangles).
                                    if (cpuFallbackHit.UsedTriangleTest || cpuFallbackHit.Distance > 0f)
                                    {
                                        finalHit = cpuFallbackHit;
                                    }
                                }
                                else if (cpuFallbackHit.UsedTriangleTest && cpuFallbackHit.Distance < finalHit.Distance)
                                {
                                    finalHit = cpuFallbackHit;
                                }
                            }
                        }
                    }
                    else if (!token.IsCancellationRequested)
                    {
                        finalHit = Scene3DRayPicker.PickClosestItem(
                            rayOrigin,
                            rayDir,
                            snapshot,
                            visibilityFilter: item =>
                                (gpuMeshes == null || scene3DGlMeshesDeferred || ((uint)item.MeshIndex < (uint)meshCount && gpuMeshes[item.MeshIndex] != null))
                                && visibilityFilter(item),
                            occluderMeshesByMeshIndex: occluders,
                            worldMatrixOverride: worldOverride);
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!PickSession.Complete(lease)
                            || token.IsCancellationRequested
                            || scene3DSuspendedByHiddenTab
                            || !IsUnifiedSceneRendererActive
                            || !ReferenceEquals(activeSceneSnapshot, snapshot))
                        {
                            return;
                        }

                        ApplyScene3DPickResult(finalHit, clickCount);
                    }, DispatcherPriority.Input);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                    PickSession.Complete(lease);
                }
                catch (Exception ex)
                {
                    PickSession.Complete(lease);
                    Logger.Warning($"Scene 3D GPU pick continuation failed: {ex.Message}");
                }
            }, System.Threading.Tasks.TaskScheduler.Default);

            return true;
        }

        private Scene3DPickHit? TryPickScene3DAtViewportPoint(double x, double y)
        {
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            bool isUnifiedSingle = isUnifiedAssetPreviewMode && !isScene3DMode;
            if (!IsUnifiedSceneRendererActive || snapshot == null || (!isUnifiedSingle && vm == null) || Bounds.Width <= 1.0 || Bounds.Height <= 1.0)
            {
                return null;
            }

            float width = (float)Bounds.Width;
            float height = (float)Bounds.Height;
            System.Numerics.Matrix4x4 sysView;
            System.Numerics.Matrix4x4 sysProj;
            System.Numerics.Vector3 activeCamPos;
            if (isUnifiedSingle)
            {
                _camera.ComputeUnifiedOrbitMatrices(width / height, out sysView, out sysProj, out activeCamPos);
            }
            else
            {
                ComputeActiveScene3DMatrices(vm!, width, height, out sysView, out sysProj, out activeCamPos);
            }
            var sysViewProj = sysView * sysProj;

            if (!Scene3DRayPicker.CreateCameraRayFromViewportPoint((float)x, (float)y, width, height, sysViewProj, out var rayOrigin, out var rayDir))
            {
                return null;
            }

            var filters = isUnifiedSingle ? null : vm!.CreateFilterOptions();
            var gpuMeshes = _sceneMeshes.Meshes;
            int meshCount = gpuMeshes?.Length ?? 0;
            var occludersSnapshot = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluders = occludersSnapshot != null
                ? new SceneOccluderArrayDictionary(occludersSnapshot)
                : null;

            var pickLodMasks = ScenePickSession.CaptureLodMasks(snapshot, in sysProj, activeCamPos,
                filters == null || filters.EnableLodGroups);

            Scene3DLiveTransformOverride[] transformOverrides;
            lock (scene3DUploadLock)
            {
                transformOverrides = EffectiveSceneTransformOverridesLocked();
            }

            return Scene3DRayPicker.PickClosestItem(
                rayOrigin,
                rayDir,
                snapshot,
                visibilityFilter: item =>
                {
                    if (!(gpuMeshes == null || scene3DGlMeshesDeferred || ((uint)item.MeshIndex < (uint)meshCount && gpuMeshes[item.MeshIndex] != null)))
                    {
                        return false;
                    }
                    if (filters != null)
                    {
                        var ov = transformOverrides.Length > 0 ? FindTransformOverrideForItem(item, transformOverrides) : null;
                        bool effectiveActive = ov != null ? ov.IsActive : item.IsActive;
                        if (!SceneItemOverrides.PassesFilterWithOverride(item, filters, effectiveActive))
                        {
                            return false;
                        }
                    }
                    return pickLodMasks == null || Scene3DCullingAccelerator.PassesLodMask(item, pickLodMasks);
                },
                occluderMeshesByMeshIndex: occluders,
                worldMatrixOverride: transformOverrides.Length > 0
                    ? item => FindTransformOverrideForItem(item, transformOverrides)?.WorldMatrix
                    : null);
        }

        private void ComputeActiveScene3DMatrices(
            Scene3DPreviewViewModel vm,
            float aspect,
            out System.Numerics.Matrix4x4 sysView,
            out System.Numerics.Matrix4x4 sysProj,
            out System.Numerics.Vector3 activeCamPos)
            => ComputeActiveScene3DMatrices(vm, MathF.Max(1e-4f, aspect), 1f, out sysView, out sysProj, out activeCamPos);

        private void ComputeActiveScene3DMatrices(
            Scene3DPreviewViewModel vm,
            float targetWidth,
            float targetHeight,
            out System.Numerics.Matrix4x4 sysView,
            out System.Numerics.Matrix4x4 sysProj,
            out System.Numerics.Vector3 activeCamPos)
        {
            float aspect = targetHeight > 0f ? targetWidth / targetHeight : 1f;
            if (vm.UsesPlanarNavigation)
            {
                sysView = _camera.Planar.View;
                sysProj = _camera.Planar.Projection(aspect);
                activeCamPos = _camera.Planar.Eye;
            }
            else if (!vm.ForcePerspective && vm.SelectedCamera.Camera is { } camera)
            {
                sysView = camera.View;
                sysProj = camera.Projection(targetWidth, targetHeight);
                activeCamPos = camera.PositionRH;
            }
            else if (vm.CanUseWalkMode && vm.IsWalkModeEnabled)
            {
                if (!walkModeWasActive)
                {
                    SyncWalkModeStateFromViewModel(vm);
                }
                else
                {
                    EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true);
                }
                sceneWalkController.ComputeCameraPose(
                    sceneColliderIndex,
                    GetActiveWalkColliderFilter(),
                    out activeCamPos,
                    out var lookTarget,
                    out _);
                sysView = System.Numerics.Matrix4x4.CreateLookAt(activeCamPos, lookTarget, System.Numerics.Vector3.UnitY);
                sysProj = _camera.Projection(aspect, IsInspectingIn3D, walking: true);
            }
            else if (vm.IsFreeCameraEnabled)
            {
                NavigationCamera.MoveSpeed = (float)vm.CameraMoveSpeed;
                sysView = NavigationCamera.ComputeViewMatrix();
                sysProj = _camera.Projection(aspect, IsInspectingIn3D, walking: false);
                activeCamPos = NavigationCamera.Position;
            }
            else
            {
                var eye = NavigationOrbit.Eye;
                sysView = System.Numerics.Matrix4x4.CreateLookAt(eye, NavigationOrbit.Target, System.Numerics.Vector3.UnitY);
                sysProj = _camera.Projection(aspect, IsInspectingIn3D, walking: false);
                activeCamPos = eye;
            }
        }

        internal void GetEffectiveScene3DClipPlanes(out float nearPlane, out float farPlane)
        {
            if (IsPlanarCameraActive)
            {
                nearPlane = ScenePlanarCamera.Near;
                farPlane = _camera.Planar.Far;
                return;
            }
            if (SelectedSceneCamera is { } camera && (!IsInspectingIn3D || camera.NearClip > 0))
            {
                nearPlane = camera.NearClip;
                farPlane = camera.FarClip;
                return;
            }
            if (IsWalkModeActive)
            {
                nearPlane = MathF.Min(MathF.Max(0.03f, NavigationCamera.NearPlane), 0.08f);
                farPlane = Math.Max(nearPlane + 10f, NavigationCamera.FarPlane);
                return;
            }
            nearPlane = Math.Max(0.02f, NavigationCamera.NearPlane);
            farPlane = Math.Max(nearPlane + 10f, NavigationCamera.FarPlane);
        }

        private int BeginSceneLoad(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel? viewModel,
            bool streaming, bool preserveCamera)
        {
            EnsureScene3DPickingHandlersAttached();
            StopSceneFlyTimer();
            ClearNativeMeshPresentation();
            ClearAvatarPreviewState();
            ClearMeshPreviewSource();
            ApplyMaterialResetState(resetMaterialOverrides: !preserveCamera);
            ReleasePreviousSceneStateBeforeSwap(snapshot);

            // Publish the scene and its generation together. No stream producer can observe
            // a new snapshot paired with the previous project's queue or occluder table.
            int loadId;
            lock (scene3DUploadLock)
            {
                loadId = _uploads.BeginLocked(active: true);
                activeSceneSnapshot = snapshot;
                activeSceneViewModel = viewModel;
                isUnifiedAssetPreviewMode = viewModel == null;
                isScene3DMode = viewModel != null;
                isScene3DStreamingLoad = streaming;
                ClearHiddenTabSuspensionForIncomingLoad();
                ResetDeferredGlFallbackSyncStateLocked(acquireLock: false);
                pendingCleanupScene3DGpuResources = false;
                sceneOccluderMeshes = null;
                sceneOccluderLoadId = loadId;
                if (!preserveCamera)
                {
                    activeSceneLiveMaterialOverride = null;
                    ResetSessionOverridesLocked();
                    pendingLiveOverrideGpuSync = false;
                }
                else
                {
                    ClearPendingScene3DShaderFrameLocked();
                    if (activeSceneLiveMaterialOverride != null) pendingLiveOverrideGpuSync = true;
                    pendingSessionMaterialGpuSync = true;
                }
            }
            Scene3DStreamingSceneAssembler.NotifyUploadQueueDrained();
            ++meshLoadCounter;
            scene3DSelectedItemIndex = -1;
            scene3DPointerDownLeft = false;
            isSceneCameraPointerDragging = false;
            ResetSceneCameraMoveTimestamp();
            ResetScene3DShaderCameraTracking();
            InvalidateSceneOcclusionCuller();
            lastReportedVisible = lastReportedFrustumCulled = lastReportedOcclusionCulled = -1;
            lastReportedFilterCulled = lastReportedLodCulled = -1;
            if (viewModel != null)
            {
                _camera.FocusScene(snapshot, viewModel, SceneAspect);
                SyncScene3DSettingsFromViewModel();
                RefreshScene3DShaderCameraNow();
            }
            else
            {
                _scene3DDisplayMode = Scene3DDisplayMode.LitPbr;
                _scene3DUseSceneLights = snapshot.SceneLights.Count > 0;
            }
            return loadId;
        }

        public void LoadFullScene3D(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(viewModel);
            int loadId = BeginSceneLoad(snapshot, viewModel, streaming: false, preserveCamera: false);
            if (_uploads.Generation != loadId) return;
            MarkSceneShaderDirty();
            RequestNextFrameRendering();
            SceneShaderLiveUpdateRequested?.Invoke();

            // Prepare ONLY unique meshes (deduplicated ~100-1,200 instead of 6,000+ instances!) on background thread
            System.Threading.Tasks.Task.Run(() =>
            {
                if (!SceneGeometryStaging.PrepareFull(snapshot, loadId, _uploads)) return;

                Dispatcher.UIThread.Post(() =>
                {
                    if (loadId != _uploads.Generation || !isScene3DMode) return;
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

            int loadId = BeginSceneLoad(snapshot, viewModel, streaming: true, preserveCamera: false);
            if (_uploads.Generation != loadId) return;
            var initialInlineMeshes = SceneGeometryStaging.PrepareInline(snapshot, loadId, streaming: true, out long bytes);
            lock (scene3DUploadLock)
            {
                if (_uploads.Generation != loadId) return;
                _uploads.AddInitialLocked(initialInlineMeshes, bytes);
            }

            if (initialInlineMeshes != null && initialInlineMeshes.Count > 0 && Scene3DMeshBatchReceived != null)
            {
                var inlinePairs = new (int MeshIndex, Scene3DMeshGeometryPayload Payload)[initialInlineMeshes.Count];
                for (int i = 0; i < initialInlineMeshes.Count; i++)
                {
                    inlinePairs[i] = (initialInlineMeshes[i].MeshIndex, initialInlineMeshes[i].Payload);
                }
                Scene3DMeshBatchReceived.Invoke(snapshot, inlinePairs);
            }

            MarkSceneShaderDirty();
            RequestOpenGlFrameIfNeeded();
            SceneShaderLiveUpdateRequested?.Invoke();
            MeshGeometryLoaded?.Invoke(false);
        }

        public void LoadUnifiedAssetScene(
            Scene3DPreviewSnapshot snapshot,
            IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>? initialTextures = null,
            bool preserveCamera = false)
        {
            ArgumentNullException.ThrowIfNull(snapshot);

            int loadId = BeginSceneLoad(snapshot, viewModel: null, streaming: false, preserveCamera);
            var initialMeshes = SceneGeometryStaging.PrepareInline(snapshot, loadId, streaming: false, out long bytes);
            lock (scene3DUploadLock)
            {
                if (_uploads.Generation != loadId) return;
                _uploads.AddInitialLocked(initialMeshes, bytes);
                if (initialTextures != null) _uploads.AddTexturesLocked(initialTextures);
            }

            _camera.FocusAsset(snapshot, preserveCamera, viewPreset);
            RequestNextFrameRendering();
            MeshGeometryLoaded?.Invoke(false);
        }

        internal void ApplyUnifiedOrbitViewPreset(MeshPreviewViewPreset preset)
        {
            _camera.ApplyUnifiedOrbitPresetAngles(preset);
            if (HasDirect3D12MeshImage) RequestNativeMeshRender();
            RequestNextFrameRendering();
        }

        internal void ResetUnifiedOrbitView()
        {
            if (activeSceneSnapshot != null)
            {
                _camera.FocusAsset(activeSceneSnapshot, preserveCamera: false, viewPreset);
            }
            else
            {
                _camera.ApplyUnifiedOrbitPresetAngles(viewPreset);
            }
            if (HasDirect3D12MeshImage) RequestNativeMeshRender();
            RequestNextFrameRendering();
        }

        internal void RotateUnifiedOrbit(float deltaYawRadians, float deltaPitchRadians)
        {
            NavigationOrbit.Yaw += deltaYawRadians;
            NavigationOrbit.Pitch = Math.Clamp(NavigationOrbit.Pitch + deltaPitchRadians, -1.52f, 1.52f);
            if (HasDirect3D12MeshImage) RequestNativeMeshRender();
            RequestNextFrameRendering();
        }

        internal void FocusUnifiedSubMesh(int subMeshIndex)
        {
            var snapshot = activeSceneSnapshot;
            if (!isUnifiedAssetPreviewMode || snapshot == null || (uint)subMeshIndex >= (uint)snapshot.Items.Count)
            {
                return;
            }

            scene3DSelectedItemIndex = subMeshIndex;
            FocusCameraOnScene3DItem(snapshot.Items[subMeshIndex]);
        }

        /// <summary>
        /// Streams compact right-handed GPU-ready mesh payloads from an ephemeral bundle reader directly
        /// to OpenGL VRAM while the user navigates the scene; CPU arrays are released right after upload.
        /// </summary>
        public void ApplyScene3DMeshBatch(
            Scene3DPreviewSnapshot expectedSnapshot,
            IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch,
            bool forceGlUpload = false)
        {
            if (expectedSnapshot == null || batch == null || batch.Count == 0)
            {
                return;
            }

            bool deferGlUpload = ShouldDeferOpenGlStreamingUploads(forceGlUpload);
            bool addedAny = false;
            bool occludersUpdated = false;
            lock (scene3DUploadLock)
            {
                if (!IsUnifiedSceneRendererActive || !ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                {
                    return;
                }

                int currentLoadId = _uploads.Generation;
                if (deferGlUpload)
                {
                    int expectedSlots = expectedSnapshot.UniqueMeshCount;
                    int maxIdx = expectedSlots;
                    for (int i = 0; i < batch.Count; i++)
                    {
                        var item = batch[i];
                        if (item.MeshIndex >= 0 && item.Payload != null && item.Payload.IsValid)
                        {
                            addedAny = true;
                            if (item.MeshIndex + 1 > maxIdx)
                            {
                                maxIdx = item.MeshIndex + 1;
                            }
                        }
                    }

                    if (addedAny)
                    {
                        scene3DGlMeshesDeferred = true;
                        if (scene3DGlMeshSyncInFlight)
                        {
                            scene3DGlMeshDeferredWhileSyncing = true;
                        }
                        if (maxIdx > 0 && ShouldRetainCpuOccluderMeshes())
                        {
                            var occluders = EnsureOccluderArrayCapacityLocked(currentLoadId, maxIdx);
                            for (int i = 0; i < batch.Count; i++)
                            {
                                var item = batch[i];
                                if (item.Payload != null && item.Payload.IsValid && (uint)item.MeshIndex < (uint)occluders.Length)
                                {
                                    occluders[item.MeshIndex] = item.Payload.OccluderMesh;
                                    occludersUpdated = true;
                                }
                            }
                        }
                    }
                }
                else
                {
                    addedAny = _uploads.AddMeshesLocked(batch);
                }
            }

            if (addedAny)
            {
                if (occludersUpdated)
                {
                    System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                    InvalidateSceneOcclusionCuller();
                }

                if (isScene3DMode && !forceGlUpload)
                {
                    Scene3DMeshBatchReceived?.Invoke(expectedSnapshot, batch);
                    MarkSceneShaderDirty();
                }

                if (!deferGlUpload)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsUnifiedSceneRendererActive && ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                        {
                            RequestNextFrameRendering();
                        }
                    }, DispatcherPriority.Render);
                }
            }
        }

        internal (int Meshes, int Textures, bool Full, bool HasMeshTable) SceneUploadStatus
        {
            get
            {
                lock (scene3DUploadLock)
                    return (_uploads.MeshCount, _uploads.TextureCount, _uploads.HasFullUpload, _sceneMeshes.Meshes != null);
            }
        }

        public long GetPendingScene3DMeshUploadBytes()
            => _uploads.PendingMeshBytes;

        internal long PendingScene3DTextureUploadBytes => _uploads.PendingTextureBytes;

        public int GetPendingScene3DTextureUploadCount()
        {
            lock (scene3DUploadLock)
            {
                return _uploads.TextureCount;
            }
        }

        /// <summary>
        /// Streams decoded RGBA textures from the existing preview texture pipeline onto the GPU
        /// incrementally while the user is already navigating the 3D scene.
        /// </summary>
        public void ApplyScene3DTextureBatch(
            Scene3DPreviewSnapshot expectedSnapshot,
            IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch,
            bool forceGlUpload = false)
        {
            if (expectedSnapshot == null || batch == null || batch.Count == 0)
            {
                return;
            }

            bool deferGlUpload = ShouldDeferOpenGlStreamingUploads(forceGlUpload);
            lock (scene3DUploadLock)
            {
                if (!IsUnifiedSceneRendererActive || !ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                {
                    return;
                }

                if (deferGlUpload)
                {
                    scene3DGlTexturesDeferred = true;
                    if (scene3DGlTextureSyncInFlight)
                    {
                        scene3DGlTextureDeferredWhileSyncing = true;
                    }
                }
                else
                {
                    _uploads.AddTexturesLocked(batch);
                }
            }

            if (!deferGlUpload)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsUnifiedSceneRendererActive && ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                    {
                        RequestNextFrameRendering();
                    }
                }, DispatcherPriority.Render);
            }
        }

        internal void ApplyScene3DHighPrecisionTextureBatch(
            Scene3DPreviewSnapshot expectedSnapshot,
            IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)> batch,
            bool forceGlUpload = false)
        {
            if (expectedSnapshot == null || batch == null || batch.Count == 0)
            {
                return;
            }

            bool deferGlUpload = ShouldDeferOpenGlStreamingUploads(forceGlUpload);
            lock (scene3DUploadLock)
            {
                if (!IsUnifiedSceneRendererActive || !ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                {
                    return;
                }

                if (deferGlUpload)
                {
                    scene3DGlTexturesDeferred = true;
                    if (scene3DGlTextureSyncInFlight)
                    {
                        scene3DGlTextureDeferredWhileSyncing = true;
                    }
                }
                else
                {
                    _uploads.AddHighPrecisionTexturesLocked(batch);
                }
            }

            if (!deferGlUpload)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsUnifiedSceneRendererActive && ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                    {
                        RequestNextFrameRendering();
                    }
                }, DispatcherPriority.Render);
            }
        }

        public void ResetSceneFreeCamera()
        {
            if (activeSceneSnapshot != null && activeSceneViewModel != null)
            {
                _camera.FocusScene(activeSceneSnapshot, activeSceneViewModel, SceneAspect);
                activeSceneViewModel.SelectedCamera = Scene3DCameraChoice.Studio;
                _walkTeleportGeneration++;
                if (IsWalkModeActive)
                {
                    var filter = GetActiveWalkColliderFilter();
                    sceneWalkController.SyncFromFreeCamera(NavigationCamera, sceneColliderIndex, filter, snapToGroundIfWithinProbe: false);
                    PublishLiveWalkFeetForBackground(sceneWalkController.FeetPosition);
                    UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, activeSceneViewModel, allowAsync: true, allowAsyncInitialBuild: true);
                    sceneWalkController.InvalidateGroundSupport();
                    EnsureSceneFlyTimerRunning();
                }
                PublishWalkCollisionProtection(activeSceneSnapshot, force: true);
                RefreshScene3DShaderCameraNow();
                MarkSceneShaderDirty();
                RequestNextFrameRendering();
                SceneShaderLiveUpdateRequested?.Invoke();
            }
        }

        internal bool TryCaptureScene3DCameraPose(out System.Numerics.Vector3 position, out float yaw, out float pitch)
        {
            if (!isScene3DMode || isUnifiedAssetPreviewMode || activeSceneViewModel == null)
            {
                position = default;
                yaw = 0f;
                pitch = 0f;
                return false;
            }

            if (IsWalkModeActive)
            {
                var filter = GetActiveWalkColliderFilter();
                sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var walkEye, out _, out _);
                position = walkEye;
                yaw = sceneWalkController.YawRadians;
                pitch = sceneWalkController.PitchRadians;
            }
            else if (activeSceneViewModel.IsFreeCameraEnabled)
            {
                position = NavigationCamera.Position;
                yaw = NavigationCamera.YawRadians;
                pitch = NavigationCamera.PitchRadians;
            }
            else
            {
                var eye = NavigationOrbit.Eye;
                var dir = NavigationOrbit.Target - eye;
                float len = dir.Length();
                if (len > 1e-5f)
                {
                    dir /= len;
                    yaw = MathF.Atan2(dir.X, dir.Z);
                    pitch = Math.Clamp(
                        MathF.Asin(Math.Clamp(dir.Y, -0.999f, 0.999f)),
                        -FreeFlyCameraState.MaxPitchRadians,
                        FreeFlyCameraState.MaxPitchRadians);
                }
                else
                {
                    yaw = NavigationCamera.YawRadians;
                    pitch = NavigationCamera.PitchRadians;
                }
                position = eye;
            }

            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)
                || !float.IsFinite(yaw) || !float.IsFinite(pitch))
            {
                position = default;
                yaw = 0f;
                pitch = 0f;
                return false;
            }

            return true;
        }

        internal bool TryRestoreScene3DCameraPose(System.Numerics.Vector3 position, float yaw, float pitch)
        {
            if (!isScene3DMode || isUnifiedAssetPreviewMode || activeSceneViewModel == null)
            {
                return false;
            }

            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)
                || !float.IsFinite(yaw) || !float.IsFinite(pitch))
            {
                return false;
            }

            float clampedPitch = Math.Clamp(pitch, -FreeFlyCameraState.MaxPitchRadians, FreeFlyCameraState.MaxPitchRadians);
            var navCam = NavigationCamera;
            navCam.Position = position;
            navCam.YawRadians = yaw;
            navCam.PitchRadians = clampedPitch;

            if (!activeSceneViewModel.IsFreeCameraEnabled)
            {
                Scene3DWalkController.SyncOrbitFromFreeCamera(
                    navCam,
                    MathF.Max(0.5f, NavigationOrbit.Distance),
                    out var orbitTarget,
                    out float orbitYaw,
                    out float orbitPitch,
                    out float orbitDist);
                NavigationOrbit.Target = orbitTarget;
                NavigationOrbit.Yaw = orbitYaw;
                NavigationOrbit.Pitch = orbitPitch;
                NavigationOrbit.Distance = orbitDist;
            }

            if (IsWalkModeActive)
            {
                EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, activeSceneViewModel, allowAsync: true, initialBubbleCenter: position);
                if (sceneColliderIndex != null)
                {
                    UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, activeSceneViewModel, centerOverride: position, allowAsync: true, allowAsyncInitialBuild: true);
                }
                var filter = GetActiveWalkColliderFilter();
                sceneWalkController.SyncFromFreeCamera(navCam, sceneColliderIndex, filter, snapToGroundIfWithinProbe: false);
                sceneWalkController.InvalidateGroundSupport();
                EnsureSceneFlyTimerRunning();
                sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var walkEye, out _, out _);
                activeSceneViewModel.UpdateCameraReadout(walkEye);
            }
            else
            {
                activeSceneViewModel.UpdateCameraReadout(position);
            }

            InvalidateSceneOcclusionCuller();
            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();
            RequestOpenGlFrameIfNeeded();
            SceneShaderLiveUpdateRequested?.Invoke();
            return true;
        }

        internal void ApplySelectedSceneCamera()
        {
            if (!isScene3DMode || activeSceneViewModel == null || isUnifiedAssetPreviewMode) return;
            if (activeSceneSnapshot != null) _camera.AlignInspectionCamera(activeSceneSnapshot, activeSceneViewModel);
            if (activeSceneSnapshot is { } snapshot && !ReferenceEquals(SelectedSceneCamera, _camera.Planar.Source))
                _camera.Planar.Frame(snapshot.FocusBoundsMin, snapshot.FocusBoundsMax, snapshot.BoundsMin, snapshot.BoundsMax, SceneAspect, SelectedSceneCamera);
            StopSceneFlyTimer();
            InvalidateSceneOcclusionCuller();
            lock (scene3DUploadLock) ClearPendingScene3DShaderFrameLocked();
            ComputeActiveScene3DMatrices(activeSceneViewModel, 1f, out _, out _, out var eye);
            activeSceneViewModel.UpdateCameraReadout(eye);
            RefreshScene3DShaderCameraNow();
            NotifySceneShaderOptionsChanged();
        }

        public void SyncScene3DSettingsFromViewModel()
        {
            if (!isScene3DMode || activeSceneViewModel == null) return;
            PickSession.Cancel();
            lastUnifiedOverlayOnlyValid = false;
            var vm = activeSceneViewModel;
            NavigationCamera.MoveSpeed = (float)vm.CameraMoveSpeed;
            int modeIndex = Math.Clamp(vm.SelectedDisplayModeIndex, 0, (int)Scene3DDisplayMode.ShadingHeatmap);
            lastSyncedVmDisplayModeIndex = modeIndex;
            _scene3DDisplayMode = (Scene3DDisplayMode)modeIndex;
            lastSyncedVmUseSceneLights = vm.UseSceneLights;
            _scene3DUseSceneLights = vm.UseSceneLights;

            // Sync Mesh Debug Inspection Mode (0 cost when None)
            var nextDebugMode = vm.MeshDebugMode;
            if (_scene3DMeshDebugMode != nextDebugMode)
            {
                _scene3DMeshDebugMode = nextDebugMode;
                pendingReleaseMeshDebugVbos = true;
            }

            var nextDiagnosticMode = vm.DiagnosticBufferMode;
            if (_scene3DDiagnosticBufferMode != nextDiagnosticMode)
            {
                bool wasUsingDebugVbos = _scene3DDiagnosticBufferMode == Scene3DDiagnosticBufferMode.Tangents;
                _scene3DDiagnosticBufferMode = nextDiagnosticMode;
                if (wasUsingDebugVbos && _scene3DMeshDebugMode == Scene3DMeshDebugMode.None)
                {
                    pendingReleaseMeshDebugVbos = true;
                }
                MarkSceneShaderDirty();
            }

            // Sync Walk Mode transitions & config (preserves Free Cam 100% when OFF)
            SyncWalkModeStateFromViewModel(vm);

            // Sync Spatial Overlays (0 bytes / 0 draws when all OFF)
            SyncSpatialOverlayStateFromViewModel(vm);

            ComputeActiveScene3DMatrices(vm, SceneAspect, out _, out _, out var eye);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                activeSceneSnapshot?.SceneLights,
                _scene3DUseSceneLights,
                activeSceneSnapshot?.Environment, eye);
            vm.UpdateLightingSummary(lighting.SummaryText);
            if (!vm.IsShaderViewEnabled || !IsSceneShaderCompositeAllowedForCurrentModes(_scene3DDisplayMode))
            {
                EnsureDeferredGlMeshesWhenCpuOccludersNeeded();
                RequestDeferredGlFallbackSyncIfNeeded();
            }
            else
            {
                ReleaseCpuOccludersIfShaderGpuHiZActive();
            }
            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();
            RequestOpenGlFrameIfNeeded();
        }

        internal void ClearScene3DMode()
        {
            PickSession?.Cancel();
            lastUnifiedOverlayOnlySnapshot = null;
            lastUnifiedOverlayOnlyValid = false;
            ClearNativeMeshPresentation();
            NativeScenePresentationActive = false;
            ReleaseWalkMouseLookLock(pauseHover: false);
            StopSceneFlyTimer();
            DisableTransformGizmo();
            isScene3DMode = false;
            isScene3DStreamingLoad = false;
            isUnifiedAssetPreviewMode = false;
            ClearHiddenTabSuspensionForIncomingLoad();
            ResetDeferredGlFallbackSyncStateLocked(acquireLock: true);
            scene3DSelectedItemIndex = -1;
            scene3DPointerDownLeft = false;
            isSceneCameraPointerDragging = false;
            ResetSceneCameraMoveTimestamp();
            ResetScene3DShaderCameraTracking();
            InvalidateSceneOcclusionCuller();
            activeSceneSnapshot?.ReleaseRetainedUnityAssets();
            activeSceneSnapshot?.ReleasePreparedMeshGeometries();
            ReleaseWalkAndOverlayCpuResources();
            _scene3DMeshDebugMode = Scene3DMeshDebugMode.None;
            _scene3DDiagnosticBufferMode = Scene3DDiagnosticBufferMode.None;
            pendingReleaseOverlayGlBuffers = true;
            pendingReleaseWalkAvatarGlBuffers = true;
            pendingReleaseMeshDebugVbos = true;
            activeSceneSnapshot = null;
            activeSceneViewModel = null;
            lock (scene3DUploadLock)
            {
                _uploads.BeginLocked(active: false);
                activeSceneLiveMaterialOverride = null;
                ResetSessionOverridesLocked();
                pendingLiveOverrideGpuSync = false;
                pendingCleanupScene3DGpuResources = true;
            }
            Scene3DStreamingSceneAssembler.NotifyUploadQueueDrained();

            MarkSceneShaderDirty();
            lock (scene3DUploadLock)
            {
                sceneOccluderMeshes = null;
                sceneOccluderLoadId = -1;
                sceneShaderGpuHiZActive = false;
            }
            _visibility.Reset(releaseBuffer: true);
            _shaderVisibility.Reset(releaseBuffer: true);
            lastReportedLodCulled = -1;
            ClearSceneShaderViewCaches();
            _drawPlan.Clear(releaseBuffer: true);
            RequestOpenGlFrameIfNeeded();
        }

        private void InvalidateSceneOcclusionCuller()
        {
            PublishSceneOcclusionVisibilitySnapshot(null);
        }

        private void TryCleanupPendingScene3DGpuResources()
        {
            TryReleasePendingSceneShaderTextures();

            bool shouldCleanup = false;
            lock (scene3DUploadLock)
            {
                if (pendingCleanupScene3DGpuResources && !IsUnifiedSceneRendererActive)
                {
                    pendingCleanupScene3DGpuResources = false;
                    shouldCleanup = true;
                }
            }

            if (shouldCleanup)
            {
                CleanupScene3DGpuResources();
            }

            TryFlushPendingAuxiliaryGlCleanups();
        }

        private void TryFlushPendingAuxiliaryGlCleanups()
        {
            if (pendingReleaseMeshDebugVbos)
            {
                pendingReleaseMeshDebugVbos = false;
                _sceneMeshes.ReleaseDebugAttributes();
            }
            var vm = activeSceneViewModel;
            if (pendingReleaseOverlayGlBuffers && (vm == null || !vm.HasActiveSpatialOverlays))
            {
                pendingReleaseOverlayGlBuffers = false;
                ReleaseSceneOverlayLineGlBuffers();
            }
            if (pendingReleaseWalkAvatarGlBuffers && !IsWalkModeActive)
            {
                pendingReleaseWalkAvatarGlBuffers = false;
                pendingReleaseWalkCharacterGlOnly = false;
                ReleaseSceneWalkAvatarGlBuffers();
            }
            else if (pendingReleaseWalkCharacterGlOnly)
            {
                pendingReleaseWalkCharacterGlOnly = false;
                ReleaseSceneWalkCharacterGlOnly();
            }
            if (pendingDeleteMaterialShaderFrame)
            {
                pendingDeleteMaterialShaderFrame = false;
                if (!IsMaterialShaderPreview)
                {
                    DeleteMaterialShaderFrame();
                }
            }
        }

        private void ResetDeferredGlFallbackSyncStateLocked(bool acquireLock)
        {
            if (acquireLock)
            {
                lock (scene3DUploadLock)
                {
                    ResetDeferredGlFallbackSyncStateLocked(acquireLock: false);
                }
                return;
            }

            scene3DGlMeshesDeferred = false;
            scene3DGlTexturesDeferred = false;
            scene3DGlMeshSyncInFlight = false;
            scene3DGlTextureSyncInFlight = false;
            scene3DGlMeshDeferredWhileSyncing = false;
            scene3DGlTextureDeferredWhileSyncing = false;
        }

        private Scene3DOccluderMesh?[] EnsureOccluderArrayCapacityLocked(int loadId, int minCapacity)
        {
            var current = sceneOccluderMeshes;
            if (sceneOccluderLoadId != loadId || current == null)
            {
                var fresh = new Scene3DOccluderMesh?[minCapacity];
                sceneOccluderLoadId = loadId;
                sceneOccluderMeshes = fresh;
                return fresh;
            }

            if (current.Length < minCapacity)
            {
                var resized = new Scene3DOccluderMesh?[minCapacity];
                Array.Copy(current, resized, current.Length);
                sceneOccluderMeshes = resized;
                return resized;
            }

            return current;
        }

        private void CleanupScene3DMeshResources(bool clearOccluders = true)
        {
            CleanupSceneShaderComposite();
            CleanupScene3DSessionMeshOverrides();
            CleanupSceneAnimationMeshes();

            if (clearOccluders)
            {
                lock (scene3DUploadLock)
                {
                    sceneOccluderMeshes = null;
                    sceneOccluderLoadId = -1;
                }
            }

            _sceneMeshes.Release();
            _scenePass.ReleaseExtraMeshBuffers();
        }

        private void CleanupScene3DLiveOverrideTextures()
        {
            DeleteTextureIfCreated(ref liveOverrideBaseTexId);
            DeleteTextureIfCreated(ref liveOverrideNormalTexId);
            DeleteTextureIfCreated(ref liveOverrideMaskTexId);
            DeleteTextureIfCreated(ref liveOverrideEmissionTexId);
            DeleteTextureIfCreated(ref liveOverrideDetailAlbedoTexId);
            DeleteTextureIfCreated(ref liveOverrideDetailNormalTexId);
            DeleteTextureIfCreated(ref liveOverrideHeightTexId);
            uploadedLiveBasePayload = null;
            uploadedLiveNormalPayload = null;
            uploadedLiveMaskPayload = null;
            uploadedLiveEmissionPayload = null;
            uploadedLiveDetailAlbedoPayload = null;
            uploadedLiveDetailNormalPayload = null;
            uploadedLiveHeightPayload = null;
            uploadedLiveBaseSampler = null;
            uploadedLiveNormalSampler = null;
            uploadedLiveMaskSampler = null;
            uploadedLiveEmissionSampler = null;
            uploadedLiveDetailAlbedoSampler = null;
            uploadedLiveDetailNormalSampler = null;
            uploadedLiveHeightSampler = null;
            uploadedLiveBaseHasMipmaps = false;
            uploadedLiveNormalHasMipmaps = false;
            uploadedLiveMaskHasMipmaps = false;
            uploadedLiveEmissionHasMipmaps = false;
            uploadedLiveDetailAlbedoHasMipmaps = false;
            uploadedLiveDetailNormalHasMipmaps = false;
            uploadedLiveHeightHasMipmaps = false;
            liveOverrideBaseHasAlpha = false;
            lock (scene3DUploadLock)
            {
                if (activeSceneLiveMaterialOverride != null)
                {
                    pendingLiveOverrideGpuSync = true;
                }
            }
        }

        private void CleanupScene3DTextureResources()
        {
            _sceneTextures.Release();
            CleanupScene3DLiveOverrideTextures();
            CleanupScene3DSessionMaterialTextures();
            CleanupScene3DSessionTextureOverrides();
            uploadedSceneTextureLoadId = 0;
        }

        private void CleanupScene3DGpuResources()
        {
            CleanupScene3DMeshResources();
            CleanupScene3DTextureResources();
            if (sceneSelectionBoxVao != 0)
            {
                GL.DeleteVertexArray(sceneSelectionBoxVao);
                sceneSelectionBoxVao = 0;
            }
            if (sceneSelectionBoxVbo != 0)
            {
                GL.DeleteBuffer(sceneSelectionBoxVbo);
                sceneSelectionBoxVbo = 0;
            }
            _scenePass.ReleasePbr();
            _walkJobs?.CancelBubble();
            CleanupSceneWalkAndOverlayGlResources();
            CleanupScene3DGizmoResources();
        }

        private void TryUploadPendingScene3DMeshes()
        {
            SceneUploadQueue.Batch batch;
            int expectedMeshSlots, expectedTextureSlots;
            IReadOnlyList<Scene3DTextureRef>? snapshotTextures;
            lock (scene3DUploadLock)
            {
                batch = _uploads.TakeLocked();
                expectedMeshSlots = activeSceneSnapshot?.UniqueMeshCount ?? 0;
                expectedTextureSlots = activeSceneSnapshot?.UniqueTextureCount ?? 0;
                snapshotTextures = activeSceneSnapshot?.UniqueTextures;
            }
            Scene3DStreamingSceneAssembler.NotifyUploadQueueDrained();

            try
            {
                UploadSceneBatch(in batch, expectedMeshSlots, expectedTextureSlots, snapshotTextures);
            }
            finally
            {
                batch.Release();
            }
        }

        private void UploadSceneBatch(
            in SceneUploadQueue.Batch batch,
            int expectedMeshSlots,
            int expectedTextureSlots,
            IReadOnlyList<Scene3DTextureRef>? snapshotTextures = null)
        {
            int currentLoadId = batch.Generation;
            var cpuMeshes = batch.Full;
            var meshBatch = batch.Meshes;
            var texBatch = batch.Textures;
            bool uploadFullMeshes = cpuMeshes != null;
            bool resetMeshes = batch.ResetMeshes && !uploadFullMeshes;
            bool resetTextures = batch.ResetTextures;

            // Reset GPU textures ONLY once when switching to a brand-new scene snapshot —
            // NEVER wipe textures that already streamed in for the current snapshot while meshes were building!
            if (resetTextures && uploadedSceneTextureLoadId != currentLoadId)
            {
                CleanupScene3DTextureResources();
                uploadedSceneTextureLoadId = currentLoadId;
                _sceneTextures.EnsureCapacity(expectedTextureSlots);
            }

            bool occludersUpdated = false;
            // Reset GPU mesh buffers ONLY once per scene snapshot when streaming meshes incrementally.
            // Preserve early deferred occluders already populated for currentLoadId under scene3DUploadLock.
            if (resetMeshes && uploadedSceneMeshLoadId != currentLoadId)
            {
                CleanupScene3DMeshResources(clearOccluders: false);
                uploadedSceneMeshLoadId = currentLoadId;
                if (isScene3DStreamingLoad || isUnifiedAssetPreviewMode) _sceneMeshes.EnsureCapacity(expectedMeshSlots);
                if (expectedMeshSlots > 0)
                {
                    lock (scene3DUploadLock)
                    {
                        EnsureOccluderArrayCapacityLocked(currentLoadId, expectedMeshSlots);
                    }
                }
                occludersUpdated = true;
            }

            if (uploadFullMeshes)
            {
                CleanupScene3DMeshResources(clearOccluders: true);
                uploadedSceneMeshLoadId = currentLoadId;
                if (cpuMeshes != null && cpuMeshes.Length > 0)
                {
                    _sceneMeshes.EnsureCapacity(cpuMeshes.Length);
                    lock (scene3DUploadLock)
                    {
                        EnsureOccluderArrayCapacityLocked(currentLoadId, cpuMeshes.Length);
                    }
                    for (int i = 0; i < cpuMeshes.Length; i++)
                    {
                        var cpu = cpuMeshes[i];
                        if (cpu == null || cpu.InterleavedPosNormUv.Length == 0 || cpu.Indices.Length < 3)
                        {
                            continue;
                        }

                        UploadSingleSceneGpuMesh(currentLoadId, i, cpu.InterleavedPosNormUv, cpu.Indices, cpu.OccluderMesh);
                    }

                    GL.BindVertexArray(0);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                }
                occludersUpdated = true;
            }

            if (meshBatch.Count > 0)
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
                    _sceneMeshes.EnsureCapacity(maxIdx);
                    lock (scene3DUploadLock)
                    {
                        EnsureOccluderArrayCapacityLocked(currentLoadId, maxIdx);
                    }

                    for (int i = 0; i < meshBatch.Count; i++)
                    {
                        var item = meshBatch[i];
                        if (item.LoadId != currentLoadId || (uint)item.MeshIndex >= (uint)_sceneMeshes.Meshes!.Length)
                        {
                            continue;
                        }

                        var payload = item.Payload;
                        if (payload == null || !payload.IsValid)
                        {
                            continue;
                        }

                        UploadSingleSceneGpuMesh(currentLoadId, item.MeshIndex, payload.InterleavedPosNormUv, payload.Indices, payload.OccluderMesh);
                        if (payload.Uv1 != null && _sceneMeshes.Meshes != null && (uint)item.MeshIndex < (uint)_sceneMeshes.Meshes.Length)
                        {
                            _scenePass.AttachMeshUv1(_sceneMeshes.Meshes[item.MeshIndex], payload.Uv1, item.MeshIndex);
                        }
                        occludersUpdated = true;
                    }

                    GL.BindVertexArray(0);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                }
            }

            if (occludersUpdated)
            {
                System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                InvalidateSceneOcclusionCuller();
                if (isScene3DMode)
                {
                    MarkSceneShaderDirty();
                }
            }

            _sceneTextures.Upload(texBatch, expectedTextureSlots, currentLoadId, snapshotTextures);

            SyncLiveOverrideGpuTextures();
        }

        private void SyncLiveOverrideGpuTextures()
        {
            MaterialLivePreviewOverride? liveOverride;
            bool needsSync;
            lock (scene3DUploadLock)
            {
                needsSync = pendingLiveOverrideGpuSync;
                liveOverride = activeSceneLiveMaterialOverride;
                pendingLiveOverrideGpuSync = false;
            }

            if (!needsSync)
            {
                return;
            }

            if (liveOverride == null)
            {
                CleanupScene3DLiveOverrideTextures();
                return;
            }

            var desiredBase = liveOverride.BaseColorTextureMode == LiveTextureOverrideMode.Replace
                ? liveOverride.BaseColorTexture
                : null;
            var desiredNormal = liveOverride.NormalTextureMode == LiveTextureOverrideMode.Replace
                ? liveOverride.NormalTexture
                : null;
            var desiredMask = liveOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                ? liveOverride.MaskTexture
                : null;
            var desiredEmission = liveOverride.EmissionTextureMode == LiveTextureOverrideMode.Replace
                ? liveOverride.EmissionTexture
                : null;

            var reconLive = liveOverride.Surface.Reconstructed;
            var baseSampler = reconLive?.GetTextureBinding("BaseColor")?.Sampler;
            var normalSampler = reconLive?.GetTextureBinding("Normal")?.Sampler;
            var maskSampler = reconLive?.GetTextureBinding("MetallicRoughness")?.Sampler
                ?? reconLive?.GetTextureBinding("MaskMap")?.Sampler
                ?? reconLive?.GetTextureBinding("Occlusion")?.Sampler
                ?? reconLive?.GetTextureBinding("Specular")?.Sampler;
            var emissionSampler = reconLive?.GetTextureBinding("Emission")?.Sampler;
            var detailAlbedoSampler = reconLive?.GetTextureBinding("DetailAlbedo")?.Sampler;
            var detailNormalSampler = reconLive?.GetTextureBinding("DetailNormal")?.Sampler;
            var heightSampler = reconLive?.GetTextureBinding("Height")?.Sampler;

            MaterialLiveTexturePayload? desiredDetailAlbedo = null;
            SceneDrawPlanner.TryResolveSecondaryTextureOverride(
                liveOverride,
                reconLive?.GetTextureBinding("DetailAlbedo")?.PropertyName,
                Services.Scene3D.SceneMaterialResolver.DetailAlbedoTextureSlotOrder,
                out desiredDetailAlbedo);
            MaterialLiveTexturePayload? desiredDetailNormal = null;
            SceneDrawPlanner.TryResolveSecondaryTextureOverride(
                liveOverride,
                reconLive?.GetTextureBinding("DetailNormal")?.PropertyName,
                Services.Scene3D.SceneMaterialResolver.DetailNormalTextureSlotOrder,
                out desiredDetailNormal);
            MaterialLiveTexturePayload? desiredHeight = null;
            SceneDrawPlanner.TryResolveSecondaryTextureOverride(
                liveOverride,
                reconLive?.GetTextureBinding("Height")?.PropertyName,
                Services.Scene3D.SceneMaterialResolver.HeightTextureSlotOrder,
                out desiredHeight);

            bool anyBound = false;
            anyBound |= SyncSingleLiveOverrideTexture(desiredBase, ref uploadedLiveBasePayload, ref uploadedLiveBaseSampler, ref uploadedLiveBaseHasMipmaps, ref liveOverrideBaseTexId, baseSampler);
            liveOverrideBaseHasAlpha = liveOverrideBaseTexId != 0 && uploadedLiveBasePayload is { HasAlpha: true };
            anyBound |= SyncSingleLiveOverrideTexture(desiredNormal, ref uploadedLiveNormalPayload, ref uploadedLiveNormalSampler, ref uploadedLiveNormalHasMipmaps, ref liveOverrideNormalTexId, normalSampler);
            anyBound |= SyncSingleLiveOverrideTexture(desiredMask, ref uploadedLiveMaskPayload, ref uploadedLiveMaskSampler, ref uploadedLiveMaskHasMipmaps, ref liveOverrideMaskTexId, maskSampler);
            anyBound |= SyncSingleLiveOverrideTexture(desiredEmission, ref uploadedLiveEmissionPayload, ref uploadedLiveEmissionSampler, ref uploadedLiveEmissionHasMipmaps, ref liveOverrideEmissionTexId, emissionSampler);
            anyBound |= SyncSingleLiveOverrideTexture(desiredDetailAlbedo, ref uploadedLiveDetailAlbedoPayload, ref uploadedLiveDetailAlbedoSampler, ref uploadedLiveDetailAlbedoHasMipmaps, ref liveOverrideDetailAlbedoTexId, detailAlbedoSampler);
            anyBound |= SyncSingleLiveOverrideTexture(desiredDetailNormal, ref uploadedLiveDetailNormalPayload, ref uploadedLiveDetailNormalSampler, ref uploadedLiveDetailNormalHasMipmaps, ref liveOverrideDetailNormalTexId, detailNormalSampler);
            anyBound |= SyncSingleLiveOverrideTexture(desiredHeight, ref uploadedLiveHeightPayload, ref uploadedLiveHeightSampler, ref uploadedLiveHeightHasMipmaps, ref liveOverrideHeightTexId, heightSampler);

            if (anyBound)
            {
                GL.BindTexture(TextureTarget.Texture2D, 0);
            }
        }

        private bool SyncSingleLiveOverrideTexture(
            MaterialLiveTexturePayload? desired,
            ref MaterialLiveTexturePayload? uploaded,
            ref MaterialSamplerSettings? uploadedSampler,
            ref bool uploadedHasMipmaps,
            ref int glTexId,
            MaterialSamplerSettings? sampler = null)
        {
            if (ReferenceEquals(desired, uploaded))
            {
                if (glTexId == 0 || desired == null || SceneGlTextureStore.AreSamplersEqual(uploadedSampler, sampler))
                {
                    return false;
                }

                bool needsMipmaps = SceneGlTextureStore.ShouldGenerateMipmaps(sampler) && !uploadedHasMipmaps;
                GL.BindTexture(TextureTarget.Texture2D, glTexId);
                if (needsMipmaps)
                {
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                    uploadedHasMipmaps = true;
                }
                SceneGlTextureStore.ApplySamplerSettings(sampler, _sceneTextures.SamplerCapabilities, uploadedHasMipmaps);
                uploadedSampler = sampler;
                return true;
            }

            DeleteTextureIfCreated(ref glTexId);
            uploaded = desired;
            uploadedSampler = null;
            uploadedHasMipmaps = false;
            if (desired == null || desired.RgbaBytes == null || desired.Width <= 0 || desired.Height <= 0)
            {
                uploaded = null;
                return false;
            }

            int expectedBytes = checked(desired.Width * desired.Height * 4);
            if (desired.RgbaBytes.Length < expectedBytes)
            {
                uploaded = null;
                return false;
            }

            bool generateMips = SceneGlTextureStore.ShouldGenerateMipmaps(sampler);
            glTexId = UploadLiveOverrideSceneTexture(desired, sampler, _sceneTextures.SamplerCapabilities);
            if (glTexId != 0)
            {
                uploadedSampler = sampler;
                uploadedHasMipmaps = generateMips;
                return true;
            }

            return false;
        }

        private static int UploadLiveOverrideSceneTexture(
            MaterialLiveTexturePayload payload,
            MaterialSamplerSettings? sampler,
            GlSamplerCapabilities samplerCaps)
        {
            bool generateMips = SceneGlTextureStore.ShouldGenerateMipmaps(sampler);
            int texId = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, texId);
            GL.TexImage2D(
                TextureTarget.Texture2D,
                0,
                PixelInternalFormat.Rgba8,
                payload.Width,
                payload.Height,
                0,
                PixelFormat.Rgba,
                PixelType.UnsignedByte,
                payload.RgbaBytes);
            if (generateMips)
            {
                GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
            }
            SceneGlTextureStore.ApplySamplerSettings(
                sampler,
                samplerCaps,
                generateMips);
            return texId;
        }

        private void UploadSingleSceneGpuMesh(
            int loadId,
            int meshIndex,
            float[] interleavedPosNormUv,
            int[] indices,
            Scene3DOccluderMesh? occluderMesh)
        {
            lock (scene3DUploadLock)
            {
                var occluders = EnsureOccluderArrayCapacityLocked(loadId, meshIndex + 1);
                occluders[meshIndex] = occluderMesh;
            }
            _scenePass.EvictExtraMeshBuffers(meshIndex);
            _sceneMeshes.Replace(meshIndex, interleavedPosNormUv, indices, isGles);
        }

        private void RenderScene3DWithUnityCamera(Scene3DCameraInfo camera)
        {
            GL.GetInteger(GetPName.Viewport, _sceneViewportScratch);
            int savedX = _sceneViewportScratch[0];
            int savedY = _sceneViewportScratch[1];
            int savedW = Math.Max(1, _sceneViewportScratch[2]);
            int savedH = Math.Max(1, _sceneViewportScratch[3]);
            var (camX, camY, camW, camH, isSubRect) = camera.ComputePixelViewportBottomLeft(savedW, savedH);
            int vpX = savedX + camX;
            int vpY = savedY + camY;

            if (isSubRect
                && camera.ClearFlags != Scene3DCameraInfo.ClearFlagsNothing
                && camera.ClearFlags != Scene3DCameraInfo.ClearFlagsDepth)
            {
                GL.ClearColor(0f, 0f, 0f, 1f);
                GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            }

            try
            {
                if (isSubRect)
                {
                    GL.Viewport(vpX, vpY, camW, camH);
                    GL.Enable(EnableCap.ScissorTest);
                    GL.Scissor(vpX, vpY, camW, camH);
                }

                switch (camera.ClearFlags)
                {
                    case Scene3DCameraInfo.ClearFlagsNothing:
                        break;
                    case Scene3DCameraInfo.ClearFlagsDepth:
                        GL.Clear(ClearBufferMask.DepthBufferBit);
                        break;
                    default:
                        var clearColor = camera.ComputeClearColor(linearColorSpace: false);
                        GL.ClearColor(clearColor.X, clearColor.Y, clearColor.Z, 1.0f);
                        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                        break;
                }

                GL.Enable(EnableCap.DepthTest);
                GL.DepthFunc(DepthFunction.Lequal);
                GL.Enable(EnableCap.Blend);
                GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
                RenderFullScene3DInstancedPass();
            }
            finally
            {
                if (isSubRect)
                {
                    GL.Disable(EnableCap.ScissorTest);
                    GL.Viewport(savedX, savedY, savedW, savedH);
                }
            }
        }

        private void RenderFullScene3DInstancedPass()
        {
            SyncSessionTextureGpuOverrides();
            SyncSessionMeshGpuOverrides();
            SyncSceneAnimationMeshGpu();
            var gpuMeshes = _animatedMeshes.Compose(ApplySessionMeshOverrides(_sceneMeshes.Meshes), _sceneMeshes.Revision, out var animatedItemMeshIndices);
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            bool isUnifiedSingle = isUnifiedAssetPreviewMode && !isScene3DMode;
            if (isUnifiedSingle && !showMesh)
            {
                return;
            }

            if (snapshot == null || (!isUnifiedSingle && vm == null))
            {
                return;
            }

            float width = (float)Math.Max(1.0, Bounds.Width);
            float height = (float)Math.Max(1.0, Bounds.Height);
            float aspect = width / height;

            System.Numerics.Matrix4x4 sysView;
            System.Numerics.Matrix4x4 sysProj;
            System.Numerics.Vector3 activeCamPos;
            if (isUnifiedSingle)
            {
                _camera.ComputeUnifiedOrbitMatrices(aspect, out sysView, out sysProj, out activeCamPos);
            }
            else
            {
                ComputeActiveScene3DMatrices(vm!, width, height, out sysView, out sysProj, out activeCamPos);
            }

            var sysViewProj = sysView * sysProj;
            ViewFrustum? frustum = (!isUnifiedSingle && vm!.EnableFrustumCulling)
                ? ViewFrustum.FromViewProjection(sysViewProj)
                : null;
            Scene3DShaderFrame? sceneShaderFrame = null;
            bool unifiedPresented = false;
            bool waitingForShaderFrame = false;
            if (!isUnifiedSingle)
            {
                TryFlushPendingAuxiliaryGlCleanups();

                var activeDisplayMode = ResolveCurrentScene3DDisplayMode();
                _ = ResolveCurrentScene3DUseSceneLights(vm);
                GetEffectiveScene3DClipPlanes(out float activeNearPlane, out float activeFarPlane);
                bool shaderCompositeAllowed = IsSceneShaderCompositeAllowedForCurrentModes(activeDisplayMode);
                if (shaderCompositeAllowed)
                {
                    sceneShaderFrame = CompositeScene3DShaderFrame(sysView, sysProj, activeCamPos, activeNearPlane, activeFarPlane, out unifiedPresented);
                    waitingForShaderFrame = ShouldWaitForSceneShaderFrame(vm!, unifiedPresented);
                }
                else
                {
                    // Diagnostic modes (Wireframe / Albedo / Normals / Shading Heatmap / UVs / Tangents / Bone Weights)
                    // render 100% via OpenGL without compositing or hiding real-shader items, while keeping camera state fresh.
                    UpdateScene3DShaderCameraSnapshot(sysView, sysProj, activeCamPos, activeNearPlane, activeFarPlane);
                    TryReleasePendingSceneShaderTextures();
                }

                if ((!vm!.IsShaderViewEnabled || !shaderCompositeAllowed)
                    && (scene3DGlMeshesDeferred || scene3DGlTexturesDeferred))
                {
                    Dispatcher.UIThread.Post(RequestDeferredGlFallbackSyncIfNeeded, DispatcherPriority.Background);
                }
            }

            bool inspectionShading = !waitingForShaderFrame && !unifiedPresented;
            if (inspectionShading && !_scenePass.PbrAttempted)
                _scenePass.EnsurePbr(isGles);
            bool usePbrShader = inspectionShading && _scenePass.PbrProgram != 0;
            int activeProgram = usePbrShader ? _scenePass.PbrProgram : _scenePass.BasicProgram;
            bool hasGlDrawResources = gpuMeshes != null && activeProgram != 0 && _sceneMeshes.IsReady;
            if (!unifiedPresented && !hasGlDrawResources)
            {
                return;
            }



            var filters = isUnifiedSingle ? null : vm!.CreateFilterOptions();
            var items = snapshot.Items;
            var gpuTextures = _sceneTextures.Ids;
            var gpuTexAlpha = _sceneTextures.Alpha;
            ApplySessionTextureOverrides(ref gpuTextures, ref gpuTexAlpha);
            var singleAssetTints = isUnifiedSingle ? materialTintOverrides : null;
            bool enableSceneTextures = !isUnifiedSingle || useTextures;

            SyncSessionMaterialGpuTextures();
            MaterialLivePreviewOverride? liveOverride;
            Scene3DLiveTransformOverride[] transformOverrides;
            lock (scene3DUploadLock)
            {
                liveOverride = activeSceneLiveMaterialOverride;
                transformOverrides = EffectiveSceneTransformOverridesLocked();
            }
            var sessionSlots = sessionMaterialSlotsFrame;

            var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);

            bool deferredGlForShaderView = ShouldDeferOpenGlStreamingUploads();
            bool unifiedOverlayOnly = unifiedPresented
                && !isUnifiedSingle
                && (filters == null || !filters.ShowColliders || deferredGlForShaderView || accelerator.ColliderSlots.Length == 0);
            if (unifiedOverlayOnly
                && lastUnifiedOverlayOnlyValid
                && ReferenceEquals(lastUnifiedOverlayOnlySnapshot, snapshot)
                && sysViewProj == lastUnifiedOverlayOnlyViewProj)
            {
                var fastGlView = ToOpenTkMatrix(sysView);
                var fastGlProj = ToOpenTkMatrix(sysProj);
                if (vm != null && ResolveEffectiveSpatialOverlayFlags(vm) != Scene3DSpatialOverlayFlags.None)
                {
                    RenderScene3DSpatialOverlays(snapshot, vm, ref fastGlView, ref fastGlProj);
                }
                if (IsWalkModeActive && sceneWalkController.IsThirdPerson)
                {
                    RenderScene3DWalkAvatar(ref fastGlView, ref fastGlProj, activeCamPos, sceneShaderFrame, unifiedPresented);
                }
                if ((uint)scene3DSelectedItemIndex < (uint)items.Count)
                {
                    var selectedItem = items[scene3DSelectedItemIndex];
                    RenderSelectedScene3DHighlight(selectedItem, snapshot, transformOverrides.Length > 0 ? FindTransformOverrideForItem(selectedItem, transformOverrides) : null, ref fastGlView, ref fastGlProj);
                }
                if (IsTransformGizmoActive)
                {
                    RenderScene3DTransformGizmo(ref fastGlView, ref fastGlProj, activeCamPos);
                }
                GL.Disable(EnableCap.CullFace);
                GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                return;
            }

            if (unifiedOverlayOnly)
            {
                lastUnifiedOverlayOnlySnapshot = snapshot;
                lastUnifiedOverlayOnlyViewProj = sysViewProj;
                lastUnifiedOverlayOnlyValid = true;
            }
            else
            {
                lastUnifiedOverlayOnlyValid = false;
            }
            var (culledFrustum, culledFilter, culledLod) = _visibility.Cull(
                snapshot, accelerator, in sysProj, in sysViewProj, activeCamPos, frustum, filters,
                waitingForShaderFrame, unifiedPresented, gpuMeshes, transformOverrides);
            bool runOcclusion = ShouldRunCpuOcclusionCulling(
                isUnifiedSingle, vm?.IsShaderViewEnabled == true, ResolveCurrentScene3DDisplayMode(),
                vm?.EnableOcclusionCulling == true) && _visibility.Visible.Count > 0;
            int currentMeshVersion = System.Threading.Volatile.Read(ref sceneOccluderMeshVersion);
            float occlusionNear = 0;
            if (runOcclusion) GetEffectiveScene3DClipPlanes(out occlusionNear, out _);
            var (visibleUnified, culledOcclusion) = _visibility.ResolvePresentation(
                runOcclusion, unifiedPresented, sceneShaderFrame, filters, transformOverrides,
                animatedItemMeshIndices, sceneOccluderMeshes, gpuTexAlpha, in sysViewProj, activeCamPos, occlusionNear, width, height);
            if (runOcclusion)
            {
                PublishSceneOcclusionVisibilitySnapshot(SceneOcclusionVisibilitySnapshot.Create(
                    snapshot, sysViewProj, width, height, currentMeshVersion, _visibility.Occluded));
            }
            else if (!isUnifiedSingle && System.Threading.Volatile.Read(ref latestSceneOcclusionSnapshot) != null)
            {
                InvalidateSceneOcclusionCuller();
            }

            var (visibleOpaque, visibleOverlay) = _drawPlan.Build(
                _visibility.Visible, gpuMeshes, animatedItemMeshIndices, gpuTextures, gpuTexAlpha,
                enableSceneTextures, usePbrShader, isUnifiedSingle, liveOverride, transformOverrides, sessionSlots,
                singleAssetTints, liveOverrideBaseTexId, liveOverrideNormalTexId, liveOverrideMaskTexId,
                liveOverrideEmissionTexId, liveOverrideBaseHasAlpha, snapshot.UniqueTextures,
                liveOverrideDetailAlbedoTexId, liveOverrideDetailNormalTexId, liveOverrideHeightTexId);

            int visibleTotal = visibleOpaque + visibleOverlay;
            int telemetryVisible = unifiedPresented ? (visibleUnified + visibleOverlay) : visibleTotal;
            if (!isUnifiedSingle
                && vm != null
                && (telemetryVisible != lastReportedVisible
                    || culledFrustum != lastReportedFrustumCulled
                    || culledOcclusion != lastReportedOcclusionCulled
                    || culledFilter != lastReportedFilterCulled
                    || culledLod != lastReportedLodCulled))
            {
                lastReportedVisible = telemetryVisible;
                lastReportedFrustumCulled = culledFrustum;
                lastReportedOcclusionCulled = culledOcclusion;
                lastReportedFilterCulled = culledFilter;
                lastReportedLodCulled = culledLod;
                var camPosCopy = activeCamPos;
                var vmCopy = vm;
                int generation = _uploads.Generation;
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _uploads.Generation || !ReferenceEquals(vmCopy, activeSceneViewModel)) return;
                    vmCopy.UpdateTelemetry(telemetryVisible, culledFrustum, culledFilter, culledOcclusion, culledLod);
                    vmCopy.UpdateCameraReadout(camPosCopy);
                }, DispatcherPriority.Background);
            }

            if (visibleTotal == 0 && sceneShaderFrame == null)
            {
                return;
            }

            var glView = ToOpenTkMatrix(sysView);
            var glProj = ToOpenTkMatrix(sysProj);

            if (visibleTotal > 0 && hasGlDrawResources && gpuMeshes != null)
            {
                int writeCursor = _drawPlan.Pack(visibleTotal, snapshot, activeCamPos, liveOverride,
                    transformOverrides, sessionSlots, singleAssetTints);
                _sceneMeshes.UploadInstances(_drawPlan.InstanceData, writeCursor);

                var effectiveGlDisplayMode = _scene3DDisplayMode;
                var effectiveGlMeshDebugMode = _scene3DMeshDebugMode;
                var effectiveGlDiagnosticMode = Scene3DDiagnosticBufferMode.None;
                if (effectiveGlDisplayMode == Scene3DDisplayMode.LitPbr
                    && effectiveGlMeshDebugMode == Scene3DMeshDebugMode.None
                    && _scene3DDiagnosticBufferMode != Scene3DDiagnosticBufferMode.None)
                {
                    switch (_scene3DDiagnosticBufferMode)
                    {
                        case Scene3DDiagnosticBufferMode.Albedo:
                            effectiveGlDisplayMode = Scene3DDisplayMode.AlbedoOnly;
                            break;
                        case Scene3DDiagnosticBufferMode.BaseColor:
                            effectiveGlDiagnosticMode = Scene3DDiagnosticBufferMode.BaseColor;
                            break;
                        case Scene3DDiagnosticBufferMode.Normals:
                            effectiveGlDisplayMode = Scene3DDisplayMode.Normals;
                            break;
                        case Scene3DDiagnosticBufferMode.Uv0:
                            effectiveGlMeshDebugMode = Scene3DMeshDebugMode.Uvs;
                            break;
                        case Scene3DDiagnosticBufferMode.Tangents:
                            effectiveGlMeshDebugMode = Scene3DMeshDebugMode.Tangents;
                            break;
                    }
                }

                _scenePass.Draw(snapshot, _drawPlan, _sceneMeshes, gpuMeshes, gpuTextures, gpuTexAlpha,
                    sessionSlots, new SceneLiveTextureBindings(liveOverrideBaseTexId, liveOverrideNormalTexId,
                        liveOverrideMaskTexId, liveOverrideEmissionTexId, liveOverrideBaseHasAlpha)
                    {
                        DetailAlbedo = liveOverrideDetailAlbedoTexId,
                        DetailNormal = liveOverrideDetailNormalTexId,
                        Height = liveOverrideHeightTexId
                    },
                    ref glView, ref glProj, activeCamPos, activeProgram, usePbrShader, enableSceneTextures,
                    isUnifiedSingle, wireFrameMode, effectiveGlDisplayMode, effectiveGlMeshDebugMode, _scene3DUseSceneLights,
                    isGles, supportsBaseInstanceDraw, Scene3DResolveMeshForDebug, effectiveGlDiagnosticMode, _sceneTextures);
            }

            if (!isUnifiedSingle && !unifiedPresented && IsSceneShaderCompositeAllowedForCurrentModes(_scene3DDisplayMode) && sceneShaderFrame != null)
            {
                CompositeScene3DShaderTransparentFrame(sceneShaderFrame);
            }

            // 3.5) Optional batched Spatial Wireframe Overlays (0 draws & 0 bytes when OFF)
            if (!isUnifiedSingle && vm != null && ResolveEffectiveSpatialOverlayFlags(vm) != Scene3DSpatialOverlayFlags.None)
            {
                RenderScene3DSpatialOverlays(snapshot, vm, ref glView, ref glProj);
            }

            // 3.6) 3rd-person Walk Mode Character Avatar (0 draws when Walk Mode is OFF or 1st-person)
            if (!isUnifiedSingle && IsWalkModeActive && sceneWalkController.IsThirdPerson)
            {
                RenderScene3DWalkAvatar(ref glView, ref glProj, activeCamPos, sceneShaderFrame, unifiedPresented);
            }

            // 4) Selection highlight wireframe bounding box for currently picked 3D object
            if ((uint)scene3DSelectedItemIndex < (uint)items.Count)
            {
                var selectedItem = items[scene3DSelectedItemIndex];
                RenderSelectedScene3DHighlight(selectedItem, snapshot, transformOverrides.Length > 0 ? FindTransformOverrideForItem(selectedItem, transformOverrides) : null, ref glView, ref glProj);
            }

            // 5) Interactive 3D Transform gizmo (Translate XYZ arrows / Rotate XYZ rings / Scale XYZ handles)
            if (IsTransformGizmoActive)
            {
                RenderScene3DTransformGizmo(ref glView, ref glProj, activeCamPos);
            }

            GL.Disable(EnableCap.CullFace);
            for (int unit = 6; unit >= 0; unit--)
            {
                GL.ActiveTexture(TextureUnit.Texture0 + unit);
                GL.BindTexture(TextureTarget.Texture2D, 0);
            }
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }

        private void RenderSelectedScene3DHighlight(
            Scene3DRenderItem selectedItem,
            Scene3DPreviewSnapshot? snapshot,
            Scene3DLiveTransformOverride? transformOverride,
            ref Matrix4 glView,
            ref Matrix4 glProj)
        {
            if (pgmYellowID == 0)
            {
                return;
            }

            ComputeEffectiveWorldBounds(selectedItem, snapshot, transformOverride, out _, out var min, out var max, out _);
            var pad = System.Numerics.Vector3.Max(new System.Numerics.Vector3(0.01f), (max - min) * 0.01f);
            min -= pad;
            max += pad;

            float x0 = min.X, y0 = min.Y, z0 = min.Z;
            float x1 = max.X, y1 = max.Y, z1 = max.Z;
            var v = sceneSelectionBoxVertsScratch;
            int p = 0;

            void AddEdge(float ax, float ay, float az, float bx, float by, float bz)
            {
                v[p++] = ax; v[p++] = ay; v[p++] = az;
                v[p++] = bx; v[p++] = by; v[p++] = bz;
            }

            // Bottom rectangle
            AddEdge(x0, y0, z0, x1, y0, z0);
            AddEdge(x1, y0, z0, x1, y0, z1);
            AddEdge(x1, y0, z1, x0, y0, z1);
            AddEdge(x0, y0, z1, x0, y0, z0);
            // Top rectangle
            AddEdge(x0, y1, z0, x1, y1, z0);
            AddEdge(x1, y1, z0, x1, y1, z1);
            AddEdge(x1, y1, z1, x0, y1, z1);
            AddEdge(x0, y1, z1, x0, y1, z0);
            // Vertical pillars
            AddEdge(x0, y0, z0, x0, y1, z0);
            AddEdge(x1, y0, z0, x1, y1, z0);
            AddEdge(x1, y0, z1, x1, y1, z1);
            AddEdge(x0, y0, z1, x0, y1, z1);

            if (sceneSelectionBoxVao == 0)
            {
                sceneSelectionBoxVao = GL.GenVertexArray();
                sceneSelectionBoxVbo = GL.GenBuffer();
                GL.BindVertexArray(sceneSelectionBoxVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneSelectionBoxVbo);
                GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(v.Length * sizeof(float)), v, BufferUsageHint.StreamDraw);
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);
            }
            else
            {
                GL.BindVertexArray(sceneSelectionBoxVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneSelectionBoxVbo);
                GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(v.Length * sizeof(float)), v);
            }

            var identity = Matrix4.Identity;
            GL.UseProgram(pgmYellowID);
            GL.UniformMatrix4(uniformModelMatrixYellow, false, ref identity);
            GL.UniformMatrix4(uniformViewMatrixYellow, false, ref glView);
            GL.UniformMatrix4(uniformProjMatrixYellow, false, ref glProj);

            GL.Disable(EnableCap.DepthTest);
            GL.DrawArrays(PrimitiveType.Lines, 0, 24);
            GL.Enable(EnableCap.DepthTest);
            GL.BindVertexArray(0);
        }

        internal static PreparedUniqueMeshCpu BuildUniqueMeshCpuPayloadForTests(Scene3DUniqueMesh unique)
            => SceneGeometryStaging.PrepareUnique(unique);
        private static Matrix4 ToOpenTkMatrix(System.Numerics.Matrix4x4 m) => new(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);

        // Walk Mode Avatar & Memory-Less Spatial Overlays / Mesh Debug Helpers

        private Scene3DSpatialOverlayFlags ResolveEffectiveSpatialOverlayFlags(Scene3DPreviewViewModel? vm)
            => vm?.ActiveSpatialOverlayFlags ?? Scene3DSpatialOverlayFlags.None;

        private ColliderQueryFilter GetActiveWalkColliderFilter()
        {
            var vm = activeSceneViewModel;
            bool visualOnly = vm?.UseVisualMeshColliders == true;
            return new ColliderQueryFilter
            {
                LayerMask = vm?.VisibleLayerMask ?? uint.MaxValue,
                RejectAllLayers = vm?.HasAllLayersHidden == true,
                IncludeTriggers = false,
                IncludeInactive = vm?.ShowInactiveObjects == true,
                IncludeVisualFallback = visualOnly || (vm?.WalkUseVisualMeshFallback ?? true),
                OnlyVisualFallback = visualOnly
            };
        }

        private Scene3DLiveTransformOverride[] CaptureLiveTransformOverridesSnapshot()
        {
            lock (scene3DUploadLock)
            {
                return EffectiveSceneTransformOverridesLocked();
            }
        }

        private WalkCollisionResidencyState GetEffectiveWalkResidencyState(Scene3DPreviewViewModel vm)
        {
            if (_walkJobs.IndexState == WalkCollisionResidencyState.Failed && (sceneColliderIndex == null || sceneColliderIndex.IsDisposed))
            {
                return WalkCollisionResidencyState.Failed;
            }
            if (vm.UseVisualMeshColliders && !vm.HasAllLayersHidden && _walkJobs.BubbleState == WalkCollisionResidencyState.Failed)
            {
                return WalkCollisionResidencyState.Failed;
            }
            if (walkTeleportPending || _walkJobs.IndexPending)
            {
                return WalkCollisionResidencyState.Loading;
            }
            if (vm.UseVisualMeshColliders && !vm.HasAllLayersHidden)
            {
                if (_walkJobs.BubblePending)
                {
                    return WalkCollisionResidencyState.Loading;
                }
                if (sceneColliderIndex is { HasVisualMeshProximityBubble: true })
                {
                    return sceneColliderIndex.HasFailedTerrainInBubble
                        ? WalkCollisionResidencyState.Failed
                        : WalkCollisionResidencyState.Resident;
                }
                return WalkCollisionResidencyState.Unloaded;
            }
            return sceneColliderIndex != null && !sceneColliderIndex.IsDisposed
                ? WalkCollisionResidencyState.Resident
                : WalkCollisionResidencyState.Unloaded;
        }

        private WalkResidencyConstraint EvaluateWalkResidencyConstraint(Scene3DPreviewViewModel vm)
        {
            if (walkTeleportPending)
            {
                return new WalkResidencyConstraint(gateGravity: true, holdHorizontalMovement: true);
            }

            var index = sceneColliderIndex;
            var snapshot = activeSceneSnapshot;
            bool indexMatchesSnapshot = index != null
                && !index.IsDisposed
                && ReferenceEquals(sceneColliderIndexSnapshot, snapshot);

            if (!indexMatchesSnapshot)
            {
                return new WalkResidencyConstraint(gateGravity: true, holdHorizontalMovement: true);
            }

            bool needVisualBubble = vm.UseVisualMeshColliders && !vm.HasAllLayersHidden;
            float safeMargin = MathF.Max(sceneWalkController.Config.SafeRadius() * 4f, 4.0f);

            if (needVisualBubble)
            {
                if (!index!.HasVisualMeshProximityBubble || !index.TryGetVisualMeshBubbleBounds(out var bMin, out var bMax))
                {
                    return new WalkResidencyConstraint(gateGravity: true, holdHorizontalMovement: true);
                }

                float innerMargin = MathF.Min(safeMargin, MathF.Max(0.5f, MathF.Min(bMax.X - bMin.X, bMax.Z - bMin.Z) * 0.25f));
                bool insideInterior = index.IsPositionInsideVisualMeshBubbleMargin(sceneWalkController.FeetPosition, innerMargin);
                bool bubbleTransitioning = _walkJobs.BubblePending || _walkJobs.BubbleState == WalkCollisionResidencyState.Failed;
                if (!insideInterior)
                {
                    return new WalkResidencyConstraint(
                        gateGravity: true,
                        holdHorizontalMovement: false,
                        clampToResidentBounds: true,
                        residentBoundsMin: bMin,
                        residentBoundsMax: bMax,
                        boundaryMargin: MathF.Max(sceneWalkController.Config.SafeRadius() * 2f, 0.75f));
                }

                float clampMargin = bubbleTransitioning
                    ? innerMargin
                    : MathF.Max(sceneWalkController.Config.SafeRadius() * 2f, 0.75f);
                return new WalkResidencyConstraint(
                    gateGravity: _walkJobs.IndexPending,
                    holdHorizontalMovement: false,
                    clampToResidentBounds: true,
                    residentBoundsMin: bMin,
                    residentBoundsMax: bMax,
                    boundaryMargin: clampMargin);
            }

            if (_walkJobs.IndexPending)
            {
                return new WalkResidencyConstraint(gateGravity: true, holdHorizontalMovement: false);
            }

            if (_walkJobs.IndexState == WalkCollisionResidencyState.Failed && !index!.HasAnyColliders)
            {
                return new WalkResidencyConstraint(gateGravity: true, holdHorizontalMovement: false);
            }

            return WalkResidencyConstraint.Unrestricted;
        }

        private void PublishWalkCollisionProtection(Scene3DPreviewSnapshot? snapshot, bool force = false)
        {
            if (!IsWalkModeActive || snapshot == null)
            {
                if (snapshot == null)
                {
                    System.Threading.Volatile.Write(ref cachedWalkSpatialIndex, null);
                }
                if (lastPublishedWalkProtectionActive || force)
                {
                    lastPublishedWalkProtectionActive = false;
                    lastPublishedWalkRegionCount = 0;
                    lastPublishedWalkRegionHash = 0;
                    lastPublishedWalkSnapshot = null;
                    protectedWalkRegionKeys.Clear();
                    protectedWalkBundlePaths.Clear();
                    WalkCollisionEnvelopeChanged?.Invoke(
                        default(AssetStudio.Models.WalkCollisionEnvelope) with { TeleportGeneration = _walkTeleportGeneration },
                        protectedWalkRegionKeys,
                        protectedWalkBundlePaths);
                }
                return;
            }

            sceneWalkController.BubbleLoadTimeEmaSeconds = _walkJobs.BubbleLoadTimeEmaSeconds;
            var env = sceneWalkController.ComputeCollisionEnvelope(isActive: true);
            var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
            var cachedSpatial = System.Threading.Volatile.Read(ref cachedWalkSpatialIndex);
            Scene3DSpatialIndex? spatialIndex = cachedSpatial != null && ReferenceEquals(cachedSpatial.Snapshot, snapshot)
                ? cachedSpatial.Index
                : null;
            if (spatialIndex == null)
            {
                ScheduleWalkSpatialIndexBuild(snapshot, accelerator);
            }

            var nextRegions = new HashSet<Scene3DRegionKey>();
            if (spatialIndex != null)
            {
                spatialIndex.CollectRegionKeysInBounds(env.BoundsMin, env.BoundsMax, nextRegions);
                spatialIndex.CollectRegionKeysInSweptEnvelope(env.Origin, env.Velocity, env.LookAheadSeconds, env.CoreRadius, nextRegions);

                if (walkTeleportPending)
                {
                    float tpRadius = MathF.Max(env.CoreRadius, Scene3DColliderIndex.DefaultVisualMeshBubbleRadius);
                    var tpMin = walkTeleportTargetFeet - new System.Numerics.Vector3(tpRadius);
                    var tpMax = walkTeleportTargetFeet + new System.Numerics.Vector3(tpRadius);
                    spatialIndex.CollectRegionKeysInBounds(tpMin, tpMax, nextRegions);
                }
            }

            int regionHash = 0;
            foreach (var rk in nextRegions)
            {
                regionHash = unchecked(regionHash + HashCode.Combine(rk.X, rk.Z));
            }

            if (spatialIndex != null
                && !force
                && lastPublishedWalkProtectionActive
                && ReferenceEquals(lastPublishedWalkSnapshot, snapshot)
                && lastPublishedWalkRegionCount == nextRegions.Count
                && lastPublishedWalkRegionHash == regionHash)
            {
                return;
            }

            protectedWalkRegionKeys.Clear();
            foreach (var rk in nextRegions)
            {
                protectedWalkRegionKeys.Add(rk);
            }

            protectedWalkBundlePaths.Clear();
            if (spatialIndex != null)
            {
                var items = snapshot.Items;
                var uniqueMeshes = snapshot.UniqueMeshes;
                var queriedItems = new List<int>(128);
                spatialIndex.QueryBox(env.BoundsMin, env.BoundsMax, queriedItems);
                for (int i = 0; i < queriedItems.Count; i++)
                {
                    int idx = queriedItems[i];
                    if ((uint)idx >= (uint)items.Count) continue;
                    var item = items[idx];
                    if (item == null || item.MeshIndex < 0 || (uint)item.MeshIndex >= (uint)uniqueMeshes.Count) continue;
                    var um = uniqueMeshes[item.MeshIndex];
                    if (!string.IsNullOrWhiteSpace(um.MeshOriginalPath))
                    {
                        protectedWalkBundlePaths.Add(um.MeshOriginalPath);
                    }
                    else if (!string.IsNullOrWhiteSpace(um.MeshSourceFileName))
                    {
                        protectedWalkBundlePaths.Add(um.MeshSourceFileName);
                    }
                }
            }

            var terrainColliders = snapshot.TerrainColliders;
            for (int t = 0; t < terrainColliders.Count; t++)
            {
                var tc = terrainColliders[t];
                if (tc == null || !tc.IsEnabled) continue;
                if (tc.WorldMax.X < env.BoundsMin.X || tc.WorldMin.X > env.BoundsMax.X
                    || tc.WorldMax.Y < env.BoundsMin.Y || tc.WorldMin.Y > env.BoundsMax.Y
                    || tc.WorldMax.Z < env.BoundsMin.Z || tc.WorldMin.Z > env.BoundsMax.Z)
                    continue;
                if (!string.IsNullOrWhiteSpace(tc.TerrainDataOriginalPath))
                {
                    protectedWalkBundlePaths.Add(tc.TerrainDataOriginalPath);
                }
                else if (!string.IsNullOrWhiteSpace(tc.TerrainDataSourceFileName))
                {
                    protectedWalkBundlePaths.Add(tc.TerrainDataSourceFileName);
                }
            }

            lastPublishedWalkProtectionActive = true;
            lastPublishedWalkRegionCount = protectedWalkRegionKeys.Count;
            lastPublishedWalkRegionHash = regionHash;
            lastPublishedWalkSnapshot = snapshot;
            env = env with { TeleportGeneration = _walkTeleportGeneration };
            WalkCollisionEnvelopeChanged?.Invoke(env, protectedWalkRegionKeys, protectedWalkBundlePaths);
        }

        private void ScheduleWalkSpatialIndexBuild(Scene3DPreviewSnapshot snapshot, Scene3DCullingAccelerator accelerator)
        {
            if (System.Threading.Interlocked.CompareExchange(ref walkSpatialIndexBuildInFlight, 1, 0) != 0)
            {
                return;
            }

            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var built = accelerator.GetOrBuildSpatialIndex();
                    if (ReferenceEquals(activeSceneSnapshot, snapshot))
                    {
                        System.Threading.Volatile.Write(ref cachedWalkSpatialIndex, new CachedWalkSpatialIndex(snapshot, built));
                    }
                }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref walkSpatialIndexBuildInFlight, 0);
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(activeSceneSnapshot, snapshot) && IsWalkModeActive)
                    {
                        PublishWalkCollisionProtection(snapshot, force: true);
                    }
                }, DispatcherPriority.Background);
            });
        }

        internal bool IsWalkColliderPreparationPending
        {
            get
            {
                if (walkTeleportPending)
                {
                    return true;
                }

                if (_walkJobs == null)
                {
                    return false;
                }

                if (_walkJobs.IndexPending)
                {
                    return true;
                }

                var vm = activeSceneViewModel;
                if (vm is { CanUseWalkMode: true, IsWalkModeEnabled: true, UseVisualMeshColliders: true, HasAllLayersHidden: false })
                {
                    if (sceneColliderIndex is not { HasVisualMeshProximityBubble: true })
                    {
                        return _walkJobs.BubblePending;
                    }

                    float safeMargin = MathF.Max(sceneWalkController.Config.SafeRadius() * 4f, 4.0f);
                    if (!sceneColliderIndex.IsPositionInsideVisualMeshBubbleMargin(sceneWalkController.FeetPosition, safeMargin))
                    {
                        return _walkJobs.BubblePending;
                    }
                }

                return false;
            }
        }

        private bool ShouldUseAsyncWalkColliderBuild(bool allowAsync) =>
            allowAsync && (global::Avalonia.Controls.TopLevel.GetTopLevel(this) != null || isScene3DStreamingLoad);

        private bool TryApplyPendingColliderIndexOnUiThread(Scene3DPreviewViewModel? vm)
        {
            if (_walkJobs == null || !_walkJobs.HasIndex)
            {
                return false;
            }

            var prepared = _walkJobs.TakeIndex(out var preparedSnapshot, out bool preparedFallback,
                out bool preparedSkipNative);

            if (prepared == null)
            {
                return false;
            }

            bool walkActive = vm is { CanUseWalkMode: true, IsWalkModeEnabled: true };
            bool needColliderOverlay = vm != null && (ResolveEffectiveSpatialOverlayFlags(vm) & Scene3DSpatialOverlayFlags.Colliders) != 0;
            bool needIndex = walkActive || needColliderOverlay;
            bool expectedSkipNative = walkActive && vm!.UseVisualMeshColliders && !needColliderOverlay;
            bool expectedFallback = !(walkActive && vm!.UseVisualMeshColliders) && vm?.WalkUseVisualMeshFallback == true;

            if (!needIndex
                || !ReferenceEquals(activeSceneSnapshot, preparedSnapshot)
                || preparedFallback != expectedFallback
                || preparedSkipNative != expectedSkipNative)
            {
                prepared.Dispose();
                return false;
            }

            _walkJobs.CancelBubble();
            var previousIndex = sceneColliderIndex;
            sceneColliderIndex = prepared;
            sceneColliderIndexSnapshot = preparedSnapshot;
            sceneColliderIndexUsedVisualFallback = preparedFallback;
            sceneColliderIndexSkippedNativeColliders = preparedSkipNative;
            sceneSpatialOverlayDirty = true;
            previousIndex?.Dispose();
            if (walkActive)
            {
                sceneWalkCharacterAnimator?.NotifyColliderTransition();
                if (!TryCompletePendingWalkTeleport(vm!))
                {
                    sceneWalkController.ReconcileAfterColliderSwap(prepared, GetActiveWalkColliderFilter());
                    UpdateWalkStatusReadout(vm!);
                }
                PublishWalkCollisionProtection(preparedSnapshot, force: true);
            }
            return true;
        }

        private void ApplyPendingColliderIndexFromDispatcher()
        {
            if (scene3DSuspendedByHiddenTab || _suspendedForHiddenTab)
            {
                return;
            }

            var vm = activeSceneViewModel;
            if (TryApplyPendingColliderIndexOnUiThread(vm) && vm != null)
            {
                if (IsWalkModeActive)
                {
                    EnsureSceneFlyTimerRunning();
                    RefreshScene3DShaderCameraNow();
                    MarkSceneShaderDirty();
                    RequestOpenGlFrameIfNeeded();
                    SceneShaderLiveUpdateRequested?.Invoke();
                }
                else
                {
                    InvalidateSceneOverlay();
                    RequestOpenGlFrameIfNeeded();
                }
            }
            else if (vm != null && IsWalkModeActive)
            {
                UpdateWalkStatusReadout(vm);
                EnsureSceneFlyTimerRunning();
            }
        }

        private IReadOnlyDictionary<int, Scene3DOccluderMesh>? CaptureWalkOccluders()
            => sceneOccluderMeshes is { } slots ? new SceneOccluderArrayDictionary(slots) : null;

        private Func<System.Threading.CancellationToken, Scene3DLazyResolveScope> CaptureWalkResolver()
        {
            var fallbackTerrainWithPath = Scene3DResolveTerrainDataWithPath;
            if (Scene3DBeginLazyResolveScope is { } factory)
            {
                if (fallbackTerrainWithPath == null)
                {
                    return factory;
                }

                return token =>
                {
                    var scope = factory(token);
                    if (scope.ResolveTerrainDataWithPath != null)
                    {
                        return scope;
                    }
                    return new Scene3DLazyResolveScope(
                        scope.ResolveMesh,
                        scope.ResolveTerrainData,
                        ownedScope: scope,
                        resolveTerrainDataWithPath: fallbackTerrainWithPath);
                };
            }
            var mesh = Scene3DResolveMeshForDebug;
            var terrain = Scene3DResolveTerrainData;
            return _ => new Scene3DLazyResolveScope(mesh, terrain, ownedScope: null, resolveTerrainDataWithPath: fallbackTerrainWithPath);
        }

        private void PostWalkIndexReady()
        {
            try
            {
                Dispatcher.UIThread.Post(ApplyPendingColliderIndexFromDispatcher, DispatcherPriority.Render);
            }
            catch
            {
            }
        }

        private void PostWalkBubbleReady()
        {
            try
            {
                Dispatcher.UIThread.Post(ApplyPendingVisualMeshBubbleFromDispatcher, DispatcherPriority.Render);
            }
            catch
            {
            }
        }
        private void EnsureWalkColliderIndexIfNeeded(
            Scene3DPreviewSnapshot? snapshot,
            Scene3DPreviewViewModel? vm,
            bool allowAsync = false,
            System.Numerics.Vector3? initialBubbleCenter = null)
        {
            if (snapshot == null || vm == null)
            {
                ReleaseSceneColliderIndex();
                return;
            }

            if (_walkJobs?.HasIndex == true)
            {
                TryApplyPendingColliderIndexOnUiThread(vm);
            }

            bool walkActive = vm.CanUseWalkMode && vm.IsWalkModeEnabled;
            bool needColliderOverlay = (ResolveEffectiveSpatialOverlayFlags(vm) & Scene3DSpatialOverlayFlags.Colliders) != 0;
            bool needIndex = walkActive || needColliderOverlay;
            if (!needIndex)
            {
                ReleaseSceneColliderIndex();
                return;
            }

            bool skipNativeColliders = walkActive && vm.UseVisualMeshColliders && !needColliderOverlay;
            bool wantFullFallback = !(walkActive && vm.UseVisualMeshColliders) && vm.WalkUseVisualMeshFallback;
            if (sceneColliderIndex != null
                && !sceneColliderIndex.IsDisposed
                && ReferenceEquals(sceneColliderIndexSnapshot, snapshot)
                && sceneColliderIndexUsedVisualFallback == wantFullFallback
                && sceneColliderIndexSkippedNativeColliders == skipNativeColliders)
            {
                return;
            }

            if (ShouldUseAsyncWalkColliderBuild(allowAsync))
            {
                if (_walkJobs == null)
                {
                    return;
                }

                if (scene3DSuspendedByHiddenTab || _suspendedForHiddenTab)
                {
                    colliderBuildCancelledByHiddenTab = true;
                    return;
                }

                // Keep the previous index active while rebuilding for the same snapshot so collision never drops to null.
                if (sceneColliderIndex != null && !ReferenceEquals(sceneColliderIndexSnapshot, snapshot))
                {
                    _walkJobs.CancelBubble();
                    sceneColliderIndex.Dispose();
                    sceneColliderIndex = null;
                    sceneColliderIndexSnapshot = null;
                    sceneColliderIndexUsedVisualFallback = false;
                    sceneColliderIndexSkippedNativeColliders = false;
                }

                bool wantInitialBubble = walkActive && vm.UseVisualMeshColliders && !vm.HasAllLayersHidden;
                var bubbleCenter = initialBubbleCenter ?? (walkTeleportPending ? walkTeleportTargetFeet : sceneWalkController.FeetPosition);
                sceneWalkController.BubbleLoadTimeEmaSeconds = _walkJobs.BubbleLoadTimeEmaSeconds;
                var env = sceneWalkController.ComputeCollisionEnvelope(isActive: walkActive);
                float bubbleRadius = sceneWalkController.ComputeRecommendedBubbleRadius(Scene3DColliderIndex.DefaultVisualMeshBubbleRadius);
                var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
                var liveOverrides = CaptureLiveTransformOverridesSnapshot();
                _walkJobs.StartIndex(CaptureWalkOccluders(), CaptureWalkResolver(), PostWalkIndexReady,
                    snapshot,
                    wantFullFallback,
                    skipNativeColliders,
                    wantInitialBubble,
                    bubbleCenter,
                    vm.ShowInactiveObjects,
                    vm.VisibleLayerMask,
                    bubbleRadius: bubbleRadius,
                    envelopeBoundsMin: env.BoundsMin,
                    envelopeBoundsMax: env.BoundsMax,
                    lookAheadVelocity: env.Velocity,
                    lookAheadSeconds: env.LookAheadSeconds,
                    cullingAccelerator: accelerator,
                    liveTransformOverrides: liveOverrides);
                return;
            }

            ReleaseSceneColliderIndex();

            // Reuse any already-built CPU occluder meshes without duplicating arrays
            var occArr = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap = occArr != null
                ? new SceneOccluderArrayDictionary(occArr)
                : null;

            using var resolveScope = BeginScene3DLazyResolveScopeOrFallback(System.Threading.CancellationToken.None);
            sceneColliderIndex = Scene3DColliderIndex.BuildFromSnapshot(
                snapshot,
                includeVisualMeshFallbackWhenNoColliders: wantFullFallback,
                occluderMeshes: occMap,
                resolveTerrainData: resolveScope.ResolveTerrainData,
                skipNativeColliders: skipNativeColliders,
                resolveMesh: resolveScope.ResolveMesh,
                liveTransformOverrides: CaptureLiveTransformOverridesSnapshot(),
                resolveTerrainDataWithPath: resolveScope.ResolveTerrainDataWithPath);
            sceneColliderIndexSnapshot = snapshot;
            sceneColliderIndexUsedVisualFallback = wantFullFallback;
            sceneColliderIndexSkippedNativeColliders = skipNativeColliders;
            sceneSpatialOverlayDirty = true;
            if (walkActive)
            {
                sceneWalkCharacterAnimator?.NotifyColliderTransition();
                sceneWalkController.ReconcileAfterColliderSwap(sceneColliderIndex, GetActiveWalkColliderFilter());
            }
        }

        private Scene3DLazyResolveScope BeginScene3DLazyResolveScopeOrFallback(System.Threading.CancellationToken cancellationToken)
        {
            var factory = Scene3DBeginLazyResolveScope;
            var fallbackTerrainWithPath = Scene3DResolveTerrainDataWithPath;
            if (factory != null)
            {
                var scope = factory(cancellationToken);
                if (scope.ResolveTerrainDataWithPath != null || fallbackTerrainWithPath == null)
                {
                    return scope;
                }
                return new Scene3DLazyResolveScope(
                    scope.ResolveMesh,
                    scope.ResolveTerrainData,
                    ownedScope: scope,
                    resolveTerrainDataWithPath: fallbackTerrainWithPath);
            }
            return new Scene3DLazyResolveScope(Scene3DResolveMeshForDebug, Scene3DResolveTerrainData, ownedScope: null, resolveTerrainDataWithPath: fallbackTerrainWithPath);
        }

        private bool TryApplyPendingVisualMeshBubbleOnUiThread(Scene3DPreviewViewModel? vm)
        {
            if (_walkJobs == null || !_walkJobs.HasBubble)
            {
                return false;
            }

            var prepared = _walkJobs.TakeBubble(out var targetIndex, out bool invalidatesGround);

            if (prepared == null)
            {
                return false;
            }

            var activeIndex = sceneColliderIndex;
            bool valid = vm != null
                && vm.CanUseWalkMode
                && vm.IsWalkModeEnabled
                && vm.UseVisualMeshColliders
                && !vm.HasAllLayersHidden
                && activeIndex != null
                && !activeIndex.IsDisposed
                && ReferenceEquals(activeIndex, targetIndex)
                && ReferenceEquals(activeSceneSnapshot, prepared.Snapshot)
                && prepared.IncludeInactive == vm.ShowInactiveObjects
                && prepared.LayerMask == vm.VisibleLayerMask;

            if (!valid)
            {
                prepared.Dispose();
                return false;
            }

            if (!activeIndex!.ApplyPreparedVisualMeshProximityBubble(prepared))
            {
                prepared.Dispose();
                return false;
            }

            sceneWalkCharacterAnimator?.NotifyColliderTransition();
            if (!TryCompletePendingWalkTeleport(vm!))
            {
                if (invalidatesGround || activeIndex.VisualMeshBubbleColliderCount > 0)
                {
                    sceneWalkController.ReconcileAfterColliderSwap(activeIndex, GetActiveWalkColliderFilter());
                }
                UpdateWalkStatusReadout(vm!);
            }
            PublishWalkCollisionProtection(activeSceneSnapshot, force: true);
            return true;
        }

        private void ApplyPendingVisualMeshBubbleFromDispatcher()
        {
            if (scene3DSuspendedByHiddenTab || _suspendedForHiddenTab)
            {
                return;
            }

            var vm = activeSceneViewModel;
            if (TryApplyPendingVisualMeshBubbleOnUiThread(vm) && vm != null && IsWalkModeActive)
            {
                EnsureSceneFlyTimerRunning();
                RequestOpenGlFrameIfNeeded();
            }
            else if (vm != null && IsWalkModeActive)
            {
                UpdateWalkStatusReadout(vm);
                EnsureSceneFlyTimerRunning();
            }
        }

        private void UpdateWalkVisualMeshBubbleIfNeeded(
            Scene3DPreviewSnapshot? snapshot,
            Scene3DPreviewViewModel? vm,
            System.Numerics.Vector3? centerOverride = null,
            bool allowAsync = false,
            bool allowAsyncInitialBuild = false)
        {
            var index = sceneColliderIndex;
            if (index == null || index.IsDisposed || snapshot == null || vm == null)
            {
                return;
            }

            // Apply any completed background bubble atomically in O(1) before checking whether another build is needed.
            if (_walkJobs?.HasBubble == true)
            {
                TryApplyPendingVisualMeshBubbleOnUiThread(vm);
            }

            bool wantBubble = vm.CanUseWalkMode && vm.IsWalkModeEnabled && vm.UseVisualMeshColliders;
            if (!wantBubble)
            {
                _walkJobs?.CancelBubble();
                if (index.HasVisualMeshProximityBubble)
                {
                    index.ClearVisualMeshProximityBubble();
                    sceneWalkCharacterAnimator?.NotifyColliderTransition();
                    sceneWalkController.InvalidateGroundSupport();
                    if (vm.CanUseWalkMode && vm.IsWalkModeEnabled)
                    {
                        EnsureSceneFlyTimerRunning();
                    }
                }
                return;
            }

            if (vm.HasAllLayersHidden)
            {
                _walkJobs?.CancelBubble();
                if (index.HasVisualMeshProximityBubble)
                {
                    index.ClearVisualMeshProximityBubble();
                    sceneWalkCharacterAnimator?.NotifyColliderTransition();
                    sceneWalkController.InvalidateGroundSupport();
                    EnsureSceneFlyTimerRunning();
                }
                return;
            }

            if (walkTeleportPending)
            {
                if (TryCompletePendingWalkTeleport(vm) || !walkTeleportPending)
                {
                    return;
                }

                if (_walkJobs != null && (_walkJobs.BubblePending || _walkJobs.IndexPending))
                {
                    return;
                }

                float tpMargin = MathF.Max(sceneWalkController.Config.SafeRadius() * 4f, 4.0f);
                var tpItemCenter = (walkTeleportTargetMin + walkTeleportTargetMax) * 0.5f;
                if (index.IsPositionInsideVisualMeshBubbleMargin(walkTeleportTargetFeet, tpMargin)
                    && index.IsPositionInsideVisualMeshBubbleMargin(tpItemCenter, tpMargin))
                {
                    return;
                }
            }

            var bubbleCenter = walkTeleportPending
                ? walkTeleportBubbleCenter
                : (centerOverride ?? sceneWalkController.FeetPosition);
            sceneWalkController.BubbleLoadTimeEmaSeconds = _walkJobs?.BubbleLoadTimeEmaSeconds ?? 0.15f;
            var env = sceneWalkController.ComputeCollisionEnvelope(isActive: true);
            float bubbleRadius = sceneWalkController.ComputeRecommendedBubbleRadius(Scene3DColliderIndex.DefaultVisualMeshBubbleRadius);
            if (walkTeleportPending)
            {
                bubbleRadius = MathF.Max(bubbleRadius, walkTeleportBubbleRadius);
            }
            float recenterThresh = MathF.Min(
                Scene3DColliderIndex.DefaultVisualMeshBubbleRecenterThreshold,
                MathF.Max(4f, bubbleRadius * 0.30f));
            float interiorMargin = MathF.Max(env.CoreRadius, bubbleRadius * 0.35f);

            bool needsUpdate = walkTeleportPending
                || index.NeedsVisualMeshBubbleUpdate(
                    snapshot,
                    bubbleCenter,
                    recenterThresh,
                    vm.ShowInactiveObjects,
                    vm.VisibleLayerMask)
                || !index.IsPositionInsideVisualMeshBubbleMargin(bubbleCenter, MathF.Min(interiorMargin, bubbleRadius * 0.45f))
                || (index.HasVisualMeshProximityBubble && index.VisualMeshBubbleRadius < bubbleRadius * 0.85f)
                || (index.HasFailedTerrainInBubble && (_walkJobs?.CanRetryBubbleNow ?? true));

            if (!needsUpdate)
            {
                return;
            }

            var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
            var liveOverrides = CaptureLiveTransformOverridesSnapshot();

            // Uncapped velocity- and direction-aware look-ahead target derived from rolling bubble load time EMA.
            var horizVel = new System.Numerics.Vector3(env.Velocity.X, 0f, env.Velocity.Z);
            float horizSpeed = horizVel.Length();
            float leadDist = horizSpeed * env.LookAheadSeconds;
            var targetCenter = walkTeleportPending || centerOverride.HasValue || horizSpeed <= 0.25f
                ? bubbleCenter
                : bubbleCenter + horizVel * (leadDist / horizSpeed);
            System.Numerics.Vector3 envMin;
            System.Numerics.Vector3 envMax;
            if (walkTeleportPending)
            {
                var tpEnvPad = new System.Numerics.Vector3(bubbleRadius, MathF.Max(bubbleRadius, 96f), bubbleRadius);
                envMin = System.Numerics.Vector3.Min(walkTeleportTargetMin, bubbleCenter - tpEnvPad);
                envMax = System.Numerics.Vector3.Max(walkTeleportTargetMax, bubbleCenter + tpEnvPad);
            }
            else
            {
                envMin = env.BoundsMin;
                envMax = env.BoundsMax;
            }
            System.Numerics.Vector3? lookAheadVelocity = walkTeleportPending ? null : env.Velocity;
            float lookAheadSeconds = walkTeleportPending ? 0f : env.LookAheadSeconds;
            float staleTol = walkTeleportPending
                ? MathF.Max(bubbleRadius, env.CoreRadius + leadDist)
                : MathF.Max(bubbleRadius * 0.65f, env.CoreRadius + leadDist);

            bool useAsyncInitial = allowAsyncInitialBuild && ShouldUseAsyncWalkColliderBuild(allowAsync);
            bool useAsyncRecenter = allowAsync && (index.HasVisualMeshProximityBubble || walkTeleportPending);
            if (useAsyncInitial || useAsyncRecenter)
            {
                if (_walkJobs == null || scene3DSuspendedByHiddenTab || _suspendedForHiddenTab)
                {
                    return;
                }

                _walkJobs.StartBubble(CaptureWalkOccluders(), CaptureWalkResolver(), PostWalkBubbleReady,
                    index,
                    snapshot,
                    targetCenter,
                    vm.ShowInactiveObjects,
                    vm.VisibleLayerMask,
                    invalidatesGround: !index.HasVisualMeshProximityBubble,
                    bubbleRadius: bubbleRadius,
                    envelopeBoundsMin: envMin,
                    envelopeBoundsMax: envMax,
                    lookAheadVelocity: lookAheadVelocity,
                    lookAheadSeconds: lookAheadSeconds,
                    cullingAccelerator: accelerator,
                    liveTransformOverrides: liveOverrides,
                    getLiveFeetPosition: ReadPublishedLiveWalkFeet,
                    staleDistanceTolerance: staleTol);
                return;
            }

            _walkJobs?.CancelBubble();

            var occArr = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap = occArr != null
                ? new SceneOccluderArrayDictionary(occArr)
                : null;

            using var resolveScope = BeginScene3DLazyResolveScopeOrFallback(System.Threading.CancellationToken.None);
            if (index.UpdateVisualMeshProximityBubble(
                    snapshot,
                    targetCenter,
                    bubbleRadius,
                    recenterThresh,
                    occMap,
                    resolveMesh: resolveScope.ResolveMesh,
                    includeInactive: vm.ShowInactiveObjects,
                    layerMask: vm.VisibleLayerMask,
                    resolveTerrainData: resolveScope.ResolveTerrainData,
                    envelopeBoundsMin: envMin,
                    envelopeBoundsMax: envMax,
                    lookAheadVelocity: lookAheadVelocity,
                    lookAheadSeconds: lookAheadSeconds,
                    cullingAccelerator: accelerator,
                    liveTransformOverrides: liveOverrides,
                    resolveTerrainDataWithPath: resolveScope.ResolveTerrainDataWithPath))
            {
                sceneWalkCharacterAnimator?.NotifyColliderTransition();
                sceneWalkController.ReconcileAfterColliderSwap(index, GetActiveWalkColliderFilter());
                PublishWalkCollisionProtection(snapshot, force: true);
                EnsureSceneFlyTimerRunning();
            }
        }

        private void ReleaseSceneColliderIndex()
        {
            _walkJobs?.CancelIndex();
            _walkJobs?.CancelBubble();
            if (sceneColliderIndex != null)
            {
                sceneColliderIndex.Dispose();
                sceneColliderIndex = null;
            }
            sceneColliderIndexSnapshot = null;
            sceneColliderIndexUsedVisualFallback = false;
            sceneColliderIndexSkippedNativeColliders = false;
        }

        private void ReleaseWalkAndOverlayCpuResources(bool preserveWalkCharacter = false)
        {
            walkModeWasActive = false;
            walkTeleportPending = false;
            walkTeleportSnapshot = null;
            walkStatusInitialized = false;
            walkStatusLastColliderCount = -1;
            walkStatusLastVisualBubbleCount = -1;
            PublishWalkCollisionProtection(snapshot: null, force: true);
            ReleaseWalkMouseLookLock(pauseHover: false);
            if (!preserveWalkCharacter)
            {
                ReleaseSceneWalkCharacterCpuResources();
            }
            ReleaseSceneColliderIndex();
            if (sceneSpatialOverlayBuffer != null)
            {
                sceneSpatialOverlayBuffer.Dispose();
                sceneSpatialOverlayBuffer = null;
            }
            sceneSpatialOverlayBuiltFlags = Scene3DSpatialOverlayFlags.None;
            sceneSpatialOverlayBuiltSnapshot = null;
            sceneSpatialOverlayDirty = false;
        }

        private void SyncWalkModeStateFromViewModel(Scene3DPreviewViewModel vm)
        {
            bool walkNow = vm.CanUseWalkMode && vm.IsWalkModeEnabled;

            // Update capsule & camera config unconditionally (pure value-type writes, zero allocs)
            bool prevThirdPerson = sceneWalkController.IsThirdPerson;
            int prevWalkAssetId = sceneWalkCharacterInstanceId;
            bool prevWalkWasRigged = HasActiveAnimatedWalkCharacter;
            ref var cfg = ref sceneWalkController.Config;
            cfg.Height = (float)vm.WalkCapsuleHeight;
            cfg.Radius = (float)vm.WalkCapsuleRadius;
            cfg.WalkSpeed = (float)vm.WalkMoveSpeed;
            cfg.StepOffset = (float)vm.WalkStepOffset;
            sceneWalkController.IsThirdPerson = vm.IsThirdPersonWalkCamera;
            SyncWalkAvatarModeFromViewModel(vm);
            bool walkAvatarOrPerspectiveChanged = prevThirdPerson != sceneWalkController.IsThirdPerson
                || prevWalkAssetId != sceneWalkCharacterInstanceId
                || prevWalkWasRigged != HasActiveAnimatedWalkCharacter
                || (walkNow && sceneWalkController.IsThirdPerson && ShouldUseRiggedWalkCharacter() && !HasActiveAnimatedWalkCharacter && !WalkAvatarLoadFailed);

            int colliderSettingsHash = HashCode.Combine(
                vm.ShowInactiveObjects,
                vm.ShowTriggers,
                vm.VisibleLayerMask,
                vm.HasAllLayersHidden,
                vm.UseVisualMeshColliders,
                vm.WalkUseVisualMeshFallback,
                vm.WalkCapsuleHeight,
                HashCode.Combine(vm.WalkCapsuleRadius, vm.WalkStepOffset));

            if (walkNow && !walkModeWasActive)
            {
                walkModeWasActive = true;
                lastWalkColliderSettingsHash = colliderSettingsHash;
                walkStatusInitialized = false;
                walkStatusLastVisualBubbleCount = -1;
                ReleaseWalkMouseLookLock(pauseHover: false);
                walkHoverLookInitialized = false;

                if (!vm.IsFreeCameraEnabled)
                {
                    Scene3DWalkController.SyncFreeCameraFromOrbit(
                        NavigationCamera,
                        NavigationOrbit.Target,
                        NavigationOrbit.Yaw,
                        NavigationOrbit.Pitch,
                        NavigationOrbit.Distance);
                }
                EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true, initialBubbleCenter: NavigationCamera.Position);
                if (sceneColliderIndex != null)
                {
                    UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, vm, centerOverride: NavigationCamera.Position, allowAsync: true, allowAsyncInitialBuild: true);
                }
                var filter = GetActiveWalkColliderFilter();
                sceneWalkController.SyncFromFreeCamera(NavigationCamera, sceneColliderIndex, filter, snapToGroundIfWithinProbe: false);
                PublishLiveWalkFeetForBackground(sceneWalkController.FeetPosition);
                sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var eye, out _, out _);
                UpdateWalkCharacterAnimationAndFootIk(0f, notify: false);
                vm.UpdateCameraReadout(eye);
                UpdateWalkStatusReadout(vm);
                PublishWalkCollisionProtection(activeSceneSnapshot, force: true);
                // Always start physics loop on Walk Mode entry so gravity and ground-support settle
                // take effect immediately without requiring WASD input!
                EnsureSceneFlyTimerRunning();
                RefreshScene3DShaderCameraNow();
            }
            else if (!walkNow && walkModeWasActive)
            {
                walkModeWasActive = false;
                lastWalkColliderSettingsHash = 0;
                walkStatusInitialized = false;
                walkStatusLastColliderCount = -1;
                walkStatusLastVisualBubbleCount = -1;
                ReleaseWalkMouseLookLock(pauseHover: false);
                var filter = GetActiveWalkColliderFilter();
                sceneWalkController.SyncToFreeCamera(NavigationCamera, sceneColliderIndex, filter);
                if (!vm.IsFreeCameraEnabled)
                {
                    float desiredOrbitDist = sceneWalkController.IsThirdPerson
                        ? MathF.Max(0.5f, sceneWalkController.CurrentSpringArmDistance)
                        : NavigationOrbit.Distance;
                    Scene3DWalkController.SyncOrbitFromFreeCamera(
                        NavigationCamera,
                        desiredOrbitDist,
                        out var orbitTarget,
                        out float orbitYaw,
                        out float orbitPitch,
                        out float orbitDist);
                    NavigationOrbit.Target = orbitTarget;
                    NavigationOrbit.Yaw = orbitYaw;
                    NavigationOrbit.Pitch = orbitPitch;
                    NavigationOrbit.Distance = orbitDist;
                }
                StopSceneFlyTimer();
                vm.UpdateCameraReadout(NavigationCamera.Position);
                vm.UpdateWalkStatus(string.Empty);
                ReleaseSceneWalkCharacterCpuResources();
                pendingReleaseWalkAvatarGlBuffers = true;
                _walkJobs.CancelBubble();
                sceneColliderIndex?.ClearVisualMeshProximityBubble();
                if ((ResolveEffectiveSpatialOverlayFlags(vm) & Scene3DSpatialOverlayFlags.Colliders) == 0)
                {
                    ReleaseSceneColliderIndex();
                }
                RefreshScene3DShaderCameraNow();
            }
            else if (walkNow)
            {
                bool colliderSettingsChanged = lastWalkColliderSettingsHash != colliderSettingsHash;
                lastWalkColliderSettingsHash = colliderSettingsHash;
                if (colliderSettingsChanged)
                {
                    EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true, initialBubbleCenter: sceneWalkController.FeetPosition);
                    if (sceneColliderIndex != null)
                    {
                        UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, vm, allowAsync: true, allowAsyncInitialBuild: true);
                    }
                    UpdateWalkCharacterAnimationAndFootIk(0f, notify: false);
                    // Re-verify gravity & ground support whenever layers, triggers, inactive, or visual-mesh settings change.
                    sceneWalkController.InvalidateGroundSupport();
                    EnsureSceneFlyTimerRunning();
                }
                else if (walkAvatarOrPerspectiveChanged)
                {
                    UpdateWalkCharacterAnimationAndFootIk(0f, notify: false);
                    if (sceneWalkController.IsThirdPerson && ShouldUseRiggedWalkCharacter() && !WalkAvatarLoadFailed)
                    {
                        EnsureSceneFlyTimerRunning();
                    }
                }
                UpdateWalkStatusReadout(vm);
            }
        }

        private void SyncSpatialOverlayStateFromViewModel(Scene3DPreviewViewModel vm)
        {
            var flags = ResolveEffectiveSpatialOverlayFlags(vm);
            if (flags == Scene3DSpatialOverlayFlags.None)
            {
                if (sceneSpatialOverlayBuffer != null)
                {
                    sceneSpatialOverlayBuffer.Dispose();
                    sceneSpatialOverlayBuffer = null;
                }
                sceneSpatialOverlayBuiltFlags = Scene3DSpatialOverlayFlags.None;
                sceneSpatialOverlayBuiltSnapshot = null;
                sceneSpatialOverlayDirty = false;
                pendingReleaseOverlayGlBuffers = true;
                if (!walkModeWasActive)
                {
                    ReleaseSceneColliderIndex();
                }
                return;
            }

            if ((flags & Scene3DSpatialOverlayFlags.Colliders) != 0)
            {
                EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true);
            }
            else if (!walkModeWasActive)
            {
                ReleaseSceneColliderIndex();
            }

            if (sceneSpatialOverlayBuiltFlags != flags
                || !ReferenceEquals(sceneSpatialOverlayBuiltSnapshot, activeSceneSnapshot)
                || sceneSpatialOverlayBuiltTriggers != vm.ShowTriggers
                || sceneSpatialOverlayBuiltInactive != vm.ShowInactiveObjects
                || sceneSpatialOverlayBuiltLayerMask != vm.VisibleLayerMask
                || sceneSpatialOverlayBuiltRejectAllLayers != vm.HasAllLayersHidden)
            {
                sceneSpatialOverlayDirty = true;
            }
        }

        internal void StepWalkControllerFromTimer(
            float dt,
            float fwd,
            float right,
            bool jumpPressed,
            bool jumpHeld,
            bool sprintHeld,
            bool slowHeld,
            bool deferLiveUpdateToHost = false)
        {
            var vm = activeSceneViewModel;
            if (!IsWalkModeActive || vm == null)
            {
                return;
            }

            EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true);
            if (walkTeleportPending)
            {
                TryCompletePendingWalkTeleport(vm);
            }
            UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, vm, allowAsync: true, allowAsyncInitialBuild: true);

            var filter = GetActiveWalkColliderFilter();
            var residency = EvaluateWalkResidencyConstraint(vm);
            var input = new WalkInputState(fwd, right, jumpPressed, jumpHeld, sprintHeld, slowHeld);
            sceneWalkController.Step(sceneColliderIndex, in input, dt, filter, in residency);
            PublishLiveWalkFeetForBackground(walkTeleportPending ? walkTeleportTargetFeet : sceneWalkController.FeetPosition);
            PublishWalkCollisionProtection(activeSceneSnapshot);
            UpdateWalkCharacterAnimationAndFootIk(dt, notify: false);
            sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var eye, out _, out _);
            vm.UpdateCameraReadout(eye);
            UpdateWalkStatusReadout(vm);
            NotifySceneCameraMoved(deferLiveUpdateToHost: deferLiveUpdateToHost);
            RequestOpenGlFrameIfNeeded();
        }

        internal void ToggleWalkPerspectiveFromShortcut()
        {
            var vm = activeSceneViewModel;
            if (!IsWalkModeActive || vm == null) return;
            vm.IsThirdPersonWalkCamera = !vm.IsThirdPersonWalkCamera;
        }

        private void UpdateWalkStatusReadout(Scene3DPreviewViewModel vm)
        {
            if (!vm.IsWalkModeEnabled) return;
            int colCount = sceneColliderIndex?.ColliderCount ?? 0;
            int visCount = sceneColliderIndex?.VisualMeshBubbleColliderCount ?? 0;
            bool visualOnly = vm.UseVisualMeshColliders;
            bool grounded = sceneWalkController.IsGrounded;
            bool steep = sceneWalkController.IsOnTooSteepSlope;
            bool isThird = sceneWalkController.IsThirdPerson;
            bool mouseLocked = walkMouseLookLocked;
            bool mousePaused = walkMouseLookPausedByEsc;
            var residencyState = GetEffectiveWalkResidencyState(vm);
            bool teleportPending = walkTeleportPending;
            bool gravityGated = sceneWalkController.IsGravityGated;
            bool boundaryClamped = sceneWalkController.IsClampedByResidentBoundary;
            if (walkStatusInitialized
                && walkStatusLastThirdPerson == isThird
                && walkStatusLastGrounded == grounded
                && walkStatusLastSteepSlope == steep
                && walkStatusLastVisualOnly == visualOnly
                && walkStatusLastMouseLookLocked == mouseLocked
                && walkStatusLastMouseLookPaused == mousePaused
                && walkStatusLastColliderCount == colCount
                && walkStatusLastVisualBubbleCount == visCount
                && walkStatusLastResidencyState == residencyState
                && walkStatusLastTeleportPending == teleportPending
                && walkStatusLastGravityGated == gravityGated
                && walkStatusLastBoundaryClamped == boundaryClamped)
            {
                return;
            }

            walkStatusInitialized = true;
            walkStatusLastThirdPerson = isThird;
            walkStatusLastGrounded = grounded;
            walkStatusLastSteepSlope = steep;
            walkStatusLastVisualOnly = visualOnly;
            walkStatusLastMouseLookLocked = mouseLocked;
            walkStatusLastMouseLookPaused = mousePaused;
            walkStatusLastColliderCount = colCount;
            walkStatusLastVisualBubbleCount = visCount;
            walkStatusLastResidencyState = residencyState;
            walkStatusLastTeleportPending = teleportPending;
            walkStatusLastGravityGated = gravityGated;
            walkStatusLastBoundaryClamped = boundaryClamped;
            string ground = teleportPending
                ? "Teleporting"
                : (gravityGated
                    ? "Held"
                    : (grounded ? "Grounded" : (steep ? "Sliding" : "Air")));
            string persp = isThird ? "3rd" : "1st";
            string colLabel = visualOnly
                ? $"{visCount} vis meshes (only)"
                : $"{colCount} colliders";
            string stateSuffix = residencyState switch
            {
                WalkCollisionResidencyState.Loading => " · Loading collision",
                WalkCollisionResidencyState.Failed => !string.IsNullOrWhiteSpace(_walkJobs.LastBubbleError ?? _walkJobs.LastIndexError)
                    ? $" · Collision failed ({_walkJobs.LastBubbleError ?? _walkJobs.LastIndexError})"
                    : " · Collision retry pending",
                _ => boundaryClamped ? " · Boundary held" : string.Empty
            };
            string lookLabel = mouseLocked
                ? "360° Look (Esc)"
                : (mousePaused ? "Cursor Free (Click=Look)" : "Mouse Look (Click=360°)");
            string customErr = vm.WalkAvatarMode == Scene3DWalkAvatarMode.CustomGlb && !string.IsNullOrEmpty(vm.CustomWalkAvatarError)
                ? $" · Custom avatar failed ({vm.CustomWalkAvatarError})"
                : string.Empty;
            vm.UpdateWalkStatus($"Walk ({persp}) · {ground} · {colLabel} · {lookLabel}{stateSuffix}{customErr}");
        }

        private void EnsureSceneOverlayLinesShaderReady()
        {
            if (pgmSceneOverlayLinesID != 0 || sceneOverlayLinesCompileAttempted)
            {
                return;
            }

            sceneOverlayLinesCompileAttempted = true;
            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision mediump float;" : "";
                pgmSceneOverlayLinesID = CreateShaderProgram(
                    glslVersion,
                    precision,
                    vsSceneOverlayLinesSource,
                    fsSceneOverlayLinesSource,
                    nameof(pgmSceneOverlayLinesID));
                uniformViewMatrixSceneOverlay = GL.GetUniformLocation(pgmSceneOverlayLinesID, "viewMatrix");
                uniformProjMatrixSceneOverlay = GL.GetUniformLocation(pgmSceneOverlayLinesID, "projMatrix");
            }
            catch
            {
                pgmSceneOverlayLinesID = 0;
            }
        }

        private void EnsureSceneWalkAvatarShaderReady()
        {
            if (pgmSceneWalkAvatarID != 0 || sceneWalkAvatarCompileAttempted)
            {
                return;
            }

            sceneWalkAvatarCompileAttempted = true;
            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision mediump float;" : "";
                pgmSceneWalkAvatarID = CreateShaderProgram(
                    glslVersion,
                    precision,
                    vsSceneWalkAvatarSource,
                    fsSceneWalkAvatarSource,
                    nameof(pgmSceneWalkAvatarID));
                uniformModelMatrixWalkAvatar = GL.GetUniformLocation(pgmSceneWalkAvatarID, "modelMatrix");
                uniformViewMatrixWalkAvatar = GL.GetUniformLocation(pgmSceneWalkAvatarID, "viewMatrix");
                uniformProjMatrixWalkAvatar = GL.GetUniformLocation(pgmSceneWalkAvatarID, "projMatrix");
                uniformColorWalkAvatar = GL.GetUniformLocation(pgmSceneWalkAvatarID, "uColor");
            }
            catch
            {
                pgmSceneWalkAvatarID = 0;
            }
        }

        private void RenderScene3DSpatialOverlays(
            Scene3DPreviewSnapshot snapshot,
            Scene3DPreviewViewModel vm,
            ref Matrix4 glView,
            ref Matrix4 glProj)
        {
            var flags = ResolveEffectiveSpatialOverlayFlags(vm);
            if (flags == Scene3DSpatialOverlayFlags.None)
            {
                return;
            }

            bool needRebuild = sceneSpatialOverlayBuffer == null
                || sceneSpatialOverlayDirty
                || sceneSpatialOverlayBuiltFlags != flags
                || !ReferenceEquals(sceneSpatialOverlayBuiltSnapshot, snapshot)
                || sceneSpatialOverlayBuiltTriggers != vm.ShowTriggers
                || sceneSpatialOverlayBuiltInactive != vm.ShowInactiveObjects
                || sceneSpatialOverlayBuiltLayerMask != vm.VisibleLayerMask
                || sceneSpatialOverlayBuiltRejectAllLayers != vm.HasAllLayersHidden;

            if (needRebuild)
            {
                if ((flags & Scene3DSpatialOverlayFlags.Colliders) != 0)
                {
                    EnsureWalkColliderIndexIfNeeded(snapshot, vm);
                }

                sceneSpatialOverlayBuffer ??= new Scene3DSpatialOverlayBuffer();
                sceneSpatialOverlayBuffer.Build(
                    flags,
                    snapshot,
                    sceneColliderIndex,
                    includeTriggerColliders: vm.ShowTriggers,
                    includeInactiveColliders: vm.ShowInactiveObjects,
                    visibleLayerMask: vm.VisibleLayerMask,
                    rejectAllLayers: vm.HasAllLayersHidden);

                sceneSpatialOverlayBuiltFlags = flags;
                sceneSpatialOverlayBuiltSnapshot = snapshot;
                sceneSpatialOverlayBuiltTriggers = vm.ShowTriggers;
                sceneSpatialOverlayBuiltInactive = vm.ShowInactiveObjects;
                sceneSpatialOverlayBuiltLayerMask = vm.VisibleLayerMask;
                sceneSpatialOverlayBuiltRejectAllLayers = vm.HasAllLayersHidden;
                sceneSpatialOverlayDirty = false;
                sceneOverlayLinesUploadedVertexCount = -1;
            }

            if (sceneSpatialOverlayBuffer == null || sceneSpatialOverlayBuffer.IsEmpty)
            {
                return;
            }

            EnsureSceneOverlayLinesShaderReady();
            if (pgmSceneOverlayLinesID == 0)
            {
                return;
            }

            if (sceneOverlayLinesVao == 0)
            {
                sceneOverlayLinesVao = GL.GenVertexArray();
                sceneOverlayLinesVbo = GL.GenBuffer();
                GL.BindVertexArray(sceneOverlayLinesVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneOverlayLinesVbo);
                int strideBytes = Scene3DSpatialOverlayBuffer.VertexFloatStride * sizeof(float);
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, strideBytes, 0);
                GL.EnableVertexAttribArray(1);
                GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, strideBytes, 3 * sizeof(float));
                sceneOverlayLinesVboCapacityFloats = 0;
            }
            else
            {
                GL.BindVertexArray(sceneOverlayLinesVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneOverlayLinesVbo);
            }

            if (sceneOverlayLinesUploadedVertexCount != sceneSpatialOverlayBuffer.VertexCount)
            {
                var span = sceneSpatialOverlayBuffer.VertexData;
                unsafe
                {
                    fixed (float* ptr = span)
                    {
                        if (span.Length > sceneOverlayLinesVboCapacityFloats)
                        {
                            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(span.Length * sizeof(float)), (IntPtr)ptr, BufferUsageHint.DynamicDraw);
                            sceneOverlayLinesVboCapacityFloats = span.Length;
                        }
                        else
                        {
                            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(span.Length * sizeof(float)), (IntPtr)ptr);
                        }
                    }
                }
                sceneOverlayLinesUploadedVertexCount = sceneSpatialOverlayBuffer.VertexCount;
            }

            GL.UseProgram(pgmSceneOverlayLinesID);
            if (uniformViewMatrixSceneOverlay >= 0) GL.UniformMatrix4(uniformViewMatrixSceneOverlay, false, ref glView);
            if (uniformProjMatrixSceneOverlay >= 0) GL.UniformMatrix4(uniformProjMatrixSceneOverlay, false, ref glProj);

            GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.DrawArrays(PrimitiveType.Lines, 0, sceneOverlayLinesUploadedVertexCount);
            GL.DepthMask(true);
            GL.BindVertexArray(0);
        }

        private void RenderScene3DWalkAvatar(
            ref Matrix4 glView,
            ref Matrix4 glProj,
            System.Numerics.Vector3 cameraPos,
            Scene3DShaderFrame? sceneShaderFrame = null,
            bool unifiedPresented = false)
        {
            if (UsesNativeWalkAvatar && TryGetNativeWalkAvatarState(out _, out _))
            {
                return;
            }

            // 1. Populate real OpenGL depth buffer in Shader View (Path A pixel depth or Path B zero-readback geometry)
            RenderWalkDepthOcclusionPrePass(sceneShaderFrame, unifiedPresented, ref glView, ref glProj, cameraPos);

            // 2. Render ground-aligned contact & blob shadow beneath the avatar before drawing the avatar body
            RenderScene3DWalkContactShadow(ref glView, ref glProj);

            // 3. Draw animated / custom .glb character, or fall back cleanly to procedural capsule
            if (TryRenderScene3DWalkCharacter(ref glView, ref glProj, cameraPos))
            {
                return;
            }

            EnsureSceneWalkAvatarShaderReady();
            if (pgmSceneWalkAvatarID == 0)
            {
                return;
            }

            var visual = sceneWalkController.AvatarVisual;
            ref readonly var cfg = ref sceneWalkController.Config;
            visual.EnsureDimensions(cfg.SafeRadius(), cfg.SafeHeight());

            if (sceneWalkAvatarVao == 0 || sceneWalkAvatarUploadedVersion != visual.GeometryVersion)
            {
                if (sceneWalkAvatarVao == 0)
                {
                    sceneWalkAvatarVao = GL.GenVertexArray();
                    sceneWalkAvatarVbo = GL.GenBuffer();
                    sceneWalkAvatarEbo = GL.GenBuffer();
                }

                GL.BindVertexArray(sceneWalkAvatarVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneWalkAvatarVbo);
                var verts = visual.InterleavedPositionsAndNormals;
                unsafe
                {
                    fixed (float* vPtr = verts)
                    {
                        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(verts.Length * sizeof(float)), (IntPtr)vPtr, BufferUsageHint.StaticDraw);
                    }
                }
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), 0);
                GL.EnableVertexAttribArray(1);
                GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), 3 * sizeof(float));

                GL.BindBuffer(BufferTarget.ElementArrayBuffer, sceneWalkAvatarEbo);
                var indices = visual.TriangleIndices;
                unsafe
                {
                    fixed (int* iPtr = indices)
                    {
                        GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(indices.Length * sizeof(int)), (IntPtr)iPtr, BufferUsageHint.StaticDraw);
                    }
                }
                sceneWalkAvatarIndexCount = indices.Length;
                sceneWalkAvatarUploadedVersion = visual.GeometryVersion;
            }
            else
            {
                GL.BindVertexArray(sceneWalkAvatarVao);
            }

            if (sceneWalkAvatarIndexCount <= 0)
            {
                GL.BindVertexArray(0);
                return;
            }

            var glModel = ToOpenTkMatrix(sceneWalkController.ComputeAvatarWorldMatrix());
            GL.UseProgram(pgmSceneWalkAvatarID);
            if (uniformModelMatrixWalkAvatar >= 0) GL.UniformMatrix4(uniformModelMatrixWalkAvatar, false, ref glModel);
            if (uniformViewMatrixWalkAvatar >= 0) GL.UniformMatrix4(uniformViewMatrixWalkAvatar, false, ref glView);
            if (uniformProjMatrixWalkAvatar >= 0) GL.UniformMatrix4(uniformProjMatrixWalkAvatar, false, ref glProj);
            if (uniformColorWalkAvatar >= 0)
            {
                if (sceneWalkController.IsGrounded)
                {
                    GL.Uniform3(uniformColorWalkAvatar, 0.28f, 0.78f, 0.96f);
                }
                else
                {
                    GL.Uniform3(uniformColorWalkAvatar, 0.96f, 0.72f, 0.28f);
                }
            }

            GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(true);
            GL.Enable(EnableCap.CullFace);
            GL.CullFace(CullFaceMode.Back);
            GL.FrontFace(FrontFaceDirection.Ccw);
            GL.DrawElements(PrimitiveType.Triangles, sceneWalkAvatarIndexCount, DrawElementsType.UnsignedInt, IntPtr.Zero);
            GL.Disable(EnableCap.CullFace);
            GL.BindVertexArray(0);
        }

        private void ReleaseSceneOverlayLineGlBuffers()
        {
            if (sceneOverlayLinesVao != 0)
            {
                GL.DeleteVertexArray(sceneOverlayLinesVao);
                sceneOverlayLinesVao = 0;
            }
            if (sceneOverlayLinesVbo != 0)
            {
                GL.DeleteBuffer(sceneOverlayLinesVbo);
                sceneOverlayLinesVbo = 0;
            }
            sceneOverlayLinesVboCapacityFloats = 0;
            sceneOverlayLinesUploadedVertexCount = 0;
        }

        private void ReleaseSceneWalkAvatarGlBuffers()
        {
            ReleaseSceneWalkCharacterGlResources();
            if (sceneWalkAvatarVao != 0)
            {
                GL.DeleteVertexArray(sceneWalkAvatarVao);
                sceneWalkAvatarVao = 0;
            }
            if (sceneWalkAvatarVbo != 0)
            {
                GL.DeleteBuffer(sceneWalkAvatarVbo);
                sceneWalkAvatarVbo = 0;
            }
            if (sceneWalkAvatarEbo != 0)
            {
                GL.DeleteBuffer(sceneWalkAvatarEbo);
                sceneWalkAvatarEbo = 0;
            }
            sceneWalkAvatarIndexCount = 0;
            sceneWalkAvatarUploadedVersion = -1;
        }

        private void CleanupSceneWalkAndOverlayGlResources()
        {
            ReleaseSceneOverlayLineGlBuffers();
            DeleteProgramIfCreated(ref pgmSceneOverlayLinesID);
            sceneOverlayLinesCompileAttempted = false;

            ReleaseSceneWalkAvatarGlBuffers();
            DeleteProgramIfCreated(ref pgmSceneWalkAvatarID);
            sceneWalkAvatarCompileAttempted = false;
            CleanupSceneWalkCharacterAndDepthPrograms();
        }
    }
}
