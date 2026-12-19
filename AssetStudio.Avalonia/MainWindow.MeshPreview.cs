using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal MeshPreviewViewModel MeshPreview => ViewModel.MeshPreview;
    private long _activeMeshBadgePreviewId;
    private string? _activeMeshBadgeSourceKind;
    private bool _activeMeshGeometryFromCache;
    private bool _activeMeshMaterialsLoading;
    private readonly HashSet<string> _activePreviewDependencyFileNames = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _activePreviewNeedsConnectionRefresh;

    private void SetActivePreviewDependencyFiles(params AssetStudio.Object?[] assets)
    {
        lock (preloaderLock)
        {
            _activePreviewDependencyFileNames.Clear();
            foreach (var asset in assets)
            {
                var fileName = asset?.assetsFile?.fileName;
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    _activePreviewDependencyFileNames.Add(fileName);
                }
            }
        }
    }

    private void AddActivePreviewDependencyFiles(IEnumerable<string?> fileNames)
    {
        lock (preloaderLock)
        {
            foreach (var fileName in fileNames)
            {
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    _activePreviewDependencyFileNames.Add(fileName);
                }
            }
        }
    }

    private void TriggerAutoRefreshActivePreviewIfNeeded()
    {
        if (!_activePreviewNeedsConnectionRefresh)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_activePreviewNeedsConnectionRefresh)
            {
                return;
            }

            if (AssetListDataGrid?.SelectedItem is AssetItem selectedAsset
                && selectedAsset.Type is ClassIDType.AnimationClip or ClassIDType.Avatar or ClassIDType.Mesh)
            {
                _activePreviewNeedsConnectionRefresh = false;
                QueuePreviewAsset(selectedAsset, immediate: true);
            }
        });
    }

    private void OnMeshPreviewGeometryLoaded(bool fromCache)
    {
        if (ShaderPreviewRendererFactory.Default.PreferredBackend is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Vulkan)
        {
            Dispatcher.UIThread.Post(async () =>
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
            }, DispatcherPriority.Render);
        }
        if (texturePreviewIdCounter != _activeMeshBadgePreviewId)
        {
            return;
        }

        _activeMeshGeometryFromCache = fromCache;
        PreviewSession.UpdateCacheBadge(
            fromCache: fromCache,
            sourceKind: _activeMeshBadgeSourceKind ?? "mesh-geometry",
            materialsLoading: _activeMeshMaterialsLoading);
        UpdatePreviewCacheBadge(
            fromCache: fromCache,
            sourceKind: _activeMeshBadgeSourceKind ?? "mesh-geometry",
            materialsLoading: _activeMeshMaterialsLoading);
    }

    internal sealed class CompositePreviewMaterialPart
    {
        public required Mesh Mesh { get; init; }
        public string? RendererAssetId { get; init; }
        public int ExpectedSubMeshCount { get; init; }
    }

    internal const string EmptyMeshPlaceholderMessage = "Empty mesh asset (0 vertices, 0 indices; no external stream referenced)";
    internal const string MissingMeshStreamErrorMessage = "Mesh contains no vertex data. Companion resource file might be missing or failed to decompress.";

    internal static bool TryGetEmptyMeshPreviewDiagnostic(Mesh mesh, out bool isMissingStreamError, out string message)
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

    private void PreviewMesh(
        AssetItem assetItem,
        Mesh m_Mesh,
        bool rebuildCandidateControls = true,
        PreviewCandidateItem? selectedCandidate = null,
        bool? preferModelGroup = null)
    {
        var effectivePreferModelGroup = preferModelGroup ?? MeshPreview.ShowFullModelGroup;
        if (rebuildCandidateControls)
        {
            QueueMeshPreviewCandidateBuild(assetItem, m_Mesh, selectedCandidate, effectivePreferModelGroup);
            return;
        }

        var token = BeginAsyncPreviewRequest(out var requestId, out var meshPreviewId);
        PreviewSession.ActivateSurface(
            PreviewSurfaceKind.Mesh3D,
            assetItem,
            isLoading: true,
            loadingStatusText: "Preparing mesh preview...");
        MeshPreview.ActiveMeshName = m_Mesh.m_Name ?? assetItem.Name;
        PreviewLabel.IsVisible = false;
        StatusStripUpdate("Preparing mesh preview...");
        if (ViewModel.Options.DisplayInfo)
        {
            SetPreviewInfoOverlay("Loading details...");
        }

        var localAssetItem = assetItem;
        var includeMeshInfo = ViewModel.Options.DisplayInfo;
        _ = Task.Run(async () =>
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

                    var emptySummary = FormatMeshPreviewSummary(m_Mesh, localAssetItem)
                        + Environment.NewLine
                        + emptyDiagnosticMessage;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (meshPreviewId != texturePreviewIdCounter || !ReferenceEquals(AssetListDataGrid.SelectedItem, localAssetItem))
                        {
                            return;
                        }

                        _activeMeshMaterialsLoading = false;
                        PreviewSession.IsLoading = false;
                        ClearPreviewCacheBadge();
                        MeshPreview.SetMeshAndRigSummary(
                            meshSummary: emptySummary,
                            associatedMaterialsSummary: emptyDiagnosticMessage,
                            meshName: m_Mesh.m_Name);
                        PreviewSession.PreviewMetadataSummary = includeMeshInfo ? emptySummary : emptyDiagnosticMessage;
                        StatusStripUpdate($"Mesh preview: {emptyDiagnosticMessage}");
                        SetPreviewInfoOverlay(includeMeshInfo ? emptySummary : emptyDiagnosticMessage);
                    });
                    return;
                }

                var meshSummary = FormatMeshPreviewSummary(m_Mesh, localAssetItem);
                var quickInfoText = includeMeshInfo
                    ? meshSummary + Environment.NewLine + "Loading material details..."
                    : string.Empty;

                // Unified PBR renderer (exact same OpenGL PBR instanced pipeline as Full-Scene 3D)
                var initialBlendWeights = TryFindInMemoryBlendShapeWeights(m_Mesh);
                var initialPart = new Services.UnifiedMeshPartInput
                {
                    Mesh = m_Mesh,
                    WorldMatrix = System.Numerics.Matrix4x4.Identity,
                    Name = m_Mesh.m_Name ?? localAssetItem.Name,
                    SourceFileName = m_Mesh.assetsFile?.fileName ?? string.Empty,
                    SubMeshSurfaces = Array.Empty<AssetStudio.Models.Scene3DResolvedSurface>(),
                    InitialBlendShapeWeights = initialBlendWeights
                };
                var initialParts = new[] { initialPart };
                var initialSnapshot = Services.UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
                    initialParts,
                    m_Mesh.m_Name ?? localAssetItem.Name);

                Dispatcher.UIThread.Post(() =>
                {
                    if (meshPreviewId != texturePreviewIdCounter || !ReferenceEquals(AssetListDataGrid.SelectedItem, localAssetItem))
                    {
                        return;
                    }

                    MeshPreview.SetMeshAndRigSummary(
                        meshSummary: meshSummary,
                        associatedMaterialsSummary: "Loading material details...",
                        meshName: m_Mesh.m_Name);
                    PreviewSession.PreviewMetadataSummary = quickInfoText;

                    if (GLPreviewControl != null)
                    {
                        currentPreviewMesh = m_Mesh;
                        _activeMeshBadgePreviewId = meshPreviewId;
                        _activeMeshBadgeSourceKind = "mesh-geometry";
                        _activeMeshGeometryFromCache = false;
                        _activeMeshMaterialsLoading = true;
                        PreviewSession.UpdateCacheBadge(fromCache: false, sourceKind: "mesh-geometry", materialsLoading: true);
                        UpdatePreviewCacheBadge(fromCache: false, sourceKind: "mesh-geometry", materialsLoading: true);
                        GLPreviewControl.LoadUnifiedAssetScene(initialSnapshot);
                        AttachInteractiveBlendShapes(initialSnapshot, initialParts, preserveMatchingWeights: false);
                        GLPreviewControl.IsVisible = true;
                        ShowPreviewGeometryControls(showBoneControls: false);
                        GLPreviewControl.Focus();
                    }

                    StatusStripUpdate("OpenGL PBR Preview | Mesh loaded | Loading materials...");
                });

                if (!IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                {
                    return;
                }

                SetActivePreviewDependencyFiles(m_Mesh);

                var cacheFolder = GetCurrentCacheFolderPath();
                string? cacheSignature = currentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder)
                    ? _sqliteCache.GetFolderSignature(currentScanResult)
                    : null;

                // Cache-first O(1) lookup via v15 MeshMaterialResolvedCache
                var resolvedSlots = TryLoadResolvedMeshMaterialsForPreview(m_Mesh);
                if (!IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                {
                    return;
                }

                var subMeshSurfaces = new List<AssetStudio.Models.Scene3DResolvedSurface>();
                string infoText;
                string materialsSummary;
                bool hasAnyMaterial;

                if (resolvedSlots.Count > 0)
                {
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
                        if (!IsPreviewRequestCurrent(requestId, meshPreviewId, token)) return;
                        if (bySubMesh.TryGetValue(s, out var resolved))
                        {
                            subMeshSurfaces.Add(BuildUnifiedPbrSurfaceFromResolvedSlot(resolved, cacheFolder, cacheSignature, m_Mesh.m_Name));
                        }
                        else
                        {
                            subMeshSurfaces.Add(new AssetStudio.Models.Scene3DResolvedSurface(
                                BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
                                TextureAssetId: string.Empty,
                                UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                                PreserveAlpha: false,
                                MaterialName: string.Empty,
                                ShadingMode: AssetStudio.Models.Scene3DShadingMode.BasicFallback));
                        }
                    }

                    var distinctNames = resolvedSlots
                        .Where(s => !string.IsNullOrWhiteSpace(s.MaterialAssetId))
                        .Select(s => !string.IsNullOrWhiteSpace(s.MaterialName)
                            ? s.MaterialName
                            : GetPreviewHandleName(s.MaterialAssetId, "Material"))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    hasAnyMaterial = distinctNames.Count > 0;
                    materialsSummary = $"Associated Materials ({distinctNames.Count}): {string.Join(", ", distinctNames.Take(20))}"
                        + (distinctNames.Count > 20 ? $" (+{distinctNames.Count - 20} more)" : string.Empty);
                    infoText = includeMeshInfo
                        ? FormatLazyMeshPreviewFromResolved(m_Mesh, localAssetItem, resolvedSlots)
                        : string.Empty;
                    _activePreviewNeedsConnectionRefresh = false;
                }
                else
                {
                    var allMaterials = FindMaterialsForMeshPreview(m_Mesh, cancellationToken: token);
                    if (!allMaterials.Any(m => m != null))
                    {
                        EnsureMeshPreviewDependenciesLoaded(m_Mesh, token);
                        allMaterials = FindMaterialsForMeshPreview(m_Mesh, cancellationToken: token);
                    }

                    if (!IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                    {
                        return;
                    }

                    int slotCount = Math.Max(m_Mesh.m_SubMeshes?.Length ?? 0, allMaterials.Count);
                    if (slotCount <= 0 && m_Mesh.m_Indices?.Count > 0)
                    {
                        slotCount = 1;
                    }

                    for (int s = 0; s < slotCount; s++)
                    {
                        if (!IsPreviewRequestCurrent(requestId, meshPreviewId, token)) return;
                        var mat = s < allMaterials.Count ? allMaterials[s] : null;
                        if (mat != null)
                        {
                            subMeshSurfaces.Add(ResolveUnifiedPbrSurfaceForMaterial(mat, cacheFolder, cacheSignature, m_Mesh.m_Name));
                        }
                        else
                        {
                            subMeshSurfaces.Add(new AssetStudio.Models.Scene3DResolvedSurface(
                                BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
                                TextureAssetId: string.Empty,
                                UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                                PreserveAlpha: false,
                                MaterialName: string.Empty,
                                ShadingMode: AssetStudio.Models.Scene3DShadingMode.BasicFallback));
                        }
                    }

                    hasAnyMaterial = allMaterials.Any(m => m != null);
                    infoText = includeMeshInfo
                        ? assetsManager.LazyLoading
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
                    _activePreviewNeedsConnectionRefresh = !hasAnyMaterial && assetsManager.LazyLoading && !CanUseLazySemanticRelationCache(cacheFolder);
                }

                var pbrPart = new Services.UnifiedMeshPartInput
                {
                    Mesh = m_Mesh,
                    WorldMatrix = System.Numerics.Matrix4x4.Identity,
                    Name = m_Mesh.m_Name ?? localAssetItem.Name,
                    SourceFileName = m_Mesh.assetsFile?.fileName ?? string.Empty,
                    SubMeshSurfaces = subMeshSurfaces,
                    InitialBlendShapeWeights = initialBlendWeights
                };
                var pbrParts = new[] { pbrPart };
                var pbrSnapshot = Services.UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(
                    pbrParts,
                    m_Mesh.m_Name ?? localAssetItem.Name);

                var hasTextures = pbrSnapshot.UniqueTextureCount > 0;
                var loadedSnapshotReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (!IsPreviewRequestCurrent(requestId, meshPreviewId, token) || !ReferenceEquals(AssetListDataGrid.SelectedItem, localAssetItem))
                        {
                            return;
                        }

                        MeshPreview.SetMeshAndRigSummary(
                            meshSummary: meshSummary,
                            associatedMaterialsSummary: materialsSummary,
                            meshName: m_Mesh.m_Name);
                        PreviewSession.PreviewMetadataSummary = infoText;
                        PreviewSession.IsLoading = false;

                        if (GLPreviewControl != null)
                        {
                            currentPreviewMesh = m_Mesh;
                            _lastPreviewMeshUnifiedSurfaces = subMeshSurfaces;
                            GLPreviewControl.LoadUnifiedAssetScene(pbrSnapshot, preserveCamera: true);
                            AttachInteractiveBlendShapes(pbrSnapshot, pbrParts, preserveMatchingWeights: true);
                            GLPreviewControl.IsVisible = true;
                            BuildMeshMaterialControlsFromUnifiedSurfaces(subMeshSurfaces);
                            ShowPreviewGeometryControls(showBoneControls: false);
                            GLPreviewControl.Focus();
                        }

                        _activeMeshMaterialsLoading = false;
                        UpdatePreviewCacheBadge(
                            fromCache: _activeMeshGeometryFromCache,
                            sourceKind: _activeMeshBadgeSourceKind ?? "mesh-geometry",
                            materialsLoading: false);

                        StatusStripUpdate(hasTextures
                            ? $"OpenGL PBR Preview | {pbrSnapshot.UniqueTextureCount} PBR texture(s) | 'Ctrl W'=Wireframe | 'Ctrl S'=Textured/Shaded"
                            : "OpenGL PBR Preview | No texture found for this mesh | 'Ctrl W'=Wireframe");
                    }
                    finally
                    {
                        loadedSnapshotReady.TrySetResult(true);
                    }
                });

                if (hasTextures)
                {
                    try
                    {
                        await loadedSnapshotReady.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                    }

                    if (IsPreviewRequestCurrent(requestId, meshPreviewId, token))
                    {
                        StreamSnapshotTexturesToGpu(
                            pbrSnapshot,
                            shouldCancel: () => IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, meshPreviewId, token));
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Error, $"Mesh preview failed for {localAssetItem.Name}: {ex.Message}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsPreviewRequestCurrent(requestId, meshPreviewId, token) && ReferenceEquals(AssetListDataGrid.SelectedItem, localAssetItem))
                    {
                        _activeMeshMaterialsLoading = false;
                        PreviewSession.IsLoading = false;
                        ClearPreviewCacheBadge();
                        StatusStripUpdate($"Mesh preview error: {ex.Message}");
                        SetPreviewInfoOverlay($"Failed to load mesh: {ex.Message}");
                    }
                });
            }
        }, token);
    }

    private void QueueLoadMaterialsForUnifiedMeshPreviewAsync(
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

    private void QueueLoadMaterialsForUnifiedMeshPreviewAsync(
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
        var token = BeginAsyncPreviewRequest(out var requestId, out _);
        _ = Task.Run(() =>
        {
            try
            {
                if (token.IsCancellationRequested || !_previewRequestCoordinator.IsCurrent(requestId) || expectedPreviewId != texturePreviewIdCounter)
                {
                    return;
                }

                var allSlotSpecs = new List<(string MaterialName, global::OpenTK.Mathematics.Vector4 BaseColor)>();
                var allResolvedSurfaces = new List<AssetStudio.Models.Scene3DResolvedSurface>();
                var allSubMeshTextureIds = new List<string?>();
                var allSubMeshPreserveAlpha = new List<bool>();
                var allSubMeshEyeMaterialIds = new List<string?>();
                var fallbackTexturesBySlot = new Dictionary<int, Texture2D>();

                var cacheFolder = GetCurrentCacheFolderPath();
                string? cacheSignature = currentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder)
                    ? _sqliteCache.GetFolderSignature(currentScanResult)
                    : null;
                var defaultSkinnedSurface = new AssetStudio.Models.Scene3DResolvedSurface(
                    BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
                    TextureAssetId: string.Empty,
                    UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                    PreserveAlpha: false,
                    MaterialName: string.Empty,
                    ShadingMode: AssetStudio.Models.Scene3DShadingMode.BasicFallback);

                for (var partIdx = 0; partIdx < partsSnapshot.Length; partIdx++)
                {
                    if (token.IsCancellationRequested || expectedPreviewId != texturePreviewIdCounter)
                    {
                        return;
                    }

                    var part = partsSnapshot[partIdx];
                    var mesh = part.Mesh;
                    var resolvedPartSlots = TryLoadResolvedMeshMaterialsForPreview(mesh, part.RendererAssetId);
                    if (token.IsCancellationRequested || expectedPreviewId != texturePreviewIdCounter)
                    {
                        return;
                    }

                    if (resolvedPartSlots.Count > 0)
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
                                var pbrSurf = BuildUnifiedPbrSurfaceFromResolvedSlot(resolved, cacheFolder, cacheSignature, mesh.m_Name);
                                allResolvedSurfaces.Add(pbrSurf);
                                var matName = !string.IsNullOrWhiteSpace(pbrSurf.MaterialName)
                                    ? pbrSurf.MaterialName
                                    : !string.IsNullOrWhiteSpace(resolved.MaterialName)
                                        ? resolved.MaterialName
                                        : !string.IsNullOrWhiteSpace(resolved.MaterialAssetId)
                                            ? GetPreviewHandleName(resolved.MaterialAssetId, "Material")
                                            : "No Material";
                                allSlotSpecs.Add((matName, new global::OpenTK.Mathematics.Vector4(
                                    ClampPreviewColor(pbrSurf.BaseColor.X),
                                    ClampPreviewColor(pbrSurf.BaseColor.Y),
                                    ClampPreviewColor(pbrSurf.BaseColor.Z),
                                    ClampPreviewColor(pbrSurf.BaseColor.W))));
                                allSubMeshTextureIds.Add(string.IsNullOrWhiteSpace(pbrSurf.TextureAssetId)
                                    ? (string.IsNullOrWhiteSpace(resolved.MainTextureAssetId) ? null : resolved.MainTextureAssetId)
                                    : pbrSurf.TextureAssetId);
                                allSubMeshPreserveAlpha.Add(pbrSurf.PreserveAlpha || ShouldPreserveResolvedSlotTextureAlphaForPreview(resolved, mesh.m_Name));
                                allSubMeshEyeMaterialIds.Add(IsEyeIrisSlotName(resolved.MainTextureSlotName) && !string.IsNullOrWhiteSpace(resolved.MaterialAssetId)
                                    ? resolved.MaterialAssetId
                                    : null);
                            }
                            else
                            {
                                allResolvedSurfaces.Add(defaultSkinnedSurface);
                                allSlotSpecs.Add(("No Material", global::OpenTK.Mathematics.Vector4.One));
                                allSubMeshTextureIds.Add(null);
                                allSubMeshPreserveAlpha.Add(IsDecalMeshOrObjectName(mesh.m_Name));
                                allSubMeshEyeMaterialIds.Add(null);
                            }
                        }
                    }
                    else
                    {
                        var materials = FindMaterialsForMeshPreview(mesh, part.RendererAssetId, token);
                        if (!materials.Any(m => m != null))
                        {
                            EnsureMeshPreviewDependenciesLoaded(mesh, token);
                            materials = FindMaterialsForMeshPreview(mesh, part.RendererAssetId, token);
                        }

                        if (token.IsCancellationRequested || expectedPreviewId != texturePreviewIdCounter)
                        {
                            return;
                        }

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
                                ? ResolveUnifiedPbrSurfaceForMaterial(mat, cacheFolder, cacheSignature, mesh.m_Name)
                                : defaultSkinnedSurface;
                            allResolvedSurfaces.Add(pbrSurf);

                            var matName = string.IsNullOrEmpty(mat?.m_Name) ? "No Material" : mat!.m_Name;
                            allSlotSpecs.Add((matName, GetMeshMaterialBaseColor(mat)));
                            var tex = pbrSurf.DirectTexture ?? (mat != null ? FindTextureForMaterial(mat) : null);
                            var texKey = !string.IsNullOrWhiteSpace(pbrSurf.TextureAssetId)
                                ? pbrSurf.TextureAssetId
                                : (tex != null ? GetPreviewObjectKey(tex) : null);
                            var preserveAlpha = pbrSurf.PreserveAlpha || IsDecalMeshOrObjectName(mesh.m_Name) || ShouldPreserveMaterialTextureAlpha(mat);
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
                            var eyeMatId = mat != null && IsEyeIrisSlotName(MaterialPreviewBuilder.SelectMainTextureSlotName(ResolveMaterialForPreview(mat) ?? mat))
                                ? GetPreviewObjectKey(mat)
                                : null;
                            allSubMeshEyeMaterialIds.Add(eyeMatId);
                        }
                    }
                }

                if (expectedPreviewId != texturePreviewIdCounter)
                {
                    return;
                }

                BuildDeduplicatedPreviewTexturesByAssetIds(
                    allSubMeshTextureIds,
                    () => token.IsCancellationRequested || expectedPreviewId != texturePreviewIdCounter,
                    out var uniqueTextures,
                    out var uniqueWidths,
                    out var uniqueHeights,
                    out var subMeshToTextureIndex,
                    out var loadedTextureFiles,
                    allSubMeshPreserveAlpha,
                    allSubMeshEyeMaterialIds);

                if (fallbackTexturesBySlot.Count > 0)
                {
                    foreach (var kvp in fallbackTexturesBySlot)
                    {
                        if (expectedPreviewId != texturePreviewIdCounter)
                        {
                            return;
                        }

                        var mappedIdx = kvp.Key < subMeshToTextureIndex.Length ? subMeshToTextureIndex[kvp.Key] : -1;
                        if (mappedIdx >= 0 && mappedIdx < uniqueTextures.Count && uniqueTextures[mappedIdx] == null)
                        {
                            try
                            {
                                var preserveAlpha = kvp.Key < allSubMeshPreserveAlpha.Count && allSubMeshPreserveAlpha[kvp.Key];
                                using var previewImg = LoadTexturePreviewThumbnail(kvp.Value, MaxCachedPreviewTextureDimension);
                                var rgba = ConvertPreviewImageToRgbaBytes(previewImg, out var tw, out var th, preserveAlpha);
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
                }

                // Decode secondary PBR maps (Normal, Mask, Emission) per submesh for skinned Avatar / AnimationClip PBR shading
                var secondaryMaps = new List<(int SlotIndex, byte[]? NormalRgba, int NormalW, int NormalH, byte[]? MaskRgba, int MaskW, int MaskH, byte[]? EmissionRgba, int EmissionW, int EmissionH)>();
                var secondaryRgbaCache = new Dictionary<string, (byte[]? Rgba, int W, int H)>(StringComparer.Ordinal);

                (byte[]? Rgba, int W, int H) DecodeSecondaryMap(string? assetId, Texture2D? directTex, bool preserveAlpha)
                {
                    if (string.IsNullOrWhiteSpace(assetId) && directTex == null)
                    {
                        return (null, 0, 0);
                    }

                    string key = !string.IsNullOrWhiteSpace(assetId)
                        ? $"{assetId}:{(preserveAlpha ? 1 : 0)}"
                        : $"direct:{GetPreviewObjectKey(directTex)}:{(preserveAlpha ? 1 : 0)}";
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
                            var h = assetsManager.ProjectIndex?.GetHandle(assetId);
                            if (h != null)
                            {
                                texObj = (h.RealObject ?? ResolveSemanticRelationHandleForPreview(h)) as Texture2D;
                            }
                        }
                        if (texObj != null)
                        {
                            using var previewImg = LoadTexturePreviewThumbnail(texObj, Math.Min(MaxCachedPreviewTextureDimension, 512));
                            var rgba = ConvertPreviewImageToRgbaBytes(previewImg, out var tw, out var th, preserveAlpha);
                            if (rgba != null && tw > 0 && th > 0)
                            {
                                decoded = (rgba, tw, th);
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
                    if (expectedPreviewId != texturePreviewIdCounter)
                    {
                        return;
                    }

                    var surf = allResolvedSurfaces[slotIdx];
                    var normal = DecodeSecondaryMap(surf.NormalTextureAssetId, surf.DirectNormalTexture, preserveAlpha: true);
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
                }

                if (expectedPreviewId != texturePreviewIdCounter)
                {
                    return;
                }

                if (loadedTextureFiles.Count > 0)
                {
                    AddActivePreviewDependencyFiles(loadedTextureFiles);
                }

                var hasAnyTexture = uniqueTextures.Any(t => t != null);
                var hasAnyNamedMaterial = allSlotSpecs.Any(s => !string.Equals(s.MaterialName, "No Material", StringComparison.Ordinal));

                Dispatcher.UIThread.Post(() =>
                {
                    if (IsWindowClosingOrClosed
                        || token.IsCancellationRequested
                        || expectedPreviewId != texturePreviewIdCounter
                        || (expectedPrimaryMesh != null && !ReferenceEquals(currentPreviewMesh, expectedPrimaryMesh))
                        || (expectedSelectedAsset != null && !ReferenceEquals(AssetListDataGrid?.SelectedItem, expectedSelectedAsset)))
                    {
                        return;
                    }

                    if (GLPreviewControl == null)
                    {
                        return;
                    }

                    // Apply textures asynchronously without resetting animation playback frame/timer.
                    if (hasAnyTexture)
                    {
                        GLPreviewControl.ApplyMeshTextures(expectedPrimaryMesh, uniqueTextures, uniqueWidths, uniqueHeights, subMeshToTextureIndex);
                    }

                    if (allResolvedSurfaces.Count > 0)
                    {
                        GLPreviewControl.ApplySkinnedMeshPbrMetadata(
                            expectedPrimaryMesh,
                            allResolvedSurfaces,
                            secondaryMaps.Count > 0 ? secondaryMaps : null);
                    }

                    if (allResolvedSurfaces.Count > 0 && (hasAnyTexture || hasAnyNamedMaterial))
                    {
                        BuildMeshMaterialControlsFromUnifiedSurfaces(allResolvedSurfaces);
                    }
                    else if (allSlotSpecs.Count > 0 && (hasAnyTexture || hasAnyNamedMaterial))
                    {
                        BuildMeshMaterialControlsFromSlotSpecs(allSlotSpecs);
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Best-effort material/texture enrichment for Avatar and AnimationClip previews.
            }
        }, token);
    }

    private static string GetPreviewObjectKey(AssetStudio.Object? asset)
    {
        return asset?.assetsFile != null
            ? AssetHandle.BuildUniqueID(asset.assetsFile, asset.m_PathID)
            : asset != null
                ? $"runtime:{asset.GetType().Name}:{asset.m_PathID}"
                : string.Empty;
    }

    private static bool AreSamePreviewObject(AssetStudio.Object? left, AssetStudio.Object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        var leftKey = GetPreviewObjectKey(left);
        var rightKey = GetPreviewObjectKey(right);
        return !string.IsNullOrEmpty(leftKey)
            && !string.IsNullOrEmpty(rightKey)
            && string.Equals(leftKey, rightKey, StringComparison.Ordinal);
    }

    private AssetStudio.Object? ResolvePreviewCandidateAsset(string? assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
        {
            return null;
        }

        var handle = assetsManager.ProjectIndex.GetHandle(assetId);
        return handle == null ? null : ResolveSemanticRelationHandleForPreview(handle);
    }

    private Mesh? ResolveMeshPreviewCandidate(string? meshId)
    {
        return ResolvePreviewCandidateAsset(meshId) as Mesh;
    }

    private Avatar? ResolveAvatarPreviewCandidate(string? avatarId)
    {
        return ResolvePreviewCandidateAsset(avatarId) as Avatar;
    }

    private string GetPreviewHandleName(string assetId, string fallbackName)
    {
        var handle = string.IsNullOrWhiteSpace(assetId) ? null : assetsManager.ProjectIndex.GetHandle(assetId);
        return !string.IsNullOrWhiteSpace(handle?.Name) ? handle!.Name : fallbackName;
    }

    private static HashSet<string> GetPathTokens(string path)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = path.Split(new[] { '/', '\\', '_', '.', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part.Length > 2 &&
                !string.Equals(part, "fbx", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(part, "mat", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(part, "assets", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(part, "models", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(part, "materials", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add(part);
            }
        }
        return tokens;
    }

    private static global::OpenTK.Mathematics.Vector2[]? BuildMeshPreviewUvs(Mesh mesh)
    {
        var componentCount = GetMeshPreviewUvComponentCount(mesh.m_UV0, mesh.m_VertexCount);
        if (componentCount < 2)
        {
            return null;
        }

        var uvs = new global::OpenTK.Mathematics.Vector2[mesh.m_VertexCount];
        for (int i = 0; i < mesh.m_VertexCount; i++)
        {
            var offset = i * componentCount;
            uvs[i] = new global::OpenTK.Mathematics.Vector2(mesh.m_UV0[offset], mesh.m_UV0[offset + 1]);
        }

        return uvs;
    }

    private static int GetMeshPreviewUvComponentCount(float[]? uv, int vertexCount)
    {
        if (uv == null || vertexCount <= 0 || uv.Length < vertexCount * 2 || uv.Length % vertexCount != 0)
        {
            return 0;
        }

        var componentCount = uv.Length / vertexCount;
        return componentCount is >= 2 and <= 4 ? componentCount : 0;
    }

    private string FormatMeshPreviewSummary(Mesh mesh, AssetItem item)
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

    private string FormatMeshPreview(Mesh mesh, AssetItem item)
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

        if (meshToMaterialsCache == null || meshAssociatedRenderersCache == null || meshSourceTypesCache == null)
        {
            BuildAssetReferenceIndexes();
        }

        meshSourceTypesCache!.TryGetValue(mesh, out var cachedSourceTypes);
        var sourceTypes = cachedSourceTypes?.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>();
        sb.AppendLine($"Referenced By: {(sourceTypes.Count > 0 ? string.Join(", ", sourceTypes) : "None (Orphaned Mesh)")}");

        var materials = FindMaterialsForMesh(mesh);
        sb.AppendLine($"Associated Materials ({materials.Count}):");
        foreach (var mat in materials)
        {
            if (mat != null)
            {
                sb.AppendLine($"  - {mat.m_Name} (PathID: {mat.m_PathID})");
            }
        }

        meshAssociatedRenderersCache!.TryGetValue(mesh, out var associatedRenderers);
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

    private string FormatLazyMeshPreviewFromResolved(
        Mesh mesh,
        AssetItem item,
        IReadOnlyList<ResolvedMeshSubMeshMaterial> resolvedSlots)
    {
        var sb = new StringBuilder();
        sb.Append(FormatMeshPreviewSummary(mesh, item));

        var folderPath = GetCurrentCacheFolderPath();
        var connectionsReady = CanUseLazySemanticRelationCache(folderPath);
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

    private string FormatLazyMeshPreview(Mesh mesh, AssetItem item, List<Material?> materials)
    {
        var sb = new StringBuilder();
        sb.Append(FormatMeshPreviewSummary(mesh, item));

        var folderPath = GetCurrentCacheFolderPath();
        var connectionsReady = CanUseLazySemanticRelationCache(folderPath);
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
}
