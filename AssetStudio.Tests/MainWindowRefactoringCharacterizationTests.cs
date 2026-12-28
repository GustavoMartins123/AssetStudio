#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.MeshPreview;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.ProjectStorage;
using SkiaSharp;
using Xunit;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;
using UnityColor = AssetStudio.Color;

namespace AssetStudio.Tests;

public sealed class MainWindowRefactoringCharacterizationTests
{
    private const string BundleFixtureRelativePath = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string StandaloneFixtureRelativePath = "2022.3/player-mono/sharedassets0.assets";

    private static readonly Regex MainWindowCodeRefRegex = new(
        @"\bMainWindow\.",
        RegexOptions.CultureInvariant);

    private static readonly Regex AvaloniaUsingRegex = new(
        @"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    [Fact]
    public async Task Flow1_ProjectLoadSqliteIndexAndLazySafeModeLifecycle_CompletesAndReclaimsCleanly()
    {
        using var temp = new TempTestDir("char-flow1-");
        var projectDir = Path.Combine(temp.Root, "GameProject");
        var cacheDir = Path.Combine(temp.Root, "IndexCache");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(cacheDir);

        var bundlePath = Path.Combine(projectDir, "fixture.unity3d");
        File.Copy(UnityFixtureCorpus.File(BundleFixtureRelativePath), bundlePath, overwrite: true);

        var scanResult = ProjectScanner.ScanFolder(projectDir);
        Assert.NotEmpty(scanResult.Files);

        using var coordinator = new ProjectSessionCoordinatorService();
        var progressStages = new ConcurrentQueue<string>();
        var progressSink = new DelegateOperationProgressSink(s => progressStages.Enqueue(s.Stage));

        AssetsManager? firstManager = null;
        SQLiteProjectIndexCache? firstCache = null;

        var firstOutcome = await coordinator.RunSessionLoadAsync(
            projectDir,
            activation =>
            {
                firstCache = activation.Resources.Track(new SQLiteProjectIndexCache(cacheDir));
                firstManager = activation.Resources.Track(new AssetsManager
                {
                    LazyLoading = true,
                    AutoLoadExternalDependencies = false,
                    AutoLoadCatalogDependencies = false,
                    ProjectRoot = projectDir
                });

                activation.ReportProgress(1, 3, "Scanning", projectDir);
                firstManager.LoadFiles(bundlePath);
                Assert.True(firstManager.ProjectIndex.Count > 0);
                // Lazy/safe mode indexes into ProjectIndex without eagerly materializing SerializedFile objects into RAM.
                Assert.NotEmpty(firstManager.assetsFileList);
                Assert.All(firstManager.assetsFileList, sf => Assert.Empty(sf.Objects));

                var runningUpdate = ProjectLoadingService.CreateStepProgressUpdate("running", 1, 2, bundlePath);
                ProjectLoadingService.TrySaveIndexingProgress(firstCache, new[] { projectDir }, scanResult, runningUpdate);
                Assert.False(ProjectLoadingService.HasCompletedLazyConnectionBuild(firstCache, projectDir, scanResult));

                var firstHandle = firstManager.ProjectIndex.MaterializeHandle(0);
                var secondHandle = firstManager.ProjectIndex.Count > 1
                    ? firstManager.ProjectIndex.MaterializeHandle(1)
                    : firstHandle;
                var relations = new SemanticAssetRelations();
                relations.SourceFiles.Add(new SemanticSourceFileEntry(Path.GetFileName(bundlePath), bundlePath, "6000.5", firstManager.ProjectIndex.Count));
                relations.AssetEdges.Add(new SemanticAssetEdgeRelation(
                    firstHandle.UniqueID,
                    "PPtr",
                    "m_GameObject",
                    0,
                    secondHandle.UniqueID,
                    sourceFileId: 0,
                    sourcePathId: firstHandle.PathID,
                    targetFileId: 0,
                    targetPathId: secondHandle.PathID,
                    isResolved: true));
                Assert.True(ProjectLoadingService.TrySaveSemanticRelations(firstCache, projectDir, scanResult, relations, replaceExisting: true));

                var connDone = ProjectLoadingService.CreateStepProgressUpdate("connections_completed", 2, 2, bundlePath);
                ProjectLoadingService.TrySaveIndexingProgress(firstCache, new[] { projectDir }, scanResult, connDone);
                Assert.True(ProjectLoadingService.HasCompletedLazyConnectionBuild(firstCache, projectDir, scanResult));
                Assert.True(ProjectLoadingService.CanUseLazySemanticRelationCache(firstCache, projectDir, scanResult));

                var structDone = ProjectLoadingService.CreateStepProgressUpdate("structure_completed", 2, 2, "Ready");
                ProjectLoadingService.TrySaveIndexingProgress(firstCache, new[] { projectDir }, scanResult, structDone);
                Assert.True(ProjectLoadingService.HasCompletedLazyStructureBuild(firstCache, projectDir, scanResult));

                var handles = new AssetHandle[firstManager.ProjectIndex.Count];
                for (var i = 0; i < handles.Length; i++)
                {
                    handles[i] = firstManager.ProjectIndex.MaterializeHandle(i);
                }

                var pathIdMap = new Dictionary<string, AssetItem>(StringComparer.Ordinal);
                var objMap = new Dictionary<AssetStudio.Object, AssetItem>();
                var exportables = new List<AssetItem>();
                var newExportables = new List<AssetItem>();
                ProjectLoadingService.BuildLazyAssetItemsBackground(
                    handles,
                    displayAllChecked: true,
                    pathIdMap,
                    objMap,
                    exportables,
                    newExportables);

                activation.ReportProgress(3, 3, "Indexed", projectDir);
                return Task.FromResult(exportables.Count);
            },
            progressSink);

        Assert.True(firstOutcome.IsCompleted, string.Join(" | ", firstOutcome.Diagnostics.Select(d => d.Message)));
        Assert.True(firstOutcome.Value > 0);
        Assert.True(coordinator.HasActiveSession);
        Assert.Contains("Starting", progressStages);
        Assert.Contains("Scanning", progressStages);
        Assert.Contains("Completed", progressStages);

        // Superseding with a second project session cancels and disposes the first session deterministically.
        var switchStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTask = coordinator.RunSessionLoadAsync(
            "project-b-superseded",
            async activation =>
            {
                switchStarted.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(10), activation.CancellationToken).ConfigureAwait(false);
                return 0;
            });

        await switchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var thirdOutcome = await coordinator.RunSessionLoadAsync(
            "project-c-winner",
            _ => Task.FromResult(1));
        var secondOutcome = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(secondOutcome.IsCancelled);
        Assert.True(thirdOutcome.IsCompleted);
        Assert.Equal("project-c-winner", coordinator.ActiveProjectKey);

        coordinator.TeardownCurrentSession();
        Assert.False(coordinator.HasActiveSession);
        Assert.NotNull(firstManager);
        Assert.Empty(firstManager!.assetsFileList);

        var reclaim = ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(
            clearSharedCaches: true,
            trimOsWorkingSet: false);
        Assert.True(reclaim.ManagedHeapBytesAfter > 0);
        Assert.False(reclaim.TrimmedOsWorkingSet);
    }

    [Fact]
    public async Task Flow2_PreviewResolutionAndTransitionStateMachine_RejectsStaleCompletionsWithZeroDoubleDispose()
    {
        using var coordinator = new PreviewResolutionCoordinatorService();
        using var requestGate = new AsyncPreviewRequestCoordinator();
        using var previewVm = new PreviewSessionViewModel(dispatchToUi: static action => action());

        var resourcesByIndex = new ConcurrentDictionary<int, TrackingDisposable>();
        var appliedDisplays = new ConcurrentQueue<(int Index, string Title)>();

        const int totalRequests = 16;
        var tasks = new Task<OperationExecutionResult<string>>[totalRequests];

        for (var i = 0; i < totalRequests; i++)
        {
            var index = i;
            var isFinal = index == totalRequests - 1;
            var assetKey = $"bundle0.assets#{1000 + index}";
            var surfaceKind = (index % 4) switch
            {
                0 => PreviewSurfaceKind.Texture,
                1 => PreviewSurfaceKind.Mesh3D,
                2 => PreviewSurfaceKind.Audio,
                _ => PreviewSurfaceKind.Text
            };

            tasks[index] = coordinator.ResolveLatestAsync(
                assetKey,
                async ctx =>
                {
                    var resource = new TrackingDisposable($"preview-res-{index}");
                    if (ctx.Resources.TryTrack(resource))
                    {
                        resourcesByIndex[index] = resource;
                    }

                    var (applied, _, resultText) = await requestGate.RunLatestAsync(
                        async (_, token) =>
                        {
                            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken, token);
                            if (!isFinal)
                            {
                                await Task.Delay(TimeSpan.FromSeconds(5), linked.Token).ConfigureAwait(false);
                            }

                            linked.Token.ThrowIfCancellationRequested();
                            return $"Rendered:{assetKey}";
                        },
                        (_, payload) =>
                        {
                            if (coordinator.IsCurrent(ctx.Generation))
                            {
                                var asset = CreateSyntheticAssetItem($"Asset_{index}", ClassIDType.TextAsset, 1000 + index);
                                previewVm.ShowTextPreview(payload, surfaceKind, asset);
                                previewVm.UpdateCacheBadge(fromCache: true, sourceKind: "mesh");
                                appliedDisplays.Enqueue((index, payload));
                            }
                        }).ConfigureAwait(false);

                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    if (!applied)
                    {
                        throw new OperationCanceledException(ctx.CancellationToken);
                    }

                    return resultText ?? string.Empty;
                });
        }

        var outcomes = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

        // All 15 superseded requests are cancelled and their tracked resources are disposed exactly once.
        for (var i = 0; i < totalRequests - 1; i++)
        {
            Assert.True(outcomes[i].IsCancelled, $"Expected request {i} to be cancelled.");
            if (resourcesByIndex.TryGetValue(i, out var staleRes))
            {
                Assert.Equal(1, staleRes.DisposeCount);
            }
        }

        // Only the final request wins and displays on PreviewSessionViewModel.
        var winner = outcomes[^1];
        Assert.True(winner.IsCompleted);
        Assert.Equal($"Rendered:bundle0.assets#{1000 + totalRequests - 1}", winner.Value);
        Assert.Equal($"Asset_{totalRequests - 1}", previewVm.ActiveAsset?.Name);
        Assert.Equal($"Rendered:bundle0.assets#{1000 + totalRequests - 1}", previewVm.TextContent);
        Assert.Equal("Cached Mesh", previewVm.CacheBadgeText);
        Assert.True(previewVm.IsCacheBadgeVisible);
        Assert.All(appliedDisplays, entry => Assert.Equal(totalRequests - 1, entry.Index));

