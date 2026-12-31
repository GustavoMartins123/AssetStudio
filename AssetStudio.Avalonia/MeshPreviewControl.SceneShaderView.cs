#nullable enable
using System;
using static AssetStudio.Avalonia.Services.Viewport.SceneGlProgramFactory;
using AssetStudio.Avalonia.Services.Viewport;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    public readonly record struct Scene3DShaderViewItem(
        Scene3DRenderItem Item,
        System.Numerics.Matrix4x4 WorldRightHanded,
        float ViewDepth,
        System.Numerics.Vector3 EffectiveWorldMinRH = default,
        System.Numerics.Vector3 EffectiveWorldMaxRH = default,
        bool IsShadowOnlyCapture = false)
    {
        internal bool IsPlanarOnlyCapture { get; init; }
    }

    internal sealed record Scene3DShaderViewRequest(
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
        bool IsInteractiveQuality = false,
        float? NearPlane = null,
        float? FarPlane = null,
        Scene3DEffectiveLighting? EffectiveLighting = null,
        MaterialLivePreviewOverride? LiveMaterialOverride = null,
        IReadOnlyDictionary<Scene3DEditKey, MaterialLivePreviewOverride>? SessionMaterialOverrides = null,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? SessionTextureOverrides = null,
        bool Uses2DRenderer = false,
        bool EnableGpuOcclusionCulling = false,
        Scene3DWalkAvatarGpuPayload? WalkAvatar = null,
        Scene3DDiagnosticBufferMode DiagnosticBufferMode = Scene3DDiagnosticBufferMode.None)
    {
        internal IReadOnlyList<Scene3DRenderItem>? ActivatedItems { get; init; }
        internal bool PreviewAllEffects { get; init; }
    }

    public partial class MeshPreviewControl
    {
        public const int SceneCameraSettleDelayMs = 150;
        internal const float SceneShaderPoseAbsoluteEpsilon = 1e-5f;
        internal const float SceneShaderPoseRelativeEpsilon = 1e-6f;
        internal const int AngleZeroCopyMaxConsecutiveFailures = 3;

        private int _maxGpuTextureDimension2D;
        private int _angleBusyConsecutiveCount;
        private int _angleBusyRetryPostPending;
        private global::Avalonia.Threading.DispatcherTimer? _angleBusyRetryTimer;
        private int _deferredShaderLiveUpdatePosted;
        private int _lastRequestedSceneShaderWidth;
        private int _lastRequestedSceneShaderHeight;
        private Scene3DPreviewSnapshot? _shaderViewPooledSnapshot;
        private readonly List<Scene3DShaderViewItem>?[] _shaderViewItemsRing = new List<Scene3DShaderViewItem>?[8];
        private int _shaderViewRingCursor;
        private Scene3DEffectiveLighting? _lastShaderViewBaseLighting;
        private Scene3DCameraInfo? _lastShaderViewLightingCamera;
        private Scene3DEffectiveLighting? _lastShaderViewCombinedLighting;
        private int _nativeWalkAvatarPreparedVersion = -1;
        private int _nativeWalkAvatarUploadedMorphHash;
        private WalkAvatarVertex[]? _nativeWalkAvatarVertices;
        private Scene3DWalkAvatarGpuBatch[]? _nativeWalkAvatarBatches;
        private Scene3DWalkAvatarMaterialData[]? _nativeWalkAvatarMaterials;
        private readonly System.Numerics.Matrix4x4[][] _nativeWalkAvatarSkinRing =
        [
            [], [], [], [], [], [], [], []
        ];
        private readonly Scene3DWalkAvatarLocalLight[][] _nativeWalkAvatarLightRing =
        [
            [], [], [], [], [], [], [], []
        ];
        private int _nativeWalkAvatarRingCursor;

        private void ClearNativeWalkAvatarCache()
        {
            _nativeWalkAvatarPreparedVersion = -1;
            _nativeWalkAvatarUploadedMorphHash = 0;
            _nativeWalkAvatarVertices = null;
            _nativeWalkAvatarBatches = null;
            _nativeWalkAvatarMaterials = null;
        }

        private void ClearSceneShaderViewCaches(bool clearNativeWalkAvatar = true)
        {
            _shaderViewPooledSnapshot = null;
            Array.Clear(_shaderViewItemsRing);
            _shaderViewRingCursor = 0;
            _lastShaderViewBaseLighting = null;
            _lastShaderViewLightingCamera = null;
            _lastShaderViewCombinedLighting = null;
            if (clearNativeWalkAvatar)
            {
                ClearNativeWalkAvatarCache();
            }
        }

        private List<Scene3DShaderViewItem> AcquireSceneShaderViewItemBuffer(Scene3DPreviewSnapshot snapshot, int initialCapacityHint)
        {
            // The first capture for a new snapshot is retained by background preparation & environment loading tasks,
            // so hand out a dedicated non-pooled list on snapshot switch and reuse ring slots on steady-state frames.
            if (!ReferenceEquals(_shaderViewPooledSnapshot, snapshot))
            {
                _shaderViewPooledSnapshot = snapshot;
                Array.Clear(_shaderViewItemsRing);
                _shaderViewRingCursor = 0;
                return new List<Scene3DShaderViewItem>(initialCapacityHint);
            }

            int slotIndex = _shaderViewRingCursor;
            _shaderViewRingCursor = (slotIndex + 1) & (_shaderViewItemsRing.Length - 1);
            var list = _shaderViewItemsRing[slotIndex];
            if (list == null)
            {
                list = new List<Scene3DShaderViewItem>(initialCapacityHint);
                _shaderViewItemsRing[slotIndex] = list;
            }
            else
            {
                if (list.Capacity > 16384 && initialCapacityHint <= 4096)
                {
                    list = new List<Scene3DShaderViewItem>(initialCapacityHint);
                    _shaderViewItemsRing[slotIndex] = list;
                }
                else
                {
                    list.Clear();
                }
            }

            return list;
        }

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
    if (!(depth >= 0.0 && depth < 1.0))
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
    if (!(depth >= 0.0 && depth < 1.0))
    {
        discard;
    }
    vec4 color = texture(uColor, uv);
    if (color.a <= 0.0 && max(max(color.r, color.g), color.b) <= 0.0)
    {
        discard;
    }
    fragColor = color;
    gl_FragDepth = depth;
}";

        private const string fsSceneShaderUnifiedPresent = @"
