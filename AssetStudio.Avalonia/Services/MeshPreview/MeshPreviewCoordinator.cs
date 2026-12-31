#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.MeshPreview;

internal sealed class MeshPreviewCoordinator : IMeshPreviewServices, IDisposable
{
    public const string EmptyMeshPlaceholderMessage = "Empty mesh asset (0 vertices, 0 indices; no external stream referenced)";
    public const string MissingMeshStreamErrorMessage = "Mesh contains no vertex data. Companion resource file might be missing or failed to decompress.";

    private int _disposed;

    public MeshPreviewCoordinator(IMeshPreviewHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Host = host;
        State = new MeshPreviewSessionState(
            outcome => MeshPreviewAnimationCoordinator.EstimatePreparedAnimationOutcomeBytes(
                outcome,
                host.AvatarGlFactory.EstimateGlPayloadBytes));
        Dependencies = new MeshPreviewDependencyService(this);
        Materials = new MeshPreviewMaterialResolver(this);
        RigAndAvatar = new MeshPreviewRigAndAvatarService(this);
        ModelGroup = new MeshPreviewModelGroupService(this);
        Animation = new MeshPreviewAnimationCoordinator(this);
    }

    public MeshPreviewSessionState State { get; }
    public IMeshPreviewHost Host { get; }
    public MeshPreviewCoordinator Coordinator => this;
    public MeshPreviewDependencyService Dependencies { get; }
    public MeshPreviewMaterialResolver Materials { get; }
    public MeshPreviewRigAndAvatarService RigAndAvatar { get; }
    public MeshPreviewModelGroupService ModelGroup { get; }
    public MeshPreviewAnimationCoordinator Animation { get; }