        var winnerResource = resourcesByIndex[totalRequests - 1];
        Assert.Equal(0, winnerResource.DisposeCount);

        // ClearPreview transitions to None and disposes winning resource exactly once (idempotent on repeat).
        coordinator.ClearActivePreview();
        coordinator.ClearActivePreview();
        previewVm.ClearPreview();

        Assert.Equal(1, winnerResource.DisposeCount);
        Assert.Equal(PreviewSurfaceKind.None, previewVm.ActiveKind);
        Assert.Null(previewVm.ActiveAsset);
        Assert.False(previewVm.IsCacheBadgeVisible);

        // PreviewScope rejects late resource acquisition after disposal and disposes late resource once.
        using var scope = new PreviewScope("tex-preview", "bundle0.assets#99", generationId: 1, PreviewSurfaceKind.Texture);
        var tracked = scope.AcquireResource(new TrackingDisposable("tex-buffer"), estimatedManagedBytes: 1024, estimatedGpuBytes: 4096);
        Assert.Equal(1024, scope.EstimatedManagedBytes);
        Assert.Equal(4096, scope.EstimatedGpuBytes);

        scope.Dispose();
        scope.Dispose();
        Assert.Equal(1, tracked.DisposeCount);
        Assert.Equal(0, scope.EstimatedManagedBytes);
        Assert.Equal(0, scope.EstimatedGpuBytes);