in vec2 vUv;
uniform sampler2D uColor;
out vec4 fragColor;
void main()
{
    vec2 uv = vec2(vUv.x, 1.0 - vUv.y);
    fragColor = vec4(texture(uColor, uv).rgb, 1.0);
}";

        internal static string SceneShaderCompositeFragmentShaderSource => fsSceneShaderComposite;
        internal static string SceneShaderTransparentCompositeFragmentShaderSource => fsSceneShaderTransparentComposite;
        internal static string SceneShaderUnifiedPresentFragmentShaderSource => fsSceneShaderUnifiedPresent;

        internal static string BuildSceneShaderFragmentPrecisionHeader(bool isGlesContext) =>
            isGlesContext
                ? "precision highp float;\nprecision highp sampler2D;"
                : string.Empty;

        internal sealed class SceneOcclusionVisibilitySnapshot
        {
            private const int MaxBitsetItemIndex = 1 << 20;

            private readonly uint[] _occludedBits;
            private readonly HashSet<int>? _overflowOccludedIndices;

            private SceneOcclusionVisibilitySnapshot(
                Scene3DPreviewSnapshot snapshot,
                System.Numerics.Matrix4x4 viewProj,
                float viewportWidth,
                float viewportHeight,
                int meshVersion,
                uint[] occludedBits,
                HashSet<int>? overflowOccludedIndices,
                int occludedCount)
            {
                Snapshot = snapshot;
                ViewProj = viewProj;
                ViewportWidth = viewportWidth;
                ViewportHeight = viewportHeight;
                MeshVersion = meshVersion;
                _occludedBits = occludedBits;
                _overflowOccludedIndices = overflowOccludedIndices;
                OccludedCount = occludedCount;
            }

            public Scene3DPreviewSnapshot Snapshot { get; }
            public System.Numerics.Matrix4x4 ViewProj { get; }
            public float ViewportWidth { get; }
            public float ViewportHeight { get; }
            public int MeshVersion { get; }
            public int OccludedCount { get; }

            public static SceneOcclusionVisibilitySnapshot Create(
                Scene3DPreviewSnapshot snapshot,
                in System.Numerics.Matrix4x4 viewProj,
                float viewportWidth,
                float viewportHeight,
                int meshVersion,
                IReadOnlyList<int>? occludedItemIndices)
            {
                if (occludedItemIndices == null || occludedItemIndices.Count == 0)
                {
                    return new SceneOcclusionVisibilitySnapshot(
                        snapshot,
                        viewProj,
                        viewportWidth,
                        viewportHeight,
                        meshVersion,
                        Array.Empty<uint>(),
                        null,
                        0);
                }

                int maxBitIndex = -1;
                for (int i = 0; i < occludedItemIndices.Count; i++)
                {
                    int idx = occludedItemIndices[i];
                    if (idx >= 0 && idx <= MaxBitsetItemIndex && idx > maxBitIndex)
                    {
                        maxBitIndex = idx;
                    }
                }

                uint[] bits = maxBitIndex >= 0 ? new uint[(maxBitIndex >> 5) + 1] : Array.Empty<uint>();
                HashSet<int>? overflow = null;
                int uniqueCount = 0;

                for (int i = 0; i < occludedItemIndices.Count; i++)
                {
                    int idx = occludedItemIndices[i];
                    if (idx < 0)
                    {
                        continue;
                    }

                    if (idx <= MaxBitsetItemIndex)
                    {
                        int word = idx >> 5;
                        uint mask = 1u << (idx & 31);
                        if ((bits[word] & mask) == 0)
                        {
                            bits[word] |= mask;
                            uniqueCount++;
                        }
                    }
                    else
                    {
                        overflow ??= new HashSet<int>();
                        if (overflow.Add(idx))
                        {
                            uniqueCount++;
                        }
                    }
                }

                return new SceneOcclusionVisibilitySnapshot(
                    snapshot,
                    viewProj,
                    viewportWidth,
                    viewportHeight,
                    meshVersion,
                    bits,
                    overflow,
                    uniqueCount);
            }

            public bool Matches(
                Scene3DPreviewSnapshot snapshot,
                in System.Numerics.Matrix4x4 viewProj,
                float viewportWidth,
                float viewportHeight,
                int meshVersion)
            {
                return ReferenceEquals(Snapshot, snapshot)
                    && MeshVersion == meshVersion
                    && MathF.Abs(ViewportWidth - viewportWidth) <= 0.5f
                    && MathF.Abs(ViewportHeight - viewportHeight) <= 0.5f
                    && ViewProj == viewProj;
            }

            public bool HasSameVisibility(SceneOcclusionVisibilitySnapshot other) =>
                Matches(other.Snapshot, other.ViewProj, other.ViewportWidth, other.ViewportHeight, other.MeshVersion)
                && OccludedCount == other.OccludedCount
                && _occludedBits.AsSpan().SequenceEqual(other._occludedBits)
                && (_overflowOccludedIndices == null ? other._overflowOccludedIndices == null :
                    other._overflowOccludedIndices != null && _overflowOccludedIndices.SetEquals(other._overflowOccludedIndices));

            public bool IsOccluded(int itemIndex)
            {
                if (itemIndex < 0)
                {
                    return false;
                }

                int word = itemIndex >> 5;
                if ((uint)word < (uint)_occludedBits.Length)
                {
                    return (_occludedBits[word] & (1u << (itemIndex & 31))) != 0;
                }

                return _overflowOccludedIndices != null && _overflowOccludedIndices.Contains(itemIndex);
            }
        }

        internal struct SceneShaderPboPair
        {
            public int Pbo0;
            public int Pbo1;
            public int NextSlot;

            public int AdvanceAndGetBuffer()
            {
                int selected = NextSlot == 0 ? Pbo0 : Pbo1;
                NextSlot ^= 1;
                return selected;
            }
        }

        private sealed record Scene3DShaderCameraSnapshot(
            System.Numerics.Matrix4x4 View,
            System.Numerics.Matrix4x4 Projection,
            System.Numerics.Vector3 Eye,
            System.Numerics.Matrix4x4 ViewProj,
            float NearPlane,
            float FarPlane);

        private readonly record struct SharedPresentSurfaceKey(nint Handle, int Width, int Height);

        private Scene3DShaderCameraSnapshot? lastScene3DShaderCamera;
        private Scene3DShaderCameraSnapshot? lastCapturedScene3DShaderCamera;
        private Scene3DShaderFrame? pendingScene3DShaderFrame;
        private System.Numerics.Matrix4x4? pendingScene3DShaderViewProj;
        private Scene3DShaderFrame? uploadedScene3DShaderFrame;
        private volatile bool pendingReleaseSceneShaderTextures;
        private int sceneShaderCompositeProgram;
        private int sceneShaderTransparentCompositeProgram;
        private int sceneShaderUnifiedPresentProgram;
        private int uniformSceneShaderColor = -1;
        private int uniformSceneShaderDepth = -1;
        private int uniformSceneShaderTransparentColor = -1;
        private int uniformSceneShaderTransparentDepth = -1;
        private int uniformSceneShaderUnifiedColor = -1;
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
        private int sceneShaderAngleSharedTexture;
        private nint sceneShaderLastPresentedAngleSurface;
        private readonly Dictionary<SharedPresentSurfaceKey, nint> sceneShaderAngleSurfaces = new();
        private SceneShaderPboPair sceneShaderColorPbos;
        private SceneShaderPboPair sceneShaderDepthPbos;
        private SceneShaderPboPair sceneShaderTransparentColorPbos;
        private SceneShaderPboPair sceneShaderTransparentDepthPbos;
        private bool sceneShaderBytePboProbed;
        private bool sceneShaderFloatPboProbed;
        private bool sceneShaderPboDisabled;
        private bool sceneShaderCompositeFailed;

        private long sceneShaderDirtyVersion;
        private int lastObservedSessionOverridesVersion;
        private int lastObservedAnimationMeshVersion;
        private Scene3DLiveTransformOverride[]? lastObservedLiveTransformOverrides;
        private Scene3DLiveTransformOverride[]? lastObservedAnimationTransformOverrides;
        private int lastSyncedVmDisplayModeIndex;
        private bool lastSyncedVmUseSceneLights = true;
        private Scene3DDisplayMode lastObservedShaderDisplayMode = Scene3DDisplayMode.LitPbr;
        private volatile bool lastShaderFrameGpuOcclusionActive;
        private bool lastObservedShaderUseSceneLights = true;
        private bool lastObservedShaderEnableShadows = true;
        private bool lastObservedPreviewAllEffects;
        private bool lastObservedShaderEnableSkybox = true;
        private bool lastObservedShaderEnableSceneFog = true;
        private bool lastObservedShaderEnableLodGroups = true;
        private bool lastObservedShaderEnableOcclusionCulling = true;
        private long lastSceneCameraMoveTimestamp;
        private volatile bool isSceneCameraPointerDragging;

        internal event Action? SceneShaderLiveUpdateRequested;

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
            !isScene3DMode || scene3DSuspendedByHiddenTab || !IsEffectivelyVisible;

        internal int MaxGpuTextureDimension2D => Volatile.Read(ref _maxGpuTextureDimension2D);

        private bool _nativeScenePresentationActive;
        internal bool NativeScenePresentationActive
        {
            get => _nativeScenePresentationActive;
            set
            {
                if (_nativeScenePresentationActive == value) return;
                PickSession.Cancel();
                lastUnifiedOverlayOnlyValid = false;
                _nativeScenePresentationActive = value;
            }
        }
        internal bool NativeMeshPresentationActive { get; private set; }
        internal Func<Task<PreviewGpuSurface>>? GetNativeMeshSurface { get; set; }

        private Task<PreviewGpuSurface> GetNativeMeshSurfaceAsync()
        {
            return GetNativeMeshSurface?.Invoke()
                ?? Task.FromException<PreviewGpuSurface>(
                    new InvalidOperationException("Native mesh presentation surface is unavailable."));
        }

        internal bool HasPendingScene3DShaderFrame
        {
            get
            {
                lock (scene3DUploadLock)
                {
                    return pendingScene3DShaderFrame != null;
                }
            }
        }

        internal void MarkSceneShaderDirty()
        {
            Interlocked.Increment(ref sceneShaderDirtyVersion);
        }

        internal void PublishSceneOcclusionVisibilitySnapshot(SceneOcclusionVisibilitySnapshot? snapshot)
        {
            var previous = Interlocked.Exchange(ref latestSceneOcclusionSnapshot, snapshot);
            if ((previous is { OccludedCount: > 0 } || snapshot is { OccludedCount: > 0 })
                && (previous == null || snapshot == null || !previous.HasSameVisibility(snapshot)))
                MarkSceneShaderDirty();
        }

        private void ResetScene3DShaderCameraTracking()
        {
            Volatile.Write(ref lastScene3DShaderCamera, null);
            Volatile.Write(ref lastCapturedScene3DShaderCamera, null);
        }

        private void ClearPendingScene3DShaderFrameLocked()
        {
            DiscardPendingVulkanFrame();
            pendingScene3DShaderFrame?.ViewportBuffer?.Release(pendingScene3DShaderFrame);
            pendingScene3DShaderFrame?.OpenGlPresentPacket?.Release();
            pendingScene3DShaderFrame = null;
            pendingScene3DShaderViewProj = null;
            Volatile.Write(ref uploadedScene3DShaderFrame, null);
            pendingReleaseSceneShaderTextures = true;
        }

        internal void RequestOpenGlFrameIfNeeded()
        {
            if (!NativeScenePresentationActive)
            {
                RequestNextFrameRendering();
            }
        }

        public void NotifySceneShaderOptionsChanged()
        {
            PickSession.Cancel();
            lastUnifiedOverlayOnlyValid = false;
            MarkSceneShaderDirty();
            if (isScene3DMode && !scene3DSuspendedByHiddenTab)
            {
                RequestOpenGlFrameIfNeeded();
                SceneShaderLiveUpdateRequested?.Invoke();
            }
        }

        private void RefreshScene3DShaderCameraNow()
        {
            var vm = activeSceneViewModel;
            if (!isScene3DMode || vm == null || Bounds.Width <= 1.0 || Bounds.Height <= 1.0)
            {
                return;
            }

            float width = (float)Bounds.Width;
            float height = (float)Bounds.Height;
            ComputeActiveScene3DMatrices(vm, width, height, out var sysView, out var sysProj, out var activeCamPos);
            GetEffectiveScene3DClipPlanes(out float nearPlane, out float farPlane);
            UpdateScene3DShaderCameraSnapshot(sysView, sysProj, activeCamPos, nearPlane, farPlane);
        }

        private long lastSceneLiveEditNotifyTimestamp;

        internal void NotifySceneShaderLiveEditChanged(bool immediate = false)
        {
            if (!isScene3DMode || scene3DSuspendedByHiddenTab)
            {
                return;
            }

            PickSession.Cancel();
            lastUnifiedOverlayOnlyValid = false;
            MarkSceneShaderDirty();
            long now = Stopwatch.GetTimestamp();
            long prevNotify = Volatile.Read(ref lastSceneLiveEditNotifyTimestamp);
            if (immediate || prevNotify == 0 || (now - prevNotify) * 1000.0 / Stopwatch.Frequency >= 12.0)
            {
                Volatile.Write(ref lastSceneLiveEditNotifyTimestamp, now);
                SceneShaderLiveUpdateRequested?.Invoke();
            }
        }

        private void NotifySceneCameraMoved(bool pointerDrag = false, bool deferLiveUpdateToHost = false)
        {
            if (!isScene3DMode)
            {
                if (HasDirect3D12MeshImage) RequestNativeMeshRender();
                return;
            }

            if (pointerDrag)
            {
                isSceneCameraPointerDragging = true;
            }

            long now = Stopwatch.GetTimestamp();
            Volatile.Write(ref lastSceneCameraMoveTimestamp, now);
            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();

            if (!deferLiveUpdateToHost)
            {
                SceneShaderLiveUpdateRequested?.Invoke();
            }
        }

        private void ResetSceneCameraMoveTimestamp()
        {
            Volatile.Write(ref lastSceneCameraMoveTimestamp, 0);
        }

        internal static bool IsSceneShaderCompositeAllowed(Scene3DDisplayMode displayMode) =>
            displayMode == Scene3DDisplayMode.LitPbr;

        internal Scene3DDisplayMode ResolveCurrentScene3DDisplayMode()
        {
            var vm = activeSceneViewModel;
            if (vm != null)
            {
                int vmModeIndex = Math.Clamp(vm.SelectedDisplayModeIndex, 0, (int)Scene3DDisplayMode.ShadingHeatmap);
                if (vmModeIndex != lastSyncedVmDisplayModeIndex)
                {
                    lastSyncedVmDisplayModeIndex = vmModeIndex;
                    _scene3DDisplayMode = (Scene3DDisplayMode)vmModeIndex;
                }
            }

            return _scene3DDisplayMode;
        }

        internal bool ResolveCurrentScene3DUseSceneLights(Scene3DPreviewViewModel? vm)
        {
            if (vm != null && vm.UseSceneLights != lastSyncedVmUseSceneLights)
            {
                lastSyncedVmUseSceneLights = vm.UseSceneLights;
                _scene3DUseSceneLights = vm.UseSceneLights;
            }

            return _scene3DUseSceneLights;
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

                if (_animationState.Version != lastObservedAnimationMeshVersion)
                {
                    lastObservedAnimationMeshVersion = _animationState.Version;
                    changed = true;
                }

                if (!ReferenceEquals(activeSceneLiveTransformOverrides, lastObservedLiveTransformOverrides))
                {
                    lastObservedLiveTransformOverrides = activeSceneLiveTransformOverrides;
                    changed = true;
                }

                if (!ReferenceEquals(_animationState.Transforms, lastObservedAnimationTransformOverrides))
                {
                    lastObservedAnimationTransformOverrides = _animationState.Transforms;
                    changed = true;
                }
            }

            var currentDisplayMode = ResolveCurrentScene3DDisplayMode();
            if (currentDisplayMode != lastObservedShaderDisplayMode)
            {
                lastObservedShaderDisplayMode = currentDisplayMode;
                changed = true;
            }

            bool currentUseSceneLights = ResolveCurrentScene3DUseSceneLights(activeSceneViewModel);
            if (currentUseSceneLights != lastObservedShaderUseSceneLights)
            {
                lastObservedShaderUseSceneLights = currentUseSceneLights;
                changed = true;
            }

            var vm = activeSceneViewModel;
            if (vm != null)
            {
                if (vm.PreviewAllEffects != lastObservedPreviewAllEffects)
                {
                    lastObservedPreviewAllEffects = vm.PreviewAllEffects;
                    changed = true;
                }

                if (vm.EnableShadows != lastObservedShaderEnableShadows)
                {
                    lastObservedShaderEnableShadows = vm.EnableShadows;
                    changed = true;
                }

                if (vm.EnableSkybox != lastObservedShaderEnableSkybox)
                {
                    lastObservedShaderEnableSkybox = vm.EnableSkybox;
                    changed = true;
                }

                if (vm.EnableSceneFog != lastObservedShaderEnableSceneFog)
                {
                    lastObservedShaderEnableSceneFog = vm.EnableSceneFog;
                    changed = true;
                }

                if (vm.EnableLodGroups != lastObservedShaderEnableLodGroups)
                {
                    lastObservedShaderEnableLodGroups = vm.EnableLodGroups;
                    changed = true;
                }

                if (vm.EnableOcclusionCulling != lastObservedShaderEnableOcclusionCulling)
                {
                    lastObservedShaderEnableOcclusionCulling = vm.EnableOcclusionCulling;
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
            bool isInteractiveQuality = false,
            int maxTextureDimension = 0)
        {
            _ = isInteractiveQuality;
            double safeLogicalW = double.IsFinite(logicalWidth) && logicalWidth > 0 ? logicalWidth : 1.0;
            double safeLogicalH = double.IsFinite(logicalHeight) && logicalHeight > 0 ? logicalHeight : 1.0;
            double baseScale = double.IsFinite(renderScaling) && renderScaling > 0
                ? renderScaling
                : 1.0;

            double targetW = safeLogicalW * baseScale;
            double targetH = safeLogicalH * baseScale;

            if (maxTextureDimension > 0)
            {
                double longEdge = Math.Max(targetW, targetH);
                if (longEdge > maxTextureDimension)
                {
                    double clampFactor = maxTextureDimension / longEdge;
                    targetW *= clampFactor;
                    targetH *= clampFactor;
                }
            }

            int width = Math.Max(1, (int)Math.Round(targetW, MidpointRounding.AwayFromZero));
            int height = Math.Max(1, (int)Math.Round(targetH, MidpointRounding.AwayFromZero));
            return (width, height);
        }

        internal static bool AreViewProjectionsApproximatelyEqual(
            in System.Numerics.Matrix4x4 a,
            in System.Numerics.Matrix4x4 b)
        {
            return ComponentsClose(a.M11, b.M11)
                && ComponentsClose(a.M12, b.M12)
                && ComponentsClose(a.M13, b.M13)
                && ComponentsClose(a.M14, b.M14)
                && ComponentsClose(a.M21, b.M21)
                && ComponentsClose(a.M22, b.M22)
                && ComponentsClose(a.M23, b.M23)
                && ComponentsClose(a.M24, b.M24)
                && ComponentsClose(a.M31, b.M31)
                && ComponentsClose(a.M32, b.M32)
                && ComponentsClose(a.M33, b.M33)
                && ComponentsClose(a.M34, b.M34)
                && ComponentsClose(a.M41, b.M41)
                && ComponentsClose(a.M42, b.M42)
                && ComponentsClose(a.M43, b.M43)
                && ComponentsClose(a.M44, b.M44);

            static bool ComponentsClose(float lhs, float rhs)
            {
                if (!float.IsFinite(lhs) || !float.IsFinite(rhs))
                {
                    return false;
                }

                float diff = MathF.Abs(lhs - rhs);
                float scale = MathF.Max(MathF.Abs(lhs), MathF.Abs(rhs));
                float tolerance = MathF.Max(SceneShaderPoseAbsoluteEpsilon, scale * SceneShaderPoseRelativeEpsilon);
                return diff <= tolerance;
            }
        }

        internal static bool IsValidSceneShaderFrame(Scene3DShaderFrame? frame)
        {
            if (frame == null
                || frame.Width <= 0
                || frame.Height <= 0)
            {
                return false;
            }

            long pixelCount = (long)frame.Width * frame.Height;
            if (pixelCount <= 0 || pixelCount > int.MaxValue / 4)
            {
                return false;
            }

            if (frame.IsUnifiedSceneFrame)
            {
                return frame.VulkanPresentPacket is { IsZeroCopy: true }
                    || frame.OpenGlPresentPacket != null
                    || frame.SharedPresentHandle != 0
                    || (frame.RgbaPixels != null && frame.RgbaPixels.Length >= pixelCount * 4);
            }

            if (frame.RenderedItemIndices == null
                || frame.RenderedItemIndices.Count == 0
                || frame.RgbaPixels == null
                || frame.Depth == null)
            {
                return false;
            }

            return frame.RgbaPixels.Length >= pixelCount * 4
                && frame.Depth.Length >= pixelCount;
        }

        internal static bool HasValidTransparentLayer(Scene3DShaderFrame frame)
        {
            if (frame.TransparentRgbaPixels == null || frame.TransparentDepth == null)
            {
                return false;
            }

            long pixelCount = (long)frame.Width * frame.Height;
            if (pixelCount <= 0 || pixelCount > int.MaxValue / 4)
            {
                return false;
            }

            return frame.TransparentRgbaPixels.Length >= pixelCount * 4
                && frame.TransparentDepth.Length >= pixelCount;
        }

        internal static bool CanCompositeScene3DShaderFrame(
            Scene3DShaderFrame? frame,
            bool isCameraMoving,
            System.Numerics.Matrix4x4? renderedViewProj,
            in System.Numerics.Matrix4x4 currentViewProj)
        {
            if (!IsValidSceneShaderFrame(frame))
            {
                return false;
            }

            // Unified GPU frames render the entire scene (skybox + real shaders + fallback PBR + shadows + transparents),
            // so never suppress them during camera movement and never pop back to OpenGL while the next 60 FPS frame renders.
            if (frame!.IsUnifiedSceneFrame)
            {
                return true;
            }

            if (isCameraMoving)
            {
                return false;
            }

            if (renderedViewProj.HasValue
                && !AreViewProjectionsApproximatelyEqual(renderedViewProj.Value, currentViewProj))
            {
                return false;
            }

            return true;
        }

        internal bool CanRetainViewportPixels
        {
            get
            {
                lock (scene3DUploadLock)
                    return pendingScene3DShaderFrame is
                    {
                        IsUnifiedSceneFrame: true, OpenGlPresentPacket: null,
                        SharedPresentHandle: 0, VulkanPresentPacket: null
                    } frame && IsValidSceneShaderFrame(frame);
            }
        }

        internal Scene3DShaderFrame? CaptureViewportSnapshot()
        {
            lock (scene3DUploadLock)
            {
                if (pendingScene3DShaderFrame is not { } frame || !CanRetainViewportPixels) return null;
                return CopyViewportPixels(frame);
            }
        }

        internal static Scene3DShaderFrame CopyViewportPixels(Scene3DShaderFrame frame)
        {
            if (frame.ViewportBuffer is { } buffer && !buffer.BeginRead(frame))
                throw new InvalidOperationException("The previous scene image was replaced.");
            try
            {
                var pixels = frame.RgbaPixels.AsSpan(0, checked(frame.Width * frame.Height * 4)).ToArray();
                return CreateViewportSnapshot(frame.Width, frame.Height, pixels);
            }
            finally
            {
                frame.ViewportBuffer?.EndRead();
            }
        }

        internal static Scene3DShaderFrame CreateViewportSnapshot(int width, int height, byte[] pixels)
        {
            var image = new Scene3DShaderFrame(width, height, pixels, [],
                System.Collections.Frozen.FrozenSet<int>.Empty, IsUnifiedSceneFrame: true);
            if (!IsValidSceneShaderFrame(image))
                throw new InvalidOperationException("The OpenGL scene image is incomplete.");
            return image;
        }

        internal async Task DetachSharedSceneFrameAsync(Scene3DShaderViewWorker worker, CancellationToken token)
        {
            Scene3DShaderFrame? frame;
            lock (scene3DUploadLock) frame = pendingScene3DShaderFrame;
            if (frame?.OpenGlPresentPacket is not { } packet) return;
            var viewport = SharedOpenGlViewport;
            if (viewport == null || !ReferenceEquals(viewport, worker.OpenGlViewport))
                throw new InvalidOperationException("The scene viewport changed before the renderer switch.");
            int width = frame.Width, height = frame.Height;
            var pixels = await worker.InvokeAsync(_ => packet.CopyForTransition(viewport, width, height), token)
                .WaitAsync(token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            lock (scene3DUploadLock)
            {
                if (!ReferenceEquals(frame, pendingScene3DShaderFrame) || !ReferenceEquals(SharedOpenGlViewport, viewport)
                    || !packet.CanPresent(width, height))
                    throw new OperationCanceledException("The OpenGL frame was replaced before the renderer switch.");
                pendingScene3DShaderFrame = CreateViewportSnapshot(width, height, pixels);
                pendingReleaseSceneShaderTextures = true;
                packet.Release();
            }
            RequestOpenGlFrameIfNeeded();
        }

        public void SetScene3DShaderFrame(Scene3DShaderFrame? frame)
        {
            System.Numerics.Matrix4x4? inferredViewProj = null;
            if (frame != null)
            {
                inferredViewProj = Volatile.Read(ref lastCapturedScene3DShaderCamera)?.ViewProj
                    ?? Volatile.Read(ref lastScene3DShaderCamera)?.ViewProj;
            }

            SetScene3DShaderFrame(frame, inferredViewProj);
        }

        public void SetScene3DShaderFrame(Scene3DShaderFrame? frame, System.Numerics.Matrix4x4? renderedViewProj)
        {
            lock (scene3DUploadLock)
            {
                if (!ReferenceEquals(pendingScene3DShaderFrame, frame))
                    pendingScene3DShaderFrame?.ViewportBuffer?.Release(pendingScene3DShaderFrame);
                if (pendingScene3DShaderFrame?.VulkanPresentPacket != frame?.VulkanPresentPacket)
                    DiscardPendingVulkanFrame();
                if (pendingScene3DShaderFrame?.OpenGlPresentPacket != frame?.OpenGlPresentPacket)
                    pendingScene3DShaderFrame?.OpenGlPresentPacket?.Release();
                // A replacement can arrive before the GL thread has processed the previous scene's clear.
                if (frame == null || (pendingScene3DShaderFrame is { } previous && !CanReuseSceneShaderTextures(previous, frame)))
                    pendingReleaseSceneShaderTextures = true;
                pendingScene3DShaderFrame = frame;
                pendingScene3DShaderViewProj = frame != null ? renderedViewProj : null;
                lastShaderFrameGpuOcclusionActive = frame is { IsGpuOcclusionActive: true };
            }

            RequestOpenGlFrameIfNeeded();
        }

        private static bool CanReuseSceneShaderTextures(Scene3DShaderFrame previous, Scene3DShaderFrame next) =>
            previous.Width == next.Width && previous.Height == next.Height
            && previous.IsUnifiedSceneFrame == next.IsUnifiedSceneFrame
            && (previous.SharedPresentHandle != 0) == (next.SharedPresentHandle != 0)
            && previous.OpenGlPresentPacket.HasValue == next.OpenGlPresentPacket.HasValue
            && (previous.VulkanPresentPacket is { IsZeroCopy: true }) == (next.VulkanPresentPacket is { IsZeroCopy: true });

        internal void SetSceneShaderTargetSize(int width, int height)
        {
            if (width == Volatile.Read(ref _lastRequestedSceneShaderWidth) &&
                height == Volatile.Read(ref _lastRequestedSceneShaderHeight))
                return;

            lock (scene3DUploadLock)
            {
                Volatile.Write(ref _lastRequestedSceneShaderWidth, width);
                Volatile.Write(ref _lastRequestedSceneShaderHeight, height);
                if (pendingScene3DShaderFrame?.VulkanPresentPacket is not { } packet || IsRequestedVulkanSize(packet))
                    return;
                ClearPendingScene3DShaderFrameLocked();
            }
            RequestOpenGlFrameIfNeeded();
        }

        internal Scene3DShaderViewRequest? CaptureScene3DShaderViewRequest()
        {
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            var camera = Volatile.Read(ref lastScene3DShaderCamera);
            if (snapshot == null
                || vm?.IsShaderViewEnabled != true
                || camera == null
                || IsScene3DRenderingPaused
                || !IsSceneShaderCompositeAllowed(ResolveCurrentScene3DDisplayMode()))
            {
                return null;
            }

            double scale = global::Avalonia.Controls.TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            var (width, height) = ComputeSceneShaderTargetSize(
                Bounds.Width,
                Bounds.Height,
                scale,
                isInteractiveQuality: false,
                maxTextureDimension: Volatile.Read(ref _maxGpuTextureDimension2D));
            SetSceneShaderTargetSize(width, height);
            Scene3DLiveTransformOverride[] overrides;
            int sessionVersion;
            int animationVersion;
            MaterialLivePreviewOverride? liveMaterial;
            HashSet<Scene3DEditKey>? sessionMaterialKeys;
            HashSet<int>? sessionTextureIndices;
            Dictionary<int, Scene3DMeshGeometryPayload>? sessionMeshOverrides;
            Dictionary<Scene3DEditKey, MaterialLivePreviewOverride>? sessionMaterialOverrides = null;
            Dictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides = null;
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
                if (desiredSessionMaterialOverrides.Count > 0)
                {
                    sessionMaterialOverrides = new Dictionary<Scene3DEditKey, MaterialLivePreviewOverride>(desiredSessionMaterialOverrides);
                }
                if (desiredSessionTextureOverrides.Count > 0)
                {
                    sessionTextureOverrides = new Dictionary<int, MaterialLiveTexturePayload>();
                    foreach (var req in desiredSessionTextureOverrides.Values)
                    {
                        foreach (int idx in req.TextureIndices)
                        {
                            if (idx >= 0)
                            {
                                sessionTextureOverrides[idx] = req.Payload;
                            }
                        }
                    }
                }
                animationVersion = _animationState.Version;
                animatedMeshes = _animationState.Meshes;
            }

            int overrideVersion = HashCode.Combine(sessionVersion, animationVersion, liveMaterial);
            var view = camera.View;
            var projection = camera.Projection;
            var eye = camera.Eye;
            var viewProj = camera.ViewProj;
            var filters = vm.CreateFilterOptions();
            bool useSceneLights = ResolveCurrentScene3DUseSceneLights(vm);
            var baseLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(snapshot.SceneLights, useSceneLights, snapshot.Environment, eye);
            var selectedCamera = vm.SelectedCamera.FromCurrentScene ? vm.SelectedCamera.Camera : null;
            Scene3DEffectiveLighting effectiveLighting;
            if (selectedCamera == null && baseLighting.Camera == null)
            {
                effectiveLighting = baseLighting;
            }
            else if (ReferenceEquals(baseLighting, _lastShaderViewBaseLighting)
                && ReferenceEquals(selectedCamera, _lastShaderViewLightingCamera)
                && _lastShaderViewCombinedLighting != null)
            {
                effectiveLighting = _lastShaderViewCombinedLighting;
            }
            else
            {
                effectiveLighting = baseLighting with { Camera = selectedCamera };
                _lastShaderViewBaseLighting = baseLighting;
                _lastShaderViewLightingCamera = selectedCamera;
                _lastShaderViewCombinedLighting = effectiveLighting;
            }
            vm.UpdateLightingSummary(effectiveLighting.SummaryText);

            // Reuse the lock-free occlusion snapshot published by the GL pass; never lock or rasterize on the UI thread.
            var occlusionSnapshot = filters.EnableOcclusionCulling
                ? Volatile.Read(ref latestSceneOcclusionSnapshot)
                : null;
            bool usePublishedOcclusion = occlusionSnapshot != null
                && occlusionSnapshot.OccludedCount > 0
                && occlusionSnapshot.Matches(
                    snapshot,
                    viewProj,
                    (float)Math.Max(1.0, Bounds.Width),
                    (float)Math.Max(1.0, Bounds.Height),
                    Volatile.Read(ref sceneOccluderMeshVersion));

            var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
            bool includeInactive = filters.ShowInactiveObjects;
            var activeLodMasks = SceneVisibilityScratch.EvaluateSceneActiveLodMasks(
                accelerator,
                in projection,
                eye,
                filters.EnableLodGroups,
                ref _shaderVisibility.LodMasks,
                includeInactive);
            bool hasLodMasks = !activeLodMasks.IsEmpty;
            int scanCount = includeInactive ? accelerator.TotalCount : accelerator.ActiveCount;
            bool enableFrustum = filters.EnableFrustumCulling;
            bool enableShadows = vm.EnableShadows;
            bool hasLiveEditFilters = liveMaterial != null || sessionMaterialKeys != null || sessionTextureIndices != null;
            bool hasAnimatedMeshes = animatedMeshes.Count > 0;
            bool hasOverrides = overrides.Length > 0;

            ViewFrustum frustum = enableFrustum ? ViewFrustum.FromViewProjection(viewProj) : default;
            if (enableFrustum && filters.ShowRenderers && scanCount > 0)
            {
                accelerator.EvaluateFrustumIntoCache(in viewProj, in frustum, includeInactive, _shaderVisibility.Frustum);
            }

            if (hasOverrides)
            {
                accelerator.ResolveOverriddenSlots(overrides, _shaderVisibility.Overrides, ref _shaderVisibility.OverrideBits);
            }
            else
            {
                _shaderVisibility.Overrides.Clear();
            }

            ulong visibleLayerMask = Scene3DCullingAccelerator.BuildVisibleLayerMask(filters.VisibleLayers, out bool hasOutOfRangeLayers);
            bool hasLayerFilter = filters.VisibleLayers != null;
            int culledOcclusion = 0;
            var visible = AcquireSceneShaderViewItemBuffer(snapshot, Math.Min(Math.Max(scanCount, 64), 2048));
            HashSet<int>? liveEditedItems = null;
            List<Scene3DRenderItem>? activatedItems = null;
            float activeShadowDistance = ResolveActiveShadowDistance(snapshot.Environment, effectiveLighting.MainLightInfo, camera.NearPlane, camera.FarPlane);
            float shadowOnlyMaxDistSq = activeShadowDistance * activeShadowDistance;

            var snapshotItems = snapshot.Items;
            var origIndexSpan = accelerator.OriginalItemIndices;
            var logicalIndexSpan = accelerator.ItemLogicalIndices;
            var flagsSpan = accelerator.PackedFlagsAndLayers;
            var radiusSpan = accelerator.BoundingRadii;
            var minXSpan = accelerator.MinX;
            var minYSpan = accelerator.MinY;
            var minZSpan = accelerator.MinZ;
            var maxXSpan = accelerator.MaxX;
            var maxYSpan = accelerator.MaxY;
            var maxZSpan = accelerator.MaxZ;

            float viewM13 = view.M13, viewM23 = view.M23, viewM33 = view.M33, viewM43 = view.M43;
            float eyeX = eye.X, eyeY = eye.Y, eyeZ = eye.Z;

            if (filters.ShowRenderers && scanCount > 0)
            {
                if (enableFrustum)
                {
                    int passedLimit = includeInactive
                        ? _shaderVisibility.Frustum.TotalPassedCount
                        : _shaderVisibility.Frustum.ActivePassedCount;
                    var passedSlots = _shaderVisibility.Frustum.PassedSlots;

                    for (int pi = 0; pi < passedLimit; pi++)
                    {
                        int slot = passedSlots[pi];
                        if (hasOverrides && ((_shaderVisibility.OverrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                        {
                            continue;
                        }

                        uint flags = flagsSpan[slot];
                        if ((flags & Scene3DCullingAccelerator.FlagIsCollider) != 0)
                        {
                            continue;
                        }

                        if (!accelerator.MatchesLayerFilter(slot, visibleLayerMask, hasOutOfRangeLayers, filters.VisibleLayers))
                        {
                            continue;
                        }

                        if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                        {
                            continue;
                        }

                        if ((flags & Scene3DCullingAccelerator.FlagIsShadowsOnly) != 0)
                        {
                            if ((flags & Scene3DCullingAccelerator.FlagCastShadows) == 0)
                            {
                                continue;
                            }

                            var item = snapshotItems[origIndexSpan[slot]];
                            float cx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                            float cy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                            float cz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                            float negViewZ = -(cx * viewM13 + cy * viewM23 + cz * viewM33 + viewM43);
                            float shadowDepth;
                            if (negViewZ >= 0f)
                            {
                                shadowDepth = negViewZ;
                            }
                            else
                            {
                                float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
                                shadowDepth = 1_000_000f + MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                            }

                            visible.Add(new Scene3DShaderViewItem(item, item.WorldMatrix, shadowDepth, item.WorldMin, item.WorldMax));
                            continue;
                        }

                        int logicalIdx = logicalIndexSpan[slot];
                        bool occluded = usePublishedOcclusion && occlusionSnapshot!.IsOccluded(logicalIdx);
                        if (occluded
                            && (flags & Scene3DCullingAccelerator.FlagFollowsCamera) == 0
                            && !(hasAnimatedMeshes && animatedMeshes.ContainsKey(logicalIdx)))
                        {
                            culledOcclusion++;
                            if (enableShadows
                                && (flags & Scene3DCullingAccelerator.FlagCastShadows) != 0
                                && (flags & Scene3DCullingAccelerator.FlagIsAlphaBlend) == 0)
                            {
                                float cx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                                float cy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                                float cz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                                float maxCasterDist = activeShadowDistance + radiusSpan[slot];
                                float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
                                float distSq = dx * dx + dy * dy + dz * dz;
                                if (distSq <= maxCasterDist * maxCasterDist)
                                {
                                    var item = snapshotItems[origIndexSpan[slot]];
                                    visible.Add(new Scene3DShaderViewItem(item, item.WorldMatrix, 1_000_000f + MathF.Sqrt(distSq), item.WorldMin, item.WorldMax, IsShadowOnlyCapture: true));
                                }
                            }
                            continue;
                        }

                        var visibleItem = snapshotItems[origIndexSpan[slot]];
                        if (hasLiveEditFilters && IsItemLiveEditedForShaderView(visibleItem, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                        {
                            liveEditedItems ??= new HashSet<int>();
                            liveEditedItems.Add(visibleItem.Index);
                        }

                        float vcx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                        float vcy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                        float vcz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                        float viewDepth = -(vcx * viewM13 + vcy * viewM23 + vcz * viewM33 + viewM43);
                        visible.Add(new Scene3DShaderViewItem(visibleItem, visibleItem.WorldMatrix, viewDepth, visibleItem.WorldMin, visibleItem.WorldMax));
                    }

                    // Camera-following height-fog items outside the frustum remain visible.
                    var followsCameraSlots = accelerator.FollowsCameraSlots;
                    for (int fi = 0; fi < followsCameraSlots.Length; fi++)
                    {
                        int slot = followsCameraSlots[fi];
                        if (slot >= scanCount || _shaderVisibility.Frustum.IsSlotInsideFrustum(slot))
                        {
                            continue;
                        }
                        if (hasOverrides && ((_shaderVisibility.OverrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                        {
                            continue;
                        }

                        uint flags = flagsSpan[slot];
                        if ((flags & (Scene3DCullingAccelerator.FlagIsCollider | Scene3DCullingAccelerator.FlagIsShadowsOnly)) != 0)
                        {
                            continue;
                        }
                        if (!accelerator.MatchesLayerFilter(slot, visibleLayerMask, hasOutOfRangeLayers, filters.VisibleLayers))
                        {
                            continue;
                        }

                        if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                        {
                            continue;
                        }

                        var fogItem = snapshotItems[origIndexSpan[slot]];
                        if (hasLiveEditFilters && IsItemLiveEditedForShaderView(fogItem, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                        {
                            liveEditedItems ??= new HashSet<int>();
                            liveEditedItems.Add(fogItem.Index);
                        }

                        float fcx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                        float fcy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                        float fcz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                        float viewDepth = -(fcx * viewM13 + fcy * viewM23 + fcz * viewM33 + viewM43);
                        visible.Add(new Scene3DShaderViewItem(fogItem, fogItem.WorldMatrix, viewDepth, fogItem.WorldMin, fogItem.WorldMax));
                    }

                    // Animated meshes outside the static bind-pose frustum remain visible.
                    if (hasAnimatedMeshes)
                    {
                        foreach (int animLogicalIdx in animatedMeshes.Keys)
                        {
                            if (!accelerator.TryGetSlotByLogicalItemIndex(animLogicalIdx, out int slot)
                                || slot >= scanCount
                                || _shaderVisibility.Frustum.IsSlotInsideFrustum(slot))
                            {
                                continue;
                            }
                            if (hasOverrides && ((_shaderVisibility.OverrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                            {
                                continue;
                            }

                            uint flags = flagsSpan[slot];
                            if ((flags & (Scene3DCullingAccelerator.FlagIsCollider | Scene3DCullingAccelerator.FlagIsShadowsOnly | Scene3DCullingAccelerator.FlagFollowsCamera)) != 0)
                            {
                                continue;
                            }
                            if (!accelerator.MatchesLayerFilter(slot, visibleLayerMask, hasOutOfRangeLayers, filters.VisibleLayers))
                            {
                                continue;
                            }

                            if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                            {
                                continue;
                            }

                            var animItem = snapshotItems[origIndexSpan[slot]];
                            if (hasLiveEditFilters && IsItemLiveEditedForShaderView(animItem, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                            {
                                liveEditedItems ??= new HashSet<int>();
                                liveEditedItems.Add(animItem.Index);
                            }

                            float acx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                            float acy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                            float acz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                            float viewDepth = -(acx * viewM13 + acy * viewM23 + acz * viewM33 + viewM43);
                            visible.Add(new Scene3DShaderViewItem(animItem, animItem.WorldMatrix, viewDepth, animItem.WorldMin, animItem.WorldMax));
                        }
                    }

                    // Off-screen shadow casters (ShadowsOnly proxies + opaque casters within active shadow distance + radius).
                    int failedShadowLimit = includeInactive
                        ? _shaderVisibility.Frustum.TotalFailedShadowCount
                        : _shaderVisibility.Frustum.ActiveFailedShadowCount;
                    var failedShadowSlots = _shaderVisibility.Frustum.FailedShadowEligibleSlots;

                    for (int fi = 0; fi < failedShadowLimit; fi++)
                    {
                        int slot = failedShadowSlots[fi];
                        if (hasOverrides && ((_shaderVisibility.OverrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                        {
                            continue;
                        }

                        uint flags = flagsSpan[slot];
                        if (!accelerator.MatchesLayerFilter(slot, visibleLayerMask, hasOutOfRangeLayers, filters.VisibleLayers))
                        {
                            continue;
                        }

                        if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                        {
                            continue;
                        }

                        if ((flags & Scene3DCullingAccelerator.FlagIsShadowsOnly) != 0)
                        {
                            float cx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                            float cy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                            float cz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                            float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
                            float distSq = dx * dx + dy * dy + dz * dz;
                            if (distSq > shadowOnlyMaxDistSq)
                            {
                                continue;
                            }

                            var item = snapshotItems[origIndexSpan[slot]];
                            float negViewZ = -(cx * viewM13 + cy * viewM23 + cz * viewM33 + viewM43);
                            float shadowDepth = negViewZ >= 0f ? negViewZ : (1_000_000f + MathF.Sqrt(distSq));
                            visible.Add(new Scene3DShaderViewItem(item, item.WorldMatrix, shadowDepth, item.WorldMin, item.WorldMax));
                        }
                        else if (enableShadows)
                        {
                            if ((flags & Scene3DCullingAccelerator.FlagFollowsCamera) != 0
                                || (hasAnimatedMeshes && animatedMeshes.ContainsKey(logicalIndexSpan[slot])))
                            {
                                continue;
                            }

                            float cx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                            float cy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                            float cz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                            float maxCasterDist = activeShadowDistance + radiusSpan[slot];
                            float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
                            float distSq = dx * dx + dy * dy + dz * dz;
                            if (distSq <= maxCasterDist * maxCasterDist)
                            {
                                var item = snapshotItems[origIndexSpan[slot]];
                                visible.Add(new Scene3DShaderViewItem(item, item.WorldMatrix, 1_000_000f + MathF.Sqrt(distSq), item.WorldMin, item.WorldMax, IsShadowOnlyCapture: true));
                            }
                        }
                    }
                }
                else
                {
                    for (int slot = 0; slot < scanCount; slot++)
                    {
                        if (hasOverrides && ((_shaderVisibility.OverrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                        {
                            continue;
                        }

                        uint flags = flagsSpan[slot];
                        if ((flags & Scene3DCullingAccelerator.FlagIsCollider) != 0)
                        {
                            continue;
                        }

                        if (!accelerator.MatchesLayerFilter(slot, visibleLayerMask, hasOutOfRangeLayers, filters.VisibleLayers))
                        {
                            continue;
                        }

                        if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                        {
                            continue;
                        }

                        if ((flags & Scene3DCullingAccelerator.FlagIsShadowsOnly) != 0)
                        {
                            if ((flags & Scene3DCullingAccelerator.FlagCastShadows) == 0)
                            {
                                continue;
                            }

                            var item = snapshotItems[origIndexSpan[slot]];
                            float cx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                            float cy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                            float cz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                            float negViewZ = -(cx * viewM13 + cy * viewM23 + cz * viewM33 + viewM43);
                            float shadowDepth;
                            if (negViewZ >= 0f)
                            {
                                shadowDepth = negViewZ;
                            }
                            else
                            {
                                float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
                                shadowDepth = 1_000_000f + MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                            }

                            visible.Add(new Scene3DShaderViewItem(item, item.WorldMatrix, shadowDepth, item.WorldMin, item.WorldMax));
                            continue;
                        }

                        int logicalIdx = logicalIndexSpan[slot];
                        bool occluded = usePublishedOcclusion && occlusionSnapshot!.IsOccluded(logicalIdx);
                        if (occluded
                            && (flags & Scene3DCullingAccelerator.FlagFollowsCamera) == 0
                            && !(hasAnimatedMeshes && animatedMeshes.ContainsKey(logicalIdx)))
                        {
                            culledOcclusion++;
                            if (enableShadows
                                && (flags & Scene3DCullingAccelerator.FlagCastShadows) != 0
                                && (flags & Scene3DCullingAccelerator.FlagIsAlphaBlend) == 0)
                            {
                                float cx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                                float cy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                                float cz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                                float maxCasterDist = activeShadowDistance + radiusSpan[slot];
                                float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
                                float distSq = dx * dx + dy * dy + dz * dz;
                                if (distSq <= maxCasterDist * maxCasterDist)
                                {
                                    var item = snapshotItems[origIndexSpan[slot]];
                                    visible.Add(new Scene3DShaderViewItem(item, item.WorldMatrix, 1_000_000f + MathF.Sqrt(distSq), item.WorldMin, item.WorldMax, IsShadowOnlyCapture: true));
                                }
                            }
                            continue;
                        }

                        var visibleItem = snapshotItems[origIndexSpan[slot]];
                        if (hasLiveEditFilters && IsItemLiveEditedForShaderView(visibleItem, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                        {
                            liveEditedItems ??= new HashSet<int>();
                            liveEditedItems.Add(visibleItem.Index);
                        }

                        float vcx = (minXSpan[slot] + maxXSpan[slot]) * 0.5f;
                        float vcy = (minYSpan[slot] + maxYSpan[slot]) * 0.5f;
                        float vcz = (minZSpan[slot] + maxZSpan[slot]) * 0.5f;
                        float viewDepth = -(vcx * viewM13 + vcy * viewM23 + vcz * viewM33 + viewM43);
                        visible.Add(new Scene3DShaderViewItem(visibleItem, visibleItem.WorldMatrix, viewDepth, visibleItem.WorldMin, visibleItem.WorldMax));
                    }
                }
            }

            if (_shaderVisibility.Overrides.Count > 0)
            {
                var heightFog = snapshot.Environment?.HeightFog is { CameraRelativeBasis: not null } fog ? fog : null;
                for (int mi = 0; mi < _shaderVisibility.Overrides.Count; mi++)
                {
                    var (slot, transformOverride) = _shaderVisibility.Overrides[mi];
                    var item = snapshotItems[origIndexSpan[slot]];
                    if (item.IsCollider)
                    {
                        continue;
                    }

                    if (!item.IsActive && transformOverride.IsActive)
                    {
                        (activatedItems ??= []).Add(item);
                    }

                    if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                    {
                        continue;
                    }

                    ComputeEffectiveWorldBounds(item, snapshot, transformOverride, out var world, out var min, out var max, out bool active);
                    if (item.IsShadowsOnly)
                    {
                        if (!PassesShadowCasterFilterWithOverride(item, filters, active))
                        {
                            continue;
                        }

                        var shadowCenterWorld = (min + max) * 0.5f;
                        if (enableFrustum
                            && !frustum.IntersectsAabb(min, max)
                            && System.Numerics.Vector3.DistanceSquared(shadowCenterWorld, eye) > shadowOnlyMaxDistSq)
                        {
                            continue;
                        }

                        var shadowViewCenter = System.Numerics.Vector3.Transform(shadowCenterWorld, view);
                        float shadowDepth = -shadowViewCenter.Z >= 0f
                            ? -shadowViewCenter.Z
                            : (1_000_000f + System.Numerics.Vector3.Distance(shadowCenterWorld, eye));
                        visible.Add(new Scene3DShaderViewItem(item, world, shadowDepth, min, max));
                        continue;
                    }

                    if (!SceneItemOverrides.PassesFilterWithOverride(item, filters, active))
                    {
                        continue;
                    }

                    bool hasAnimatedMesh = hasAnimatedMeshes && animatedMeshes.ContainsKey(item.Index);
                    bool outsideFrustum = enableFrustum && !frustum.IntersectsAabb(min, max);
                    bool followsCamera = heightFog != null && heightFog.Owns(item);
                    if (!hasAnimatedMesh && !followsCamera && outsideFrustum)
                    {
                        if (enableShadows
                            && item.CastShadows != Renderer.ShadowCastingModeOff
                            && item.AlphaMode != 2)
                        {
                            var offCenterWorld = (min + max) * 0.5f;
                            float boundsRadius = System.Numerics.Vector3.Distance(min, max) * 0.5f;
                            float maxCasterDist = activeShadowDistance + boundsRadius;
                            float distSq = System.Numerics.Vector3.DistanceSquared(offCenterWorld, eye);
                            if (distSq <= maxCasterDist * maxCasterDist)
                            {
                                float shadowSortDepth = 1_000_000f + MathF.Sqrt(distSq);
                                visible.Add(new Scene3DShaderViewItem(item, world, shadowSortDepth, min, max, IsShadowOnlyCapture: true));
                            }
                        }
                        continue;
                    }

                    if (hasLiveEditFilters && IsItemLiveEditedForShaderView(item, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                    {
                        liveEditedItems ??= new HashSet<int>();
                        liveEditedItems.Add(item.Index);
                    }

                    var center = System.Numerics.Vector3.Transform((min + max) * 0.5f, view);
                    visible.Add(new Scene3DShaderViewItem(item, world, -center.Z, min, max));
                }

            }

            if (filters.ShowRenderers && (enableFrustum || usePublishedOcclusion)
                && snapshot.Environment?.PlanarReflectionProbes is { Count: > 0 } mirrors)
            {
                var submitted = _shaderVisibility.OverriddenItemIndices;
                submitted.Clear();
                foreach (var entry in visible)
                    if (!entry.IsShadowOnlyCapture)
                        submitted.Add(entry.Item.Index);

                var slots = _shaderVisibility.LbvhSlots;
                var bvh = accelerator.GetOrBuildLbvh(includeInactive);
                foreach (var mirror in mirrors)
                {
                    if (!mirror.IsEnabled || mirror.Weight <= 0f || mirror.Intensity <= 0f
                        || (mirror.LightLayerMask & (selectedCamera?.Hdrp?.ProbeLayerMask ?? uint.MaxValue)) == 0)
                        continue;
                    var mirrorVp = ScenePlanarCamera.ReflectViewProjection(viewProj, mirror.PlaneOriginUnity, mirror.PlaneNormalUnity);
                    var mirrorFrustum = ViewFrustum.FromViewProjection(mirrorVp);
                    slots.Clear();
                    bvh.QueryFrustumSlots(in mirrorFrustum, slots, includeColliders: false, includeTriggers: false,
                        visibleLayerMask: visibleLayerMask, activeLodMasks: activeLodMasks);
                    foreach (int slot in slots)
                    {
                        if (hasOverrides && ((_shaderVisibility.OverrideBits[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                            continue;
                        if (!accelerator.MatchesLayerFilter(slot, visibleLayerMask, hasOutOfRangeLayers, filters.VisibleLayers))
                            continue;
                        var item = snapshotItems[origIndexSpan[slot]];
                        if (!submitted.Add(item.Index)) continue;
                        visible.Add(new Scene3DShaderViewItem(item, item.WorldMatrix, 0f, item.WorldMin, item.WorldMax)
                            { IsPlanarOnlyCapture = true });
                        if (hasLiveEditFilters && IsItemLiveEditedForShaderView(item, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                            (liveEditedItems ??= new HashSet<int>()).Add(item.Index);
                    }
                    foreach (var (slot, transformOverride) in _shaderVisibility.Overrides)
                    {
                        var item = snapshotItems[origIndexSpan[slot]];
                        if (submitted.Contains(item.Index) || item.IsCollider || item.IsShadowsOnly
                            || (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks)))
                            continue;
                        ComputeEffectiveWorldBounds(item, snapshot, transformOverride, out var world, out var min, out var max, out bool active);
                        if (!SceneItemOverrides.PassesFilterWithOverride(item, filters, active) || !mirrorFrustum.IntersectsAabb(min, max))
                            continue;
                        submitted.Add(item.Index);
                        visible.Add(new Scene3DShaderViewItem(item, world, 0f, min, max) { IsPlanarOnlyCapture = true });
                        if (hasLiveEditFilters && IsItemLiveEditedForShaderView(item, liveMaterial, sessionMaterialKeys, sessionTextureIndices))
                            (liveEditedItems ??= new HashSet<int>()).Add(item.Index);
                    }
                }
                submitted.Clear();
                slots.Clear();
            }
            if (hasOverrides)
                Scene3DCullingAccelerator.ClearOverrideBitset(_shaderVisibility.Overrides, _shaderVisibility.OverrideBits);

            Volatile.Write(ref lastCapturedScene3DShaderCamera, camera);

            if (NativeScenePresentationActive)
            {
                int totalItems = accelerator.TotalCount;
                int visibleRenderers = 0;
                for (int vi = 0; vi < visible.Count; vi++)
                {
                    if (!visible[vi].IsShadowOnlyCapture && !visible[vi].IsPlanarOnlyCapture && !visible[vi].Item.IsShadowsOnly)
                    {
                        visibleRenderers++;
                    }
                }

                int culledFilter;
                int culledLod = 0;
                if (!filters.ShowRenderers)
                {
                    culledFilter = totalItems;
                }
                else
                {
                    int inactiveItems = includeInactive ? 0 : accelerator.InactiveCount;
                    int scannedColliders = includeInactive
                        ? accelerator.ColliderCount
                        : (accelerator.ColliderCount - accelerator.InactiveColliderTotalCount);
                    culledFilter = inactiveItems + scannedColliders;

                    if (!hasLayerFilter && !hasLodMasks)
                    {
                        var counts = accelerator.GetOrBuildRendererTelemetryCounts();
                        culledFilter += includeInactive ? counts.TotalShadowsOnlyTotal : counts.ActiveShadowsOnlyTotal;
                    }
                    else
                    {
                        var telemetry = accelerator.GetOrBuildLayerAndLodTelemetry();
                        var nonShByLayer = includeInactive ? telemetry.TotalNonShadowsByLayer : telemetry.ActiveNonShadowsByLayer;
                        var shByLayer = includeInactive ? telemetry.TotalShadowsOnlyByLayer : telemetry.ActiveShadowsOnlyByLayer;
                        for (int layer = 0; layer < 65; layer++)
                        {
                            int nonSh = nonShByLayer[layer];
                            int sh = shByLayer[layer];
                            if ((nonSh | sh) == 0)
                            {
                                continue;
                            }

                            bool layerVisible = layer == 64 ? !hasLayerFilter : (((visibleLayerMask >> layer) & 1UL) != 0);
                            if (!layerVisible)
                            {
                                culledFilter += nonSh + sh;
                            }
                            else
                            {
                                culledFilter += sh;
                            }
                        }

                        if (hasOutOfRangeLayers && hasLayerFilter && telemetry.TotalNonShadowsByLayer[64] + telemetry.TotalShadowsOnlyByLayer[64] > 0)
                        {
                            for (int slot = 0; slot < scanCount; slot++)
                            {
                                uint oFlags = flagsSpan[slot];
                                if ((oFlags & Scene3DCullingAccelerator.FlagOutOfRangeLayer) == 0
                                    || (oFlags & Scene3DCullingAccelerator.FlagIsCollider) != 0)
                                {
                                    continue;
                                }

                                if (filters.VisibleLayers!.Contains(snapshotItems[origIndexSpan[slot]].Layer)
                                    && (oFlags & Scene3DCullingAccelerator.FlagIsShadowsOnly) == 0)
                                {
                                    culledFilter--;
                                }
                            }
                        }

                        if (hasLodMasks && telemetry.LodBuckets.Length > 0)
                        {
                            var offsets = telemetry.LodGroupBucketOffsets;
                            var buckets = telemetry.LodBuckets;
                            int groupLimit = Math.Min(offsets.Length - 1, activeLodMasks.Length);
                            for (int g = 0; g < offsets.Length - 1; g++)
                            {
                                uint activeMask = g < groupLimit ? activeLodMasks[g] : 0u;
                                int start = offsets[g];
                                int end = offsets[g + 1];
                                for (int b = start; b < end; b++)
                                {
                                    ref readonly var bucket = ref buckets[b];
                                    bool bucketLayerVisible = bucket.Layer == 64
                                        ? !hasLayerFilter
                                        : (((visibleLayerMask >> bucket.Layer) & 1UL) != 0);
                                    if (!bucketLayerVisible || bucket.IsShadowsOnly || (bucket.LodMask & activeMask) != 0u)
                                    {
                                        continue;
                                    }

                                    culledLod += includeInactive ? bucket.TotalAllCount : bucket.ActiveAllCount;
                                }
                            }

                            if (hasOutOfRangeLayers && hasLayerFilter && telemetry.TotalNonShadowsByLayer[64] > 0)
                            {
                                for (int slot = 0; slot < scanCount; slot++)
                                {
                                    uint oFlags = flagsSpan[slot];
                                    if ((oFlags & Scene3DCullingAccelerator.FlagOutOfRangeLayer) == 0
                                        || (oFlags & (Scene3DCullingAccelerator.FlagIsCollider | Scene3DCullingAccelerator.FlagIsShadowsOnly)) != 0)
                                    {
                                        continue;
                                    }

                                    if (filters.VisibleLayers!.Contains(snapshotItems[origIndexSpan[slot]].Layer)
                                        && !accelerator.PassesLodMask(slot, activeLodMasks))
                                    {
                                        culledLod++;
                                    }
                                }
                            }
                        }
                    }

                    if (_shaderVisibility.Overrides.Count > 0)
                    {
                        for (int mi = 0; mi < _shaderVisibility.Overrides.Count; mi++)
                        {
                            var (oSlot, transformOverride) = _shaderVisibility.Overrides[mi];
                            uint oFlags = flagsSpan[oSlot];
                            bool oIsCollider = (oFlags & Scene3DCullingAccelerator.FlagIsCollider) != 0;
                            bool oIsShadowsOnly = (oFlags & Scene3DCullingAccelerator.FlagIsShadowsOnly) != 0;
                            bool oLayerVisible = accelerator.MatchesLayerFilter(oSlot, visibleLayerMask, hasOutOfRangeLayers, filters.VisibleLayers);

                            if (!includeInactive && oSlot >= accelerator.ActiveCount)
                            {
                                culledFilter--;
                            }
                            else if (oIsCollider || !oLayerVisible || oIsShadowsOnly)
                            {
                                culledFilter--;
                            }
                            else if (hasLodMasks && !accelerator.PassesLodMask(oSlot, activeLodMasks))
                            {
                                culledLod--;
                            }

                            var oItem = snapshotItems[origIndexSpan[oSlot]];
                            ComputeEffectiveWorldBounds(oItem, snapshot, transformOverride, out _, out _, out _, out bool effectiveActive);
                            if (oIsCollider || (!effectiveActive && !includeInactive) || !oLayerVisible || oIsShadowsOnly)
                            {
                                culledFilter++;
                            }
                            else if (hasLodMasks && !accelerator.PassesLodMask(oSlot, activeLodMasks))
                            {
                                culledLod++;
                            }
                        }
                    }
                }

                culledFilter = Math.Max(0, culledFilter);
                culledLod = Math.Max(0, culledLod);
                int culledFrustum = enableFrustum
                    ? Math.Max(0, totalItems - visibleRenderers - culledFilter - culledLod - culledOcclusion)
                    : 0;
                bool gpuOcclusionActive = filters.EnableOcclusionCulling
                    && culledOcclusion == 0
                    && sceneShaderGpuHiZActive
                    && lastShaderFrameGpuOcclusionActive
                    && !ShouldRunCpuOcclusionCulling(
                        isUnifiedSingle: false,
                        isShaderViewEnabled: vm.IsShaderViewEnabled,
                        displayMode: ResolveCurrentScene3DDisplayMode(),
                        enableOcclusionCulling: filters.EnableOcclusionCulling);
                vm.UpdateTelemetry(visibleRenderers, culledFrustum, culledFilter, culledOcclusion, culledLod, gpuOcclusionActive);
            }

            var walkAvatar = CaptureNativeWalkAvatarGpuPayload(view);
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
                IsInteractiveQuality: false,
                NearPlane: camera.NearPlane,
                FarPlane: camera.FarPlane,
                EffectiveLighting: effectiveLighting,
                LiveMaterialOverride: liveMaterial,
                SessionMaterialOverrides: sessionMaterialOverrides,
                SessionTextureOverrides: sessionTextureOverrides,
                Uses2DRenderer: vm.Uses2DRenderer,
                EnableGpuOcclusionCulling: filters.EnableOcclusionCulling,
                WalkAvatar: walkAvatar,
                DiagnosticBufferMode: _scene3DDiagnosticBufferMode)
            {
                ActivatedItems = activatedItems,
                PreviewAllEffects = vm.PreviewAllEffects
            };
        }

        private static float ResolveActiveShadowDistance(
            Scene3DEnvironmentInfo? environment,
            Scene3DLightInfo? mainLight,
            float nearPlane,
            float farPlane)
        {
            float distance = 0f;
            if (environment?.HdrpVolumes is { } hdrpVolumes)
            {
                if (hdrpVolumes.DefaultProfile?.ShadowSettings?.MaxShadowDistance is float defaultDist
                    && float.IsFinite(defaultDist)
                    && defaultDist > distance)
                {
                    distance = defaultDist;
                }

                var volumes = hdrpVolumes.Volumes;
                for (int i = 0; i < volumes.Count; i++)
                {
                    var volume = volumes[i];
                    if (volume == null || volume.Weight <= 0f)
                    {
                        continue;
                    }

                    if (volume.ShadowSettings?.MaxShadowDistance is float volumeDist
                        && float.IsFinite(volumeDist)
                        && volumeDist > distance)
                    {
                        distance = volumeDist;
                    }
                }
            }

            const float DefaultUrpShadowDistance = 150f;
            if (distance <= 0f)
            {
                if (environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition)
                {
                    distance = 500f;
                }
                else if (mainLight?.Hdrp is { ShadowFadeDistance: > 0f and < 10000f } fadeLight
                    && float.IsFinite(fadeLight.ShadowFadeDistance))
                {
                    distance = fadeLight.ShadowFadeDistance;
                }
                else
                {
                    distance = DefaultUrpShadowDistance;
                }
            }

            if (mainLight?.Hdrp is { ShadowFadeDistance: > 0f } hdrpLight
                && float.IsFinite(hdrpLight.ShadowFadeDistance)
                && distance > 0f)
            {
                distance = MathF.Min(distance, hdrpLight.ShadowFadeDistance);
            }

            float safeFar = float.IsFinite(farPlane) && farPlane > 0f
                ? MathF.Max(farPlane, (float.IsFinite(nearPlane) ? MathF.Max(0.05f, nearPlane) : 0.05f) + 1f)
                : 0f;
            if (safeFar > 0f)
            {
                distance = MathF.Min(distance, safeFar);
            }

            return MathF.Max(1f, distance);
        }

        private Scene3DWalkAvatarGpuPayload? CaptureNativeWalkAvatarGpuPayload(
            System.Numerics.Matrix4x4 viewRightHanded)
        {
            if (!UsesNativeWalkAvatar)
                return null;

            var mode = activeSceneViewModel?.WalkAvatarShaderMode ?? WalkCharacterShadingMode.Toon;
            float outlineWidth = mode == WalkCharacterShadingMode.Toon
                ? MathF.Max(0f, float.IsFinite((float)(activeSceneViewModel?.WalkAvatarOutlineWidth ?? WalkCharacterOutlineBaseWidth))
                    ? (float)(activeSceneViewModel?.WalkAvatarOutlineWidth ?? WalkCharacterOutlineBaseWidth)
                    : WalkCharacterOutlineBaseWidth)
                : 0f;

            WalkLighting.ResolveWalkCharacterLighting(
                activeSceneSnapshot,
                activeSceneViewModel?.UseSceneLights != false,
                out var lightDirRH,
                out var lightColor,
                out var ambientSky,
                out var ambientEquator,
                out var ambientGround);
            var lightDirUnity = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(-lightDirRH.X, lightDirRH.Y, lightDirRH.Z));
            bool allowSceneLights = activeSceneViewModel?.UseSceneLights != false;
            var torsoSamplePos = sceneWalkController.FeetPosition + new System.Numerics.Vector3(0f, 1.0f, 0f);
            int localLightCount = allowSceneLights
                ? WalkLighting.CollectWalkCharacterLocalLights(activeSceneSnapshot?.SceneLights, torsoSamplePos, walkLocalLightsList)
                : 0;
            int ringIdx = (_nativeWalkAvatarRingCursor++) & (_nativeWalkAvatarSkinRing.Length - 1);
            var localLightsBuf = _nativeWalkAvatarLightRing[ringIdx];
            if (localLightsBuf.Length < localLightCount)
            {
                localLightsBuf = new Scene3DWalkAvatarLocalLight[localLightCount];
                _nativeWalkAvatarLightRing[ringIdx] = localLightsBuf;
            }
            for (int li = 0; li < localLightCount; li++)
            {
                localLightsBuf[li] = walkLocalLightsList[li];
            }

            if (ShouldUseRiggedWalkCharacter())
            {
                EnsureWalkCharacterCpuLoadedIfNeeded(notify: false);
                var asset = sceneWalkCharacterAsset;
                var animator = sceneWalkCharacterAnimator;
                if (!sceneWalkCharacterLoadFailed
                    && asset is { IsDisposed: false }
                    && animator != null)
                {
                    int geometryVersion = HashCode.Combine(1, sceneWalkCharacterInstanceId);
                    bool hasPreparedGeometry = _nativeWalkAvatarVertices != null
                        && _nativeWalkAvatarBatches != null
                        && _nativeWalkAvatarMaterials != null;
                    if (asset.HasCpuGeometry || hasPreparedGeometry)
                    {
                        if (_nativeWalkAvatarPreparedVersion != geometryVersion
                            || _nativeWalkAvatarVertices == null
                            || _nativeWalkAvatarBatches == null
                            || _nativeWalkAvatarMaterials == null)
                        {
                            var vertices = new WalkAvatarVertex[asset.VertexCount];
                            var source = asset.InterleavedVertices;
                            for (int i = 0; i < vertices.Length; i++)
                            {
                                int o = i * Scene3DWalkCharacterAsset.VertexFloatStride;
                                var normal = new System.Numerics.Vector3(-source[o + 3], source[o + 4], source[o + 5]);
                                float normalLength = normal.LengthSquared();
                                normal = normalLength > 1e-8f ? normal / MathF.Sqrt(normalLength) : System.Numerics.Vector3.UnitY;
                                var smoothNormal = new System.Numerics.Vector3(-source[o + 16], source[o + 17], source[o + 18]);
                                float smoothLength = smoothNormal.LengthSquared();
                                smoothNormal = smoothLength > 1e-8f ? smoothNormal / MathF.Sqrt(smoothLength) : normal;
                                int maxJointIdx = Math.Max(0, asset.SkinMatrixCount - 1);
                                uint b0 = (uint)Math.Clamp((int)MathF.Round(source[o + 8]), 0, maxJointIdx);
                                uint b1 = (uint)Math.Clamp((int)MathF.Round(source[o + 9]), 0, maxJointIdx);
                                uint b2 = (uint)Math.Clamp((int)MathF.Round(source[o + 10]), 0, maxJointIdx);
                                uint b3 = (uint)Math.Clamp((int)MathF.Round(source[o + 11]), 0, maxJointIdx);
                                vertices[i] = new WalkAvatarVertex(
                                    Position: new System.Numerics.Vector4(-source[o], source[o + 1], source[o + 2], 1f),
                                    Normal: new System.Numerics.Vector4(normal, 0f),
                                    SmoothNormal: new System.Numerics.Vector4(smoothNormal, 1f),
                                    Uv: new System.Numerics.Vector4(source[o + 6], source[o + 7], 0f, 0f),
                                    BlendWeights: new System.Numerics.Vector4(source[o + 12], source[o + 13], source[o + 14], source[o + 15]),
                                    BlendIndex0: b0,
                                    BlendIndex1: b1,
                                    BlendIndex2: b2,
                                    BlendIndex3: b3);
                            }

                            var sourceIndices = asset.Indices;
                            var batches = asset.DrawBatches;
                            var centroids = asset.BatchLocalCentroids;
                            if (sourceIndices.Length < 3 || batches.Length == 0)
                                return null;
                            var gpuBatches = new Scene3DWalkAvatarGpuBatch[batches.Length];
                            for (int i = 0; i < batches.Length; i++)
                            {
                                var batch = batches[i];
                                if (batch.IndexOffset < 0 || batch.IndexCount < 3 || batch.IndexOffset > sourceIndices.Length - batch.IndexCount)
                                    throw new InvalidDataException($"Walk avatar batch {i} is outside the index buffer.");
                                if ((uint)batch.MaterialIndex >= (uint)asset.Materials.Length)
                                    throw new InvalidDataException($"Walk avatar batch {i} references material {batch.MaterialIndex}.");
                                var batchIndices = sourceIndices.Slice(batch.IndexOffset, batch.IndexCount).ToArray();
                                var localC = i < centroids.Length ? centroids[i] : System.Numerics.Vector3.Zero;
                                var centroidUnity = new System.Numerics.Vector3(-localC.X, localC.Y, localC.Z);
                                // ConvertSceneCamera mirrors X back, so RH CCW indices project CCW with FrontCounterClockwise = !isMirrored.
                                gpuBatches[i] = new Scene3DWalkAvatarGpuBatch(batch.MaterialIndex, batchIndices, centroidUnity);
                            }

                            var materialMetadata = asset.Materials.ToArray();
                            var encodedImages = new byte[asset.Images.Count][];
                            for (int i = 0; i < encodedImages.Length; i++)
                                encodedImages[i] = asset.Images[i].EncodedBytes;
                            _nativeWalkAvatarMaterials = Scene3DWalkAvatarMaterials.Prepare(materialMetadata, encodedImages);
                            _nativeWalkAvatarVertices = vertices;
                            _nativeWalkAvatarBatches = gpuBatches;
                            _nativeWalkAvatarPreparedVersion = geometryVersion;
                            _nativeWalkAvatarUploadedMorphHash = animator.MorphStateHash;
                        }

                        if (asset.HasMorphTargets && animator.MorphStateHash != _nativeWalkAvatarUploadedMorphHash && _nativeWalkAvatarVertices != null)
                        {
                            asset.ApplyMorphWeightsToWalkAvatarVertices(animator.MorphWeights, _nativeWalkAvatarVertices, mirrorX: true);
                            _nativeWalkAvatarUploadedMorphHash = animator.MorphStateHash;
                        }

                        var modelRightHanded = asset.LocalNormalizationMatrix * sceneWalkController.ComputeAvatarWorldMatrix();
                        var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(modelRightHanded);
                        var localCenter = (asset.NormalizedBoundsMin + asset.NormalizedBoundsMax) * 0.5f;
                        var centerRightHanded = System.Numerics.Vector3.Transform(localCenter, modelRightHanded);
                        var centerUnity = new System.Numerics.Vector3(-centerRightHanded.X, centerRightHanded.Y, centerRightHanded.Z);
                        var extent = System.Numerics.Vector3.Abs(asset.NormalizedBoundsMax - asset.NormalizedBoundsMin) * 0.5f;
                        var viewCenter = System.Numerics.Vector3.Transform(centerRightHanded, viewRightHanded);
                        var srcSkin = animator.SkinMatrices;
                        int jointCount = srcSkin.Length;
                        var skin = _nativeWalkAvatarSkinRing[ringIdx];
                        if (skin.Length != jointCount)
                        {
                            skin = new System.Numerics.Matrix4x4[jointCount];
                            _nativeWalkAvatarSkinRing[ringIdx] = skin;
                        }
                        var poseHash = new HashCode();
                        for (int i = 0; i < jointCount; i++)
                        {
                            var m = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(srcSkin[i]);
                            skin[i] = m;
                            poseHash.Add(m.M11);
                            poseHash.Add(m.M12);
                            poseHash.Add(m.M13);
                            poseHash.Add(m.M21);
                            poseHash.Add(m.M22);
                            poseHash.Add(m.M23);
                            poseHash.Add(m.M31);
                            poseHash.Add(m.M32);
                            poseHash.Add(m.M33);
                            poseHash.Add(m.M41);
                            poseHash.Add(m.M42);
                            poseHash.Add(m.M43);
                        }

                        var contactShadow = CaptureNativeWalkContactShadowPayload(viewRightHanded, includeFootContactsFromAnimator: true, in modelRightHanded);
                        return new Scene3DWalkAvatarGpuPayload(
                            geometryVersion,
                            _nativeWalkAvatarVertices!,
                            _nativeWalkAvatarBatches!,
                            _nativeWalkAvatarMaterials!,
                            worldUnity,
                            centerUnity,
                            extent,
                            -viewCenter.Z,
                            skin,
                            ShadingMode: mode,
                            OutlineWidthMeters: outlineWidth,
                            SkinPoseHash: poseHash.ToHashCode(),
                            ContactShadow: contactShadow,
                            HasExplicitLighting: true,
                            LightDirUnity: lightDirUnity,
                            LightColor: lightColor,
                            AmbientSky: ambientSky,
                            AmbientGround: ambientGround,
                            LocalLights: localLightsBuf,
                            LocalLightCount: localLightCount,
                            AmbientEquator: ambientEquator,
                            HasAmbientEquator: true,
                            MorphStateHash: animator.MorphStateHash);
                    }
                }
            }

            // Native DX11/Vulkan fallback for Capsule mode (or when Custom GLB load failed).
            var capsule = sceneWalkController.AvatarVisual;
            if (capsule == null)
                return null;

            float radius = sceneWalkController.Config.SafeRadius();
            float height = sceneWalkController.Config.SafeHeight();
            capsule.EnsureDimensions(radius, height);
            var capVerts = capsule.InterleavedPositionsAndNormals;
            var capIndices = capsule.TriangleIndices;
            if (capVerts.Length < 18 || capIndices.Length < 3)
                return null;

            int capVersion = HashCode.Combine(2, radius, height);
            if (_nativeWalkAvatarPreparedVersion != capVersion
                || _nativeWalkAvatarVertices == null
                || _nativeWalkAvatarBatches == null
                || _nativeWalkAvatarMaterials == null)
            {
                int vCount = capVerts.Length / 6;
                var vertices = new WalkAvatarVertex[vCount];
                for (int i = 0; i < vCount; i++)
                {
                    int o = i * 6;
                    var normal = new System.Numerics.Vector3(-capVerts[o + 3], capVerts[o + 4], capVerts[o + 5]);
                    float nLen = normal.LengthSquared();
                    normal = nLen > 1e-8f ? normal / MathF.Sqrt(nLen) : System.Numerics.Vector3.UnitY;
                    vertices[i] = new WalkAvatarVertex(
                        Position: new System.Numerics.Vector4(-capVerts[o], capVerts[o + 1], capVerts[o + 2], 1f),
                        Normal: new System.Numerics.Vector4(normal, 0f),
                        SmoothNormal: new System.Numerics.Vector4(normal, 1f),
                        Uv: System.Numerics.Vector4.Zero,
                        BlendWeights: System.Numerics.Vector4.Zero,
                        BlendIndex0: 0u,
                        BlendIndex1: 0u,
                        BlendIndex2: 0u,
                        BlendIndex3: 0u);
                }

                var indices = new uint[capIndices.Length];
                for (int i = 0; i < capIndices.Length; i++)
                {
                    indices[i] = (uint)capIndices[i];
                }

                _nativeWalkAvatarVertices = vertices;
                _nativeWalkAvatarBatches = [new Scene3DWalkAvatarGpuBatch(0, indices)];
                _nativeWalkAvatarMaterials =
                [
                    new Scene3DWalkAvatarMaterialData(
                        BaseColorFactor: new System.Numerics.Vector4(0.08f, 0.56f, 0.90f, 1f),
                        MetallicFactor: 0.05f,
                        RoughnessFactor: 0.45f,
                        Region: WalkCharacterMaterialRegion.Default,
                        AlphaMode: 0,
                        AlphaCutoff: 0.5f,
                        DoubleSided: false,
                        BaseColorMap: null,
                        MetallicRoughnessMap: null,
                        NormalMap: null)
                ];
                _nativeWalkAvatarPreparedVersion = capVersion;
            }

            var capWorldRH = sceneWalkController.ComputeAvatarWorldMatrix();
            var capWorldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(capWorldRH);
            var capCenterRH = System.Numerics.Vector3.Transform(new System.Numerics.Vector3(0f, height * 0.5f, 0f), capWorldRH);
            var capCenterUnity = new System.Numerics.Vector3(-capCenterRH.X, capCenterRH.Y, capCenterRH.Z);
            var capExtent = new System.Numerics.Vector3(radius, height * 0.5f, radius);
            var capViewCenter = System.Numerics.Vector3.Transform(capCenterRH, viewRightHanded);
            var capContactShadow = CaptureNativeWalkContactShadowPayload(viewRightHanded, includeFootContactsFromAnimator: false, in capWorldRH);
            return new Scene3DWalkAvatarGpuPayload(
                capVersion,
                _nativeWalkAvatarVertices!,
                _nativeWalkAvatarBatches!,
                _nativeWalkAvatarMaterials!,
                capWorldUnity,
                capCenterUnity,
                capExtent,
                -capViewCenter.Z,
                SkinMatrices: null,
                ShadingMode: mode,
                OutlineWidthMeters: outlineWidth,
                SkinPoseHash: 0,
                ContactShadow: capContactShadow,
                HasExplicitLighting: true,
                LightDirUnity: lightDirUnity,
                LightColor: lightColor,
                AmbientSky: ambientSky,
                AmbientGround: ambientGround,
                LocalLights: localLightsBuf,
                LocalLightCount: localLightCount,
                AmbientEquator: ambientEquator,
                HasAmbientEquator: true);
        }

        private Scene3DWalkContactShadowPayload? CaptureNativeWalkContactShadowPayload(
            System.Numerics.Matrix4x4 viewRightHanded,
            bool includeFootContactsFromAnimator,
            in System.Numerics.Matrix4x4 avatarWorldRH)
        {
            ResolveWalkCharacterLighting(out var lightDir, out _, out _, out _);

            WalkFootIkTelemetry ikTelemetry = default;
            System.Numerics.Vector3? leftFootWorld = null;
            System.Numerics.Vector3? rightFootWorld = null;
            bool includeFootContacts = false;

            if (includeFootContactsFromAnimator
                && HasActiveAnimatedWalkCharacter
                && sceneWalkController.IsGrounded
                && sceneWalkCharacterAnimator != null)
            {
                ikTelemetry = sceneWalkCharacterAnimator.LastIkTelemetry;
                sceneWalkCharacterAnimator.GetSolvedFootWorldPositions(in avatarWorldRH, out leftFootWorld, out rightFootWorld);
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
                return null;
            }

            var shadowWorldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(shadow.WorldMatrix);
            var centerUnity = new System.Numerics.Vector3(-shadow.CenterWorld.X, shadow.CenterWorld.Y, shadow.CenterWorld.Z);
            var extentUnity = new System.Numerics.Vector3(shadow.Radius, 0.05f, shadow.Radius);
            var viewCenter = System.Numerics.Vector3.Transform(shadow.CenterWorld, viewRightHanded);
            return new Scene3DWalkContactShadowPayload(
                shadowWorldUnity,
                centerUnity,
                extentUnity,
                -viewCenter.Z,
                shadow.Opacity,
                shadow.LeftFootLocalXZ,
                shadow.RightFootLocalXZ,
                shadow.LeftFootContactStrength,
                shadow.RightFootContactStrength);
        }

        private static bool PassesShadowCasterFilterWithOverride(
            Scene3DRenderItem item,
            Scene3DFilterOptions filters,
            bool effectiveIsActive)
        {
            if (item.IsCollider || item.CastShadows == Renderer.ShadowCastingModeOff) return false;
            if (!filters.ShowRenderers) return false;
            if (!effectiveIsActive && !filters.ShowInactiveObjects) return false;
            if (filters.VisibleLayers != null && !filters.VisibleLayers.Contains(item.Layer))
            {
                return false;
            }
            return true;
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
            if (sessionTextureIndices != null && item.HdrpLit is { } lit)
                foreach (var map in lit.Maps)
                    if (sessionTextureIndices.Contains(map.TextureIndex)) return true;

            return false;
        }

        internal static bool TryExtractOpenGlPerspectiveClipPlanes(
            in System.Numerics.Matrix4x4 projectionOpenGl,
            out float nearPlane,
            out float farPlane)
        {
            nearPlane = 0f;
            farPlane = 0f;
            if (!float.IsFinite(projectionOpenGl.M33) || !float.IsFinite(projectionOpenGl.M43))
            {
                return false;
            }

            if (MathF.Abs(projectionOpenGl.M34) <= 1e-5f
                && MathF.Abs(projectionOpenGl.M44 - 1f) <= 1e-5f)
            {
                if (MathF.Abs(projectionOpenGl.M33) <= 1e-7f)
                {
                    return false;
                }

                float orthoNear = (projectionOpenGl.M43 + 1f) / projectionOpenGl.M33;
                float orthoFar = (projectionOpenGl.M43 - 1f) / projectionOpenGl.M33;
                if (!float.IsFinite(orthoNear) || !float.IsFinite(orthoFar) || orthoFar <= orthoNear)
                {
                    return false;
                }

                nearPlane = orthoNear;
                farPlane = orthoFar;
                return true;
            }

            if (MathF.Abs(projectionOpenGl.M34 + 1f) > 1e-3f)
            {
                return false;
            }

            float denomNear = projectionOpenGl.M33 - 1f;
            float denomFar = projectionOpenGl.M33 + 1f;
            if (MathF.Abs(denomNear) <= 1e-6f || MathF.Abs(denomFar) <= 1e-7f)
            {
                return false;
            }

            float near = projectionOpenGl.M43 / denomNear;
            float far = projectionOpenGl.M43 / denomFar;
            if (!float.IsFinite(near) || !float.IsFinite(far) || near <= 0f || far <= near)
            {
                return false;
            }

            nearPlane = near;
            farPlane = far;
            return true;
        }

        private System.Numerics.Matrix4x4 UpdateScene3DShaderCameraSnapshot(
            System.Numerics.Matrix4x4 view,
            System.Numerics.Matrix4x4 projection,
            System.Numerics.Vector3 eye,
            float nearPlane,
            float farPlane)
        {
            var currentViewProj = view * projection;
            var previousCamera = Volatile.Read(ref lastScene3DShaderCamera);
            bool cameraChanged = previousCamera == null
                || previousCamera.View != view
                || previousCamera.Projection != projection
                || previousCamera.Eye != eye
                || previousCamera.NearPlane != nearPlane
                || previousCamera.FarPlane != farPlane;
            if (cameraChanged)
            {
                PickSession.Cancel();
                Volatile.Write(
                    ref lastScene3DShaderCamera,
                    new Scene3DShaderCameraSnapshot(view, projection, eye, currentViewProj, nearPlane, farPlane));
                MarkSceneShaderDirty();
            }

            return currentViewProj;
        }

        internal Scene3DShaderFrame? TrySelectScene3DShaderFrameForComposite(
            System.Numerics.Matrix4x4 view,
            System.Numerics.Matrix4x4 projection,
            System.Numerics.Vector3 eye)
        {
            GetEffectiveScene3DClipPlanes(out float nearPlane, out float farPlane);
            if (TryExtractOpenGlPerspectiveClipPlanes(projection, out float extractedNear, out float extractedFar))
            {
                bool nearDiffers = MathF.Abs(extractedNear - nearPlane) > MathF.Max(1e-3f, nearPlane * 0.02f);
                bool farDiffers = MathF.Abs(extractedFar - farPlane) > MathF.Max(1f, farPlane * 0.05f);
                if (nearDiffers || farDiffers)
                {
                    nearPlane = extractedNear;
                    farPlane = extractedFar;
                }
            }

            return TrySelectScene3DShaderFrameForComposite(view, projection, eye, nearPlane, farPlane);
        }

        internal Scene3DShaderFrame? TrySelectScene3DShaderFrameForComposite(
            System.Numerics.Matrix4x4 view,
            System.Numerics.Matrix4x4 projection,
            System.Numerics.Vector3 eye,
            float nearPlane,
            float farPlane)
        {
            var currentViewProj = UpdateScene3DShaderCameraSnapshot(view, projection, eye, nearPlane, farPlane);

            if (activeSceneViewModel?.IsShaderViewEnabled != true || !IsSceneShaderCompositeAllowed(ResolveCurrentScene3DDisplayMode()))
            {
                return null;
            }

            Scene3DShaderFrame? frame;
            System.Numerics.Matrix4x4? frameViewProj;
            lock (scene3DUploadLock)
            {
                frame = pendingScene3DShaderFrame;
                frameViewProj = pendingScene3DShaderViewProj;
            }

            if (!CanCompositeScene3DShaderFrame(frame, IsSceneCameraMoving, frameViewProj, currentViewProj))
            {
                return null;
            }

            if (!frame!.IsUnifiedSceneFrame && !frameViewProj.HasValue)
            {
                lock (scene3DUploadLock)
                {
                    if (ReferenceEquals(pendingScene3DShaderFrame, frame) && !pendingScene3DShaderViewProj.HasValue)
                    {
                        pendingScene3DShaderViewProj = currentViewProj;
                    }
                }
            }

            return frame;
        }

        private Scene3DShaderFrame? CompositeScene3DShaderFrame(
            System.Numerics.Matrix4x4 view,
            System.Numerics.Matrix4x4 projection,
            System.Numerics.Vector3 eye,
            float nearPlane,
            float farPlane,
            out bool unifiedPresented)
        {
            unifiedPresented = false;
            var frame = TrySelectScene3DShaderFrameForComposite(view, projection, eye, nearPlane, farPlane);

            if (!TryReleasePendingSceneShaderTextures(frame) || frame == null || sceneShaderCompositeFailed || !EnsureSceneShaderCompositeProgram())
            {
                frame?.CompleteViewportDraw(false);
                return null;
            }

            if (frame.IsUnifiedSceneFrame)
            {
                if (frame.ViewportBuffer is { } buffer && !buffer.BeginRead(frame)) return null;
                try
                {
                    unifiedPresented = TryPresentUnifiedScene3DShaderFrame(frame);
                    return unifiedPresented ? frame : null;
                }
                finally
                {
                    frame.ViewportBuffer?.EndRead();
                    frame.CompleteViewportDraw(unifiedPresented);
                }
            }

            if (!ReferenceEquals(uploadedScene3DShaderFrame, frame))
            {
                UploadSceneShaderTexture(
                    ref sceneShaderColorTexture,
                    ref sceneShaderColorTexWidth,
                    ref sceneShaderColorTexHeight,
                    ref sceneShaderColorPbos,
                    frame.Width,
                    frame.Height,
                    PixelInternalFormat.Rgba8,
                    PixelFormat.Rgba,
                    PixelType.UnsignedByte,
                    frame.RgbaPixels);
                UploadSceneShaderTexture(
                    ref sceneShaderDepthTexture,
                    ref sceneShaderDepthTexWidth,
                    ref sceneShaderDepthTexHeight,
                    ref sceneShaderDepthPbos,
                    frame.Width,
                    frame.Height,
                    PixelInternalFormat.R32f,
                    PixelFormat.Red,
                    PixelType.Float,
                    frame.Depth);
                if (HasValidTransparentLayer(frame))
                {
                    UploadSceneShaderTexture(
                        ref sceneShaderTransparentColorTexture,
                        ref sceneShaderTransparentColorTexWidth,
                        ref sceneShaderTransparentColorTexHeight,
                        ref sceneShaderTransparentColorPbos,
                        frame.Width,
                        frame.Height,
                        PixelInternalFormat.Rgba8,
                        PixelFormat.Rgba,
                        PixelType.UnsignedByte,
                        frame.TransparentRgbaPixels!);
                    UploadSceneShaderTexture(
                        ref sceneShaderTransparentDepthTexture,
                        ref sceneShaderTransparentDepthTexWidth,
                        ref sceneShaderTransparentDepthTexHeight,
                        ref sceneShaderTransparentDepthPbos,
                        frame.Width,
                        frame.Height,
                        PixelInternalFormat.R32f,
                        PixelFormat.Red,
                        PixelType.Float,
                        frame.TransparentDepth!);
                }
                uploadedScene3DShaderFrame = frame;
            }

            if (sceneShaderColorTexture == 0 || sceneShaderDepthTexture == 0)
            {
                return null;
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

        private bool TryPresentUnifiedScene3DShaderFrame(Scene3DShaderFrame frame)
        {
            if (sceneShaderUnifiedPresentProgram == 0 || sceneShaderCompositeVao == 0)
            {
                return false;
            }

            _activeUnifiedBlitFrameWidth = frame.Width;
            _activeUnifiedBlitFrameHeight = frame.Height;

            if (frame.OpenGlPresentPacket is { } openGlPacket)
            {
                return openGlPacket.Draw(SharedOpenGlViewport, _drawSharedOpenGlTexture ??= DrawSharedOpenGlTexture);
            }

            if (frame.VulkanPresentPacket is { IsZeroCopy: true } vulkanPacket)
            {
                lock (scene3DUploadLock)
                {
                    if (!ReferenceEquals(frame, pendingScene3DShaderFrame)) return false;
                    if (TryPresentVulkanZeroCopyFrame(vulkanPacket, out bool packetDiscarded)) return true;
                    if (packetDiscarded && ReferenceEquals(frame, pendingScene3DShaderFrame))
                    {
                        pendingScene3DShaderFrame = null;
                    }
                }
                if (VulkanZeroCopyUnavailableReason is { Length: > 0 } reason)
                    GpuErrorOccurred?.Invoke($"Vulkan zero-copy scene presentation failed: {reason}");

                return false;
            }

            // 1. Zero-copy ANGLE/D3D11 shared texture presentation (per-draw acquire -> blit -> release)
            // so ANGLE NEVER holds a DXGI keyed mutex across frames and NEVER holds two slots at once.
            if (frame.SharedPresentHandle != 0 && SupportsZeroCopyD3D11Interop && _d3d11AngleInterop != null)
            {
                bool busy = false;
                if (TryGetOrWrapSceneShaderAngleSurface(frame.SharedPresentHandle, frame.Width, frame.Height, out nint eglSurface))
                {
                    if (TryDrawSceneShaderAngleSurface(eglSurface, timeoutMs: 2u, out busy))
                    {
                        _angleZeroCopyConsecutiveFailures = 0;
                        _angleZeroCopyLastFailedHandle = 0;
                        Volatile.Write(ref _angleBusyConsecutiveCount, 0);
                        sceneShaderLastPresentedAngleSurface = eglSurface;
                        return true;
                    }

                    if (busy)
                    {
                        // Non-blocking ping-pong with bounded backoff posted off the render callback.
                        ScheduleAngleBusyRetry();
                        nint fallbackSurface = sceneShaderLastPresentedAngleSurface;
                        if (fallbackSurface != 0 && fallbackSurface != eglSurface
                            && TryDrawSceneShaderAngleSurface(fallbackSurface, timeoutMs: 0u, out _))
                        {
                            return true;
                        }
                        return false;
                    }

                    EvictSceneShaderAngleSurface(new SharedPresentSurfaceKey(frame.SharedPresentHandle, frame.Width, frame.Height));
                }

                // Tolerate transient resize / stale-handle races without permanently killing ANGLE zero-copy.
                // Only fall back permanently to PBO readback after consecutive distinct failures on steady-state handles.
                long minBytes = (long)frame.Width * frame.Height * 4;
                if (frame.RgbaPixels == null || frame.RgbaPixels.Length < minBytes)
                {
                    int expectedW = Volatile.Read(ref _lastRequestedSceneShaderWidth);
                    int expectedH = Volatile.Read(ref _lastRequestedSceneShaderHeight);
                    if (ShouldDisableAngleZeroCopyAfterFailure(
                        frame.Width,
                        frame.Height,
                        frame.SharedPresentHandle,
                        expectedW,
                        expectedH,
                        ref _angleZeroCopyConsecutiveFailures,
                        ref _angleZeroCopyLastFailedHandle,
                        ref _angleZeroCopyLastFailedWidth,
                        ref _angleZeroCopyLastFailedHeight,
                        isBusy: busy))
                    {
                        _angleZeroCopyRuntimeDisabled = true;
                    }

                    MarkSceneShaderDirty();
                    PostDeferredShaderLiveUpdate();
                    return false;
                }
            }

            // 2. Clean single-texture PBO fallback (non-ANGLE WGL / Linux / macOS / runtime interop fallback).
            long requiredBytes = (long)frame.Width * frame.Height * 4;
            if (frame.RgbaPixels == null || frame.RgbaPixels.Length < requiredBytes)
            {
                return false;
            }

            if (!ReferenceEquals(uploadedScene3DShaderFrame, frame))
            {
                UploadSceneShaderTexture(
                    ref sceneShaderColorTexture,
                    ref sceneShaderColorTexWidth,
                    ref sceneShaderColorTexHeight,
                    ref sceneShaderColorPbos,
                    frame.Width,
                    frame.Height,
                    PixelInternalFormat.Rgba8,
                    PixelFormat.Rgba,
                    PixelType.UnsignedByte,
                    frame.RgbaPixels);
                uploadedScene3DShaderFrame = frame;
            }

            if (sceneShaderColorTexture == 0)
            {
                return false;
            }

            DrawUnifiedFullscreenBlit(sceneShaderColorTexture, alreadyBoundOnUnit0: false);
            return true;
        }

        internal static bool ShouldDisableAngleZeroCopyAfterFailure(
            int frameWidth,
            int frameHeight,
            nint shareHandle,
            int expectedWidth,
            int expectedHeight,
            ref int consecutiveFailures,
            ref nint lastFailedHandle,
            ref int lastFailedWidth,
            ref int lastFailedHeight,
            int maxConsecutiveFailures = AngleZeroCopyMaxConsecutiveFailures,
            bool isBusy = false)
        {
            if (isBusy)
            {
                return false;
            }

            if (expectedWidth > 0 && expectedHeight > 0
                && (frameWidth != expectedWidth || frameHeight != expectedHeight))
            {
                return false;
            }

            if (shareHandle != 0
                && shareHandle == lastFailedHandle
                && frameWidth == lastFailedWidth
                && frameHeight == lastFailedHeight)
            {
                return false;
            }

            lastFailedHandle = shareHandle;
            lastFailedWidth = frameWidth;
            lastFailedHeight = frameHeight;
            consecutiveFailures++;
            return consecutiveFailures >= Math.Max(1, maxConsecutiveFailures);
        }

        private bool TryDrawSceneShaderAngleSurface(nint eglSurface, uint timeoutMs, out bool busy)
        {
            busy = false;
            var interop = _d3d11AngleInterop;
            if (interop == null || eglSurface == 0)
            {
                return false;
            }

            GL.ActiveTexture(TextureUnit.Texture0);
            if (sceneShaderAngleSharedTexture == 0)
            {
                sceneShaderAngleSharedTexture = GL.GenTexture();
                GL.BindTexture(TextureTarget.Texture2D, sceneShaderAngleSharedTexture);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, 0);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, 0);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            }
            else
            {
                GL.BindTexture(TextureTarget.Texture2D, sceneShaderAngleSharedTexture);
            }

            if (!interop.BindTexImage(eglSurface, timeoutMs, out busy))
            {
                GL.BindTexture(TextureTarget.Texture2D, 0);
                return false;
            }

            try
            {
                DrawUnifiedFullscreenBlit(sceneShaderAngleSharedTexture, alreadyBoundOnUnit0: true);
                return true;
            }
            finally
            {
                GL.ActiveTexture(TextureUnit.Texture0);
                GL.BindTexture(TextureTarget.Texture2D, sceneShaderAngleSharedTexture);
                interop.ReleaseTexImage(eglSurface);
                GL.BindTexture(TextureTarget.Texture2D, 0);
            }
        }

        // Invoked only for an explicitly armed viewport capture. The observer reads
        // the actual consumer framebuffer before its GL context is released.
        internal Action? SceneBlitCapture { get; set; }

        private Action<int>? _drawSharedOpenGlTexture;
        private int _activeUnifiedBlitFrameWidth;
        private int _activeUnifiedBlitFrameHeight;
        private readonly int[] _unifiedBlitViewportScratch = new int[4];
        private readonly bool[] _unifiedBlitColorMaskScratch = new bool[4];

        internal static (int X, int Y, int Width, int Height) ComputeAspectPreservingOpenGlViewport(
            int vpX,
            int vpY,
            int vpW,
            int vpH,
            int frameW,
            int frameH,
            double renderScaling = 1.0)
        {
            _ = renderScaling;
            if (vpW <= 0 || vpH <= 0 || frameW <= 0 || frameH <= 0)
            {
                return (vpX, vpY, Math.Max(1, vpW), Math.Max(1, vpH));
            }

            double frameAspect = frameW / (double)frameH;
            double vpAspect = vpW / (double)vpH;
            double aspectTolerance = (2.0 / Math.Max(1.0, Math.Min(vpW, vpH))) + 0.005;
            if (Math.Abs(frameAspect - vpAspect) <= aspectTolerance)
            {
                return (vpX, vpY, vpW, vpH);
            }

            // Aspect ratios genuinely differ mid-resize: scale uniformly to fit inside the viewport
            // preserving exact frame aspect ratio, top-left anchored in OpenGL bottom-up coordinates.
            double uniformScale = Math.Min((double)vpW / frameW, (double)vpH / frameH);
            int drawW = Math.Max(1, (int)Math.Round(frameW * uniformScale, MidpointRounding.AwayFromZero));
            int drawH = Math.Max(1, (int)Math.Round(frameH * uniformScale, MidpointRounding.AwayFromZero));
            int drawY = vpY + (vpH - drawH);
            return (vpX, drawY, drawW, drawH);
        }

        private void DrawSharedOpenGlTexture(int texture) => DrawUnifiedFullscreenBlit(texture, alreadyBoundOnUnit0: false);

        private void DrawUnifiedFullscreenBlit(int glTextureId, bool alreadyBoundOnUnit0)
        {
            bool overrideViewport = false;
            int savedVpX = 0, savedVpY = 0, savedVpW = 0, savedVpH = 0;
            if (_activeUnifiedBlitFrameWidth > 0 && _activeUnifiedBlitFrameHeight > 0)
            {
                GL.GetInteger(GetPName.Viewport, _unifiedBlitViewportScratch);
                savedVpX = _unifiedBlitViewportScratch[0];
                savedVpY = _unifiedBlitViewportScratch[1];
                savedVpW = _unifiedBlitViewportScratch[2];
                savedVpH = _unifiedBlitViewportScratch[3];
                double scale = global::Avalonia.Controls.TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
                var (blitX, blitY, blitW, blitH) = ComputeAspectPreservingOpenGlViewport(
                    savedVpX,
                    savedVpY,
                    savedVpW,
                    savedVpH,
                    _activeUnifiedBlitFrameWidth,
                    _activeUnifiedBlitFrameHeight,
                    scale);
                if (blitX != savedVpX || blitY != savedVpY || blitW != savedVpW || blitH != savedVpH)
                {
                    GL.Viewport(blitX, blitY, blitW, blitH);
                    overrideViewport = true;
                }
            }

            bool savedBlend = GL.IsEnabled(EnableCap.Blend);
            bool savedDepthTest = GL.IsEnabled(EnableCap.DepthTest);
            bool savedCullFace = GL.IsEnabled(EnableCap.CullFace);
            bool savedScissorTest = GL.IsEnabled(EnableCap.ScissorTest);
            bool savedStencilTest = GL.IsEnabled(EnableCap.StencilTest);
            bool savedFramebufferSrgb = GL.IsEnabled(EnableCap.FramebufferSrgb);
            GL.GetBoolean(GetPName.ColorWritemask, _unifiedBlitColorMaskScratch);
            GL.GetBoolean(GetPName.DepthWritemask, out bool savedDepthMask);
            GL.GetInteger(GetPName.ActiveTexture, out int savedActiveTexture);
            int savedSampler0 = 0;

            try
            {
                GL.ActiveTexture(TextureUnit.Texture0);
                GL.GetInteger(GetPName.SamplerBinding, out savedSampler0);
                GL.UseProgram(sceneShaderUnifiedPresentProgram);
                GL.BindSampler(0, 0);
                if (!alreadyBoundOnUnit0)
                {
                    GL.BindTexture(TextureTarget.Texture2D, glTextureId);
                }
                if (uniformSceneShaderUnifiedColor >= 0) GL.Uniform1(uniformSceneShaderUnifiedColor, 0);
                GL.Disable(EnableCap.Blend);
                GL.Disable(EnableCap.DepthTest);
                GL.Disable(EnableCap.ScissorTest);
                GL.Disable(EnableCap.StencilTest);
                GL.Disable(EnableCap.FramebufferSrgb);
                GL.Disable(EnableCap.CullFace);
                GL.ColorMask(true, true, true, true);
                GL.DepthMask(false);
                GL.BindVertexArray(sceneShaderCompositeVao);
                GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
                SceneBlitCapture?.Invoke();
            }
            finally
            {
                GL.BindVertexArray(0);
                GL.ActiveTexture(TextureUnit.Texture0);
                if (!alreadyBoundOnUnit0)
                {
                    GL.BindTexture(TextureTarget.Texture2D, 0);
                }
                GL.BindSampler(0, savedSampler0);
                GL.ActiveTexture((TextureUnit)savedActiveTexture);
                GL.UseProgram(0);
                GL.ColorMask(
                    _unifiedBlitColorMaskScratch[0],
                    _unifiedBlitColorMaskScratch[1],
                    _unifiedBlitColorMaskScratch[2],
                    _unifiedBlitColorMaskScratch[3]);
                GL.DepthMask(savedDepthMask);
                if (savedDepthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
                if (savedBlend) GL.Enable(EnableCap.Blend); else GL.Disable(EnableCap.Blend);
                if (savedCullFace) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
                if (savedScissorTest) GL.Enable(EnableCap.ScissorTest); else GL.Disable(EnableCap.ScissorTest);
                if (savedStencilTest) GL.Enable(EnableCap.StencilTest); else GL.Disable(EnableCap.StencilTest);
                if (savedFramebufferSrgb) GL.Enable(EnableCap.FramebufferSrgb); else GL.Disable(EnableCap.FramebufferSrgb);
                if (overrideViewport)
                {
                    GL.Viewport(savedVpX, savedVpY, savedVpW, savedVpH);
                }
            }
        }

        private bool TryGetOrWrapSceneShaderAngleSurface(nint shareHandle, int width, int height, out nint eglSurface)
        {
            eglSurface = 0;
            var interop = _d3d11AngleInterop;
            if (interop == null || !interop.IsAvailable || shareHandle == 0 || width <= 0 || height <= 0)
            {
                return false;
            }

            var key = new SharedPresentSurfaceKey(shareHandle, width, height);
            if (sceneShaderAngleSurfaces.TryGetValue(key, out eglSurface) && eglSurface != 0)
            {
                return true;
            }

            // Destroy stale surfaces from previous viewport sizes or old workers before wrapping a new one.
            if (sceneShaderAngleSurfaces.Count > 0)
            {
                List<SharedPresentSurfaceKey>? staleKeys = null;
                foreach (var existing in sceneShaderAngleSurfaces)
                {
                    bool dimensionChanged = existing.Key.Width != width || existing.Key.Height != height;
                    if (dimensionChanged || (existing.Value != sceneShaderLastPresentedAngleSurface && sceneShaderAngleSurfaces.Count >= 4))
                    {
                        staleKeys ??= new List<SharedPresentSurfaceKey>(sceneShaderAngleSurfaces.Count);
                        staleKeys.Add(existing.Key);
                    }
                }

                if (staleKeys != null)
                {
                    for (int i = 0; i < staleKeys.Count; i++)
                    {
                        EvictSceneShaderAngleSurface(staleKeys[i]);
                    }
                }
            }

            if (!interop.TryWrapSharedTexture(shareHandle, width, height, out eglSurface) || eglSurface == 0)
            {
                return false;
            }

            sceneShaderAngleSurfaces[key] = eglSurface;
            return true;
        }

        private void EvictSceneShaderAngleSurface(SharedPresentSurfaceKey key)
        {
            if (sceneShaderAngleSurfaces.Remove(key, out nint surface) && surface != 0)
            {
                if (sceneShaderLastPresentedAngleSurface == surface)
                {
                    sceneShaderLastPresentedAngleSurface = 0;
                }
                try
                {
                    _d3d11AngleInterop?.DestroySurface(surface);
                }
                catch
                {
                }
            }
        }

        private void ReleaseSceneShaderAngleSurfaces()
        {
            sceneShaderLastPresentedAngleSurface = 0;

            if (sceneShaderAngleSurfaces.Count > 0)
            {
                var interop = _d3d11AngleInterop;
                foreach (var surface in sceneShaderAngleSurfaces.Values)
                {
                    if (surface != 0 && interop != null)
                    {
                        try
                        {
                            interop.DestroySurface(surface);
                        }
                        catch
                        {
                        }
                    }
                }
                sceneShaderAngleSurfaces.Clear();
            }

            DeleteTextureIfCreated(ref sceneShaderAngleSharedTexture);
        }

        private void CompositeScene3DShaderTransparentFrame(Scene3DShaderFrame? frame)
        {
            if (frame == null
                || !HasValidTransparentLayer(frame)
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
            GL.BlendEquation(BlendEquationMode.FuncAdd);
            GL.BlendFuncSeparate(
                BlendingFactorSrc.One,
                BlendingFactorDest.OneMinusSrcAlpha,
                BlendingFactorSrc.Zero,
                BlendingFactorDest.One);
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

        private void ScheduleAngleBusyRetry()
        {
            Interlocked.Increment(ref _angleBusyConsecutiveCount);
            if (Interlocked.CompareExchange(ref _angleBusyRetryPostPending, 1, 0) != 0)
            {
                return;
            }

            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _angleBusyRetryPostPending, 0);
                if (IsScene3DRenderingPaused || !isScene3DMode)
                {
                    _angleBusyRetryTimer?.Stop();
                    return;
                }

                int count = Volatile.Read(ref _angleBusyConsecutiveCount);
                if (count <= 0)
                {
                    return;
                }

                int delayMs = Math.Min(64, 2 << Math.Min(5, count - 1));
                if (_angleBusyRetryTimer == null)
                {
                    _angleBusyRetryTimer = new global::Avalonia.Threading.DispatcherTimer();
                    _angleBusyRetryTimer.Tick += OnAngleBusyRetryTimerTick;
                }

                _angleBusyRetryTimer.Stop();
                _angleBusyRetryTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
                _angleBusyRetryTimer.Start();
            }, global::Avalonia.Threading.DispatcherPriority.Render);
        }

        private void OnAngleBusyRetryTimerTick(object? sender, EventArgs e)
        {
            _angleBusyRetryTimer?.Stop();
            if (!IsScene3DRenderingPaused && isScene3DMode)
            {
                RequestOpenGlFrameIfNeeded();
            }
        }

        private void PostDeferredShaderLiveUpdate()
        {
            if (Interlocked.CompareExchange(ref _deferredShaderLiveUpdatePosted, 1, 0) != 0)
            {
                return;
            }

            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _deferredShaderLiveUpdatePosted, 0);
                if (!IsScene3DRenderingPaused && isScene3DMode)
                {
                    SceneShaderLiveUpdateRequested?.Invoke();
                }
            }, global::Avalonia.Threading.DispatcherPriority.Render);
        }

        internal void DetachSceneShaderTimers()
        {
            if (_angleBusyRetryTimer != null)
            {
                _angleBusyRetryTimer.Stop();
                _angleBusyRetryTimer.Tick -= OnAngleBusyRetryTimerTick;
                _angleBusyRetryTimer = null;
            }
            Volatile.Write(ref _angleBusyConsecutiveCount, 0);
            Volatile.Write(ref _angleBusyRetryPostPending, 0);
            Volatile.Write(ref _deferredShaderLiveUpdatePosted, 0);
        }

        private bool EnsureSceneShaderCompositeProgram()
        {
            if (Volatile.Read(ref _maxGpuTextureDimension2D) <= 0)
            {
                int maxTextureSize = GL.GetInteger(GetPName.MaxTextureSize);
                if (maxTextureSize > 0)
                {
                    Volatile.Write(ref _maxGpuTextureDimension2D, maxTextureSize);
                }
            }

            if (sceneShaderCompositeProgram != 0
                && sceneShaderTransparentCompositeProgram != 0
                && sceneShaderUnifiedPresentProgram != 0)
            {
                return true;
            }

            bool createdVao = false;
            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = BuildSceneShaderFragmentPrecisionHeader(isGles);
                sceneShaderCompositeProgram = CreateShaderProgram(glslVersion, precision, vsSceneShaderComposite, fsSceneShaderComposite, nameof(sceneShaderCompositeProgram));
                uniformSceneShaderColor = GL.GetUniformLocation(sceneShaderCompositeProgram, "uColor");
                uniformSceneShaderDepth = GL.GetUniformLocation(sceneShaderCompositeProgram, "uDepth");
                sceneShaderTransparentCompositeProgram = CreateShaderProgram(glslVersion, precision, vsSceneShaderComposite, fsSceneShaderTransparentComposite, nameof(sceneShaderTransparentCompositeProgram));
                uniformSceneShaderTransparentColor = GL.GetUniformLocation(sceneShaderTransparentCompositeProgram, "uColor");
                uniformSceneShaderTransparentDepth = GL.GetUniformLocation(sceneShaderTransparentCompositeProgram, "uDepth");
                sceneShaderUnifiedPresentProgram = CreateShaderProgram(glslVersion, precision, vsSceneShaderComposite, fsSceneShaderUnifiedPresent, nameof(sceneShaderUnifiedPresentProgram));
                uniformSceneShaderUnifiedColor = GL.GetUniformLocation(sceneShaderUnifiedPresentProgram, "uColor");
                if (sceneShaderCompositeVao == 0)
                {
                    sceneShaderCompositeVao = GL.GenVertexArray();
                    createdVao = true;
                }
                return true;
            }
            catch (Exception ex)
            {
                sceneShaderCompositeFailed = true;
                if (createdVao && sceneShaderCompositeVao != 0)
                {
                    GL.DeleteVertexArray(sceneShaderCompositeVao);
                    sceneShaderCompositeVao = 0;
                }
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
                if (sceneShaderUnifiedPresentProgram != 0)
                {
                    GL.DeleteProgram(sceneShaderUnifiedPresentProgram);
                    sceneShaderUnifiedPresentProgram = 0;
                }
                uniformSceneShaderColor = -1;
                uniformSceneShaderDepth = -1;
                uniformSceneShaderTransparentColor = -1;
                uniformSceneShaderTransparentDepth = -1;
                uniformSceneShaderUnifiedColor = -1;
                GpuErrorOccurred?.Invoke($"Scene shader view could not start: {ex.Message}");
                return false;
            }
        }

        private void UploadSceneShaderTexture<T>(
            ref int texture,
            ref int allocatedWidth,
            ref int allocatedHeight,
            ref SceneShaderPboPair pboPair,
            int width,
            int height,
            PixelInternalFormat internalFormat,
            PixelFormat format,
            PixelType type,
            T[] pixels)
            where T : struct
        {
            int components = format == PixelFormat.Rgba ? 4 : 1;
            int requiredElements = checked(width * height * components);
            if (pixels.Length < requiredElements)
            {
                return;
            }

            int byteSize = checked(requiredElements * Unsafe.SizeOf<T>());
            bool needsAllocation = texture == 0 || allocatedWidth != width || allocatedHeight != height;

            GL.ActiveTexture(TextureUnit.Texture0);
            if (texture == 0)
            {
                texture = GL.GenTexture();
                GL.BindTexture(TextureTarget.Texture2D, texture);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, 0);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, 0);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            }
            else
            {
                GL.BindTexture(TextureTarget.Texture2D, texture);
            }

            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
            try
            {
                if (needsAllocation)
                {
                    GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
                    GL.TexImage2D(TextureTarget.Texture2D, 0, internalFormat, width, height, 0, format, type, IntPtr.Zero);
                    allocatedWidth = width;
                    allocatedHeight = height;
                }

                if (TryUploadViaPingPongPbo(ref pboPair, width, height, format, type, byteSize, pixels))
                {
                    return;
                }

                GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
                GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, width, height, format, type, pixels);
            }
            finally
            {
                GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
                GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
            }
        }

        private bool TryUploadViaPingPongPbo<T>(
            ref SceneShaderPboPair pboPair,
            int width,
            int height,
            PixelFormat format,
            PixelType type,
            int byteSize,
            T[] pixels)
            where T : struct
        {
            if (sceneShaderPboDisabled || byteSize <= 0)
            {
                return false;
            }

            bool isFloatUpload = type == PixelType.Float;
            bool needsProbe = isFloatUpload ? !sceneShaderFloatPboProbed : !sceneShaderBytePboProbed;

            try
            {
                if (pboPair.Pbo0 == 0 || pboPair.Pbo1 == 0)
                {
                    if (pboPair.Pbo0 == 0) pboPair.Pbo0 = GL.GenBuffer();
                    if (pboPair.Pbo1 == 0) pboPair.Pbo1 = GL.GenBuffer();
                    if (pboPair.Pbo0 == 0 || pboPair.Pbo1 == 0)
                    {
                        ReleaseSceneShaderPbos();
                        sceneShaderPboDisabled = true;
                        return false;
                    }
                }

                if (needsProbe)
                {
                    while (GL.GetError() != ErrorCode.NoError) { }
                }

                int pbo = pboPair.AdvanceAndGetBuffer();
                GL.BindBuffer(BufferTarget.PixelUnpackBuffer, pbo);
                GL.BufferData(BufferTarget.PixelUnpackBuffer, (IntPtr)byteSize, IntPtr.Zero, BufferUsageHint.StreamDraw);
                GL.BufferSubData(BufferTarget.PixelUnpackBuffer, IntPtr.Zero, (IntPtr)byteSize, pixels);
                GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, width, height, format, type, IntPtr.Zero);
                GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);

                if (needsProbe)
                {
                    var error = GL.GetError();
                    if (error != ErrorCode.NoError)
                    {
                        ReleaseSceneShaderPbos();
                        sceneShaderPboDisabled = true;
                        return false;
                    }

                    if (isFloatUpload)
                    {
                        sceneShaderFloatPboProbed = true;
                    }
                    else
                    {
                        sceneShaderBytePboProbed = true;
                    }
                }

                return true;
            }
            catch
            {
                GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
                ReleaseSceneShaderPbos();
                sceneShaderPboDisabled = true;
                return false;
            }
        }

        private static void DeleteSceneShaderPboPair(ref SceneShaderPboPair pair)
        {
            if (pair.Pbo0 != 0)
            {
                GL.DeleteBuffer(pair.Pbo0);
                pair.Pbo0 = 0;
            }

            if (pair.Pbo1 != 0)
            {
                GL.DeleteBuffer(pair.Pbo1);
                pair.Pbo1 = 0;
            }

            pair.NextSlot = 0;
        }

        private void ReleaseSceneShaderPbos()
        {
            DeleteSceneShaderPboPair(ref sceneShaderColorPbos);
            DeleteSceneShaderPboPair(ref sceneShaderDepthPbos);
            DeleteSceneShaderPboPair(ref sceneShaderTransparentColorPbos);
            DeleteSceneShaderPboPair(ref sceneShaderTransparentDepthPbos);
        }

        private bool TryReleasePendingSceneShaderTextures(Scene3DShaderFrame? selectedFrame = null)
        {
            if (!pendingReleaseSceneShaderTextures)
                return true;

            lock (scene3DUploadLock)
            {
                if (selectedFrame != null && !ReferenceEquals(selectedFrame, pendingScene3DShaderFrame))
                    return false;
                pendingReleaseSceneShaderTextures = false;
            }

            ReleaseVulkanZeroCopySurfaces();
            ReleaseSceneShaderCompositeTextures();
            return true;
        }

        private void ReleaseSceneShaderCompositeTextures()
        {
            DeleteTextureIfCreated(ref sceneShaderColorTexture);
            DeleteTextureIfCreated(ref sceneShaderDepthTexture);
            DeleteTextureIfCreated(ref sceneShaderTransparentColorTexture);
            DeleteTextureIfCreated(ref sceneShaderTransparentDepthTexture);
            ReleaseSceneShaderAngleSurfaces();
            ReleaseSceneShaderPbos();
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

            if (sceneShaderUnifiedPresentProgram != 0)
            {
                GL.DeleteProgram(sceneShaderUnifiedPresentProgram);
                sceneShaderUnifiedPresentProgram = 0;
            }

            uniformSceneShaderColor = -1;
            uniformSceneShaderDepth = -1;
            uniformSceneShaderTransparentColor = -1;
            uniformSceneShaderTransparentDepth = -1;
            uniformSceneShaderUnifiedColor = -1;

            if (sceneShaderCompositeVao != 0)
            {
                GL.DeleteVertexArray(sceneShaderCompositeVao);
                sceneShaderCompositeVao = 0;
            }

            ReleaseSceneShaderCompositeTextures();
            Volatile.Write(ref _maxGpuTextureDimension2D, 0);
            Volatile.Write(ref _angleBusyConsecutiveCount, 0);
            _angleZeroCopyConsecutiveFailures = 0;
            _angleZeroCopyLastFailedHandle = 0;
            _angleZeroCopyLastFailedWidth = 0;
            _angleZeroCopyLastFailedHeight = 0;
            sceneShaderBytePboProbed = false;
            sceneShaderFloatPboProbed = false;
            sceneShaderPboDisabled = false;
            sceneShaderCompositeFailed = false;
        }
    }
}