    public void SetActivePreviewDependencyFiles(params AssetStudio.Object?[] assets)
    {
        lock (Host.PreloaderLock)
        {
            State.ActivePreviewDependencyFileNames.Clear();
            foreach (var asset in assets)
            {
                var fileName = asset?.assetsFile?.fileName;
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    State.ActivePreviewDependencyFileNames.Add(fileName);
                }
            }
        }
    }

    public void AddActivePreviewDependencyFiles(IEnumerable<string?> fileNames)
    {
        lock (Host.PreloaderLock)
        {
            foreach (var fileName in fileNames)
            {
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    State.ActivePreviewDependencyFileNames.Add(fileName);
                }
            }
        }
    }

    public void TriggerAutoRefreshActivePreviewIfNeeded()
    {
        if (!State.ActivePreviewNeedsConnectionRefresh)
        {
            return;
        }

        Host.PostToUi(() =>
        {
            if (!State.ActivePreviewNeedsConnectionRefresh)
            {
                return;
            }

            if (Host.SelectedAssetItem is { } selectedAsset
                && selectedAsset.Type is ClassIDType.AnimationClip or ClassIDType.Avatar or ClassIDType.Mesh)
            {
                State.ActivePreviewNeedsConnectionRefresh = false;
                Host.QueuePreviewAsset(selectedAsset, immediate: true);
            }
        });
    }

    public void OnMeshPreviewGeometryLoaded(bool fromCache)
    {
        if (ShaderPreviewRendererFactory.Default.PreferredBackend is ShaderPreviewBackendKind.Direct3D11
            or ShaderPreviewBackendKind.Direct3D12 or ShaderPreviewBackendKind.Vulkan)
        {
            Host.PostToUi(() =>
            {
                _ = Host.RenderNativeMeshPresentationAsync();
            }, MeshPreviewUiDispatchPriority.Render);
        }

        if (Host.TexturePreviewIdCounter != State.ActiveMeshBadgePreviewId)
        {
            return;
        }

        State.ActiveMeshGeometryFromCache = fromCache;
        Host.PreviewSession.UpdateCacheBadge(
            fromCache: fromCache,
            sourceKind: State.ActiveMeshBadgeSourceKind ?? "mesh-geometry",
            materialsLoading: State.ActiveMeshMaterialsLoading);
        Host.UpdatePreviewCacheBadge(
            fromCache: fromCache,
            sourceKind: State.ActiveMeshBadgeSourceKind ?? "mesh-geometry",
            materialsLoading: State.ActiveMeshMaterialsLoading);
    }

    public static bool TryGetEmptyMeshPreviewDiagnostic(Mesh mesh, out bool isMissingStreamError, out string message)
    {
        if (mesh.m_Vertices != null && mesh.m_Vertices.Length > 0)
        {
            isMissingStreamError = false;
            message = string.Empty;
            return false;
        }

        if (mesh.HasDeclaredVertexData)
        {
            isMissingStreamError = true;
            message = MissingMeshStreamErrorMessage;
            return true;
        }

        isMissingStreamError = false;
        message = EmptyMeshPlaceholderMessage;
        return true;
    }

    public void PreviewMesh(
        AssetItem assetItem,
        Mesh m_Mesh,
        bool rebuildCandidateControls = true,
        PreviewCandidateItem? selectedCandidate = null,
        bool? preferModelGroup = null)
    {
        var effectivePreferModelGroup = preferModelGroup ?? Host.MeshPreview.ShowFullModelGroup;
        if (rebuildCandidateControls)
        {
            ModelGroup.QueueMeshPreviewCandidateBuild(assetItem, m_Mesh, selectedCandidate, effectivePreferModelGroup);
            return;
        }

        var token = Host.BeginAsyncPreviewRequest(out var requestId, out var meshPreviewId);
        Host.PreviewSession.ActivateSurface(
            PreviewSurfaceKind.Mesh3D,
            assetItem,
            isLoading: true,
            loadingStatusText: "Preparing mesh preview...");
        Host.MeshPreview.ActiveMeshName = m_Mesh.m_Name ?? assetItem.Name;
        Host.SetPreviewLabelVisible(false);
        Host.StatusStripUpdate("Preparing mesh preview...");
        if (Host.DisplayInfoEnabled)
        {
            Host.SetPreviewInfoOverlay("Loading details...");
        }

        var localAssetItem = assetItem;
        var includeMeshInfo = Host.DisplayInfoEnabled;
        _ = Task.Run(async () =>
        {
            await ExecuteSingleMeshPreviewBackgroundAsync(
                localAssetItem,
                m_Mesh,
                includeMeshInfo,
                requestId,
                meshPreviewId,
                token).ConfigureAwait(false);
        }, token);
    }

    private async Task ExecuteSingleMeshPreviewBackgroundAsync(
        AssetItem localAssetItem,
        Mesh m_Mesh,
        bool includeMeshInfo,
        long requestId,
        long meshPreviewId,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            m_Mesh.EnsureProcessed();
            if (TryGetEmptyMeshPreviewDiagnostic(m_Mesh, out var isMissingStreamError, out var emptyDiagnosticMessage))
            {
                if (isMissingStreamError)
                {
                    throw new Exception(emptyDiagnosticMessage);
                }

                HandleEmptyMeshPreview(localAssetItem, m_Mesh, includeMeshInfo, meshPreviewId, emptyDiagnosticMessage);
                return;
            }

            var meshSummary = FormatMeshPreviewSummary(m_Mesh, localAssetItem);
            var quickInfoText = includeMeshInfo
                ? meshSummary + Environment.NewLine + "Loading material details..."
                : string.Empty;

            var initialBlendWeights = Host.TryFindInMemoryBlendShapeWeights(m_Mesh);
            var initialPart = new UnifiedMeshPartInput
            {
                Mesh = m_Mesh,
                WorldMatrix = System.Numerics.Matrix4x4.Identity,
                Name = m_Mesh.m_Name ?? localAssetItem.Name,
                SourceFileName = m_Mesh.assetsFile?.fileName ?? string.Empty,
                SubMeshSurfaces = Array.Empty<AssetStudio.Models.Scene3DResolvedSurface>(),
                InitialBlendShapeWeights = initialBlendWeights
            };
            var initialParts = new[] { initialPart };
            var initialSnapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
                initialParts,
                m_Mesh.m_Name ?? localAssetItem.Name);

            PostInitialSingleMeshPreviewOnUi(
                localAssetItem,
                m_Mesh,
                meshPreviewId,
                meshSummary,
                quickInfoText,
                initialSnapshot,
                initialParts);

            if (!Host.IsPreviewRequestCurrent(requestId, meshPreviewId, token))
            {
                return;
            }

            SetActivePreviewDependencyFiles(m_Mesh);

            var cacheFolder = Host.GetCurrentCacheFolderPath();
            string? cacheSignature = Host.CurrentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder)
                ? Host.SqliteCache.GetFolderSignature(Host.CurrentScanResult)
                : null;

            var resolvedSlots = Materials.TryLoadResolvedMeshMaterialsForPreview(m_Mesh);
            if (!Host.IsPreviewRequestCurrent(requestId, meshPreviewId, token))
            {
                return;
            }

            List<AssetStudio.Models.Scene3DResolvedSurface> subMeshSurfaces;
            string infoText;
            string materialsSummary;
            if (resolvedSlots.Count > 0)
            {
                if (!TryBuildSingleMeshSurfacesFromResolved(
                        m_Mesh,
                        localAssetItem,
                        resolvedSlots,
                        cacheFolder,
                        cacheSignature,
                        includeMeshInfo,
                        requestId,
                        meshPreviewId,
                        token,
                        out subMeshSurfaces,
                        out materialsSummary,
                        out infoText))
                {
                    return;
                }
            }
            else
            {
                if (!TryBuildSingleMeshSurfacesFromMaterials(
                        m_Mesh,
                        localAssetItem,
                        cacheFolder,
                        cacheSignature,
                        includeMeshInfo,
                        requestId,
                        meshPreviewId,
                        token,
                        out subMeshSurfaces,
                        out materialsSummary,
                        out infoText))
                {
                    return;
                }
            }

            var pbrPart = new UnifiedMeshPartInput
            {
                Mesh = m_Mesh,
                WorldMatrix = System.Numerics.Matrix4x4.Identity,
                Name = m_Mesh.m_Name ?? localAssetItem.Name,
                SourceFileName = m_Mesh.assetsFile?.fileName ?? string.Empty,
                SubMeshSurfaces = subMeshSurfaces,
                InitialBlendShapeWeights = initialBlendWeights
            };
            var pbrParts = new[] { pbrPart };
            var pbrSnapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
                pbrParts,
                m_Mesh.m_Name ?? localAssetItem.Name);

            var hasTextures = pbrSnapshot.UniqueTextureCount > 0;
            var loadedSnapshotReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            ApplyCompletedSingleMeshPreviewOnUi(
                localAssetItem,
                m_Mesh,
                requestId,
                meshPreviewId,
                token,
                meshSummary,
                materialsSummary,
                infoText,
                subMeshSurfaces,
                pbrSnapshot,
                pbrParts,
                hasTextures,
                loadedSnapshotReady);

            if (hasTextures)
            {
                try
                {
                    await loadedSnapshotReady.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }

                if (Host.IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                {
                    Host.StreamSnapshotTexturesToGpu(
                        pbrSnapshot,
                        shouldCancel: () => Host.IsClosingOrClosed || !Host.IsPreviewRequestCurrent(requestId, meshPreviewId, token));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Host.LogError($"Mesh preview failed for {localAssetItem.Name}: {ex.Message}");
            Host.PostToUi(() =>
            {
                if (Host.IsPreviewRequestCurrent(requestId, meshPreviewId, token)
                    && ReferenceEquals(Host.SelectedAssetListItem, localAssetItem))
                {
                    State.ActiveMeshMaterialsLoading = false;
                    Host.PreviewSession.IsLoading = false;
                    Host.ClearPreviewCacheBadge();
                    Host.StatusStripUpdate($"Mesh preview error: {ex.Message}");
                    Host.SetPreviewInfoOverlay($"Failed to load mesh: {ex.Message}");
                }
            });
        }
    }

    private void HandleEmptyMeshPreview(
        AssetItem localAssetItem,
        Mesh m_Mesh,
        bool includeMeshInfo,
        long meshPreviewId,
        string emptyDiagnosticMessage)
    {
        var emptySummary = FormatMeshPreviewSummary(m_Mesh, localAssetItem)
            + Environment.NewLine
            + emptyDiagnosticMessage;
        Host.PostToUi(() =>
        {
            if (meshPreviewId != Host.TexturePreviewIdCounter
                || !ReferenceEquals(Host.SelectedAssetListItem, localAssetItem))
            {
                return;
            }

            State.ActiveMeshMaterialsLoading = false;
            Host.PreviewSession.IsLoading = false;
            Host.ClearPreviewCacheBadge();
            Host.MeshPreview.SetMeshAndRigSummary(
                meshSummary: emptySummary,
                associatedMaterialsSummary: emptyDiagnosticMessage,
                meshName: m_Mesh.m_Name);
            Host.PreviewSession.PreviewMetadataSummary = includeMeshInfo ? emptySummary : emptyDiagnosticMessage;
            Host.StatusStripUpdate($"Mesh preview: {emptyDiagnosticMessage}");
            Host.SetPreviewInfoOverlay(includeMeshInfo ? emptySummary : emptyDiagnosticMessage);
        });
    }

    private void PostInitialSingleMeshPreviewOnUi(
        AssetItem localAssetItem,
        Mesh m_Mesh,
        long meshPreviewId,
        string meshSummary,
        string quickInfoText,
        AssetStudio.Models.Scene3DPreviewSnapshot initialSnapshot,
        UnifiedMeshPartInput[] initialParts)
    {
        Host.PostToUi(() =>
        {
            if (meshPreviewId != Host.TexturePreviewIdCounter
                || !ReferenceEquals(Host.SelectedAssetListItem, localAssetItem))
            {
                return;
            }

            Host.MeshPreview.SetMeshAndRigSummary(
                meshSummary: meshSummary,
                associatedMaterialsSummary: "Loading material details...",
                meshName: m_Mesh.m_Name);
            Host.PreviewSession.PreviewMetadataSummary = quickInfoText;

            if (Host.IsViewportAvailable)
            {
                Host.CurrentPreviewMesh = m_Mesh;
                State.ActiveMeshBadgePreviewId = meshPreviewId;
                State.ActiveMeshBadgeSourceKind = "mesh-geometry";
                State.ActiveMeshGeometryFromCache = false;
                State.ActiveMeshMaterialsLoading = true;
                Host.PreviewSession.UpdateCacheBadge(fromCache: false, sourceKind: "mesh-geometry", materialsLoading: true);
                Host.UpdatePreviewCacheBadge(fromCache: false, sourceKind: "mesh-geometry", materialsLoading: true);
                Host.LoadUnifiedAssetScene(initialSnapshot);
                Host.AttachInteractiveBlendShapes(initialSnapshot, initialParts, preserveMatchingWeights: false);
                Host.SetViewportVisible(true);
                Host.ShowPreviewGeometryControls(showBoneControls: false);
                Host.FocusViewport();
            }

            Host.StatusStripUpdate("OpenGL PBR Preview | Mesh loaded | Loading materials...");
        });
    }

    private bool TryBuildSingleMeshSurfacesFromResolved(
        Mesh m_Mesh,
        AssetItem localAssetItem,
        List<ResolvedMeshSubMeshMaterial> resolvedSlots,
        string cacheFolder,
        string? cacheSignature,
        bool includeMeshInfo,
        long requestId,
        long meshPreviewId,
        CancellationToken token,
        out List<AssetStudio.Models.Scene3DResolvedSurface> subMeshSurfaces,
        out string materialsSummary,
        out string infoText)
    {
        subMeshSurfaces = new List<AssetStudio.Models.Scene3DResolvedSurface>();
        materialsSummary = string.Empty;
        infoText = string.Empty;

        var bySubMesh = new Dictionary<int, ResolvedMeshSubMeshMaterial>(resolvedSlots.Count);
        foreach (var s in resolvedSlots)
        {
            if (s.SubMeshIndex >= 0 && !bySubMesh.ContainsKey(s.SubMeshIndex))
            {
                bySubMesh[s.SubMeshIndex] = s;
            }
        }

        int slotCount = Math.Max(m_Mesh.m_SubMeshes?.Length ?? 0, resolvedSlots.Max(s => s.SubMeshIndex) + 1);
        if (slotCount <= 0 && m_Mesh.m_Indices?.Count > 0)
        {
            slotCount = 1;
        }

        for (int s = 0; s < slotCount; s++)
        {
            if (!Host.IsPreviewRequestCurrent(requestId, meshPreviewId, token))
            {
                return false;
            }

            if (bySubMesh.TryGetValue(s, out var resolved))
            {
                subMeshSurfaces.Add(Host.BuildUnifiedPbrSurfaceFromResolvedSlot(resolved, cacheFolder, cacheSignature, m_Mesh.m_Name));
            }
            else
            {
                subMeshSurfaces.Add(CreateDefaultFallbackSurface());
            }
        }

        var distinctNames = resolvedSlots
            .Where(s => !string.IsNullOrWhiteSpace(s.MaterialAssetId))
            .Select(s => !string.IsNullOrWhiteSpace(s.MaterialName)
                ? s.MaterialName
                : GetPreviewHandleName(s.MaterialAssetId, "Material"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        materialsSummary = $"Associated Materials ({distinctNames.Count}): {string.Join(", ", distinctNames.Take(20))}"
            + (distinctNames.Count > 20 ? $" (+{distinctNames.Count - 20} more)" : string.Empty);
        infoText = includeMeshInfo
            ? FormatLazyMeshPreviewFromResolved(m_Mesh, localAssetItem, resolvedSlots)
            : string.Empty;
        State.ActivePreviewNeedsConnectionRefresh = false;
        return true;
    }

    private bool TryBuildSingleMeshSurfacesFromMaterials(
        Mesh m_Mesh,
        AssetItem localAssetItem,
        string cacheFolder,
        string? cacheSignature,
        bool includeMeshInfo,
        long requestId,
        long meshPreviewId,
        CancellationToken token,
        out List<AssetStudio.Models.Scene3DResolvedSurface> subMeshSurfaces,
        out string materialsSummary,
        out string infoText)
    {
        subMeshSurfaces = new List<AssetStudio.Models.Scene3DResolvedSurface>();
        materialsSummary = string.Empty;
        infoText = string.Empty;

        var allMaterials = Materials.FindMaterialsForMeshPreview(m_Mesh, cancellationToken: token);
        if (!allMaterials.Any(m => m != null))
        {
            Dependencies.EnsureMeshPreviewDependenciesLoaded(m_Mesh, token);
            allMaterials = Materials.FindMaterialsForMeshPreview(m_Mesh, cancellationToken: token);
        }

        if (!Host.IsPreviewRequestCurrent(requestId, meshPreviewId, token))
        {
            return false;
        }

        int slotCount = Math.Max(m_Mesh.m_SubMeshes?.Length ?? 0, allMaterials.Count);
        if (slotCount <= 0 && m_Mesh.m_Indices?.Count > 0)
        {
            slotCount = 1;
        }

        for (int s = 0; s < slotCount; s++)
        {
            if (!Host.IsPreviewRequestCurrent(requestId, meshPreviewId, token))
            {
                return false;
            }

            var mat = s < allMaterials.Count ? allMaterials[s] : null;
            subMeshSurfaces.Add(mat != null
                ? Host.ResolveUnifiedPbrSurfaceForMaterial(mat, cacheFolder, cacheSignature, m_Mesh.m_Name)
                : CreateDefaultFallbackSurface());
        }

        var hasAnyMaterial = allMaterials.Any(m => m != null);
        infoText = includeMeshInfo
            ? Host.AssetsManager.LazyLoading
                ? FormatLazyMeshPreview(m_Mesh, localAssetItem, allMaterials)
                : FormatMeshPreview(m_Mesh, localAssetItem)
            : string.Empty;
        var distinctMatNames = allMaterials
            .Where(m => m != null)
            .Select(m => m!.m_Name)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        materialsSummary = $"Associated Materials ({distinctMatNames.Count}): {string.Join(", ", distinctMatNames.Take(20))}"
            + (distinctMatNames.Count > 20 ? $" (+{distinctMatNames.Count - 20} more)" : string.Empty);
        State.ActivePreviewNeedsConnectionRefresh = !hasAnyMaterial
            && Host.AssetsManager.LazyLoading
            && !Host.CanUseLazySemanticRelationCache(cacheFolder);
        return true;
    }

    private void ApplyCompletedSingleMeshPreviewOnUi(
        AssetItem localAssetItem,
        Mesh m_Mesh,
        long requestId,
        long meshPreviewId,
        CancellationToken token,
        string meshSummary,
        string materialsSummary,
        string infoText,
        List<AssetStudio.Models.Scene3DResolvedSurface> subMeshSurfaces,
        AssetStudio.Models.Scene3DPreviewSnapshot pbrSnapshot,
        UnifiedMeshPartInput[] pbrParts,
        bool hasTextures,
        TaskCompletionSource<bool> loadedSnapshotReady)
    {
        Host.PostToUi(() =>
        {
            try
            {
                if (!Host.IsPreviewRequestCurrent(requestId, meshPreviewId, token)
                    || !ReferenceEquals(Host.SelectedAssetListItem, localAssetItem))
                {
                    return;
                }

                Host.MeshPreview.SetMeshAndRigSummary(
                    meshSummary: meshSummary,
                    associatedMaterialsSummary: materialsSummary,
                    meshName: m_Mesh.m_Name);
                Host.PreviewSession.PreviewMetadataSummary = infoText;
                Host.PreviewSession.IsLoading = false;

                if (Host.IsViewportAvailable)
                {
                    Host.CurrentPreviewMesh = m_Mesh;
                    Host.LastPreviewMeshUnifiedSurfaces = subMeshSurfaces;
                    Host.LoadUnifiedAssetScene(pbrSnapshot, preserveCamera: true);
                    Host.AttachInteractiveBlendShapes(pbrSnapshot, pbrParts, preserveMatchingWeights: true);
                    Host.SetViewportVisible(true);
                    Host.BuildMeshMaterialControlsFromUnifiedSurfaces(subMeshSurfaces);
                    Host.ShowPreviewGeometryControls(showBoneControls: false);
                    Host.FocusViewport();
                }

                State.ActiveMeshMaterialsLoading = false;
                Host.UpdatePreviewCacheBadge(
                    fromCache: State.ActiveMeshGeometryFromCache,
                    sourceKind: State.ActiveMeshBadgeSourceKind ?? "mesh-geometry",
                    materialsLoading: false);

                Host.StatusStripUpdate(hasTextures
                    ? $"OpenGL PBR Preview | {pbrSnapshot.UniqueTextureCount} PBR texture(s) | 'Ctrl W'=Wireframe | 'Ctrl S'=Textured/Shaded"
                    : "OpenGL PBR Preview | No texture found for this mesh | 'Ctrl W'=Wireframe");
            }
            finally
            {
                loadedSnapshotReady.TrySetResult(true);
            }
        });
    }

    public void QueueLoadMaterialsForUnifiedMeshPreviewAsync(
        Mesh m_Mesh,
        long expectedPreviewId,
        AssetItem? expectedSelectedAsset)
    {
        QueueLoadMaterialsForUnifiedMeshPreviewAsync(
            new[]
            {
                new CompositePreviewMaterialPart
                {
                    Mesh = m_Mesh,
                    RendererAssetId = null,
                    ExpectedSubMeshCount = Math.Max(1, m_Mesh.m_SubMeshes?.Length ?? 0)
                }
            },
            m_Mesh,
            expectedPreviewId,
            expectedSelectedAsset);
    }

    public void QueueLoadMaterialsForUnifiedMeshPreviewAsync(
        IReadOnlyList<CompositePreviewMaterialPart> parts,
        Mesh? expectedPrimaryMesh,
        long expectedPreviewId,
        AssetItem? expectedSelectedAsset)
    {
        if (parts == null || parts.Count == 0)
        {
            return;
        }

        var partsSnapshot = parts.ToArray();
        var token = Host.BeginAsyncPreviewRequest(out var requestId, out _);
        _ = Task.Run(() =>
        {
            ExecuteLoadUnifiedMeshMaterialsBackground(
                partsSnapshot,
                expectedPrimaryMesh,
                expectedPreviewId,
                expectedSelectedAsset,
                requestId,
                token);
        }, token);
    }

    private void ExecuteLoadUnifiedMeshMaterialsBackground(
        CompositePreviewMaterialPart[] partsSnapshot,
        Mesh? expectedPrimaryMesh,
        long expectedPreviewId,
        AssetItem? expectedSelectedAsset,
        long requestId,
        CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested
                || !Host.IsAsyncPreviewRequestCurrent(requestId)
                || expectedPreviewId != Host.TexturePreviewIdCounter)
            {
                return;
            }

            var allSlotSpecs = new List<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)>();
            var allResolvedSurfaces = new List<AssetStudio.Models.Scene3DResolvedSurface>();
            var allSubMeshTextureIds = new List<string?>();
            var allSubMeshPreserveAlpha = new List<bool>();
            var allSubMeshEyeMaterialIds = new List<string?>();
            var fallbackTexturesBySlot = new Dictionary<int, Texture2D>();

            var cacheFolder = Host.GetCurrentCacheFolderPath();
            string? cacheSignature = Host.CurrentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder)
                ? Host.SqliteCache.GetFolderSignature(Host.CurrentScanResult)
                : null;

            for (var partIdx = 0; partIdx < partsSnapshot.Length; partIdx++)
            {
                if (token.IsCancellationRequested || expectedPreviewId != Host.TexturePreviewIdCounter)
                {
                    return;
                }

                var part = partsSnapshot[partIdx];
                if (!CollectPartMaterialSlots(
                        part,
                        cacheFolder,
                        cacheSignature,
                        expectedPreviewId,
                        token,
                        allSlotSpecs,
                        allResolvedSurfaces,
                        allSubMeshTextureIds,
                        allSubMeshPreserveAlpha,
                        allSubMeshEyeMaterialIds,
                        fallbackTexturesBySlot))
                {
                    return;
                }
            }

            if (expectedPreviewId != Host.TexturePreviewIdCounter)
            {
                return;
            }

            Materials.BuildDeduplicatedPreviewTexturesByAssetIds(
                allSubMeshTextureIds,
                () => token.IsCancellationRequested || expectedPreviewId != Host.TexturePreviewIdCounter,
                out var uniqueTextures,
                out var uniqueWidths,
                out var uniqueHeights,
                out var subMeshToTextureIndex,
                out var loadedTextureFiles,
                allSubMeshPreserveAlpha,
                allSubMeshEyeMaterialIds);

            if (!FillFallbackTexturesBySlot(
                    fallbackTexturesBySlot,
                    allSubMeshPreserveAlpha,
                    subMeshToTextureIndex,
                    uniqueTextures,
                    uniqueWidths,
                    uniqueHeights,
                    expectedPreviewId))
            {
                return;
            }

            var secondaryMaps = DecodeSecondaryPbrMapsForSurfaces(allResolvedSurfaces, expectedPreviewId, out var extendedMaps, out var cancelled);
            if (cancelled || expectedPreviewId != Host.TexturePreviewIdCounter)
            {
                return;
            }

            if (loadedTextureFiles.Count > 0)
            {
                AddActivePreviewDependencyFiles(loadedTextureFiles);
            }

            var hasAnyTexture = uniqueTextures.Any(t => t != null);
            var hasAnyNamedMaterial = allSlotSpecs.Any(s => !string.Equals(s.MaterialName, "No Material", StringComparison.Ordinal));

            Host.PostToUi(() =>
            {
                if (Host.IsClosingOrClosed
                    || token.IsCancellationRequested
                    || expectedPreviewId != Host.TexturePreviewIdCounter
                    || (expectedPrimaryMesh != null && !ReferenceEquals(Host.CurrentPreviewMesh, expectedPrimaryMesh))
                    || (expectedSelectedAsset != null && !ReferenceEquals(Host.SelectedAssetListItem, expectedSelectedAsset))
                    || !Host.IsViewportAvailable)
                {
                    return;
                }

                if (hasAnyTexture)
                {
                    Host.ApplyMeshTextures(expectedPrimaryMesh, uniqueTextures, uniqueWidths, uniqueHeights, subMeshToTextureIndex);
                }

                if (allResolvedSurfaces.Count > 0)
                {
                    Host.ApplySkinnedMeshPbrMetadata(
                        expectedPrimaryMesh,
                        allResolvedSurfaces,
                        secondaryMaps.Count > 0 ? secondaryMaps : null);
                    Host.ApplySkinnedMeshExtendedMaps(
                        expectedPrimaryMesh,
                        extendedMaps.Count > 0 ? extendedMaps : null);
                }

                if (allResolvedSurfaces.Count > 0 && (hasAnyTexture || hasAnyNamedMaterial))
                {
                    Host.BuildMeshMaterialControlsFromUnifiedSurfaces(allResolvedSurfaces);
                }
                else if (allSlotSpecs.Count > 0 && (hasAnyTexture || hasAnyNamedMaterial))
                {
                    Host.BuildMeshMaterialControlsFromSlotSpecs(allSlotSpecs);
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private bool CollectPartMaterialSlots(
        CompositePreviewMaterialPart part,
        string cacheFolder,
        string? cacheSignature,
        long expectedPreviewId,
        CancellationToken token,
        List<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)> allSlotSpecs,
        List<AssetStudio.Models.Scene3DResolvedSurface> allResolvedSurfaces,
        List<string?> allSubMeshTextureIds,
        List<bool> allSubMeshPreserveAlpha,
        List<string?> allSubMeshEyeMaterialIds,
        Dictionary<int, Texture2D> fallbackTexturesBySlot)
    {
        var mesh = part.Mesh;
        var resolvedPartSlots = Materials.TryLoadResolvedMeshMaterialsForPreview(mesh, part.RendererAssetId);
        if (token.IsCancellationRequested || expectedPreviewId != Host.TexturePreviewIdCounter)
        {
            return false;
        }

        if (resolvedPartSlots.Count > 0)
        {
            AppendResolvedPartMaterialSlots(
                part,
                mesh,
                resolvedPartSlots,
                cacheFolder,
                cacheSignature,
                allSlotSpecs,
                allResolvedSurfaces,
                allSubMeshTextureIds,
                allSubMeshPreserveAlpha,
                allSubMeshEyeMaterialIds);
            return true;
        }

        var materials = Materials.FindMaterialsForMeshPreview(mesh, part.RendererAssetId, token);
        if (!materials.Any(m => m != null))
        {
            Dependencies.EnsureMeshPreviewDependenciesLoaded(mesh, token);
            materials = Materials.FindMaterialsForMeshPreview(mesh, part.RendererAssetId, token);
        }

        if (token.IsCancellationRequested || expectedPreviewId != Host.TexturePreviewIdCounter)
        {
            return false;
        }

        AppendFallbackPartMaterialSlots(
            part,
            mesh,
            materials,
            cacheFolder,
            cacheSignature,
            allSlotSpecs,
            allResolvedSurfaces,
            allSubMeshTextureIds,
            allSubMeshPreserveAlpha,
            allSubMeshEyeMaterialIds,
            fallbackTexturesBySlot);
        return true;
    }

    private void AppendResolvedPartMaterialSlots(
        CompositePreviewMaterialPart part,
        Mesh mesh,
        List<ResolvedMeshSubMeshMaterial> resolvedPartSlots,
        string cacheFolder,
        string? cacheSignature,
        List<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)> allSlotSpecs,
        List<AssetStudio.Models.Scene3DResolvedSurface> allResolvedSurfaces,
        List<string?> allSubMeshTextureIds,
        List<bool> allSubMeshPreserveAlpha,
        List<string?> allSubMeshEyeMaterialIds)
    {
        var bySubMesh = new Dictionary<int, ResolvedMeshSubMeshMaterial>(resolvedPartSlots.Count);
        foreach (var slot in resolvedPartSlots)
        {
            if (slot.SubMeshIndex >= 0 && !bySubMesh.ContainsKey(slot.SubMeshIndex))
            {
                bySubMesh[slot.SubMeshIndex] = slot;
            }
        }

        var slotCount = part.ExpectedSubMeshCount > 0
            ? part.ExpectedSubMeshCount
            : Math.Max(mesh.m_SubMeshes?.Length ?? 0, resolvedPartSlots.Max(s => s.SubMeshIndex) + 1);
        if (slotCount <= 0 && mesh.m_Indices?.Count > 0)
        {
            slotCount = 1;
        }

        for (var s = 0; s < slotCount; s++)
        {
            if (bySubMesh.TryGetValue(s, out var resolved))
            {
                var pbrSurf = Host.BuildUnifiedPbrSurfaceFromResolvedSlot(resolved, cacheFolder, cacheSignature, mesh.m_Name);
                allResolvedSurfaces.Add(pbrSurf);
                var matName = !string.IsNullOrWhiteSpace(pbrSurf.MaterialName)
                    ? pbrSurf.MaterialName
                    : !string.IsNullOrWhiteSpace(resolved.MaterialName)
                        ? resolved.MaterialName
                        : !string.IsNullOrWhiteSpace(resolved.MaterialAssetId)
                            ? GetPreviewHandleName(resolved.MaterialAssetId, "Material")
                            : "No Material";
                allSlotSpecs.Add((matName, new global::OpenTK.Mathematics.Vector4(
                    MeshPreviewGeometryHelpers.ClampPreviewColor(pbrSurf.BaseColor.X),
                    MeshPreviewGeometryHelpers.ClampPreviewColor(pbrSurf.BaseColor.Y),
                    MeshPreviewGeometryHelpers.ClampPreviewColor(pbrSurf.BaseColor.Z),
                    MeshPreviewGeometryHelpers.ClampPreviewColor(pbrSurf.BaseColor.W))));
                allSubMeshTextureIds.Add(string.IsNullOrWhiteSpace(pbrSurf.TextureAssetId)
                    ? (string.IsNullOrWhiteSpace(resolved.MainTextureAssetId) ? null : resolved.MainTextureAssetId)
                    : pbrSurf.TextureAssetId);
                allSubMeshPreserveAlpha.Add(pbrSurf.PreserveAlpha || Materials.ShouldPreserveResolvedSlotTextureAlphaForPreview(resolved, mesh.m_Name));
                allSubMeshEyeMaterialIds.Add(MeshPreviewMaterialResolver.IsEyeIrisSlotName(resolved.MainTextureSlotName)
                    && !string.IsNullOrWhiteSpace(resolved.MaterialAssetId)
                        ? resolved.MaterialAssetId
                        : null);
            }
            else
            {
                allResolvedSurfaces.Add(CreateDefaultFallbackSurface());
                allSlotSpecs.Add(("No Material", global::OpenTK.Mathematics.Vector4.One));
                allSubMeshTextureIds.Add(null);
                allSubMeshPreserveAlpha.Add(MeshPreviewMaterialResolver.IsDecalMeshOrObjectName(mesh.m_Name));
                allSubMeshEyeMaterialIds.Add(null);
            }
        }
    }

    private void AppendFallbackPartMaterialSlots(
        CompositePreviewMaterialPart part,
        Mesh mesh,
        List<Material?> materials,
        string cacheFolder,
        string? cacheSignature,
        List<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)> allSlotSpecs,
        List<AssetStudio.Models.Scene3DResolvedSurface> allResolvedSurfaces,
        List<string?> allSubMeshTextureIds,
        List<bool> allSubMeshPreserveAlpha,
        List<string?> allSubMeshEyeMaterialIds,
        Dictionary<int, Texture2D> fallbackTexturesBySlot)
    {
        var slotCount = part.ExpectedSubMeshCount > 0
            ? part.ExpectedSubMeshCount
            : Math.Max(mesh.m_SubMeshes?.Length ?? 0, materials.Count);
        if (slotCount <= 0 && mesh.m_Indices?.Count > 0)
        {
            slotCount = 1;
        }

        for (var s = 0; s < slotCount; s++)
        {
            var mat = s < materials.Count ? materials[s] : null;
            var pbrSurf = mat != null
                ? Host.ResolveUnifiedPbrSurfaceForMaterial(mat, cacheFolder, cacheSignature, mesh.m_Name)
                : CreateDefaultFallbackSurface();
            allResolvedSurfaces.Add(pbrSurf);

            var matName = string.IsNullOrEmpty(mat?.m_Name) ? "No Material" : mat!.m_Name;
            allSlotSpecs.Add((matName, Materials.GetMeshMaterialBaseColor(mat)));
            var tex = pbrSurf.DirectTexture ?? (mat != null ? Materials.FindTextureForMaterial(mat) : null);
            var texKey = !string.IsNullOrWhiteSpace(pbrSurf.TextureAssetId)
                ? pbrSurf.TextureAssetId
                : (tex != null ? MeshPreviewGeometryHelpers.GetPreviewObjectKey(tex) : null);
            var preserveAlpha = pbrSurf.PreserveAlpha
                || MeshPreviewMaterialResolver.IsDecalMeshOrObjectName(mesh.m_Name)
                || MeshPreviewMaterialResolver.ShouldPreserveMaterialTextureAlpha(mat);
            if (tex != null && !string.IsNullOrWhiteSpace(texKey))
            {
                fallbackTexturesBySlot[allSubMeshTextureIds.Count] = tex;
                allSubMeshTextureIds.Add(texKey);
            }
            else if (!string.IsNullOrWhiteSpace(texKey))
            {
                allSubMeshTextureIds.Add(texKey);
            }
            else
            {
                allSubMeshTextureIds.Add(null);
            }

            allSubMeshPreserveAlpha.Add(preserveAlpha);
            var eyeMatId = mat != null
                && MeshPreviewMaterialResolver.IsEyeIrisSlotName(
                    MaterialPreviewBuilder.SelectMainTextureSlotName(Materials.ResolveMaterialForPreview(mat) ?? mat))
                ? MeshPreviewGeometryHelpers.GetPreviewObjectKey(mat)
                : null;
            allSubMeshEyeMaterialIds.Add(eyeMatId);
        }
    }

    private bool FillFallbackTexturesBySlot(
        Dictionary<int, Texture2D> fallbackTexturesBySlot,
        List<bool> allSubMeshPreserveAlpha,
        int[] subMeshToTextureIndex,
        List<byte[]?> uniqueTextures,
        List<int> uniqueWidths,
        List<int> uniqueHeights,
        long expectedPreviewId)
    {
        if (fallbackTexturesBySlot.Count == 0)
        {
            return true;
        }

        foreach (var kvp in fallbackTexturesBySlot)
        {
            if (expectedPreviewId != Host.TexturePreviewIdCounter)
            {
                return false;
            }

            var mappedIdx = kvp.Key < subMeshToTextureIndex.Length ? subMeshToTextureIndex[kvp.Key] : -1;
            if (mappedIdx >= 0 && mappedIdx < uniqueTextures.Count && uniqueTextures[mappedIdx] == null)
            {
                try
                {
                    var preserveAlpha = kvp.Key < allSubMeshPreserveAlpha.Count && allSubMeshPreserveAlpha[kvp.Key];
                    using var previewImg = Materials.LoadTexturePreviewThumbnail(kvp.Value, Host.MaxCachedPreviewTextureDimension);
                    var rgba = MeshPreviewMaterialResolver.ConvertPreviewImageToRgbaBytes(previewImg, out var tw, out var th, preserveAlpha);
                    if (rgba != null)
                    {
                        uniqueTextures[mappedIdx] = rgba;
                        uniqueWidths[mappedIdx] = tw;
                        uniqueHeights[mappedIdx] = th;
                    }
                }
                catch
                {
                }
            }
        }

        return true;
    }

    private List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>
        DecodeSecondaryPbrMapsForSurfaces(
            List<AssetStudio.Models.Scene3DResolvedSurface> allResolvedSurfaces,
            long expectedPreviewId,
            out List<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)> extendedMaps,
            out bool cancelled)
    {
        cancelled = false;
        var secondaryMaps = new List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>();
        extendedMaps = new List<(int SlotIndex, byte[]? DetailAlbedoRgba, int DetailAlbedoW, int DetailAlbedoH, byte[]? DetailNormalRgba, int DetailNormalW, int DetailNormalH, byte[]? HeightRgba, int HeightW, int HeightH)>();
        var secondaryRgbaCache = new Dictionary<string, (byte[]? Rgba, int W, int H)>(StringComparer.Ordinal);

        (byte[]? Rgba, int W, int H) DecodeSecondaryMap(
            string? assetId,
            Texture2D? directTex,
            bool preserveAlpha,
            bool isNormalMap = false,
            NormalMapDescriptor? normalDescriptor = null)
        {
            if (string.IsNullOrWhiteSpace(assetId) && directTex == null)
            {
                return (null, 0, 0);
            }

            string key = !string.IsNullOrWhiteSpace(assetId)
                ? $"{assetId}:{(preserveAlpha ? 1 : 0)}:{(isNormalMap ? 1 : 0)}:{normalDescriptor?.Encoding ?? 0}:{(int)(normalDescriptor?.Space ?? 0)}"
                : $"direct:{MeshPreviewGeometryHelpers.GetPreviewObjectKey(directTex)}:{(preserveAlpha ? 1 : 0)}:{(isNormalMap ? 1 : 0)}:{normalDescriptor?.Encoding ?? 0}:{(int)(normalDescriptor?.Space ?? 0)}";
            if (secondaryRgbaCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            (byte[]? Rgba, int W, int H) decoded = (null, 0, 0);
            try
            {
                Texture2D? texObj = directTex;
                if (texObj == null && !string.IsNullOrWhiteSpace(assetId))
                {
                    var h = Host.AssetsManager.ProjectIndex?.GetHandle(assetId);
                    if (h != null)
                    {
                        texObj = (h.RealObject ?? Host.ResolveSemanticRelationHandleForPreview(h)) as Texture2D;
                    }
                }

                if (texObj != null)
                {
                    int maxDim = Host.MaxCachedPreviewTextureDimension > 0
                        ? Host.MaxCachedPreviewTextureDimension
                        : Math.Max(1, Math.Max(texObj.m_Width, texObj.m_Height));

                    static bool IsUnambiguousRgNormalFormat(TextureFormat format)
                        => format is TextureFormat.BC5 or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED;

                    static (byte[]? Rgba, int W, int H) ResizeAndConvertBitmap(SkiaSharp.SKBitmap rawImg, int targetMaxDim, bool keepAlpha)
                    {
                        var targetImg = rawImg;
                        bool ownedResize = false;
                        int maxSide = Math.Max(rawImg.Width, rawImg.Height);
                        if (maxSide > targetMaxDim)
                        {
                            float scale = targetMaxDim / (float)maxSide;
                            int width = Math.Max(1, (int)Math.Round(rawImg.Width * scale));
                            int height = Math.Max(1, (int)Math.Round(rawImg.Height * scale));
                            var resizedInfo = new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Unpremul);
                            var resized = rawImg.Resize(resizedInfo, new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear, SkiaSharp.SKMipmapMode.Linear));
                            if (resized != null)
                            {
                                targetImg = resized;
                                ownedResize = true;
                            }
                        }

                        var resultCopy = ownedResize ? targetImg : targetImg.Copy();
                        if (resultCopy == null)
                        {
                            return (null, 0, 0);
                        }

                        using var wrapped = new TexturePreviewImageResult(
                            resultCopy,
                            fromCache: false,
                            downscaled: ownedResize,
                            sourceWidth: rawImg.Width,
                            sourceHeight: rawImg.Height);
                        var rgba = MeshPreviewMaterialResolver.ConvertPreviewImageToRgbaBytes(wrapped, out var tw, out var th, keepAlpha);
                        return rgba != null && tw > 0 && th > 0 ? (rgba, tw, th) : (null, 0, 0);
                    }

                    if (isNormalMap && normalDescriptor != null)
                    {
                        using var rawImg = texObj.ConvertToImage(flip: true, unpackNormalMap: false);
                        if (rawImg != null)
                        {
                            if (normalDescriptor.Space != NormalMapSpace.ObjectSpace)
                            {
                                var effectiveDescriptor = normalDescriptor with
                                {
                                    Scale = 1f,
                                    VerticalOrientation = NormalMapVerticalOrientation.OpenGLPositiveY,
                                    SourceFormat = texObj.m_TextureFormat
                                };
                                Texture2DConverter.UnpackNormalMapBgra32(rawImg.GetPixelSpan(), effectiveDescriptor, forceUnpack: true);
                            }
                            decoded = ResizeAndConvertBitmap(rawImg, maxDim, preserveAlpha);
                        }
                    }
                    else if (isNormalMap && NormalMapReconstruction.IsAstcFormat(texObj.m_TextureFormat))
                    {
                        using var rawImg = texObj.ConvertToImage(flip: true, unpackNormalMap: false);
                        if (rawImg != null)
                        {
                            Texture2DConverter.UnpackNormalMapBgra32(
                                rawImg.GetPixelSpan(),
                                texObj.m_TextureFormat,
                                isNormalMap: true,
                                forceUnpack: false);
                            decoded = ResizeAndConvertBitmap(rawImg, maxDim, preserveAlpha);
                        }
                    }
                    else
                    {
                        using var previewImg = Materials.LoadTexturePreviewThumbnail(
                            texObj,
                            maxDim,
                            forceNormalMapUnpack: isNormalMap && IsUnambiguousRgNormalFormat(texObj.m_TextureFormat));
                        var rgba = MeshPreviewMaterialResolver.ConvertPreviewImageToRgbaBytes(previewImg, out var tw, out var th, preserveAlpha);
                        if (rgba != null && tw > 0 && th > 0)
                        {
                            decoded = (rgba, tw, th);
                        }
                    }
                }
            }
            catch
            {
            }

            secondaryRgbaCache[key] = decoded;
            return decoded;
        }

        for (int slotIdx = 0; slotIdx < allResolvedSurfaces.Count; slotIdx++)
        {
            if (expectedPreviewId != Host.TexturePreviewIdCounter)
            {
                cancelled = true;
                return secondaryMaps;
            }

            var surf = allResolvedSurfaces[slotIdx];
            var normal = DecodeSecondaryMap(
                surf.NormalTextureAssetId,
                surf.DirectNormalTexture,
                preserveAlpha: true,
                isNormalMap: true,
                normalDescriptor: surf.NormalMapDescriptor);
            var mask = DecodeSecondaryMap(surf.MaskTextureAssetId, surf.DirectMaskTexture, preserveAlpha: true);
            var emission = DecodeSecondaryMap(surf.EmissionTextureAssetId, surf.DirectEmissionTexture, preserveAlpha: false);
            if (normal.Rgba != null || mask.Rgba != null || emission.Rgba != null)
            {
                secondaryMaps.Add((
                    slotIdx,
                    normal.Rgba, normal.W, normal.H,
                    mask.Rgba, mask.W, mask.H,
                    emission.Rgba, emission.W, emission.H));
            }

            var detailAlbedo = DecodeSecondaryMap(surf.DetailAlbedoTextureAssetId, surf.DirectDetailAlbedoTexture, preserveAlpha: false);
            var detailNormal = DecodeSecondaryMap(
                surf.DetailNormalTextureAssetId,
                surf.DirectDetailNormalTexture,
                preserveAlpha: true,
                isNormalMap: true,
                normalDescriptor: surf.DetailNormalMapDescriptor);
            var height = DecodeSecondaryMap(surf.HeightTextureAssetId, surf.DirectHeightTexture, preserveAlpha: false);
            if (detailAlbedo.Rgba != null || detailNormal.Rgba != null || height.Rgba != null)
            {
                extendedMaps.Add((
                    slotIdx,
                    detailAlbedo.Rgba, detailAlbedo.W, detailAlbedo.H,
                    detailNormal.Rgba, detailNormal.W, detailNormal.H,
                    height.Rgba, height.W, height.H));
            }
        }

        return secondaryMaps;
    }

    private static AssetStudio.Models.Scene3DResolvedSurface CreateDefaultFallbackSurface()
    {
        return new AssetStudio.Models.Scene3DResolvedSurface(
            BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
            TextureAssetId: string.Empty,
            UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
            PreserveAlpha: false,
            MaterialName: string.Empty,
            ShadingMode: AssetStudio.Models.Scene3DShadingMode.BasicFallback);
    }

    public AssetStudio.Object? ResolvePreviewCandidateAsset(string? assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
        {
            return null;
        }

        var handle = Host.AssetsManager.ProjectIndex.GetHandle(assetId);
        return handle == null ? null : Host.ResolveSemanticRelationHandleForPreview(handle);
    }

    public Mesh? ResolveMeshPreviewCandidate(string? meshId)
    {
        return ResolvePreviewCandidateAsset(meshId) as Mesh;
    }

    public Avatar? ResolveAvatarPreviewCandidate(string? avatarId)
    {
        return ResolvePreviewCandidateAsset(avatarId) as Avatar;
    }

    public string GetPreviewHandleName(string assetId, string fallbackName)
    {
        var handle = string.IsNullOrWhiteSpace(assetId) ? null : Host.AssetsManager.ProjectIndex.GetHandle(assetId);
        return !string.IsNullOrWhiteSpace(handle?.Name) ? handle!.Name : fallbackName;
    }

    public string FormatMeshPreviewSummary(Mesh mesh, AssetItem item)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Mesh Asset: {mesh.m_Name} (PathID: {mesh.m_PathID})");
        sb.AppendLine("==================================================");
        sb.AppendLine($"Vertex Count: {mesh.m_VertexCount}");
        sb.AppendLine($"Submesh Count: {mesh.m_SubMeshes?.Length ?? 0}");
        sb.AppendLine($"Index Count: {mesh.m_Indices?.Count ?? 0}");

        bool isFbx = item.Container.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(part => string.Equals(Path.GetExtension(part), ".fbx", StringComparison.OrdinalIgnoreCase));
        sb.AppendLine($"From FBX Container: {(isFbx ? "Yes" : "No")}");
        if (isFbx)
        {
            sb.AppendLine($"FBX Path: {item.Container}");
        }

        return sb.ToString();
    }

    public string FormatMeshPreview(Mesh mesh, AssetItem item)
    {
        var sb = new StringBuilder();
        sb.Append(FormatMeshPreviewSummary(mesh, item));

        if (Host.MeshToMaterialsCache == null || Host.MeshAssociatedRenderersCache == null || Host.MeshSourceTypesCache == null)
        {
            Dependencies.BuildAssetReferenceIndexes();
        }

        Host.MeshSourceTypesCache!.TryGetValue(mesh, out var cachedSourceTypes);
        var sourceTypes = cachedSourceTypes?.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>();
        sb.AppendLine($"Referenced By: {(sourceTypes.Count > 0 ? string.Join(", ", sourceTypes) : "None (Orphaned Mesh)")}");

        var materials = Materials.FindMaterialsForMesh(mesh);
        sb.AppendLine($"Associated Materials ({materials.Count}):");
        foreach (var mat in materials)
        {
            if (mat != null)
            {
                sb.AppendLine($"  - {mat.m_Name} (PathID: {mat.m_PathID})");
            }
        }

        Host.MeshAssociatedRenderersCache!.TryGetValue(mesh, out var associatedRenderers);
        associatedRenderers ??= new List<string>();
        if (associatedRenderers.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Associated Renderers / Filters:");
            foreach (var ar in associatedRenderers.Distinct())
            {
                sb.AppendLine($"  - {ar}");
            }
        }

        sb.AppendLine();
        var dump = mesh.Dump();
        if (dump != null)
        {
            sb.AppendLine("Mesh Serialization Structure:");
            if (dump.Length > 2000)
            {
                sb.AppendLine(dump.Substring(0, 2000));
                sb.AppendLine("...");
                sb.AppendLine("[Dump truncated: too large for side overlay. View full dump in the 'Dump' tab.]");
            }
            else
            {
                sb.AppendLine(dump);
            }
        }

        return sb.ToString();
    }

    public string FormatLazyMeshPreviewFromResolved(
        Mesh mesh,
        AssetItem item,
        IReadOnlyList<ResolvedMeshSubMeshMaterial> resolvedSlots)
    {
        var sb = new StringBuilder();
        sb.Append(FormatMeshPreviewSummary(mesh, item));

        var folderPath = Host.GetCurrentCacheFolderPath();
        var connectionsReady = Host.CanUseLazySemanticRelationCache(folderPath);
        sb.AppendLine($"Connections: {(connectionsReady ? "Complete" : "Cached (lazy backfill)")}");

        var distinctMaterials = resolvedSlots
            .Where(s => !string.IsNullOrWhiteSpace(s.MaterialAssetId))
            .GroupBy(s => s.MaterialAssetId, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        sb.AppendLine($"Associated Materials ({distinctMaterials.Count} unique across {resolvedSlots.Count} submesh slots):");
        foreach (var mat in distinctMaterials.Take(32))
        {
            var matName = !string.IsNullOrWhiteSpace(mat.MaterialName)
                ? mat.MaterialName
                : GetPreviewHandleName(mat.MaterialAssetId, "Material");
            sb.AppendLine($"  - {matName}");
        }
        if (distinctMaterials.Count > 32)
        {
            sb.AppendLine($"  ... {distinctMaterials.Count - 32:N0} more");
        }

        return sb.ToString();
    }

    public string FormatLazyMeshPreview(Mesh mesh, AssetItem item, List<Material?> materials)
    {
        var sb = new StringBuilder();
        sb.Append(FormatMeshPreviewSummary(mesh, item));

        var folderPath = Host.GetCurrentCacheFolderPath();
        var connectionsReady = Host.CanUseLazySemanticRelationCache(folderPath);
        sb.AppendLine($"Connections: {(connectionsReady ? "Complete" : "Not built yet")}");

        if (connectionsReady)
        {
            sb.AppendLine($"Associated Materials ({materials.Count}):");
            foreach (var mat in materials)
            {
                if (mat != null)
                {
                    sb.AppendLine($"  - {mat.m_Name} (PathID: {mat.m_PathID})");
                }
            }
        }
        else
        {
            sb.AppendLine("Associated Materials: waiting for final connections build.");
        }

        return sb.ToString();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        State.Dispose();
    }
}