        var lateResource = new TrackingDisposable("late-buffer");
        Assert.False(scope.TryAcquireResource(lateResource));
        Assert.Equal(1, lateResource.DisposeCount);
    }

    [Fact]
    public void Flow3_WorkspaceTabSwitchingPerTabIsolationAndTabDisposal_PreservesSharedResources()
    {
        using var temp = new TempTestDir("char-flow3-");
        using var root = CreateIsolatedCompositionRoot(temp.Root);
        using var projectSession = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "tab-isolation-project",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "cache")
        });

        var sharedResource = new TrackingDisposable("shared-project-resource");
        projectSession.TrackResource(sharedResource);

        using var workspace = root.CreateWorkspaceScope(projectSession: projectSession);
        using var mainVm = root.CreateMainWindowViewModel(workspace, projectSession);

        var tab1Context = new WorkspaceTabContext
        {
            TabId = "tab-alpha",
            ContentKind = WorkspaceTabContentKind.Asset,
            Title = "HeroMesh",
            AssetUniqueId = "sharedassets0.assets#101",
            PathId = 101,
            AssetType = "Mesh",
            AssetTypeId = (int)ClassIDType.Mesh,
            SerializedFileName = "sharedassets0.assets",
            ActiveLeftTab = WorkspaceLeftTab.AssetList,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = "hero"
        };
        var tab2Context = new WorkspaceTabContext
        {
            TabId = "tab-beta",
            ContentKind = WorkspaceTabContentKind.Scene3D,
            Title = "Level01",
            ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
            ActiveRightTab = WorkspaceRightTab.References,
            SearchQuery = "terrain",
            Scene3DState = new WorkspaceTabScene3DState
            {
                SceneTitle = "Level01",
                SceneSerializedFileName = "level0",
                HasCameraPose = true,
                CameraPosX = 12f,
                CameraPosY = 4.5f,
                CameraPosZ = -8f,
                CameraYaw = 1.25f,
                CameraPitch = -0.35f,
                CameraMoveSpeed = 16.0
            }
        };

        var tabScopeA = workspace.CreateTabScope("tab-alpha", tab1Context);
        tabScopeA.AssetListScrollOffset = 240.5;
        tabScopeA.SceneTreeScrollOffset = 18.0;
        tabScopeA.ExpandedHierarchyNodeIds.Add("root/hero");
        tabScopeA.InspectorState.SelectedClassTypes.Add(ClassIDType.Mesh);
        tabScopeA.InspectorState.SortColumn = "Name";
        tabScopeA.InspectorState.SortDescending = true;
        tabScopeA.AnimationState.ActiveClipUniqueId = "sharedassets0.assets#500";
        tabScopeA.AnimationState.CurrentTimeSeconds = 1.35;
        tabScopeA.AnimationState.BlendShapeWeights["Blink"] = 0.75f;
        tabScopeA.ActiveDockedEditorKind = "Material";
        tabScopeA.ActiveDockedEditorTargetId = "sharedassets0.assets#300";
        tabScopeA.HasUnsavedDockedEditorChanges = true;
        var tabAPreviewRes = tabScopeA.BeginPreview("mesh-preview", "sharedassets0.assets#101", PreviewSurfaceKind.Mesh3D)
            .AcquireResource(new TrackingDisposable("tabA-preview-res"));

        var tabScopeB = workspace.CreateTabScope("tab-beta", tab2Context);
        tabScopeB.AssetListScrollOffset = 910.0;
        tabScopeB.SceneTreeScrollOffset = 412.25;
        tabScopeB.ExpandedHierarchyNodeIds.Add("world/terrain/chunk0");
        tabScopeB.InspectorState.SelectedClassTypes.Add(ClassIDType.Texture2D);
        tabScopeB.InspectorState.SortColumn = "ByteSize";
        tabScopeB.InspectorState.SortDescending = false;
        var tabBPreviewRes = tabScopeB.BeginPreview("scene-preview", "level0", PreviewSurfaceKind.Mesh3D)
            .AcquireResource(new TrackingDisposable("tabB-preview-res"));

        // Verify full per-tab isolation across switches.
        Assert.Same(tabScopeB, workspace.ActiveTabScope);
        Assert.True(workspace.ActivateTabScope("tab-alpha"));
        Assert.Same(tabScopeA, workspace.ActiveTabScope);

        var snapshotA = tabScopeA.CaptureSnapshot();
        var snapshotB = tabScopeB.CaptureSnapshot();

        Assert.Equal("sharedassets0.assets#101", snapshotA.SelectedAssetUniqueId);
        Assert.Equal(240.5, snapshotA.AssetListScrollOffset);
        Assert.Contains("root/hero", snapshotA.ExpandedHierarchyNodeIds);
        Assert.DoesNotContain("world/terrain/chunk0", snapshotA.ExpandedHierarchyNodeIds);
        Assert.Equal("hero", snapshotA.InspectorState.SearchQuery);
        Assert.Contains(ClassIDType.Mesh, snapshotA.InspectorState.SelectedClassTypes);
        Assert.DoesNotContain(ClassIDType.Texture2D, snapshotA.InspectorState.SelectedClassTypes);
        Assert.Equal(0.75f, snapshotA.AnimationState.BlendShapeWeights["Blink"]);
        Assert.True(snapshotA.HasUnsavedDockedEditorChanges);

        Assert.Null(snapshotB.SelectedAssetUniqueId);
        Assert.Equal(910.0, snapshotB.AssetListScrollOffset);
        Assert.Equal(12f, snapshotB.CameraState.PositionX);
        Assert.Equal(4.5f, snapshotB.CameraState.PositionY);
        Assert.Equal(-8f, snapshotB.CameraState.PositionZ);
        Assert.Equal("terrain", snapshotB.InspectorState.SearchQuery);
        Assert.Equal("ByteSize", snapshotB.InspectorState.SortColumn);
        Assert.False(snapshotB.HasUnsavedDockedEditorChanges);

        // Also exercise WorkspaceTabsViewModel tab switching side-by-side.
        var vmTab1 = mainVm.WorkspaceTabs.OpenNewTab(tab1Context);
        var vmTab2 = mainVm.WorkspaceTabs.OpenNewTab(tab2Context);
        Assert.Same(vmTab2, mainVm.WorkspaceTabs.ActiveTab);
        Assert.True(mainVm.WorkspaceTabs.ActivateTab(vmTab1));
        Assert.Same(vmTab1, mainVm.WorkspaceTabs.ActiveTab);

        // Closing Tab B disposes Tab B's resources ONLY; Tab A & shared project resources stay completely intact.
        Assert.True(workspace.CloseTabScope("tab-beta"));
        Assert.True(tabScopeB.IsDisposed);
        Assert.Equal(1, tabBPreviewRes.DisposeCount);

        Assert.False(tabScopeA.IsDisposed);
        Assert.Equal(0, tabAPreviewRes.DisposeCount);
        Assert.False(projectSession.IsTearingDownOrDisposed);
        Assert.Equal(0, sharedResource.DisposeCount);
        Assert.Equal("sharedassets0.assets#101", tabScopeA.SelectedAssetUniqueId);
    }

    [Fact]
    public async Task Flow4_DockedEditorLivePreviewUndoRedoAndTransactionalCommitRollback_MaintainIntegrity()
    {
        // Part A: Docked MaterialEditorViewModel + Live Preview + EditHistoryViewModel Undo/Redo.
        var initialColor = new UnityColor(0.25f, 0.50f, 0.75f, 1.0f);
        var editedColor = new UnityColor(0.90f, 0.20f, 0.15f, 1.0f);
        var snapshot = new MaterialEditorSnapshot(
            MaterialName: "HeroArmor",
            PathId: 404,
            Colors: new[] { new KeyValuePair<string, UnityColor>("_Color", initialColor) },
            Floats: new[]
            {
                new KeyValuePair<string, float>("_Metallic", 0.2f),
                new KeyValuePair<string, float>("_Glossiness", 0.6f)
            },
            Ints: Array.Empty<KeyValuePair<string, int>>(),
            Textures: Array.Empty<MaterialEditorTextureSnapshot>(),
            ValidKeywords: Array.Empty<string>(),
            ShaderFileId: 0,
            ShaderPathId: 0,
            CustomRenderQueue: 2000,
            EnableInstancingVariants: false,
            DoubleSidedGI: false,
            ShaderName: "Standard");

        var matVm = new MaterialEditorViewModel(snapshot);
        var editHistory = new EditHistoryViewModel();
        var undoRedo = new UndoRedoHistory();
        editHistory.Attach(undoRedo);

        MaterialLivePreviewOverride? latestLivePreview = null;
        void RefreshLivePreview()
        {
            var merged = matVm.BuildMergedLiveMaterialState();
            latestLivePreview = MaterialLivePreviewService.BuildFromMergedProperties(
                "sharedassets0.assets",
                404,
                "HeroArmor",
                "Standard",
                merged.Colors,
                merged.Floats,
                merged.TexEnvs,
                merged.Keywords,
                renderQueue: merged.RenderQueue);
        }

        (UnityColor Color, float Metallic) CaptureMaterialState() => (
            matVm.Colors.Single(c => c.PropertyName == "_Color").ToUnityColor(),
            matVm.Scalars.Single(s => s.PropertyName == "_Metallic").CurrentFloatValue);

        void ApplyMaterialState((UnityColor Color, float Metallic) state)
        {
            matVm.Colors.Single(c => c.PropertyName == "_Color").SetColor(state.Color);
            matVm.Scalars.Single(s => s.PropertyName == "_Metallic").NumericValue = state.Metallic;
            RefreshLivePreview();
        }

        long fakeClockMs = 1000;
        var tracker = new SnapshotUndoTracker<(UnityColor Color, float Metallic)>(
            undoRedo,
            "Edit HeroArmor",
            CaptureMaterialState(),
            static (a, b) => MathF.Abs(a.Color.R - b.Color.R) < 1e-5f
                && MathF.Abs(a.Color.G - b.Color.G) < 1e-5f
                && MathF.Abs(a.Color.B - b.Color.B) < 1e-5f
                && MathF.Abs(a.Metallic - b.Metallic) < 1e-5f,
            ApplyMaterialState,
            mergeWindowMilliseconds: 250,
            clockMilliseconds: () => fakeClockMs);

        RefreshLivePreview();
        Assert.NotNull(latestLivePreview);
        Assert.Equal(0.2f, latestLivePreview!.Metallic, 3);
        Assert.False(editHistory.CanUndo);
        Assert.False(editHistory.CanRedo);

        // Apply color & metallic changes beyond merge window and observe snapshots.
        matVm.Colors.Single(c => c.PropertyName == "_Color").SetColor(editedColor);
        RefreshLivePreview();
        Assert.True(tracker.Observe(CaptureMaterialState()));

        fakeClockMs += 500;
        matVm.Scalars.Single(s => s.PropertyName == "_Metallic").NumericValue = 0.85;
        RefreshLivePreview();
        Assert.True(tracker.Observe(CaptureMaterialState()));

        Assert.Equal(2, matVm.PendingChangeCount);
        Assert.NotNull(matVm.BuildEditSpec());
        Assert.Equal(0.85f, latestLivePreview.Metallic, 3);
        Assert.Equal(0.90f, latestLivePreview.Tint.X, 3);
        Assert.True(editHistory.CanUndo);
        Assert.False(editHistory.CanRedo);

        // Undo metallic edit -> live preview reverts metallic to 0.2 while keeping edited color.
        Assert.True(editHistory.Undo());
        Assert.Equal(0.2f, latestLivePreview.Metallic, 3);
        Assert.Equal(0.90f, latestLivePreview.Tint.X, 3);
        Assert.True(editHistory.CanRedo);

        // Undo color edit -> reverts completely to initial state.
        Assert.True(editHistory.Undo());
        Assert.Equal(0.25f, latestLivePreview.Tint.X, 3);
        Assert.False(editHistory.CanUndo);

        // Redo both edits restores edited live preview cleanly.
        Assert.True(editHistory.Redo());
        Assert.True(editHistory.Redo());
        Assert.Equal(0.85f, latestLivePreview.Metallic, 3);
        Assert.Equal(0.90f, latestLivePreview.Tint.X, 3);
        Assert.False(editHistory.CanRedo);

        // Part B: StructuredEditWorkbenchViewModel transactional commit + fault-injected rollback & recovery.
        using var temp = new TempTestDir("char-flow4-");
        var liveBundle = Path.Combine(temp.Root, "live_bundle.unity3d");
        var journalDir = Path.Combine(temp.Root, "journals");
        File.Copy(UnityFixtureCorpus.File(BundleFixtureRelativePath), liveBundle, overwrite: true);
        var originalBytes = File.ReadAllBytes(liveBundle);
        var originalSha = AssetEditTarget.ComputeSha256Hex(originalBytes);

        using (var wb = new StructuredEditWorkbenchViewModel(liveBundle, journalDirectoryPath: journalDir))
        {
            Assert.True(wb.ProbeContainer());
            var textEntry = wb.EditableObjects.First(o => o.ClassId == ClassIDType.TextAsset);
            wb.SelectedObject = textEntry;
            wb.TextAssetContent = "Characterization commit payload";
            Assert.True(wb.StageTextAssetEdit());

            // Unconfirmed in-place commit must be blocked without touching source file.
            wb.CommitMode = StructuredEditCommitMode.TransactionalInPlace;
            wb.ConfirmInPlaceTransaction = false;
            Assert.False(await wb.ExecuteCommitAsync());
            Assert.Equal(originalBytes, File.ReadAllBytes(liveBundle));

            // Confirmed in-place commit writes atomically with backup + WAL journal + verification pass.
            wb.ConfirmInPlaceTransaction = true;
            Assert.True(await wb.ExecuteCommitAsync());
            Assert.Equal(TransactionStatus.Committed, wb.LastTransactionStatus);
            Assert.True(wb.VerificationPassed, wb.VerificationSummary);
            Assert.NotEqual(originalSha, AssetEditTarget.ComputeSha256Hex(File.ReadAllBytes(liveBundle)));
        }

        // Now verify incomplete-transaction rollback recovery restores exact original bytes bit-for-bit.
        var rollbackTarget = Path.Combine(temp.Root, "rollback_target.assets");
        var rollbackJournalDir = Path.Combine(temp.Root, "rollback_journals");
        var standaloneSource = UnityFixtureCorpus.File(StandaloneFixtureRelativePath);
        File.Copy(standaloneSource, rollbackTarget, overwrite: true);
        var preFaultBytes = File.ReadAllBytes(rollbackTarget);
        var preFaultSha = AssetEditTarget.ComputeSha256Hex(preFaultBytes);
        var corruptedReplacement = (byte[])preFaultBytes.Clone();
        corruptedReplacement[^1] ^= 0x3C;

        var faultTx = await AssetEditTransaction.ExecuteAsync(
            new[]
            {
                FileEditOperation.FromBytes(rollbackTarget, corruptedReplacement, expectedOriginalSha256: preFaultSha, label: "Faulted edit")
            },
            new AssetEditTransactionOptions
            {
                JournalDirectory = rollbackJournalDir,
                BackupPolicy = TransactionBackupPolicy.Default,
                FaultInjector = new DelegateTransactionFaultInjector(ctx =>
                {
                    if (ctx.Stage == TransactionFaultStage.AfterReplaceFile && ctx.OperationIndex == 0)
                    {
                        throw new IOException("Injected post-replace failure");
                    }

                    if (ctx.Stage == TransactionFaultStage.DuringRollback && ctx.OperationIndex == 0)
                    {
                        throw new IOException("Injected transient rollback lock");
                    }
                })
            });

        Assert.Equal(TransactionStatus.RecoveryRequired, faultTx.Status);
        Assert.NotEqual(preFaultSha, AssetEditTarget.ComputeSha256Hex(File.ReadAllBytes(rollbackTarget)));

        using var recoveryWb = new StructuredEditWorkbenchViewModel(journalDirectoryPath: rollbackJournalDir);
        recoveryWb.RefreshJournals();
        Assert.Equal(1, recoveryWb.IncompleteJournalCount);

        var recoveryReport = await recoveryWb.RecoverIncompleteJournalsAsync();
        Assert.NotNull(recoveryReport);
        Assert.Equal(1, recoveryReport!.RecoveredCount);
        Assert.Equal(0, recoveryReport.RecoveryRequiredCount);
        Assert.Equal(preFaultSha, AssetEditTarget.ComputeSha256Hex(File.ReadAllBytes(rollbackTarget)));
    }

    [Fact]
    public async Task Flow5_UnifiedSessionTeardownOrdering_BlocksCancelsAwaitsDisposesClearsAndReleasesFileHandles()
    {
        using var temp = new TempTestDir("char-flow5-");
        var projectDir = Path.Combine(temp.Root, "DeletableProject");
        var cacheDir = Path.Combine(temp.Root, "DeletableCache");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(cacheDir);

        var bundlePath = Path.Combine(projectDir, "locked_source.unity3d");
        File.Copy(UnityFixtureCorpus.File(BundleFixtureRelativePath), bundlePath, overwrite: true);

        var lifecycleEvents = new ConcurrentQueue<string>();
        using var root = CreateIsolatedCompositionRoot(temp.Root);
        var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "teardown-order-test",
            ProjectRootPath = projectDir,
            IndexCacheDirectory = cacheDir,
            IsLazyMode = false,
            OnTeardownStage = stage => lifecycleEvents.Enqueue($"stage:{stage}"),
            OnAfterTeardown = () => lifecycleEvents.Enqueue("after-teardown")
        });

        // Load real file handles into AssetsManager (eager mode keeps open FileReaders) and write to SQLite index cache.
        session.AssetsManager.AutoLoadExternalDependencies = false;
        session.AssetsManager.AutoLoadCatalogDependencies = false;
        session.AssetsManager.LoadFiles(bundlePath);
        Assert.True(session.AssetsManager.assetsFileList.Count > 0);
        // Also hold a tracked OS read stream on the source bundle to guarantee OS-level handle release on teardown.
        session.TrackResource(new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read));

        var scanResult = ProjectScanner.ScanFolder(projectDir);
        var progressUpdate = ProjectLoadingService.CreateStepProgressUpdate("running", 1, 1, bundlePath);
        ProjectLoadingService.TrySaveIndexingProgress(session.SqliteIndexCache, new[] { projectDir }, scanResult, progressUpdate);

        // Populate per-project cache, preview resource, temp file operation, and an in-flight background task.
        session.ResolvedSourcePathCache["fixture"] = bundlePath;
        var previewScope = session.CreatePreviewScope("preview-1", "fixture#1", PreviewSurfaceKind.Mesh3D);
        var previewResource = previewScope.AcquireResource(new TrackingDisposable("preview-gpu-handle", () => lifecycleEvents.Enqueue("dispose:preview-resource")));

        var operationScope = session.CreateOperationScope(TaskCenterCategory.Indexing, "Background index");
        var ownedTempFile = operationScope.CreateOwnedTempFile("op-temp", ".tmp");
        File.WriteAllText(ownedTempFile, "transient");
        Assert.True(File.Exists(ownedTempFile));

        var taskRunning = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlightTask = Task.Run(async () =>
        {
            taskRunning.TrySetResult(true);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), operationScope.CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lifecycleEvents.Enqueue("inflight:observed-cancel");
            }
        });
        session.RegisterInFlightTask(inFlightTask);
        await taskRunning.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Execute unified teardown.
        await session.TeardownAsync();

        // 1. New operations, previews, and cache allocations must be blocked once teardown starts/completes.
        Assert.True(session.IsTearingDownOrDisposed);
        Assert.Throws<ObjectDisposedException>(() => session.CreateOperationScope(TaskCenterCategory.General, "Late op"));
        Assert.Throws<ObjectDisposedException>(() => session.CreatePreviewScope("late-preview"));
        Assert.Throws<ObjectDisposedException>(() => session.GetOrCreateCache("late", static () => new object()));

        // 2. Verify exact ordered stages: block-new-ops -> cancel -> await -> dispose-previews -> clear-caches -> release-handles.
        var ordered = lifecycleEvents.ToArray();
        int idxBlock = Array.IndexOf(ordered, "stage:block-new-ops");
        int idxCancel = Array.IndexOf(ordered, "stage:cancel");
        int idxAwait = Array.IndexOf(ordered, "stage:await");
        int idxObservedCancel = Array.IndexOf(ordered, "inflight:observed-cancel");
        int idxDisposePreviews = Array.IndexOf(ordered, "stage:dispose-previews");
        int idxPreviewRes = Array.IndexOf(ordered, "dispose:preview-resource");
        int idxClearCaches = Array.IndexOf(ordered, "stage:clear-caches");
        int idxReleaseHandles = Array.IndexOf(ordered, "stage:release-handles");
        int idxAfter = Array.IndexOf(ordered, "after-teardown");

        Assert.True(idxBlock >= 0 && idxBlock < idxCancel);
        Assert.True(idxCancel < idxAwait);
        Assert.True(idxCancel < idxObservedCancel && idxObservedCancel < idxDisposePreviews);
        Assert.True(idxDisposePreviews < idxPreviewRes && idxPreviewRes < idxClearCaches);
        Assert.True(idxClearCaches < idxReleaseHandles);
        Assert.True(idxReleaseHandles < idxAfter);

        Assert.Equal(1, previewResource.DisposeCount);
        Assert.Empty(session.ResolvedSourcePathCache);
        Assert.Empty(session.AssetsManager.assetsFileList);
        Assert.False(File.Exists(ownedTempFile));

        // 3. Source bundle file and SQLite cache directory MUST be immediately deletable (zero leaked OS file handles!).
        File.Delete(bundlePath);
        Assert.False(File.Exists(bundlePath));

        Directory.Delete(cacheDir, recursive: true);
        Assert.False(Directory.Exists(cacheDir));

        // 4. Repeat TeardownAsync / Dispose is idempotent.
        await session.TeardownAsync();
        await session.DisposeAsync();
        Assert.Equal(1, previewResource.DisposeCount);
    }

    [Fact]
    public async Task Flow6_Scene3DShaderViewAndScene3DPreviewService_DeterministicStateTransitionsAndGenerationRejection()
    {
        using var temp = new TempTestDir("char-flow6-");
        using var root = CreateIsolatedCompositionRoot(temp.Root);
        using var renderDeviceScope = root.CreateRenderDeviceScope("scene3d");
        using var previewCoordinator = new PreviewResolutionCoordinatorService();

        var sceneVm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        Assert.True(sceneVm.IsShaderViewAvailable);
        Assert.True(sceneVm.IsShaderViewEnabled);

        var resetCount = 0;
        sceneVm.ShaderViewSceneResetRequested += () => resetCount++;

        // Build two deterministic synthetic Scene3D snapshots with real items, bounds, and lighting.
        var snapshotA = BuildSyntheticSceneSnapshot("SceneAlpha", itemOffsetX: 0f);
        var snapshotB = BuildSyntheticSceneSnapshot("SceneBeta", itemOffsetX: 25f);

        // Attach fake GPU device on RenderDeviceScope and verify epoch & deferred destruction queue.
        var dx11Device = new TrackingDisposable("fake-dx11-device");
        var deferredBuffer = new TrackingDisposable("deferred-gpu-buffer");
        renderDeviceScope.AttachDevice(dx11Device, ShaderPreviewBackendKind.Direct3D11, "Direct3D 11");
        var epochDx11 = renderDeviceScope.DeviceEpoch;
        Assert.True(renderDeviceScope.HasDevice);
        Assert.True(renderDeviceScope.IsCurrentEpoch(epochDx11));

        renderDeviceScope.EnqueueDeferredDestruction(deferredBuffer);
        Assert.Equal(1, renderDeviceScope.DeferredDestructionQueueCount);
        Assert.Equal(0, deferredBuffer.DisposeCount);

        // Rapid scene switch (Scene A blocked -> Scene B supersedes) rejects Scene A's stale preparation wave.
        var sceneAEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sceneAGenTask = previewCoordinator.ResolveLatestAsync(
            snapshotA.SceneTitle,
            async ctx =>
            {
                sceneVm.BeginLoading(snapshotA.SceneTitle, "Preparing SceneAlpha...");
                sceneAEntered.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(10), ctx.CancellationToken).ConfigureAwait(false);
                return snapshotA;
            });

        await sceneAEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var sceneBOutcome = await previewCoordinator.ResolveLatestAsync(
            snapshotB.SceneTitle,
            ctx =>
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                sceneVm.LoadSnapshot(snapshotB);
                sceneVm.EndLoading();
                return Task.FromResult(snapshotB);
            });

        var sceneAOutcome = await sceneAGenTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sceneAOutcome.IsCancelled);
        Assert.True(sceneBOutcome.IsCompleted);
        Assert.Equal(1, resetCount);
        Assert.Same(snapshotB, sceneVm.CurrentSnapshot);
        Assert.True(sceneVm.IsSceneModeActive);
        Assert.False(sceneVm.IsLoading);

        // Verify Scene3DPreviewService deterministic lighting, frustum visibility culling, and ray picking on Scene B.
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(snapshotB.SceneLights, useSceneLights: true, snapshotB.Environment);
        Assert.True(lighting.KeyLightDirection.Length() > 0.5f);

        var camera = new FreeFlyCameraState
        {
            Position = new NVector3(25f, 0f, 8f),
            YawRadians = MathF.PI,
            PitchRadians = 0f
        };
        var vp = camera.ComputeViewProjectionMatrix(aspectRatio: 16f / 9f);
        var frustum = ViewFrustum.FromViewProjection(vp);

        var filters = new Scene3DFilterOptions(
            ShowRenderers: true,
            ShowColliders: false,
            ShowTriggers: true,
            ShowInactiveObjects: false,
            EnableFrustumCulling: true,
            VisibleLayers: null);
        var visibility = Scene3DSceneBuilder.EvaluateVisibility(snapshotB.Items, filters, frustum);
        Assert.Single(visibility.VisibleItems);
        Assert.Equal("SceneBeta_Cube", visibility.VisibleItems[0].Name);

        // Ray directly through item center intersects deterministic AABB.
        Assert.True(Scene3DRayPicker.TryIntersectRayAabb(
            origin: new NVector3(25f, 0f, 8f),
            dir: new NVector3(0f, 0f, -1f),
            min: snapshotB.Items[0].WorldMin,
            max: snapshotB.Items[0].WorldMax,
            out float hitMin,
            out float hitMax));
        Assert.True(hitMin > 0f && hitMax >= hitMin);

        // Switching GPU backend flushes deferred destructions, disposes old device, and advances DeviceEpoch.
        var vulkanDevice = new TrackingDisposable("fake-vulkan-device");
        ShaderPreviewBackendKind? switchedFrom = null;
        ShaderPreviewBackendKind? switchedTo = null;
        long switchedEpoch = 0;
        renderDeviceScope.BackendSwitched += (from, to, epoch) =>
        {
            switchedFrom = from;
            switchedTo = to;
            switchedEpoch = epoch;
        };

        renderDeviceScope.SwitchBackend(ShaderPreviewBackendKind.Vulkan, "Vulkan", vulkanDevice);

        Assert.Equal(1, deferredBuffer.DisposeCount);
        Assert.Equal(1, dx11Device.DisposeCount);
        Assert.Equal(0, vulkanDevice.DisposeCount);
        Assert.Equal(ShaderPreviewBackendKind.Direct3D11, switchedFrom);
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, switchedTo);
        Assert.False(renderDeviceScope.IsCurrentEpoch(epochDx11));
        Assert.True(renderDeviceScope.IsCurrentEpoch(switchedEpoch));

        // Disposing RenderDeviceScope disposes active backend device cleanly once.
        renderDeviceScope.Dispose();
        renderDeviceScope.Dispose();
        Assert.Equal(1, vulkanDevice.DisposeCount);
        Assert.False(renderDeviceScope.HasDevice);
    }

    [Fact]
    public async Task CompositionRootAndDecoupledServices_AllViewModelsAndExtractedServices_HaveZeroMainWindowCoupling()
    {
        var repoRoot = LocateRepositoryRoot();

        // 1. Verify ALL ViewModels have zero code references to MainWindow.*
        var viewModelsDir = Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels");
        var vmViolations = new List<string>();
        foreach (var file in Directory.GetFiles(viewModelsDir, "*.cs", SearchOption.AllDirectories))
        {
            var normalized = file.Replace('\\', '/');
            if (normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var withoutComments = StripComments(File.ReadAllText(file));
            if (MainWindowCodeRefRegex.IsMatch(withoutComments))
            {
                vmViolations.Add(Path.GetRelativePath(repoRoot, file));
            }
        }

        Assert.Empty(vmViolations);

        // 2. Verify decoupled Services have zero MainWindow references AND zero Avalonia imports.
        var decoupledServices = new[]
        {
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "BatchAnimationExportHelper.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "AnimationClipCandidateSelectionService.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "HdrpLitPreviewRenderer.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "FallbackPbrMaterialPreviewBuilder.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "PreviewCacheBadgeFormatter.cs")
        };

        foreach (var file in decoupledServices)
        {
            Assert.True(File.Exists(file), $"Expected service file missing: {file}");
            var content = File.ReadAllText(file);
            Assert.False(AvaloniaUsingRegex.IsMatch(content), $"Pure service must not import Avalonia: {file}");
            Assert.False(MainWindowCodeRefRegex.IsMatch(StripComments(content)), $"Service must not reference MainWindow: {file}");
        }

        // 3. Exercise decoupled GUILogger + ErrorExporter headlessly without Window or Dispatcher.
        using var temp = new TempTestDir("char-decoupled-");
        var statuses = new List<string>();
        var shownErrors = new List<(string Title, string Message)>();
        var logger = new GUILogger(
            status => statuses.Add(status),
            showErrorDialog: (title, message) => shownErrors.Add((title, message)),
            errorBatchDelay: TimeSpan.Zero)
        {
            ShowErrorMessage = true
        };

        logger.Log(LoggerEvent.Error, "Synthetic read failure #1");
        Assert.Single(shownErrors);
        Assert.Equal("Error", shownErrors[0].Title);
        Assert.Contains(statuses, s => s.Contains("1 new", StringComparison.Ordinal));

        var errorOutputPath = Path.Combine(temp.Root, "exported_errors.txt");
        var fakeDialogs = new SavePathDialogService(errorOutputPath);
        var exported = await ErrorExporter.ExportErrorLogAsync(
            fakeDialogs,
            logger,
            status => statuses.Add(status),
            ImmediateUiDispatcher.Instance,
            SystemFileSystemService.Instance,
            SystemClock.Instance);

        Assert.True(exported);
        Assert.True(File.Exists(errorOutputPath));
        var reportText = await File.ReadAllTextAsync(errorOutputPath);
        Assert.Contains("Synthetic read failure #1", reportText, StringComparison.Ordinal);

        // 4. Exercise ApplicationCompositionRoot lifecycle & UnexpectedErrorPresenter headlessly.
        using var root = CreateIsolatedCompositionRoot(temp.Root);
        Assert.NotNull(root.Scope);
        Assert.NotNull(root.TaskCenter);
        Assert.NotNull(root.Settings);
        Assert.NotNull(root.PlatformCapabilities);
        Assert.NotNull(root.ProjectSessionFactory);
        Assert.NotNull(root.RenderDeviceScopeFactory);

        var op = root.CreateOperationScope(TaskCenterCategory.Export, "Headless characterization export");
        op.ReportProgress(50.0, "Halfway");
        op.Complete("Finished");
        var taskSnapshot = root.TaskCenter.GetTask(op.OperationId);
        Assert.NotNull(taskSnapshot);
        Assert.Equal(TaskCenterState.Completed, taskSnapshot!.State);
        op.Dispose();

        await root.DisposeAsync();
        Assert.True(root.IsDisposed);
        Assert.True(root.Scope.IsDisposed);
    }

    [Fact]
    public async Task Regression3_PreviewConversionCallbackExceptions_InvokeFallbackWithoutHanging()
    {
        var ttfBytes = File.ReadAllBytes(UnityFixtureCorpus.FiraCodeFont);
        var pngBytes = File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));

        using var assetsManager = new AssetsManager
        {
            LazyLoading = false,
            AutoLoadExternalDependencies = false,
            AutoLoadCatalogDependencies = false
        };
        assetsManager.LoadFiles(UnityFixtureCorpus.File(BundleFixtureRelativePath));

        // 1. MediaPreviewCoordinator.RunFontPreview (embedded TTF): exception inside onPngReady triggers onFallback.
        var embeddedFont = (AssetStudio.Font)RuntimeHelpers.GetUninitializedObject(typeof(AssetStudio.Font));
        embeddedFont.m_Name = "FiraCodeEmbedded";
        embeddedFont.m_FontData = ttfBytes;

        bool fontPngReadyCalled = false;
        var fontPngFallbackTcs = new TaskCompletionSource<(string Fallback, string Status)>(TaskCreationOptions.RunContinuationsAsynchronously);
        MediaPreviewCoordinator.RunFontPreview(
            assetsManager,
            embeddedFont,
            maxInlineDimension: 512,
            isCancelled: static () => false,
            token: CancellationToken.None,
            setActiveDependencies: static _ => { },
            loadThumbnail: static (_, _) => null,
            resolveSemanticHandle: static _ => null,
            findTextureForMaterial: static _ => null,
            onPngReady: (_, _, _) =>
            {
                fontPngReadyCalled = true;
                throw new InvalidOperationException("Simulated font PNG conversion failure");
            },
            onAtlasReady: (_, _, _) => fontPngFallbackTcs.TrySetException(new InvalidOperationException("Unexpected atlas callback.")),
            onFallback: (fallback, status) => fontPngFallbackTcs.TrySetResult((fallback, status)));

        var fontPngFallback = await fontPngFallbackTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fontPngReadyCalled);
        Assert.Contains("Simulated font PNG conversion failure", fontPngFallback.Fallback, StringComparison.Ordinal);
        Assert.Contains("Simulated font PNG conversion failure", fontPngFallback.Status, StringComparison.Ordinal);

        // 2. MediaPreviewCoordinator.RunFontPreview (legacy atlas): exception inside onAtlasReady triggers onFallback.
        var realTex = assetsManager.assetsFileList.SelectMany(sf => sf.Objects).OfType<Texture2D>().First();
        var legacyFont = (AssetStudio.Font)RuntimeHelpers.GetUninitializedObject(typeof(AssetStudio.Font));
        legacyFont.assetsFile = realTex.assetsFile;
        legacyFont.m_PathID = 987654321L;
        legacyFont.m_Name = "LegacyBitmapFont";
        legacyFont.m_FontData = Array.Empty<byte>();
        legacyFont.m_Texture = new PPtr<Texture>(0, realTex.m_PathID, realTex.assetsFile);

        bool fontAtlasReadyCalled = false;
        var fontAtlasFallbackTcs = new TaskCompletionSource<(string Fallback, string Status)>(TaskCreationOptions.RunContinuationsAsynchronously);
        MediaPreviewCoordinator.RunFontPreview(
            assetsManager,
            legacyFont,
            maxInlineDimension: 512,
            isCancelled: static () => false,
            token: CancellationToken.None,
            setActiveDependencies: static _ => { },
            loadThumbnail: static (_, _) => new TexturePreviewImageResult(
                new SKBitmap(8, 8, SKColorType.Bgra8888, SKAlphaType.Unpremul),
                fromCache: false,
                downscaled: false,
                sourceWidth: 8,
                sourceHeight: 8),
            resolveSemanticHandle: static _ => null,
            findTextureForMaterial: static _ => null,
            onPngReady: (_, _, _) => fontAtlasFallbackTcs.TrySetException(new InvalidOperationException("Unexpected PNG callback.")),
            onAtlasReady: (_, _, _) =>
            {
                fontAtlasReadyCalled = true;
                throw new InvalidOperationException("Simulated font atlas conversion failure");
            },
            onFallback: (fallback, status) => fontAtlasFallbackTcs.TrySetResult((fallback, status)));

        var fontAtlasFallback = await fontAtlasFallbackTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(fontAtlasReadyCalled);
        Assert.Contains("Simulated font atlas conversion failure", fontAtlasFallback.Fallback, StringComparison.Ordinal);
        Assert.Contains("Simulated font atlas conversion failure", fontAtlasFallback.Status, StringComparison.Ordinal);

        // 3. TextAssetMediaPreviewHelper.RunEmbeddedImagePreview: exception inside onImageReady logs warning and invokes onFallback.
        var imgAssetItem = CreateSyntheticAssetItem("EmbeddedPattern.png", ClassIDType.TextAsset, 9101);
        var imgDetected = TextAssetMediaPreviewHelper.DetectEmbeddedMedia(imgAssetItem, pngBytes);
        Assert.NotNull(imgDetected);
        Assert.True(imgDetected!.IsPreviewableImage);

        bool embeddedImageReadyCalled = false;
        var embeddedImageWarnings = new ConcurrentQueue<string>();
        var embeddedImageFallbackTcs = new TaskCompletionSource<(string Fallback, string Status)>(TaskCreationOptions.RunContinuationsAsynchronously);
        TextAssetMediaPreviewHelper.RunEmbeddedImagePreview(
            imgAssetItem,
            pngBytes,
            imgDetected,
            fbxHeader: string.Empty,
            maxInlineDimension: 256,
            token: CancellationToken.None,
            logWarning: msg => embeddedImageWarnings.Enqueue(msg),
            onImageReady: (_, _, _) =>
            {
                embeddedImageReadyCalled = true;
                throw new InvalidOperationException("Simulated embedded image conversion failure");
            },
            onFallback: (fallback, status) => embeddedImageFallbackTcs.TrySetResult((fallback, status)));

        var embeddedImageFallback = await embeddedImageFallbackTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(embeddedImageReadyCalled);
        Assert.NotEmpty(embeddedImageFallback.Fallback);
        Assert.Contains("TextAsset metadata loaded", embeddedImageFallback.Status, StringComparison.Ordinal);
        Assert.Contains(embeddedImageWarnings, w => w.Contains("Simulated embedded image conversion failure", StringComparison.Ordinal));

        // 4. TextAssetMediaPreviewHelper.RunEmbeddedFontPreview: exception inside onPngReady invokes onFallback.
        var fontAssetItem = CreateSyntheticAssetItem("EmbeddedFira.ttf", ClassIDType.TextAsset, 9102);
        var fontDetected = TextAssetMediaPreviewHelper.DetectEmbeddedMedia(fontAssetItem, ttfBytes);
        Assert.NotNull(fontDetected);
        Assert.True(fontDetected!.IsRenderableFont);

        bool embeddedFontPngReadyCalled = false;
        var embeddedFontFallbackTcs = new TaskCompletionSource<(string Fallback, string Status)>(TaskCreationOptions.RunContinuationsAsynchronously);
        TextAssetMediaPreviewHelper.RunEmbeddedFontPreview(
            fontAssetItem,
            ttfBytes,
            fontDetected,
            fbxHeader: string.Empty,
            isCancelled: static () => false,
            token: CancellationToken.None,
            onPngReady: (_, _, _) =>
            {
                embeddedFontPngReadyCalled = true;
                throw new InvalidOperationException("Simulated embedded font PNG conversion failure");
            },
            onFallback: (fallback, status) => embeddedFontFallbackTcs.TrySetResult((fallback, status)));

        var embeddedFontFallback = await embeddedFontFallbackTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(embeddedFontPngReadyCalled);
        Assert.NotEmpty(embeddedFontFallback.Fallback);
        Assert.Contains("TextAsset font metadata loaded", embeddedFontFallback.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Regression4_EagerLoadCancellationDuringFilterAssetList_SkipsAssetClassesAndSceneHierarchy()
    {
        using var temp = new TempTestDir("reg4-eager-abort-");
        var cacheDir = Path.Combine(temp.Root, "cache");
        Directory.CreateDirectory(cacheDir);

        using var sqliteCache = new SQLiteProjectIndexCache(cacheDir);
        using var assetsManager = new AssetsManager
        {
            LazyLoading = false,
            AutoLoadExternalDependencies = false,
            AutoLoadCatalogDependencies = false
        };
        assetsManager.LoadFiles(UnityFixtureCorpus.File(BundleFixtureRelativePath));
        Assert.NotEmpty(assetsManager.assetsFileList);

        using var vm = new MainWindowViewModel(static action => action());
        var coordinator = new ProjectLoadingCoordinator();

        // 1. Project closes during FilterAssetListAsync -> must abort before FilterAssetClasses & ApplyEagerSceneHierarchy.
        var abortDuringFilterHost = new FakeEagerProjectLoadingHost(
            vm,
            assetsManager,
            sqliteCache,
            onFilterAssetListAsync: host => host.IsWindowClosingOrClosed = true);

        await coordinator.BuildAssetStructuresAsync(abortDuringFilterHost, incremental: false, showStructureProgress: false);

        Assert.Equal(new[] { "ApplyEagerBuildResult", "FilterAssetListAsync" }, abortDuringFilterHost.CallLog);
        Assert.DoesNotContain("FilterAssetClasses", abortDuringFilterHost.CallLog);
        Assert.DoesNotContain("ApplyEagerSceneHierarchy", abortDuringFilterHost.CallLog);
        Assert.False(abortDuringFilterHost.IsBuildingAssetStructures);

        // 2. Returning to Project Manager during FilterAssetClasses -> must abort before ApplyEagerSceneHierarchy.
        var abortDuringClassesHost = new FakeEagerProjectLoadingHost(
            vm,
            assetsManager,
            sqliteCache,
            onFilterAssetClasses: host => host.IsReturningToProjectManager = true);

        await coordinator.BuildAssetStructuresAsync(abortDuringClassesHost, incremental: false, showStructureProgress: false);

        Assert.Equal(new[] { "ApplyEagerBuildResult", "FilterAssetListAsync", "FilterAssetClasses" }, abortDuringClassesHost.CallLog);
        Assert.DoesNotContain("ApplyEagerSceneHierarchy", abortDuringClassesHost.CallLog);
        Assert.False(abortDuringClassesHost.IsBuildingAssetStructures);

        // 3. Normal eager build -> executes all 4 UI refresh steps in exact order.
        var completedHost = new FakeEagerProjectLoadingHost(vm, assetsManager, sqliteCache);
        await coordinator.BuildAssetStructuresAsync(completedHost, incremental: false, showStructureProgress: false);

        Assert.Equal(
            new[] { "ApplyEagerBuildResult", "FilterAssetListAsync", "FilterAssetClasses", "ApplyEagerSceneHierarchy" },
            completedHost.CallLog);
        Assert.False(completedHost.IsBuildingAssetStructures);
    }

    [Fact]
    public void EagerMaterialSlots_ResolvePerRendererAfterSharedPointerMissAndRejectMissingSlots()
    {
        using var temp = new TempTestDir("mat-slots-");
        using var cache = new SQLiteProjectIndexCache(temp.Root);
        using var manager = new AssetsManager { LazyLoading = true };
        var host = new FakeScene3DTextureProgressHost(manager, cache)
        {
            ReadSlots = id => [new ResolvedMeshSubMeshMaterial("mesh", 1, "scene#21", id!, "Renderer",
                "material-" + id, "map-" + id, "_MainTex", 1, 1, 1, 1, "test")]
        };
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        mesh.assetsFile.fileName = "scene";
        var missing = new PPtr<Material>(1, 21, null!);
        MeshRenderer MakeRenderer(long id)
        {
            var renderer = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
            renderer.assetsFile = mesh.assetsFile;
            renderer.m_PathID = id;
            renderer.m_Materials = [missing, missing];
            return renderer;
        }

        var first = MakeRenderer(11);
        var second = MakeRenderer(22);
        var resolver = new EagerSceneSurfaceResolver(host, null, null);
        Assert.Equal("map-11", resolver.ResolveForRendererSlot(first, mesh, 1)?.TextureAssetId);
        Assert.Equal("map-22", resolver.ResolveForRendererSlot(second, mesh, 1)?.TextureAssetId);
        Assert.Equal("map-11", resolver.ResolveForRendererSlot(first, mesh, 1)?.TextureAssetId);
        Assert.Null(resolver.ResolveForRendererSlot(first, mesh, 0));
        Assert.Null(resolver.ResolveForRendererSlot(second, mesh, -1));
    }

    [Fact]
    public async Task StreamGeneration_OldMeshWorkerCannotHoldNewCompletionOpen()
    {
        using var temp = new TempTestDir("mesh-generation-");
        using var cache = new SQLiteProjectIndexCache(temp.Root);
        using var manager = new AssetsManager();
        using var state = new Scene3DSessionState();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completions = new List<(string Scene, bool Busy)>();
        var host = new FakeScene3DTextureProgressHost(manager, cache)
        {
            OnResolveDiskPath = name =>
            {
                if (name != "old") return;
                started.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(15));
            },
            OnMeshComplete = scene => completions.Add((scene.SceneTitle, state.Streams.IsMeshStreamingActive))
        };
        using var coordinator = new Scene3DCoordinator(state, host);
        Task Load(string name)
        {
            var scene = new Scene3DPreviewSnapshot
            {
                SceneTitle = name,
                UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0, MeshPathId = 12, MeshSourceFileName = name }]
            };
            var cts = state.Streams.ReplacePreviewCts(new CancellationTokenSource())!;
            return coordinator.Streaming.StreamScenePreviewAssetsAsync(scene, name, "", true, cts.Token, cts);
        }

        var first = Load("old");
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(state.Streams.IsAssetStreamingActive);
            Assert.True(state.Streams.IsMeshStreamingActive);
            await Load("new").WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(state.Streams.IsMeshStreamingActive);
            Assert.False(state.Streams.IsAssetStreamingActive);
            Assert.Equal(("new", false), Assert.Single(completions));
        }
        finally
        {
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Single(completions);
        Assert.False(state.Streams.IsMeshStreamingActive);
    }

    [Fact]
    public async Task DeferredGlSync_CancelDuringDecodeAndRetrySameSnapshot_OneTerminalNotificationPerRequest()
    {
        using var temp = new TempTestDir("gl-deferred-");
        using var cache = new SQLiteProjectIndexCache(temp.Root);
        using var manager = new AssetsManager();
        using var state = new Scene3DSessionState();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var history = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        int attempts = 0;
        var host = new FakeScene3DTextureProgressHost(manager, cache)
        {
            OnConvert = () =>
            {
                if (Interlocked.Increment(ref attempts) != 1) return;
                started.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(15));
            },
            OnGlCompleted = (_, meshes, textures, success) =>
            {
                if (textures && !meshes) history.Enqueue(success);
                if (success) resumed.TrySetResult();
            }
        };
        using var coordinator = new Scene3DCoordinator(state, host);
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "same scene",
            UniqueTextures = [new Scene3DTextureRef(0, "scene#1", false)],
            DirectTexturesByIndex = new Dictionary<int, Texture2D>
            {
                [0] = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D))
            }
        };

        coordinator.Streaming.RequestGlFallbackSync(snapshot, false, true);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            coordinator.CancelPendingPreview();
            Assert.Equal(new[] { false }, history);
            coordinator.Streaming.RequestGlFallbackSync(snapshot, false, true);
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.Set();
        }
        Assert.Equal(new[] { false, true }, history);
    }

    [Fact]
    public void Regression5_Scene3DStreamSnapshotTexturesToGpu_ReportsCumulativeBatchProgress()
    {
        using var temp = new TempTestDir("reg5-tex3d-progress-");
        var cacheDir = Path.Combine(temp.Root, "cache");
        Directory.CreateDirectory(cacheDir);

        using var sqliteCache = new SQLiteProjectIndexCache(cacheDir);
        using var assetsManager = new AssetsManager { LazyLoading = false };

        const int textureCount = 32;
        var uniqueTextures = new List<Scene3DTextureRef>(textureCount);
        var directTextures = new Dictionary<int, Texture2D>(textureCount);
        for (int i = 0; i < textureCount; i++)
        {
            uniqueTextures.Add(new Scene3DTextureRef(i, $"sharedassets0.assets#{100 + i}", PreserveAlpha: false));
            directTextures[i] = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        }

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "Progress32Scene",
            UniqueTextures = uniqueTextures,
            DirectTexturesByIndex = directTextures
        };

        var host = new FakeScene3DTextureProgressHost(assetsManager, sqliteCache);
        using var state = new Scene3DSessionState();
        using var coordinator = new Scene3DCoordinator(state, host);

        var progressReports = new List<(int Loaded, int Total)>();
        var batchSizes = new List<int>();

        int loadedCount = coordinator.Textures.StreamSnapshotTexturesToGpu(
            snapshot,
            shouldCancel: static () => false,
            onProgress: (loaded, total) => progressReports.Add((loaded, total)),
            onTextureBatch: batch => batchSizes.Add(batch.Count));

        Assert.Equal(textureCount, loadedCount);
        Assert.Equal(new[] { 16, 16 }, batchSizes);
        Assert.Equal(new[] { (16, 32), (32, 32) }, progressReports);
        Assert.DoesNotContain((0, 32), progressReports);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SceneTextures_OffscreenOriginalReplacesDirectAndCachedThumbnails(bool cached, bool originalsOnly)
    {
        using var temp = new TempTestDir("scene-original-texture-");
        using var cache = new SQLiteProjectIndexCache(temp.Root);
        using var manager = new AssetsManager { LazyLoading = cached };
        var texture = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        texture.m_Name = "Original";
        texture.m_Width = 1024;
        texture.m_Height = 4;
        texture.m_MipCount = texture.m_ImageCount = 1;
        texture.m_TextureDimension = 2;
        texture.m_TextureFormat = TextureFormat.RGBA32;
        texture.m_TextureSettings = new GLTextureSettings();
        texture.version = [2022, 3, 20, 1];
        texture.platform = BuildTarget.StandaloneWindows64;
        var pixels = new byte[texture.m_Width * texture.m_Height * 4];
        Array.Fill(pixels, (byte)255);
        texture.image_data = new ResourceReader(pixels);
        var snapshot = new Scene3DPreviewSnapshot
        {
            Items = [new Scene3DRenderItem { Index = 0, IsActive = true, TextureIndex = 7, WorldMin = new(9000f), WorldMax = new(9001f) }],
            UniqueTextures = [new Scene3DTextureRef(7, "scene.assets#42", true)],
            DirectTexturesByIndex = new Dictionary<int, Texture2D> { [7] = texture }
        };
        int cacheReads = 0, thumbnailReads = 0;
        var host = new FakeScene3DTextureProgressHost(manager, cache)
        {
            ReadThumbnail = fromCache =>
            {
                if (fromCache) cacheReads++;
                else thumbnailReads++;
                var image = new SKBitmap(512, 2, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                image.Erase(SKColors.Black);
                return new TexturePreviewImageResult(image, fromCache, true, texture.m_Width, texture.m_Height);
            }
        };
        var deliveries = new List<(int Index, int Width, int Height, Scene3DRepresentationKind Kind, byte Pixel)>();
        int loaded = new SceneTextureStreamer(host).StreamSnapshotTexturesToGpu(snapshot, static () => false,
            enableProgressiveFullResUpgrade: !originalsOnly,
            sourceResolutionOnly: originalsOnly,
            onTextureBatchWithKind: batch =>
            {
                foreach (var entry in batch)
                    deliveries.Add((entry.TextureIndex, entry.Width, entry.Height, entry.RepresentationKind, entry.Rgba[0]));
            });
        Assert.Equal(1, loaded);
        Assert.Equal(originalsOnly ? 1 : 2, deliveries.Count);
        Assert.Equal(cached && !originalsOnly ? 1 : 0, cacheReads);
        Assert.Equal(!cached && !originalsOnly ? 1 : 0, thumbnailReads);
        if (!originalsOnly)
            Assert.Equal((7, 512, 2, Scene3DRepresentationKind.ReducedMipTexture, (byte)0), deliveries[0]);
        Assert.Equal((7, 1024, 4, Scene3DRepresentationKind.FullQuality, (byte)255), deliveries[^1]);
    }

    private static ApplicationCompositionRoot CreateIsolatedCompositionRoot(string tempRoot)
    {
        var storeDir = Path.Combine(tempRoot, "ProjectStore");
        var cacheDir = Path.Combine(tempRoot, "StoreIndexCache");
        Directory.CreateDirectory(storeDir);
        Directory.CreateDirectory(cacheDir);

        var store = new ProjectManagerStore(storeDir, new SQLiteProjectIndexCache(cacheDir), new ProjectAnalysisService());
        var productivity = new WorkspaceProductivityStore(Path.Combine(tempRoot, "workspace-productivity.json"));
        var recovery = new SessionRecoveryService(Path.Combine(tempRoot, "session-recovery.json"));
        var modHistory = new ModHistoryStore(Path.Combine(tempRoot, "mod-history.json"));

        var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            Clock = SystemClock.Instance,
            FileSystem = SystemFileSystemService.Instance,
            ProcessLauncher = SystemProcessLauncher.Instance,
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = store,
            ProductivityStore = productivity,
            SessionRecovery = recovery,
            ModHistory = modHistory,
            UnexpectedErrors = new UnexpectedErrorPresenter(
                ImmediateUiDispatcher.Instance,
                SystemClock.Instance,
                openWindow: static _ => false,
                activateWindow: static () => { },
                writeCrashLog: static (_, _) => { }),
            Notifications = new HeadlessNotificationService(),
            DialogServiceFactory = static _ => HeadlessDialogService.Instance
        });
        root.Scope.TrackCleanup(() => store.PrepareForApplicationShutdown());
        return root;
    }

    private static Scene3DPreviewSnapshot BuildSyntheticSceneSnapshot(string title, float itemOffsetX)
    {
        var min = new NVector3(itemOffsetX - 1f, -1f, -1f);
        var max = new NVector3(itemOffsetX + 1f, 1f, 1f);
        var item = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = $"{title}_Cube",
            HierarchyPath = $"/{title}/Cube",
            Layer = 0,
            LayerName = "Default",
            IsActive = true,
            MaterialName = "DefaultMat",
            ShaderName = "Standard",
            WorldMatrix = System.Numerics.Matrix4x4.CreateTranslation(itemOffsetX, 0f, 0f),
            WorldMin = min,
            WorldMax = max,
            Tint = NVector4.One
        };

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = title,
            Items = new[] { item },
            Layers = new[] { new SceneLayerSummary(0, "Default", 1) },
            BoundsMin = min,
            BoundsMax = max,
            FocusBoundsMin = min,
            FocusBoundsMax = max,
            RendererItemCount = 1
        };
    }

    private static AssetItem CreateSyntheticAssetItem(string name, ClassIDType type, long pathId)
    {
        var handle = new AssetHandle
        {
            SerializedFileName = "sharedassets0.assets",
            OriginalPath = Path.Combine(Path.GetTempPath(), "sharedassets0.assets"),
            PathID = pathId,
            Type = type,
            Name = name,
            ByteSize = 256,
            UniqueID = $"sharedassets0.assets#{pathId}"
        };
        return new AssetItem(handle, 0);
    }

    private static string StripComments(string source)
    {
        var noBlock = Regex.Replace(source, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return Regex.Replace(noBlock, @"//[^\r\n]*", string.Empty);
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private sealed class TrackingDisposable : IDisposable
    {
        private readonly Action? _onDispose;
        private int _disposeCount;

        public TrackingDisposable(string name, Action? onDispose = null)
        {
            Name = name;
            _onDispose = onDispose;
        }

        public string Name { get; }
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            _onDispose?.Invoke();
        }
    }

    private sealed class HeadlessNotificationService : INotificationService
    {
        public void Show(string title, string message, NotificationSeverity severity = NotificationSeverity.Info)
        {
        }

        public Task ShowAsync(string title, string message, NotificationSeverity severity = NotificationSeverity.Info, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void PublishStatus(string statusText)
        {
        }
    }

    private sealed class SavePathDialogService : IDialogService
    {
        private readonly string _savePath;

        public SavePathDialogService(string savePath)
        {
            _savePath = savePath;
        }

        public Task<IReadOnlyList<string>> PickOpenFilesAsync(FilePickerRequest request)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        public Task<string?> PickOpenFolderAsync(FolderPickerRequest request)
            => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(SaveFilePickerRequest request)
            => Task.FromResult<string?>(_savePath);

        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<RiskyLoadChoice> ShowRiskyLoadDialogAsync(string title, string message) => Task.FromResult(RiskyLoadChoice.Cancel);
        public Task<bool> ShowExportOptionsAsync(AppSettings settings) => Task.FromResult(false);
        public Task<ProjectManagerDialogResult?> ShowProjectManagerAsync(string? activeProjectPath) => Task.FromResult<ProjectManagerDialogResult?>(null);
        public Task<bool> CopyTextToClipboardAsync(string text) => Task.FromResult(false);
        public Task<bool> OpenPathInExplorerAsync(string path) => Task.FromResult(false);
        public Task<bool> OpenUrlAsync(string url) => Task.FromResult(false);
    }

    private sealed class FakeEagerProjectLoadingHost : IProjectLoadingHost
    {
        private readonly Action<FakeEagerProjectLoadingHost>? _onFilterAssetListAsync;
        private readonly Action<FakeEagerProjectLoadingHost>? _onFilterAssetClasses;

        public FakeEagerProjectLoadingHost(
            MainWindowViewModel viewModel,
            AssetsManager assetsManager,
            SQLiteProjectIndexCache sqliteCache,
            Action<FakeEagerProjectLoadingHost>? onFilterAssetListAsync = null,
            Action<FakeEagerProjectLoadingHost>? onFilterAssetClasses = null)
        {
            ViewModel = viewModel;
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            _onFilterAssetListAsync = onFilterAssetListAsync;
            _onFilterAssetClasses = onFilterAssetClasses;
        }

        public List<string> CallLog { get; } = new();
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public AppSettings AppSettings { get; } = new();
        public ProjectLaunchContext? ProjectContext => null;
        public IUiDispatcher UiDispatcher => ImmediateUiDispatcher.Instance;
        public ProjectScanResult? CurrentScanResult { get; set; }
        public bool IsWindowClosingOrClosed { get; set; }
        public bool IsReturningToProjectManager { get; set; }
        public long LazyIndexingSessionId => 1;
        public int LastReadableAssetFileCount => 1;
        public int LastEncryptedFileCount => 0;
        public bool IsArenaAssetListMode { get; set; }
        public bool IsBuildingAssetStructures { get; set; }
        public bool IsBuildingLazyConnections { get; set; }
        public int ExportableAssetCount { get; private set; }
        public int VisibleAssetCount => 0;
        public IReadOnlyList<AssetItem> VisibleAssets => Array.Empty<AssetItem>();
        public VirtualAssetList VisibleAssetItems => ViewModel.AssetList.VisibleItems;
        public IReadOnlyList<AssetClassItem> AssetClassItems => Array.Empty<AssetClassItem>();
        public AssetClassItem? ClassFilterOverride => null;
        public string? AssetListSortMember => null;
        public bool AssetListSortDescending => false;
        public string? CurrentSearchText => null;
        public string? CurrentlySelectedUniqueId => null;
        public int ForegroundLazyLoadCount => 0;
        public bool ActiveMeshMaterialsLoading => false;
        public bool IsVideoPreviewBusyForPreload => false;
        public ConcurrentDictionary<string, string> LazySourcePathBySerializedFile { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> LazySourceFileSearchCache { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> ResolvedSourcePathCache { get; } = new(StringComparer.OrdinalIgnoreCase);
        public object PreviewCacheLock { get; } = new();
        public object PreloaderLock { get; } = new();
        public HashSet<string> PreloadedUniqueIds { get; } = new(StringComparer.Ordinal);

        public HashSet<ClassIDType>? GetSelectedFilterTypesIfNotAll() => null;
        public List<ClassIDType> GetActiveFilterTypesList() => new();
        public Task<IReadOnlyList<string>> PickOpenFilesDialogAsync(string title, bool allowMultiple) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task<string?> PickLoadFolderDialogAsync(string title) => Task.FromResult<string?>(null);
        public Task<string?> PickExportFolderDialogAsync(string title) => Task.FromResult<string?>(null);
        public Task<RiskyLoadChoice> ConfirmFolderLoadIfRiskyAsync(string folderPath) => Task.FromResult(RiskyLoadChoice.Cancel);
        public Task<(int ReadableCount, int EncryptedCount, IReadOnlyList<StreamEncryptionBarrier> Barriers)> InspectSingleFilesForEncryptionAsync(string[] filePaths, bool allowPrompt)
            => Task.FromResult<(int, int, IReadOnlyList<StreamEncryptionBarrier>)>((filePaths.Length, 0, Array.Empty<StreamEncryptionBarrier>()));
        public Task<ProjectScanResult> PromptForDecryptionKeyOnScanIfNeededAsync(string folderPath, ProjectScanResult scanResult, string statusPrefix) => Task.FromResult(scanResult);
        public void EnsureLocalDecryptionLoaded(string? projectRoot) { }
        public void RecordLoadedSourcePaths(string[] paths, bool isEager, bool isSingleFiles, string statusPrefix) { }
        public void ApplyManualCoverageToUi(int readableCount, int encryptedCount, IReadOnlyList<StreamEncryptionBarrier> barriers) { }
        public void ApplyScanCoverageToUi(ProjectScanResult? scanResult) { }
        public double ComputeEffectiveLoadingProgress(double stagePercent) => stagePercent;
        public string FormatPartialCoverageSuffix() => string.Empty;
        public void SaveLoadFolder(string path) { }
        public void SaveExportFolder(string path) { }
        public void ResetFormPreservingWorkspaceTabs() { }
        public void PrepareWorkspaceTabsForLoadedProject() { }
        public void ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad() { }
        public void ApplyUnityVersionOption() { }
        public void StartProjectAnalysisAsync(string folderPath, bool forceRefresh) { }
        public bool PromptConfirmExternalCascade(int enqueuedSoFar, int currentFileExternalsCount) => false;
        public void ShowMemoryPressureError(MemoryPressureException ex) { }
        public void StatusStripUpdate(string text) { }
        public void Log(LoggerEvent loggerEvent, string message) { }
        public void ShowIndexingProgressPanel(IndexingProgressUpdate update, int percentDecimals = 1) { }
        public void ShowIndexingProgressPanel(ProjectIndexingState state, int percentDecimals = 1) { }
        public void ShowIndexingProgressPanel(string status, int processedFiles, int totalFiles, int pendingFiles, double percentComplete, string currentFile, string lastReadFile, DateTime? updatedAt, int percentDecimals = 1) { }
        public void BuildFilterTypeMenu() { }
        public void EnsureAssetListItemsSource() { }
        public void SyncFilterInputsToAssetListViewModel() { }

        public Task FilterAssetListAsync(CancellationToken token)
        {
            CallLog.Add("FilterAssetListAsync");
            _onFilterAssetListAsync?.Invoke(this);
            return Task.CompletedTask;
        }

        public void FilterAssetClasses()
        {
            CallLog.Add("FilterAssetClasses");
            _onFilterAssetClasses?.Invoke(this);
        }

        public void UpdateAssetClassesIncremental(List<AssetClassItem> items) { }
        public void RefreshLazySceneHierarchyAsync(long sessionId) { }
        public void ResetAssetGalleryThumbnails() { }
        public void TriggerAutoRefreshActivePreviewIfNeeded() { }
        public void SaveCurrentProjectAfterLoad(string? productName, int assetCount, int exportableAssetCount) { }
        public void ClearObjectToAssetItemCache() { }
        public void ClearPreviewSessionCachesAfterCacheClear() { }

        public void ApplyEagerBuildResult(ProjectAssetStructuresBuildResult result, bool incremental)
        {
            ExportableAssetCount = result.ExportableAssets.Count;
            CallLog.Add("ApplyEagerBuildResult");
        }

        public void ApplyEagerSceneHierarchy(List<GameObjectNode> eagerRoots)
        {
            CallLog.Add("ApplyEagerSceneHierarchy");
        }

        public bool IsIdentityArenaIndices(int[] indices, int count) => false;
        public bool IsStrictlyIncreasingIndices(int[] indices, int count) => false;
        public bool ShouldPauseBackgroundWork() => false;
        public Task WaitForUserInteractionPriorityToClearAsync(CancellationToken token) => Task.CompletedTask;
        public void YieldBackgroundWorkForUserInteraction() { }
        public string FormatAssetClass(AssetClassItem item) => item.Name;
        public bool ShouldSkipPreloadWindowForVideo(AssetItem currentItem) => false;
        public void RemovePendingFileFromProgressiveQueue(string sourcePath) { }
        public string? ResolveLazyHandleSourcePath(AssetHandle handle) => null;
        public void RememberLazySourcePath(string? sourcePath) { }
        public void RememberLazyHandleSourcePath(AssetHandle handle) { }
        public void RememberLazySourcePathForSerializedFile(string? serializedFileName, string? sourcePath) { }
        public OperationScope? BeginScopedOperation(TaskCenterCategory category, string title, string? detail = null, bool canCancel = true, CancellationToken externalCancellationToken = default) => null;
    }

    private sealed class FakeScene3DTextureProgressHost : IScene3DHost
    {
        public FakeScene3DTextureProgressHost(AssetsManager assetsManager, SQLiteProjectIndexCache sqliteCache)
        {
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            Scene3DPreview = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => false);
        }

        public Func<string?, List<ResolvedMeshSubMeshMaterial>>? ReadSlots { get; init; }
        public Action? OnConvert { get; init; }
        public Func<bool, TexturePreviewImageResult>? ReadThumbnail { get; init; }
        public Action<string>? OnResolveDiskPath { get; init; }
        public Action<Scene3DPreviewSnapshot>? OnMeshComplete { get; init; }
        public Action<Scene3DPreviewSnapshot, bool, bool, bool>? OnGlCompleted { get; init; }
        public bool IsClosingOrClosed => false;
        public bool IsWindowVisible => true;
        public bool IsViewportAvailable => true;
        public bool IsSceneModeActive => true;
        public bool IsTransformGizmoDragging => false;
        public AssetsManager AssetsManager { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public Scene3DPreviewViewModel Scene3DPreview { get; }
        public SceneTransformEditorViewModel? DockedTransformEditorVm => null;
        public MaterialEditorViewModel? DockedMaterialEditorVm => null;
        public int MaxCachedPreviewTextureDimension => 512;

        public void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal) => action();
        public void StatusStripUpdate(string text) { }
        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
        public Task<Scene3DLeavePromptChoice> ShowLeaveSceneSessionPromptAsync(int pendingCount) => Task.FromResult(Scene3DLeavePromptChoice.Discard);
        public Task<bool> ShowOpenModdingHubAfterQueuePromptAsync(int stagedCount, int totalQueued, int distinctFiles) => Task.FromResult(false);
        public Task OpenModdingHubAsync(int initialTabIndex) => Task.CompletedTask;
        public string? ResolveDiskPath(string serializedFileName)
        {
            OnResolveDiskPath?.Invoke(serializedFileName);
            return null;
        }
        public void RemovePendingFileFromProgressiveQueue(string diskPath) { }
        public Task ExpandLazySceneNodeAsync(GameObjectNode sceneRoot) => Task.CompletedTask;
        public Func<Renderer, Mesh?> CreateSceneMeshResolver() => static _ => null;
        public AssetHandle? FindMaterialHandleForPPtr(AssetStudio.Object owner, PPtr<Material> pptr) => null;
        public AssetHandle? FindTextureHandleForPPtr(Material owner, PPtr<Texture> pptr) => null;
        public AssetStudio.Object? ResolveSemanticRelationHandleForPreview(AssetHandle handle) => null;
        public string GetPreviewObjectKey(AssetStudio.Object obj) => obj.m_PathID.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public Texture2D? ResolveTexturePPtrForPreview(Material owner, PPtr<Texture> pptr) => null;
        public bool ShouldPreserveMaterialTextureAlpha(Material? material, string? shaderName = null) => false;
        public bool ShouldPreserveResolvedSlotTextureAlphaForPreview(ResolvedMeshSubMeshMaterial slot, string? meshOrObjectNameHint) => false;
        public List<ResolvedMeshSubMeshMaterial> TryLoadResolvedMeshMaterialsForPreview(Mesh mesh, string? rendererObjectKey) => ReadSlots?.Invoke(rendererObjectKey) ?? new();
        public AssetHandle? ResolveMaterialHandleByAssetIdForPreview(string materialAssetId) => null;
        public Material? ResolveMaterialForPreview(Material rootMat) => rootMat;
        public Texture2D? FindTextureForMaterial(Material mat) => null;
        public bool IsDecalMeshOrObjectName(string? name) => false;
        public string GetPreviewHandleName(string assetId, string fallback) => fallback;
        public float ClampPreviewColor(float channel) => Math.Clamp(channel, 0f, 1f);
        public string? ResolveLazyHandleSourcePath(AssetHandle handle) => null;
        public TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(string assetId, int maxDimension, bool isNormalMap) => ReadThumbnail?.Invoke(true);
        public TexturePreviewImageResult? LoadTexturePreviewThumbnail(Texture2D texture, int maxDimension, bool isNormalMap) => ReadThumbnail?.Invoke(false);

        public byte[]? ConvertPreviewImageToRgbaBytes(TexturePreviewImageResult? image, out int width, out int height, bool preserveAlpha, bool preserveRawAlpha)
        {
            OnConvert?.Invoke();
            if (image != null)
                return MeshPreviewMaterialResolver.ConvertScene3DPreviewImageToRgbaBytes(image, out width, out height, preserveAlpha, preserveRawAlpha);
            width = 1;
            height = 1;
            return new byte[] { 255, 128, 64, 255 };
        }

        public void ConvertBgraToPreviewRgbaInPlace(byte[] bgra, bool preserveAlpha) { }
        public (bool Meshes, bool Textures) DeferScene3DInspectionAssets(Scene3DPreviewSnapshot snapshot, bool streamMeshes) => (false, false);
        public void ApplyScene3DMeshBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch, bool forceGlUpload = false) { }
        public long GetPendingScene3DMeshUploadBytes() => 0;
        public long GetPendingScene3DTextureUploadBytes() => 0;
        public void ApplyScene3DTextureBatch(Scene3DPreviewSnapshot snapshot, IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch, bool forceGlUpload = false) { }
        public void NotifyDeferredGlFallbackSyncCompleted(Scene3DPreviewSnapshot snapshot, bool syncedMeshes, bool syncedTextures, bool completedSuccessfully) =>
            OnGlCompleted?.Invoke(snapshot, syncedMeshes, syncedTextures, completedSuccessfully);
        public void OnScene3DMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot) => OnMeshComplete?.Invoke(snapshot);
        public void SetScene3DAnimationFrame(Scene3DAnimationFrame frame) { }
        public void ClearScene3DAnimationFrame() { }
        public void SetAnimationScrubberSmallChange(double smallChange) { }
        public void StartAnimationTimer() { }
        public void StopAnimationTimer() { }
        public Task<AssetItem?> ResolveAssetItemAsync(string? sourceFileName, long pathId, ClassIDType expectedType, string? displayName) => Task.FromResult<AssetItem?>(null);
        public AssetStudio.Object? ResolveAssetForPreview(AssetItem item) => null;
        public void EnsureLocalHierarchyObjectsLoadedForFile(SerializedFile? file) { }
        public void StopShaderView() { }
        public void CloseAllDockedEditors(bool restoreLivePreview) { }
        public void ClearDockedAssetSessionEdit() { }
        public void RefreshActiveEditHistory() { }
        public void UpdateSelectedItemEditBadge() { }
        public void ForgetSessionAsset(Scene3DAssetSessionEdit edit) { }
        public void ClearAllViewportOverrides() { }
        public void ApplyLiveTransformOverride(Scene3DLiveTransformOverride liveOverride) { }
        public void RemoveLiveTransformOverride(string sourceFileName, long gameObjectPathId) { }
        public void SyncDockedTransformGizmo() { }
        public void SetSessionMaterialOverride(MaterialLivePreviewOverride liveOverride) { }
        public void RemoveSessionMaterialOverride(string fileName, long pathId) { }
        public string? ResolveCurrentProjectRootForHistory() => null;
        public string? TryFindMatchingAddressablesCatalog(string sourceFilePath) => null;
        public string DescribeTransformSpecSummary(TransformEditSpec spec) => string.Empty;
        public string DescribeGameObjectSpecSummary(GameObjectEditSpec spec) => string.Empty;
        public string DescribeMaterialSpecSummary(MaterialEditSpec spec) => string.Empty;

        public bool TryResolveLocalTextureEditTarget(
            MaterialPendingLocalTextureEdit localEdit,
            SerializedFile? materialSourceFile,
            string materialDiskPath,
            string? materialSerializedEntryName,
            out string? targetDiskPath,
            out string? targetSerializedEntry)
        {
            targetDiskPath = null;
            targetSerializedEntry = null;
            return false;
        }
    }

    private sealed class TempTestDir : IDisposable
    {
        private readonly DirectoryInfo _dir;

        public TempTestDir(string prefix)
        {
            _dir = Directory.CreateTempSubdirectory(prefix);
        }

        public string Root => _dir.FullName;

        public void Dispose()
        {
            try
            {
                if (_dir.Exists)
                {
                    _dir.Delete(recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
