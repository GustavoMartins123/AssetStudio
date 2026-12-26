#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.MeshPreview;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow : IMeshPreviewHost
{
    internal const string EmptyMeshPlaceholderMessage = MeshPreviewCoordinator.EmptyMeshPlaceholderMessage;
    internal const string MissingMeshStreamErrorMessage = MeshPreviewCoordinator.MissingMeshStreamErrorMessage;
    internal const int MaxPreparedCompositePreviewEntries = MeshPreviewGeometryHelpers.MaxPreparedCompositePreviewEntries;
    internal const long MaxPreparedCompositePreviewBytes = MeshPreviewGeometryHelpers.MaxPreparedCompositePreviewBytes;

    private MeshPreviewCoordinator? _meshPreviewCoordinator;
    private MeshPreviewCoordinator MeshPreviewCore => _meshPreviewCoordinator ??= new MeshPreviewCoordinator(this);

    internal MeshPreviewViewModel MeshPreview => ViewModel.MeshPreview;

    private AnimationPreviewLoadCoordinator _animationPreviewCoordinator => PreviewSession.AnimationCoordinator;
    private AnimationRigPreviewCache _animationRigPreviewCache => MeshPreview.RigCache;

    private bool _activeMeshMaterialsLoading
    {
        get => MeshPreviewCore.State.ActiveMeshMaterialsLoading;
        set => MeshPreviewCore.State.ActiveMeshMaterialsLoading = value;
    }

    private HashSet<string> _activePreviewDependencyFileNames => MeshPreviewCore.State.ActivePreviewDependencyFileNames;

    internal sealed class PreparedAnimationClipPreviewOutcome : PreparedAnimationClipPreviewOutcomeData
    {
        public MeshPreviewControl.PreparedAvatarPreviewGLData? GlData
        {
            get => GlPayload as MeshPreviewControl.PreparedAvatarPreviewGLData;
            init => GlPayload = value;
        }

        protected override PreparedAnimationClipPreviewOutcomeData CreateClone(
            IReadOnlyList<PreviewCandidateItem>? candidates,
            PreviewCandidateItem? selectedCandidate)
        {
            return new PreparedAnimationClipPreviewOutcome
            {
                ClipName = ClipName,
                SampleRate = SampleRate,
                Candidates = candidates,
                SelectedCandidate = selectedCandidate,
                Avatar = Avatar,
                Mesh = Mesh,
                GlPayload = GlPayload,
                GlInfo = GlInfo,
                MaterialParts = MaterialParts,
                AvailableGroupPartCount = AvailableGroupPartCount,
                HiddenInactivePartCount = HiddenInactivePartCount,
                TotalInactivePartCount = TotalInactivePartCount,
                IncludeInactiveParts = IncludeInactiveParts,
                FrameCount = FrameCount,
                StatusMessage = StatusMessage,
                SummaryText = SummaryText
            };
        }
    }

    internal sealed class PreparedCompositePreviewCache : Services.MeshPreview.PreparedCompositePreviewCache
    {
        public PreparedCompositePreviewCache(
            int maxEntries = MaxPreparedCompositePreviewEntries,
            long maxEstimatedBytes = MaxPreparedCompositePreviewBytes,
            Func<PreparedAnimationClipPreviewOutcomeData?, long>? sizeEstimator = null)
            : base(maxEntries, maxEstimatedBytes, sizeEstimator ?? EstimatePreparedAnimationOutcomeBytes)
        {
        }
    }

    private sealed class AvatarGlDataFactoryAdapter : IAvatarGlDataFactory
    {
        public static readonly AvatarGlDataFactoryAdapter Instance = new();

        public object? PrepareStaticAvatarGlData(
            Mesh mesh,
            global::OpenTK.Mathematics.Vector3[] bonePositions,
            int[] parentIndices,
            string[]? boneNames,
            float densityPercent,
            float boneScale,
            global::OpenTK.Mathematics.Vector3[]? precomputedSourceVertices = null,
            global::OpenTK.Mathematics.Vector3? precomputedMin = null,
            global::OpenTK.Mathematics.Vector3? precomputedMax = null,
            PreviewMeshGeometry? precomputedReferenceMesh = null) =>
            MeshPreviewControl.PrepareStaticAvatarGLData(
                mesh,
                bonePositions,
                parentIndices,
                boneNames,
                densityPercent,
                boneScale,
                precomputedSourceVertices,
                precomputedMin,
                precomputedMax,
                precomputedReferenceMesh);

        public object? PrepareAnimatedAvatarGlData(
            Mesh mesh,
            global::OpenTK.Mathematics.Vector3[][] frames,
            global::OpenTK.Mathematics.Matrix4[][] boneMatrices,
            int[] parentIndices,
            float fps,
            string[]? boneNames,
            float densityPercent,
            float boneScale,
            global::OpenTK.Mathematics.Vector3[]? precomputedSourceVertices = null,
            global::OpenTK.Mathematics.Vector3? precomputedMin = null,
            global::OpenTK.Mathematics.Vector3? precomputedMax = null,
            PreviewMeshGeometry? precomputedReferenceMesh = null,
            Scene3DBlendShapes? blendShapes = null) =>
            MeshPreviewControl.PrepareAnimatedAvatarGLData(
                mesh,
                frames,
                boneMatrices,
                parentIndices,
                fps,
                boneNames,
                densityPercent,
                boneScale,
                precomputedSourceVertices,
                precomputedMin,
                precomputedMax,
                precomputedReferenceMesh,
                blendShapes);

        public object? PrepareSkeletonOnlyAvatarGlData(
            global::OpenTK.Mathematics.Vector3[] bonePositions,
            int[] parentIndices,
            string[]? boneNames,
            float boneScale) =>
            MeshPreviewControl.PrepareSkeletonOnlyAvatarGLData(
                bonePositions,
                parentIndices,
                boneNames,
                boneScale);

        public object? PrepareCompositeStaticAvatarGlData(
            IReadOnlyList<AvatarPartSpec> partSpecs,
            global::OpenTK.Mathematics.Vector3[] bonePositions,
            global::OpenTK.Mathematics.Matrix4[]? restSkeletonWorldMatrices,
            int[] parentIndices,
            string[]? boneNames,
            float densityPercent,
            float boneScale) =>
            MeshPreviewControl.PrepareCompositeStaticAvatarGLData(
                ConvertPartSpecs(partSpecs),
                bonePositions,
                restSkeletonWorldMatrices,
                parentIndices,
                boneNames,
                densityPercent,
                boneScale);

        public object? PrepareCompositeAnimatedAvatarGlData(
            IReadOnlyList<AvatarPartSpec> partSpecs,
            global::OpenTK.Mathematics.Vector3[][] frames,
            global::OpenTK.Mathematics.Matrix4[][] skeletonWorldMatrices,
            int[] parentIndices,
            float fps,
            string[]? boneNames,
            float densityPercent,
            float boneScale) =>
            MeshPreviewControl.PrepareCompositeAnimatedAvatarGLData(
                ConvertPartSpecs(partSpecs),
                frames,
                skeletonWorldMatrices,
                parentIndices,
                fps,
                boneNames,
                densityPercent,
                boneScale);

        public PreparedAvatarGlInfo InspectGlData(object? glPayload, Mesh? primaryMeshFallback = null)
        {
            if (glPayload is not MeshPreviewControl.PreparedAvatarPreviewGLData gl)
            {
                return new PreparedAvatarGlInfo(
                    HasPayload: false,
                    IsAnimated: false,
                    IsComposite: false,
                    IsSkeletonOnly: false,
                    PartCount: 0,
                    CompositePartMeshes: Array.Empty<Mesh>(),
                    MaterialParts: Array.Empty<CompositePreviewMaterialPart>());
            }

            var compositeMeshes = gl.CompositeParts is { Count: > 0 }
                ? gl.CompositeParts.Select(static p => p.Mesh).ToArray()
                : Array.Empty<Mesh>();

            var materialParts = new List<CompositePreviewMaterialPart>();
            if (gl.CompositeParts is { Count: > 0 } parts)
            {
                for (var i = 0; i < parts.Count; i++)
                {
                    var part = parts[i];
                    materialParts.Add(new CompositePreviewMaterialPart
                    {
                        Mesh = part.Mesh,
                        RendererAssetId = part.RendererAssetId,
                        ExpectedSubMeshCount = Math.Max(1, part.SubMeshCount)
                    });
                }
            }
            else
            {
                var singleMesh = gl.Mesh ?? primaryMeshFallback;
                if (singleMesh != null)
                {
                    var expectedCount = gl.SubMeshIndexCounts is { Length: > 0 } counts
                        ? counts.Length
                        : Math.Max(1, singleMesh.m_SubMeshes?.Length ?? 0);
                    materialParts.Add(new CompositePreviewMaterialPart
                    {
                        Mesh = singleMesh,
                        RendererAssetId = null,
                        ExpectedSubMeshCount = expectedCount
                    });
                }
            }

            return new PreparedAvatarGlInfo(
                HasPayload: true,
                IsAnimated: gl.IsAnimated,
                IsComposite: gl.IsComposite,
                IsSkeletonOnly: gl.IsSkeletonOnly,
                PartCount: gl.PartCount,
                CompositePartMeshes: compositeMeshes,
                MaterialParts: materialParts);
        }

        public long EstimateGlPayloadBytes(
            object? glPayload,
            Mesh? fallbackMesh,
            IReadOnlyList<CompositePreviewMaterialPart>? materialParts)
        {
            if (glPayload is not MeshPreviewControl.PreparedAvatarPreviewGLData gl)
            {
                return 0L;
            }

            long bytes = 1024L;
            if (gl.AnimationFrames != null)
            {
                for (var i = 0; i < gl.AnimationFrames.Length; i++)
                {
                    bytes += (gl.AnimationFrames[i]?.LongLength ?? 0L) * 12L;
                }
            }

            if (gl.BoneMatrices != null)
            {
                for (var i = 0; i < gl.BoneMatrices.Length; i++)
                {
                    bytes += (gl.BoneMatrices[i]?.LongLength ?? 0L) * 64L;
                }
            }

            if (gl.AnimatedMeshVertices != null)
            {
                for (var i = 0; i < gl.AnimatedMeshVertices.Length; i++)
                {
                    bytes += (gl.AnimatedMeshVertices[i]?.LongLength ?? 0L) * 12L;
                }
            }

            if (gl.AnimatedMeshNormals != null)
            {
                for (var i = 0; i < gl.AnimatedMeshNormals.Length; i++)
                {
                    bytes += (gl.AnimatedMeshNormals[i]?.LongLength ?? 0L) * 12L;
                }
            }

            var firstAnimatedVerts = gl.AnimatedMeshVertices is { Length: > 0 } ? gl.AnimatedMeshVertices[0] : null;
            var firstAnimatedNormals = gl.AnimatedMeshNormals is { Length: > 0 } ? gl.AnimatedMeshNormals[0] : null;

            if (gl.SourceVertexData != null && !ReferenceEquals(gl.SourceVertexData, firstAnimatedVerts))
            {
                bytes += gl.SourceVertexData.LongLength * 12L;
            }

            if (gl.SourceNormals != null && !ReferenceEquals(gl.SourceNormals, firstAnimatedNormals))
            {
                bytes += gl.SourceNormals.LongLength * 12L;
            }

            if (gl.Normals != null
                && !ReferenceEquals(gl.Normals, gl.SourceNormals)
                && !ReferenceEquals(gl.Normals, firstAnimatedNormals))
            {
                bytes += gl.Normals.LongLength * 12L;
            }

            if (gl.CalculatedNormals != null)
            {
                bytes += gl.CalculatedNormals.LongLength * 12L;
            }

            if (gl.Uvs != null)
            {
                bytes += gl.Uvs.LongLength * 8L;
            }

            if (gl.Colors != null)
            {
                bytes += gl.Colors.LongLength * 16L;
            }

            if (gl.SkeletonVertices != null)
            {
                bytes += gl.SkeletonVertices.LongLength * 12L;
            }

            if (gl.StaticBonePositions != null)
            {
                bytes += gl.StaticBonePositions.LongLength * 12L;
            }

            if (gl.StaticSkeletonWorldMatrices != null)
            {
                bytes += gl.StaticSkeletonWorldMatrices.LongLength * 64L;
            }

            if (gl.SourceIndices != null)
            {
                bytes += gl.SourceIndices.Count * 4L;
            }

            if (gl.ReferenceMesh != null)
            {
                if (gl.ReferenceMesh.Vertices != null
                    && !ReferenceEquals(gl.ReferenceMesh.Vertices, gl.SourceVertexData)
                    && !ReferenceEquals(gl.ReferenceMesh.Vertices, firstAnimatedVerts))
                {
                    bytes += gl.ReferenceMesh.Vertices.LongLength * 12L;
                }

                bytes += (gl.ReferenceMesh.Indices?.LongLength ?? 0L) * 4L;
                bytes += (gl.ReferenceMesh.SourceVertexIndices?.LongLength ?? 0L) * 4L;
                bytes += (gl.ReferenceMesh.SubMeshIndexCounts?.LongLength ?? 0L) * 4L;
            }

            bytes += MeshPreviewGeometryHelpers.EstimateBlendShapesBytes(gl.BlendShapes, gl.Mesh ?? fallbackMesh);

            var seenMeshes = new HashSet<Mesh>(ReferenceEqualityComparer.Instance);
            if (gl.CompositeParts != null)
            {
                for (var i = 0; i < gl.CompositeParts.Count; i++)
                {
                    var part = gl.CompositeParts[i];
                    if (part == null)
                    {
                        continue;
                    }

                    bytes += (part.SourceVertices?.LongLength ?? 0L) * 12L;
                    bytes += (part.SourceNormals?.LongLength ?? 0L) * 12L;
                    bytes += (part.BoneToSkeletonNodeMap?.LongLength ?? 0L) * 4L;
                    if (part.ReferenceMesh != null)
                    {
                        if (part.ReferenceMesh.Vertices != null
                            && !ReferenceEquals(part.ReferenceMesh.Vertices, part.SourceVertices))
                        {
                            bytes += part.ReferenceMesh.Vertices.LongLength * 12L;
                        }

                        bytes += (part.ReferenceMesh.Indices?.LongLength ?? 0L) * 4L;
                        bytes += (part.ReferenceMesh.SourceVertexIndices?.LongLength ?? 0L) * 4L;
                        bytes += (part.ReferenceMesh.SubMeshIndexCounts?.LongLength ?? 0L) * 4L;
                    }

                    if (part.Mesh != null && seenMeshes.Add(part.Mesh))
                    {
                        bytes += MeshPreviewGeometryHelpers.EstimateMeshRetainedBytes(part.Mesh);
                    }

                    bytes += MeshPreviewGeometryHelpers.EstimateBlendShapesBytes(part.BlendShapes, part.Mesh);
                }
            }
            else if ((gl.Mesh ?? fallbackMesh) is { } singleMesh && seenMeshes.Add(singleMesh))
            {
                bytes += MeshPreviewGeometryHelpers.EstimateMeshRetainedBytes(singleMesh);
            }

            if (materialParts != null)
            {
                for (var i = 0; i < materialParts.Count; i++)
                {
                    var matPart = materialParts[i];
                    if (matPart == null)
                    {
                        continue;
                    }

                    bytes += 64L;
                    if (matPart.Mesh != null && seenMeshes.Add(matPart.Mesh))
                    {
                        bytes += MeshPreviewGeometryHelpers.EstimateMeshRetainedBytes(matPart.Mesh);
                    }
                }
            }

            return bytes;
        }

        private static List<MeshPreviewControl.AvatarPreviewPartSpec> ConvertPartSpecs(IReadOnlyList<AvatarPartSpec> partSpecs)
        {
            var result = new List<MeshPreviewControl.AvatarPreviewPartSpec>(partSpecs.Count);
            for (var i = 0; i < partSpecs.Count; i++)
            {
                var p = partSpecs[i];
                result.Add(new MeshPreviewControl.AvatarPreviewPartSpec
                {
                    Mesh = p.Mesh,
                    MeshAssetId = p.MeshAssetId,
                    RendererAssetId = p.RendererAssetId,
                    RendererType = p.RendererType,
                    GameObjectName = p.GameObjectName,
                    IsSkinned = p.IsSkinned,
                    BoneToSkeletonNodeMap = p.BoneToSkeletonNodeMap,
                    RigidAttachNodeIndex = p.RigidAttachNodeIndex,
                    RigidLocalOffset = p.RigidLocalOffset,
                    BlendShapes = p.BlendShapes
                });
            }

            return result;
        }
    }

    bool IMeshPreviewHost.IsClosingOrClosed => IsWindowClosingOrClosed;
    bool IMeshPreviewHost.IsRightTabPreviewSelected => RightTabControl?.SelectedIndex == 0;
    bool IMeshPreviewHost.IsViewportAvailable => GLPreviewControl != null;
    bool IMeshPreviewHost.IsScene3DMode => GLPreviewControl?.IsScene3DMode == true;
    bool IMeshPreviewHost.DisplayInfoEnabled => ViewModel.Options.DisplayInfo;

    AssetsManager IMeshPreviewHost.AssetsManager => assetsManager;
    SQLiteProjectIndexCache IMeshPreviewHost.SqliteCache => _sqliteCache;
    ProjectScanResult? IMeshPreviewHost.CurrentScanResult => currentScanResult;
    AppSettings IMeshPreviewHost.AppSettings => appSettings;
    PreviewSessionViewModel IMeshPreviewHost.PreviewSession => PreviewSession;
    MeshPreviewViewModel IMeshPreviewHost.MeshPreview => MeshPreview;
    IReadOnlyList<PreviewCandidateItem> IMeshPreviewHost.PreviewCandidateItems => previewCandidateItems;
    PreviewCandidateItem? IMeshPreviewHost.SelectedPreviewCandidate => SelectedPreviewCandidate;
    AssetItem? IMeshPreviewHost.SelectedAssetItem => AssetListDataGrid?.SelectedItem as AssetItem;
    object? IMeshPreviewHost.SelectedAssetListItem => AssetListDataGrid?.SelectedItem;
    object IMeshPreviewHost.PreloaderLock => preloaderLock;
    object IMeshPreviewHost.PreviewCacheLock => previewCacheLock ?? RelationCaches.SyncRoot;
    ConcurrentDictionary<string, string> IMeshPreviewHost.LazySourcePathBySerializedFile => lazySourcePathBySerializedFile;
    long IMeshPreviewHost.TexturePreviewIdCounter => texturePreviewIdCounter;
    int IMeshPreviewHost.MaxCachedPreviewTextureDimension => 512;
    int IMeshPreviewHost.TexturePreviewThumbnailAlgorithmVersion => AssetStudio.Models.ThumbnailDecoderVersions.TexturePreviewThumbnailAlgorithmVersion;
    int IMeshPreviewHost.UserPreviewPriorityMilliseconds => 1800;

    Mesh? IMeshPreviewHost.CurrentPreviewMesh
    {
        get => currentPreviewMesh;
        set => currentPreviewMesh = value;
    }

    Avatar? IMeshPreviewHost.CurrentPreviewAvatar
    {
        get => currentPreviewAvatar;
        set => currentPreviewAvatar = value;
    }

    AnimationClip? IMeshPreviewHost.CurrentPreviewAnimationClip
    {
        get => currentPreviewAnimationClip;
        set => currentPreviewAnimationClip = value;
    }

    IReadOnlyList<Scene3DResolvedSurface>? IMeshPreviewHost.LastPreviewMeshUnifiedSurfaces
    {
        get => _lastPreviewMeshUnifiedSurfaces;
        set => _lastPreviewMeshUnifiedSurfaces = value;
    }

    WeakPreviewNullableListCache<Mesh, Material>? IMeshPreviewHost.MeshToMaterialsCache
    {
        get => meshToMaterialsCache;
        set => meshToMaterialsCache = value;
    }

    WeakPreviewValueCache<Mesh, List<string>>? IMeshPreviewHost.MeshAssociatedRenderersCache
    {
        get => meshAssociatedRenderersCache;
        set => meshAssociatedRenderersCache = value;
    }

    WeakPreviewValueCache<Mesh, HashSet<string>>? IMeshPreviewHost.MeshSourceTypesCache
    {
        get => meshSourceTypesCache;
        set => meshSourceTypesCache = value;
    }

    WeakPreviewObjectCache<Material, Texture2D>? IMeshPreviewHost.MaterialMainTextureCache
    {
        get => materialMainTextureCache;
        set => materialMainTextureCache = value;
    }

    WeakPreviewObjectCache<Material, Material>? IMeshPreviewHost.MaterialPreviewMaterialCache
    {
        get => materialPreviewMaterialCache;
        set => materialPreviewMaterialCache = value;
    }

    WeakPreviewTextureSlotsCache? IMeshPreviewHost.MaterialTextureSlotsCache
    {
        get => materialTextureSlotsCache;
        set => materialTextureSlotsCache = value;
    }

    WeakPreviewValueCache<AssetStudio.Object, AssetItem>? IMeshPreviewHost.ObjectToAssetItemCache
    {
        get => objectToAssetItemCache;
        set => objectToAssetItemCache = value;
    }

    WeakPreviewObjectCache<AnimationClip, Avatar>? IMeshPreviewHost.AnimationClipAvatarCache
    {
        get => animationClipAvatarCache;
        set => animationClipAvatarCache = value;
    }

    WeakPreviewObjectCache<Avatar, Mesh>? IMeshPreviewHost.AvatarMeshCache
    {
        get => avatarMeshCache;
        set => avatarMeshCache = value;
    }

    WeakPreviewObjectListCache<Avatar, Mesh>? IMeshPreviewHost.AvatarMeshesCache
    {
        get => avatarMeshesCache;
        set => avatarMeshesCache = value;
    }

    WeakPreviewObjectCache<Mesh, Avatar>? IMeshPreviewHost.MeshAvatarCache
    {
        get => meshAvatarCache;
        set => meshAvatarCache = value;
    }

    WeakPreviewObjectListCache<Mesh, SkinnedMeshRenderer>? IMeshPreviewHost.MeshSkinnedRenderersCache
    {
        get => meshSkinnedRenderersCache;
        set => meshSkinnedRenderersCache = value;
    }

    WeakPreviewValueCache<AnimationClip, HashSet<uint>>? IMeshPreviewHost.AnimationClipTransformBindingsCache
    {
        get => animationClipTransformBindingsCache;
        set => animationClipTransformBindingsCache = value;
    }

    IAvatarGlDataFactory IMeshPreviewHost.AvatarGlFactory => AvatarGlDataFactoryAdapter.Instance;

    List<AssetItem> IMeshPreviewHost.GetExportableAssetsSnapshot() => exportableAssets;

    void IMeshPreviewHost.PostToUi(Action action, MeshPreviewUiDispatchPriority priority)
    {
        var dispatcherPriority = priority == MeshPreviewUiDispatchPriority.Render
            ? DispatcherPriority.Render
            : DispatcherPriority.Normal;
        Dispatcher.UIThread.Post(action, dispatcherPriority);
    }

    void IMeshPreviewHost.LogError(string message) => logger.Log(LoggerEvent.Error, message);
    void IMeshPreviewHost.LogWarning(string message) => Logger.Warning(message);
    void IMeshPreviewHost.StatusStripUpdate(string text) => StatusStripUpdate(text);
    void IMeshPreviewHost.SetPreviewInfoOverlay(string? text) => SetPreviewInfoOverlay(text);

    void IMeshPreviewHost.SetPreviewLabelVisible(bool visible)
    {
        if (PreviewLabel != null)
        {
            PreviewLabel.IsVisible = visible;
        }
    }

    void IMeshPreviewHost.ShowTextPreviewFallback(string text)
    {
        if (TextPreviewBox != null)
        {
            SetTextWithTruncation(TextPreviewBox, text);
            TextPreviewBox.IsVisible = true;
        }
    }

    void IMeshPreviewHost.HideTextPreviewFallback()
    {
        if (TextPreviewBox != null)
        {
            TextPreviewBox.IsVisible = false;
        }
    }

    void IMeshPreviewHost.UpdatePreviewCacheBadge(bool fromCache, string? sourceKind, bool materialsLoading) =>
        UpdatePreviewCacheBadge(fromCache, sourceKind, materialsLoading);

    void IMeshPreviewHost.ClearPreviewCacheBadge() => ClearPreviewCacheBadge();
    void IMeshPreviewHost.QueuePreviewAsset(AssetItem assetItem, bool immediate) => QueuePreviewAsset(assetItem, immediate);

    CancellationToken IMeshPreviewHost.BeginAsyncPreviewRequest(out long requestId, out long previewVersion) =>
        BeginAsyncPreviewRequest(out requestId, out previewVersion);

    bool IMeshPreviewHost.IsPreviewRequestCurrent(long requestId, long previewVersion, CancellationToken token) =>
        IsPreviewRequestCurrent(requestId, previewVersion, token);

    bool IMeshPreviewHost.IsAsyncPreviewRequestCurrent(long requestId) => _previewRequestCoordinator.IsCurrent(requestId);
    void IMeshPreviewHost.IncrementForegroundLazyLoad() => Interlocked.Increment(ref foregroundLazyLoadCount);
    void IMeshPreviewHost.DecrementForegroundLazyLoad() => Interlocked.Decrement(ref foregroundLazyLoadCount);
    void IMeshPreviewHost.PrioritizeUserInteraction(int milliseconds) => PrioritizeUserInteraction(milliseconds);

    float IMeshPreviewHost.GetPreviewMeshDensityPercent() =>
        GLPreviewControl?.PreviewMeshDensityPercent ?? (float)Math.Clamp(appSettings.AvatarPreviewMeshDensityPercent, 1.0, 100.0);

    float IMeshPreviewHost.GetAvatarBoneScale() =>
        GLPreviewControl?.BoneScale ?? (float)Math.Clamp(appSettings.AvatarPreviewBoneScale, 0.1, 5.0);

    async Task IMeshPreviewHost.RenderNativeMeshPresentationAsync()
    {
        try
        {
            if (IsWindowClosingOrClosed
                || GLPreviewControl == null
                || GLPreviewControl.IsScene3DMode
                || RightTabControl?.SelectedIndex != 0)
            {
                return;
            }

            await GLPreviewControl.RenderNativeMeshAsync().ConfigureAwait(true);
            if (!IsWindowClosingOrClosed
                && !GLPreviewControl.IsScene3DMode
                && GLPreviewControl.NativeMeshPresentationActive
                && SceneGpuPreviewHost != null
                && RightTabControl?.SelectedIndex == 0)
            {
                SceneGpuPreviewHost.IsVisible = true;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Native mesh preview failed: {ex.Message}");
            GLPreviewControl?.ClearNativeMeshPresentation();
            if (SceneGpuPreviewHost != null && GLPreviewControl?.NativeScenePresentationActive != true)
            {
                SceneGpuPreviewHost.IsVisible = false;
            }
        }
    }

    void IMeshPreviewHost.LoadUnifiedAssetScene(Scene3DPreviewSnapshot snapshot, bool preserveCamera) =>
        GLPreviewControl?.LoadUnifiedAssetScene(snapshot, preserveCamera: preserveCamera);

    void IMeshPreviewHost.SetViewportVisible(bool visible)
    {
        if (GLPreviewControl != null)
        {
            GLPreviewControl.IsVisible = visible;
        }
    }

    void IMeshPreviewHost.FocusViewport() => GLPreviewControl?.Focus();

    void IMeshPreviewHost.StopViewportAnimationAndClearBuffers()
    {
        if (GLPreviewControl != null)
        {
            GLPreviewControl.StopAnimation();
            GLPreviewControl.ClearAvatarCompositeAndMediaBuffers();
        }
    }

    void IMeshPreviewHost.ApplyPreparedAvatarPreview(object glPayload)
    {
        if (GLPreviewControl != null && glPayload is MeshPreviewControl.PreparedAvatarPreviewGLData typed)
        {
            GLPreviewControl.ApplyPreparedAvatarPreview(typed);
        }
    }

    void IMeshPreviewHost.ApplyMeshTextures(
        Mesh? expectedPrimaryMesh,
        List<byte[]?> uniqueTextures,
        List<int> uniqueWidths,
        List<int> uniqueHeights,
        int[] subMeshToTextureIndex) =>
        GLPreviewControl?.ApplyMeshTextures(expectedPrimaryMesh, uniqueTextures, uniqueWidths, uniqueHeights, subMeshToTextureIndex);

    void IMeshPreviewHost.ApplySkinnedMeshPbrMetadata(
        Mesh? expectedPrimaryMesh,
        IReadOnlyList<Scene3DResolvedSurface> surfaces,
        List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>? secondaryMaps) =>
        GLPreviewControl?.ApplySkinnedMeshPbrMetadata(expectedPrimaryMesh, surfaces, secondaryMaps);

    void IMeshPreviewHost.ApplySkinnedMeshExtendedMaps(
        Mesh? expectedMesh,
        IReadOnlyList<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)>? extendedMaps) =>
        GLPreviewControl?.ApplySkinnedMeshExtendedMaps(expectedMesh, extendedMaps);

    void IMeshPreviewHost.AttachInteractiveBlendShapes(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<UnifiedMeshPartInput> parts,
        bool preserveMatchingWeights) =>
        AttachInteractiveBlendShapes(snapshot, parts, preserveMatchingWeights);

    float[]? IMeshPreviewHost.TryFindInMemoryBlendShapeWeights(Mesh mesh) => TryFindInMemoryBlendShapeWeights(mesh);
    void IMeshPreviewHost.ShowPreviewGeometryControls(bool showBoneControls) => ShowPreviewGeometryControls(showBoneControls);
    void IMeshPreviewHost.HidePreviewGeometryControls() => HidePreviewGeometryControls();
    void IMeshPreviewHost.ClearPreviewCandidateControls() => ClearPreviewCandidateControls();

    void IMeshPreviewHost.BuildPreviewCandidateControls(
        IReadOnlyList<PreviewCandidateItem> candidates,
        PreviewCandidateItem? selectedCandidate,
        string label) =>
        BuildPreviewCandidateControls(candidates, selectedCandidate, label);

    void IMeshPreviewHost.QueuePreviewCandidateSelection(PreviewCandidateItem candidate) =>
        QueuePreviewCandidateSelection(candidate);

    void IMeshPreviewHost.ClearMeshMaterialControls() => ClearMeshMaterialControls();

    void IMeshPreviewHost.BuildMeshMaterialControlsFromSlotSpecs(
        IReadOnlyList<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)> slots) =>
        BuildMeshMaterialControlsFromSlotSpecs(slots);

    void IMeshPreviewHost.BuildMeshMaterialControlsFromUnifiedSurfaces(
        IReadOnlyList<Scene3DResolvedSurface> surfaces) =>
        BuildMeshMaterialControlsFromUnifiedSurfaces(surfaces);

    void IMeshPreviewHost.ShowAnimationPlayback(int totalFrames) => ShowAnimationPlayback(totalFrames);
    void IMeshPreviewHost.HideAnimationPlayback() => HideAnimationPlayback();
    void IMeshPreviewHost.Stop2DAnimation() => Stop2DAnimation();

    void IMeshPreviewHost.Preview2DAnimationClipAsync(AnimationClip clip, long requestId, long previewId, CancellationToken cancellationToken) =>
        Preview2DAnimationClipAsync(clip, requestId, previewId, cancellationToken);

    string IMeshPreviewHost.GetCurrentCacheFolderPath() => GetCurrentCacheFolderPath();
    bool IMeshPreviewHost.CanUseLazySemanticRelationCache(string folderPath) => CanUseLazySemanticRelationCache(folderPath);
    bool IMeshPreviewHost.TrySaveSemanticRelations(SemanticAssetRelations relations) => TrySaveSemanticRelations(relations);
    AssetStudio.Object? IMeshPreviewHost.ResolveSemanticRelationHandleForPreview(AssetHandle handle) => ResolveSemanticRelationHandleForPreview(handle);
    string? IMeshPreviewHost.ResolveLazyHandleSourcePath(AssetHandle handle) => ResolveLazyHandleSourcePath(handle);
    string? IMeshPreviewHost.FindSourceFileByNameInProjectRoot(string? fileName) => FindSourceFileByNameInProjectRoot(fileName);
    void IMeshPreviewHost.RemovePendingFileFromProgressiveQueue(string diskPath) => RemovePendingFileFromProgressiveQueue(diskPath);
    void IMeshPreviewHost.UpdateLazyAssetItemHandle(AssetItem assetItem, AssetHandle handle) => UpdateLazyAssetItemHandle(assetItem, handle);

    Scene3DResolvedSurface IMeshPreviewHost.BuildUnifiedPbrSurfaceFromResolvedSlot(
        ResolvedMeshSubMeshMaterial slot,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint) =>
        BuildUnifiedPbrSurfaceFromResolvedSlot(slot, cacheFolder, cacheSignature, meshOrObjectNameHint);

    Scene3DResolvedSurface IMeshPreviewHost.ResolveUnifiedPbrSurfaceForMaterial(
        Material rootMat,
        string? cacheFolder,
        string? cacheSignature,
        string? meshOrObjectNameHint) =>
        ResolveUnifiedPbrSurfaceForMaterial(rootMat, cacheFolder, cacheSignature, meshOrObjectNameHint);

    int IMeshPreviewHost.StreamSnapshotTexturesToGpu(Scene3DPreviewSnapshot snapshot, Func<bool> shouldCancel) =>
        StreamSnapshotTexturesToGpu(snapshot, shouldCancel);

    private void SetActivePreviewDependencyFiles(params AssetStudio.Object?[] assets) =>
        MeshPreviewCore.SetActivePreviewDependencyFiles(assets);

    private void TriggerAutoRefreshActivePreviewIfNeeded() =>
        MeshPreviewCore.TriggerAutoRefreshActivePreviewIfNeeded();

    private void OnMeshPreviewGeometryLoaded(bool fromCache) =>
        MeshPreviewCore.OnMeshPreviewGeometryLoaded(fromCache);

    internal static bool TryGetEmptyMeshPreviewDiagnostic(Mesh mesh, out bool isMissingStreamError, out string message) =>
        MeshPreviewCoordinator.TryGetEmptyMeshPreviewDiagnostic(mesh, out isMissingStreamError, out message);

    private void PreviewMesh(
        AssetItem assetItem,
        Mesh m_Mesh,
        bool rebuildCandidateControls = true,
        PreviewCandidateItem? selectedCandidate = null,
        bool? preferModelGroup = null) =>
        MeshPreviewCore.PreviewMesh(assetItem, m_Mesh, rebuildCandidateControls, selectedCandidate, preferModelGroup);

    private static string GetPreviewObjectKey(AssetStudio.Object? asset) =>
        MeshPreviewGeometryHelpers.GetPreviewObjectKey(asset);

    private static bool AreSamePreviewObject(AssetStudio.Object? left, AssetStudio.Object? right) =>
        MeshPreviewGeometryHelpers.AreSamePreviewObject(left, right);

    private AssetStudio.Object? ResolvePreviewCandidateAsset(string? assetId) =>
        MeshPreviewCore.ResolvePreviewCandidateAsset(assetId);

    private Mesh? ResolveMeshPreviewCandidate(string? meshId) =>
        MeshPreviewCore.ResolveMeshPreviewCandidate(meshId);

    private Avatar? ResolveAvatarPreviewCandidate(string? avatarId) =>
        MeshPreviewCore.ResolveAvatarPreviewCandidate(avatarId);

    private string GetPreviewHandleName(string assetId, string fallbackName) =>
        MeshPreviewCore.GetPreviewHandleName(assetId, fallbackName);

    internal static long EstimatePreparedAnimationOutcomeBytes(PreparedAnimationClipPreviewOutcomeData? outcome) =>
        MeshPreviewAnimationCoordinator.EstimatePreparedAnimationOutcomeBytes(
            outcome,
            AvatarGlDataFactoryAdapter.Instance.EstimateGlPayloadBytes);

    private bool TryGetCachedAnimationTargetPreview(
        AnimationClip clip,
        PreviewCandidateItem candidate,
        out PreparedAnimationClipPreviewOutcomeData? outcome) =>
        MeshPreviewCore.Animation.TryGetCachedAnimationTargetPreview(clip, candidate, out outcome);

    private void ClearPreparedCompositePreviewCache() =>
        MeshPreviewCore.Animation.ClearPreparedCompositePreviewCache();

    private void PreviewAnimationClip(
        AnimationClip clip,
        Avatar? preferredAvatar = null,
        Mesh? preferredMesh = null,
        string? preferredAvatarId = null,
        string? preferredMeshId = null,
        bool rebuildCandidateControls = true,
        PreviewCandidateItem? selectedCandidate = null) =>
        MeshPreviewCore.Animation.PreviewAnimationClip(
            clip,
            preferredAvatar,
            preferredMesh,
            preferredAvatarId,
            preferredMeshId,
            rebuildCandidateControls,
            selectedCandidate);

    private void ApplyPreparedAnimationClipPreviewOnUI(
        AnimationClip clip,
        PreparedAnimationClipPreviewOutcomeData outcome,
        bool rebuildCandidateControls) =>
        MeshPreviewCore.Animation.ApplyPreparedAnimationClipPreviewOnUI(clip, outcome, rebuildCandidateControls);

    internal static string BuildAnimationClipCurveSummaryText(AnimationClip clip, string? statusNote = null) =>
        MeshPreviewAnimationCoordinator.BuildAnimationClipCurveSummaryText(clip, statusNote);

    private List<PreviewCandidateItem> BuildAnimationClipPreviewCandidates(
        AnimationClip clip,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId = null,
        string? preferredMeshId = null,
        Avatar? currentAvatarSnapshot = null,
        Mesh? currentMeshSnapshot = null,
        CancellationToken cancellationToken = default) =>
        MeshPreviewCore.Animation.BuildAnimationClipPreviewCandidates(
            clip,
            preferredAvatar,
            preferredMesh,
            preferredAvatarId,
            preferredMeshId,
            currentAvatarSnapshot,
            currentMeshSnapshot,
            cancellationToken);

    internal static PreviewCandidateItem? SelectBestAnimationClipCandidate(
        AnimationClip clip,
        IReadOnlyList<PreviewCandidateItem> candidates,
        Avatar? preferredAvatar,
        Mesh? preferredMesh,
        string? preferredAvatarId,
        string? preferredMeshId,
        Func<AnimationClip, Avatar, bool>? isCompatibleWithAvatar = null,
        Func<AnimationClip, Mesh, bool>? isCompatibleWithMesh = null) =>
        MeshPreviewAnimationCoordinator.SelectBestAnimationClipCandidate(
            clip,
            candidates,
            preferredAvatar,
            preferredMesh,
            preferredAvatarId,
            preferredMeshId,
            isCompatibleWithAvatar,
            isCompatibleWithMesh);

    private PreviewCandidateItem? ResolveAnimationClipPreviewCandidate(PreviewCandidateItem? candidate, bool cacheRelation = true) =>
        MeshPreviewCore.Animation.ResolveAnimationClipPreviewCandidate(candidate, cacheRelation);

    private List<Avatar> FindCandidateAvatarsForAnimationClip(AnimationClip clip) =>
        MeshPreviewCore.Animation.FindCandidateAvatarsForAnimationClip(clip);

    private List<Mesh> TryLoadMeshesForAnimationClipFromSemanticCache(AnimationClip clip) =>
        MeshPreviewCore.Animation.TryLoadMeshesForAnimationClipFromSemanticCache(clip);

    internal static bool IsHumanoidMuscleClip(AnimationClip? clip) =>
        MeshPreviewAnimationCoordinator.IsHumanoidMuscleClip(clip);

    internal bool IsAnimationClipCompatibleWithMesh(AnimationClip clip, Mesh? mesh) =>
        MeshPreviewCore.Animation.IsAnimationClipCompatibleWithMesh(clip, mesh);

    private bool IsAnimationClipCompatibleWithAvatar(AnimationClip clip, Avatar avatar) =>
        MeshPreviewCore.Animation.IsAnimationClipCompatibleWithAvatar(clip, avatar);

    private void PreviewAvatar(
        Avatar avatar,
        Mesh? preferredMesh = null,
        string? preferredMeshId = null,
        PreviewCandidateItem? selectedCandidateOverride = null,
        bool rebuildCandidateControls = true,
        IReadOnlyList<PreviewCandidateItem>? preparedCandidates = null) =>
        MeshPreviewCore.RigAndAvatar.PreviewAvatar(
            avatar,
            preferredMesh,
            preferredMeshId,
            selectedCandidateOverride,
            rebuildCandidateControls,
            preparedCandidates);

    private SkinnedMeshRenderer? FindSkinnedRendererForAvatarMesh(Avatar? avatar, Mesh mesh) =>
        MeshPreviewCore.RigAndAvatar.FindSkinnedRendererForAvatarMesh(avatar, mesh);

    private Avatar? FindBestAvatarForMesh(Mesh mesh) =>
        MeshPreviewCore.RigAndAvatar.FindBestAvatarForMesh(mesh);

    private static WeakPreviewObjectListCache<Avatar, Mesh> BuildAvatarMeshListCache(Dictionary<Avatar, Mesh?>? singleMeshCache) =>
        MeshPreviewRigAndAvatarService.BuildAvatarMeshListCache(singleMeshCache);

    private List<Mesh> FindMeshesForAvatar(Avatar avatar) =>
        MeshPreviewCore.RigAndAvatar.FindMeshesForAvatar(avatar);

    private void EnsureMaterialPreviewDependenciesLoaded(Material material, CancellationToken cancellationToken = default) =>
        MeshPreviewCore.Dependencies.EnsureMaterialPreviewDependenciesLoaded(material, cancellationToken);

    private void EnsureSpritePreviewDependenciesLoaded(Sprite sprite, CancellationToken cancellationToken = default) =>
        MeshPreviewCore.Dependencies.EnsureSpritePreviewDependenciesLoaded(sprite, cancellationToken);

    private void EnsureAnimationClip2DPreviewDependenciesLoaded(AnimationClip clip, CancellationToken cancellationToken = default) =>
        MeshPreviewCore.Dependencies.EnsureAnimationClip2DPreviewDependenciesLoaded(clip, cancellationToken);

    private void EnsureIndexedExternalSourcesLoaded(SerializedFile sourceFile, CancellationToken cancellationToken = default) =>
        MeshPreviewCore.Dependencies.EnsureIndexedExternalSourcesLoaded(sourceFile, cancellationToken);

    private List<SerializedFile> GetLoadedFilesSnapshot() =>
        MeshPreviewCore.Dependencies.GetLoadedFilesSnapshot();

    private void MaterializeReferenceObjects(
        SerializedFile sourceFile,
        HashSet<ClassIDType> referenceTypes,
        LazyConnectionBuildDiagnostics? diagnostics = null,
        CancellationToken cancellationToken = default) =>
        MeshPreviewCore.Dependencies.MaterializeReferenceObjects(sourceFile, referenceTypes, diagnostics, cancellationToken);

    private void EnqueueLazySemanticRelationsBackfill(SemanticAssetRelations? relations) =>
        MeshPreviewCore.Dependencies.EnqueueLazySemanticRelationsBackfill(relations);

    private static bool IsSameLazySource(string? left, string? right) =>
        MeshPreviewDependencyService.IsSameLazySource(left, right);

    internal static bool IsTransparentOrDecalName(string? name) =>
        MeshPreviewMaterialResolver.IsTransparentOrDecalName(name);

    internal static bool IsDecalMeshOrObjectName(string? name) =>
        MeshPreviewMaterialResolver.IsDecalMeshOrObjectName(name);

    internal static bool ShouldPreserveMaterialTextureAlpha(Material? material, string? shaderName = null) =>
        MeshPreviewMaterialResolver.ShouldPreserveMaterialTextureAlpha(material, shaderName);

    internal static bool ShouldPreserveResolvedSlotTextureAlpha(
        ResolvedMeshSubMeshMaterial? slot,
        string? meshName = null,
        string? gameObjectName = null,
        string? shaderName = null,
        Material? loadedMaterial = null) =>
        MeshPreviewMaterialResolver.ShouldPreserveResolvedSlotTextureAlpha(slot, meshName, gameObjectName, shaderName, loadedMaterial);

    private bool ShouldPreserveResolvedSlotTextureAlphaForPreview(
        ResolvedMeshSubMeshMaterial? slot,
        string? meshName = null,
        string? gameObjectName = null) =>
        MeshPreviewCore.Materials.ShouldPreserveResolvedSlotTextureAlphaForPreview(slot, meshName, gameObjectName);

    internal static void BuildSubMeshTextureDeduplicationPlan(
        int slotCount,
        IReadOnlyList<string?> subMeshTextureKeys,
        out List<string> uniqueKeys,
        out int[] subMeshToUniqueIndex) =>
        MeshPreviewMaterialResolver.BuildSubMeshTextureDeduplicationPlan(slotCount, subMeshTextureKeys, out uniqueKeys, out subMeshToUniqueIndex);

    private List<ResolvedMeshSubMeshMaterial> TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererAssetId = null) =>
        MeshPreviewCore.Materials.TryLoadResolvedMeshMaterialsForPreview(mesh, rendererAssetId);

    private TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(
        string textureAssetId,
        int maxDimension,
        bool forceNormalMapUnpack) =>
        MeshPreviewCore.Materials.TryLoadCachedTexturePreviewThumbnailByAssetId(textureAssetId, maxDimension, forceNormalMapUnpack);

    private TexturePreviewImageResult? LoadTexturePreviewThumbnail(
        Texture2D texture,
        int maxDimension,
        bool forceNormalMapUnpack) =>
        MeshPreviewCore.Materials.LoadTexturePreviewThumbnail(texture, maxDimension, forceNormalMapUnpack);

    internal static byte[]? ConvertScene3DPreviewImageToRgbaBytes(
        TexturePreviewImageResult? previewImage,
        out int width,
        out int height,
        bool preserveAlpha = false,
        bool preserveRawAlpha = true) =>
        MeshPreviewMaterialResolver.ConvertScene3DPreviewImageToRgbaBytes(previewImage, out width, out height, preserveAlpha, preserveRawAlpha);

    internal static byte[]? ConvertScene3DPreviewBitmapToRgbaBytes(
        SkiaSharp.SKBitmap? image,
        out int width,
        out int height,
        bool preserveAlpha = false,
        bool preserveRawAlpha = true) =>
        MeshPreviewMaterialResolver.ConvertScene3DPreviewBitmapToRgbaBytes(image, out width, out height, preserveAlpha, preserveRawAlpha);

    internal static byte[]? ConvertPreviewImageToRgbaBytes(
        TexturePreviewImageResult? previewImage,
        out int width,
        out int height,
        bool preserveAlpha = false,
        bool preserveRawAlpha = false) =>
        MeshPreviewMaterialResolver.ConvertPreviewImageToRgbaBytes(previewImage, out width, out height, preserveAlpha, preserveRawAlpha);

    internal static byte[]? ConvertPreviewBitmapToRgbaBytes(
        SkiaSharp.SKBitmap? image,
        out int width,
        out int height,
        bool preserveAlpha = false,
        bool preserveRawAlpha = false) =>
        MeshPreviewMaterialResolver.ConvertPreviewBitmapToRgbaBytes(image, out width, out height, preserveAlpha, preserveRawAlpha);

    internal static void ConvertBgraToPreviewRgbaInPlace(
        byte[] rgba,
        bool preserveAlpha,
        bool unpremultiplyAlpha = false,
        bool preserveRawAlpha = false) =>
        MeshPreviewMaterialResolver.ConvertBgraToPreviewRgbaInPlace(rgba, preserveAlpha, unpremultiplyAlpha, preserveRawAlpha);

    internal static void CompositeEyeIrisOverScleraInPlace(
        byte[] irisRgba,
        int irisWidth,
        int irisHeight,
        byte[]? scleraBgra = null,
        int scleraWidth = 0,
        int scleraHeight = 0) =>
        MeshPreviewMaterialResolver.CompositeEyeIrisOverScleraInPlace(irisRgba, irisWidth, irisHeight, scleraBgra, scleraWidth, scleraHeight);

    internal static void CompositeBgraOverlayOntoRgbaInPlace(
        byte[] dstRgba,
        int dstWidth,
        int dstHeight,
        byte[] overlayBgra,
        int ovWidth,
        int ovHeight,
        bool overlayIsPremul = false) =>
        MeshPreviewMaterialResolver.CompositeBgraOverlayOntoRgbaInPlace(dstRgba, dstWidth, dstHeight, overlayBgra, ovWidth, ovHeight, overlayIsPremul);

    private Material? ResolveMaterialForPreview(Material material) =>
        MeshPreviewCore.Materials.ResolveMaterialForPreview(material);

    private List<Material?> FindMaterialsForMesh(Mesh mesh) =>
        MeshPreviewCore.Materials.FindMaterialsForMesh(mesh);

    private AssetHandle? ResolveMaterialHandleByAssetIdForPreview(string? materialAssetId) =>
        MeshPreviewCore.Materials.ResolveMaterialHandleByAssetIdForPreview(materialAssetId);

    private Texture2D? FindTextureForMaterial(Material material) =>
        MeshPreviewCore.Materials.FindTextureForMaterial(material);

    private Texture2D? GetMaterialTextureSlot(Material material, string slotName) =>
        MeshPreviewCore.Materials.GetMaterialTextureSlot(material, slotName);

    private Texture2D? TryLoadTextureForMaterialFromSemanticCache(Material material, string? slotName = null) =>
        MeshPreviewCore.Materials.TryLoadTextureForMaterialFromSemanticCache(material, slotName);

    private string GetMaterialParentAssetIdForSemanticCache(Material material) =>
        MeshPreviewCore.Materials.GetMaterialParentAssetIdForSemanticCache(material);

    private Texture2D? ResolveTexturePPtrForPreview(Material material, PPtr<Texture> textureRef) =>
        MeshPreviewCore.Materials.ResolveTexturePPtrForPreview(material, textureRef);

    private AssetHandle? FindTextureHandleForPPtr(Material material, PPtr<Texture> textureRef) =>
        MeshPreviewCore.Materials.FindTextureHandleForPPtr(material, textureRef);

    private AssetHandle? FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> materialRef) =>
        MeshPreviewCore.Materials.FindMaterialHandleForPPtr(owner, materialRef);

    private static void AddCandidateFileName(HashSet<string> candidates, string? fileNameOrPath) =>
        MeshPreviewMaterialResolver.AddCandidateFileName(candidates, fileNameOrPath);

    internal static List<ModelGroupMeshInfo> FilterActivePreviewModelGroupParts(
        IReadOnlyList<ModelGroupMeshInfo> infos,
        string? selectedMeshId = null) =>
        MeshPreviewModelGroupService.FilterActivePreviewModelGroupParts(infos, selectedMeshId);

    private void EnsureLocalHierarchyObjectsLoadedForFile(SerializedFile? sourceFile, CancellationToken cancellationToken = default) =>
        MeshPreviewCore.ModelGroup.EnsureLocalHierarchyObjectsLoadedForFile(sourceFile, cancellationToken);

    internal static PreviewCandidateItem? SelectBestMeshPreviewCandidate(
        Mesh mesh,
        IReadOnlyList<PreviewCandidateItem> candidates,
        PreviewCandidateItem? selectedCandidate,
        bool preferModelGroup) =>
        MeshPreviewModelGroupService.SelectBestMeshPreviewCandidate(mesh, candidates, selectedCandidate, preferModelGroup);

    private List<ModelGroupCandidateInfo> LoadModelGroupCandidatesForMeshAssetIdForPreview(string meshId) =>
        MeshPreviewCore.ModelGroup.LoadModelGroupCandidatesForMeshAssetIdForPreview(meshId);

    private Dictionary<string, List<ModelGroupInfo>> LoadModelGroupsByAvatarIdsForPreview(IReadOnlyList<string> avatarIds) =>
        MeshPreviewCore.ModelGroup.LoadModelGroupsByAvatarIdsForPreview(avatarIds);

    private List<ModelGroupMeshInfo> LoadModelGroupMeshesForPreview(string groupId) =>
        MeshPreviewCore.ModelGroup.LoadModelGroupMeshesForPreview(groupId);

    private ModelGroupInfo? LoadModelGroupByIdForPreview(string groupId) =>
        MeshPreviewCore.ModelGroup.LoadModelGroupByIdForPreview(groupId);

    internal static bool IsOverlayOrAuxiliaryModelGroupMesh(ModelGroupMeshInfo? mesh) =>
        MeshPreviewModelGroupService.IsOverlayOrAuxiliaryModelGroupMesh(mesh);

    internal static bool IsOverlayOrAuxiliaryMeshName(string? name) =>
        MeshPreviewModelGroupService.IsOverlayOrAuxiliaryMeshName(name);

    internal static ModelGroupMeshInfo? SelectRepresentativeModelGroupMesh(IReadOnlyList<ModelGroupMeshInfo> meshes) =>
        MeshPreviewModelGroupService.SelectRepresentativeModelGroupMesh(meshes);

    private List<Mesh> ResolveModelGroupMeshesForPreview(PreviewCandidateItem candidate, CancellationToken token) =>
        MeshPreviewCore.ModelGroup.ResolveModelGroupMeshesForPreview(candidate, token);

    private IReadOnlyList<float[]?> ResolveModelGroupTransformsForPreview(PreviewCandidateItem candidate, int expectedCount) =>
        MeshPreviewCore.ModelGroup.ResolveModelGroupTransformsForPreview(candidate, expectedCount);

    private void PreviewModelGroupCandidate(PreviewCandidateItem candidate) =>
        MeshPreviewCore.ModelGroup.PreviewModelGroupCandidate(candidate);

    internal static bool ShouldSkipCompositePartBeforeProcessing(
        int includedPartCount,
        int accumulatedVertices,
        int declaredVertexCount,
        bool enforceFullDensityBudget) =>
        MeshPreviewModelGroupService.ShouldSkipCompositePartBeforeProcessing(
            includedPartCount,
            accumulatedVertices,
            declaredVertexCount,
            enforceFullDensityBudget);

    internal static void CountCompactedFullDensityMeshMetrics(
        Mesh mesh,
        out int usedVertexCount,
        out int validIndexCount) =>
        MeshPreviewModelGroupService.CountCompactedFullDensityMeshMetrics(mesh, out usedVertexCount, out validIndexCount);
}
