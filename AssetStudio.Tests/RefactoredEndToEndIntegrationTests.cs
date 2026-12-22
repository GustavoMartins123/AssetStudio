#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.ProjectStorage;
using AssetStudio.Updates;
using Xunit;
using UnityObject = AssetStudio.Object;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class RefactoredEndToEndIntegrationTests
{
    private const string Fixture60005BundleRelative = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60005Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60005TextAssetPathId = 6536223139857824099L;
    private const string Fixture60005NotesTruthRelative = "6000.5/fixture/Truth/notes.txt";
    private const string Fixture60005SineMonoTruthRelative = "6000.5/fixture/Truth/sine_mono.wav";
    private const string Fixture60005VideoTruthRelative = "6000.5/fixture/Truth/fixture_video.webm";
    private const string Fixture60005AnimatedMeshRelative = "6000.5/animated-mesh/sail.bundle";
    private const string Fixture60000VideoBundleRelative = "6000.0/StandaloneWindows64/video";
    private const string Fixture60000HdrTerrainRelative = "6000.0/StandaloneWindows64/hdr-terrain";
    private const string Fixture20223PlayerAssetsRelative = "2022.3/player-mono/sharedassets0.assets";
    private const string Fixture20223PlayerResSRelative = "2022.3/player-mono/sharedassets0.assets.resS";
    private const string Fixture20223PlayerResourceRelative = "2022.3/player-mono/sharedassets0.resource";

    private static readonly TimeSpan AsyncTimeout = TimeSpan.FromSeconds(15);

    private static readonly TeardownStage[] ExpectedTeardownStages =
    [
        TeardownStage.BlockNewOperations,
        TeardownStage.RequestCancellation,
        TeardownStage.AwaitInFlightOperations,
        TeardownStage.StopStreaming,
        TeardownStage.SuspendRendering,
        TeardownStage.SynchronizeGraphics,
        TeardownStage.ReleasePreviews,
        TeardownStage.UnregisterEvents,
        TeardownStage.ReleaseNativeResources,
        TeardownStage.ReleaseSessionCaches,
        TeardownStage.CloseConnections,
        TeardownStage.ReleaseFiles,
        TeardownStage.DisposeProjectContext
    ];

    private static readonly JsonSerializerOptions JournalJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task AppStartupAndShutdown_CompositionRootInitializesPreferencesCancelsInFlightWorkAndReleasesScopes()
    {
        var originalCulture = Thread.CurrentThread.CurrentCulture;
        try
        {
            using var temp = new TempDirectoryScope("e2e-app-lifecycle");
            var (rootRef, sessionRef, reachedStages, gpuLogs, inFlightCancelled, cleanRecoveryAfterShutdown) =
                await RunIsolatedAppStartupAndShutdownAsync(temp.Root);

            Assert.Equal(ExpectedTeardownStages, reachedStages);
            Assert.NotEmpty(gpuLogs);
            Assert.True(inFlightCancelled);
            Assert.True(cleanRecoveryAfterShutdown);

            for (var attempt = 0; attempt < 20 && (IsWeakTargetAlive(sessionRef) || IsWeakTargetAlive(rootRef)); attempt++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                await Task.Yield();
            }

            Assert.False(IsWeakTargetAlive(sessionRef), "ProjectSessionScope should be released after unified teardown and disposal.");
            Assert.False(IsWeakTargetAlive(rootRef), "ApplicationCompositionRoot should be released after shutdown disposal.");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = originalCulture;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsWeakTargetAlive<T>(WeakReference<T> weakRef) where T : class => weakRef.TryGetTarget(out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(
        WeakReference<ApplicationCompositionRoot> RootRef,
        WeakReference<ProjectSessionScope> SessionRef,
        TeardownStage[] ReachedStages,
        string[] GpuLogs,
        bool InFlightCancelled,
        bool CleanRecoveryAfterShutdown)> RunIsolatedAppStartupAndShutdownAsync(string rootDir)
    {
        var projectAlphaDir = Path.Combine(rootDir, "alpha");
        var projectBetaDir = Path.Combine(rootDir, "beta");
        Directory.CreateDirectory(projectAlphaDir);
        Directory.CreateDirectory(projectBetaDir);

        var alphaBundle = CopyFixture(Fixture60005BundleRelative, projectAlphaDir, "alpha.bundle");
        var betaAssets = CopyPlayerMonoFixture(projectBetaDir);

        var storePath = Path.Combine(rootDir, "projects.json");
        var productivityPath = Path.Combine(rootDir, "workspace-productivity.json");
        var recoveryPath = Path.Combine(rootDir, "session-recovery.json");

        using var store = new ProjectManagerStore(storePath);
        var disabledUpdateSettings = store.LoadGlobalSettings();
        disabledUpdateSettings.CheckForUpdatesOnStartup = false;
        store.SaveGlobalSettings(disabledUpdateSettings);

        var productivityStore = new WorkspaceProductivityStore(productivityPath);
        using var recovery = new SessionRecoveryService(recoveryPath);
        using var taskCenter = new TaskCenterService();
        var localization = new LocalizationService(LocalizationService.DefaultCultureName);

        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = store,
            ProductivityStore = productivityStore,
            SessionRecovery = recovery,
            TaskCenterService = taskCenter,
            Localization = localization,
            ModHistory = new ModHistoryStore(Path.Combine(rootDir, "mod-history.json")),
            ProjectAnalysis = new ProjectAnalysisService(Path.Combine(rootDir, "project-analysis"))
        });

        var updateVm = root.EnsureUpdateViewModel();
        using var renderScope = root.RenderDeviceScopeFactory.Create("startup-check");
        using var lifecycle = new ApplicationLifecycleCoordinator(
            root.Scope,
            renderScope,
            () => root.UpdateCoordinator);

        ApplicationLifecycleCoordinator.InitializeThreadCulture();
        Assert.Equal("en-US", Thread.CurrentThread.CurrentCulture.Name);

        var gpuLogs = new List<string>();
        _ = lifecycle.DetectGpuTexturePreviewSupport((_, msg) => gpuLogs.Add(msg));
        Assert.NotEmpty(gpuLogs);

        var settings = root.Settings.LoadGlobalSettings();
        ApplicationLifecycleCoordinator.ApplyThemePreference(
            AppThemePreference.Dark,
            settings,
            () => root.Settings.SaveGlobalSettings(settings),
            static _ => { });
        Assert.Equal("Dark", root.Settings.LoadGlobalSettings().SelectedTheme);

        Assert.True(root.Localization.SetCulture(LocalizationService.PortugueseBrazilCultureName));
        Assert.Equal(LocalizationService.PortugueseBrazilCultureName, root.Localization.CurrentCultureName);
        Assert.True(root.Localization.SetCulture(LocalizationService.DefaultCultureName));
        Assert.Equal(LocalizationService.DefaultCultureName, root.Localization.CurrentCultureName);

        lifecycle.ScheduleStartupUpdateCheck(root.UpdateCoordinator);
        Assert.NotNull(updateVm);

        var sessionA = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "startup-alpha",
            ProjectRootPath = projectAlphaDir,
            IndexCacheDirectory = Path.Combine(rootDir, "cache-alpha"),
            IsLazyMode = false
        }, activate: true);

        var sessionB = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "startup-beta",
            ProjectRootPath = projectBetaDir,
            IndexCacheDirectory = Path.Combine(rootDir, "cache-beta"),
            IsLazyMode = false
        }, activate: false);

        sessionA.ProjectSession.AssetsManager.LoadFiles(alphaBundle);
        sessionB.ProjectSession.AssetsManager.LoadFiles(betaAssets);
        Assert.NotEmpty(sessionA.ProjectSession.AssetsManager.assetsFileList);
        Assert.NotEmpty(sessionB.ProjectSession.AssetsManager.assetsFileList);

        root.SessionRecovery.BeginSession(
            projectKey: sessionA.ProjectKey,
            projectId: "proj-alpha",
            projectName: "Alpha",
            projectRootPath: projectAlphaDir,
            activity: WorkspaceActivityKind.Inspection,
            leftTab: WorkspaceLeftTab.AssetList,
            rightTab: WorkspaceRightTab.Preview);
        root.SessionRecovery.UpdateUncommittedEdits(
        [
            new UncommittedDraftDescriptor
            {
                AssetUniqueId = "alpha#1",
                AssetName = "notes",
                AssetType = "TextAsset",
                SourceFile = "alpha.bundle",
                PathId = Fixture60005TextAssetPathId,
                Summary = "Pending draft"
            }
        ]);
        Assert.NotNull(root.SessionRecovery.DetectPendingRecovery());

        var taskEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var taskCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var activeOpScope = sessionA.ProjectSession.CreateOperationScope(
            TaskCenterCategory.Indexing,
            "Startup background index",
            "Alpha index",
            canCancel: true);

        var inFlightTask = Task.Run(async () =>
        {
            var cancellationSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var _reg = activeOpScope.CancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetResult(),
                cancellationSignal);
            taskEntered.TrySetResult();
            await cancellationSignal.Task.ConfigureAwait(false);
            if (activeOpScope.CancellationToken.IsCancellationRequested)
            {
                activeOpScope.MarkCancelled();
                taskCancelled.TrySetResult(true);
            }
        });
        sessionA.ProjectSession.RegisterInFlightTask(inFlightTask);
        await taskEntered.Task.WaitAsync(AsyncTimeout);

        var reachedStages = new List<TeardownStage>();
        using var mainVm = root.CreateMainWindowViewModel(sessionA.Workspace, sessionA.ProjectSession);
        var teardownHost = new TestSessionTeardownHost(
            mainVm,
            sessionA.ProjectSession,
            sessionA.Workspace,
            renderScope,
            onReleaseFiles: () => root.SessionRecovery.MarkCleanShutdown());

        using var lifetimeCoordinator = new ResourceLifetimeCoordinator(
            ImmediateUiDispatcher.Instance,
            onTeardownStage: null,
            onStageReached: stage => reachedStages.Add(stage));

        var teardownOk = await lifetimeCoordinator.ExecuteUnifiedTeardownAsync(teardownHost, AsyncTimeout);
        Assert.True(teardownOk);

        var cancelledObserved = await taskCancelled.Task.WaitAsync(AsyncTimeout);
        Assert.True(cancelledObserved);
        Assert.Null(root.SessionRecovery.DetectPendingRecovery());

        var rootRef = new WeakReference<ApplicationCompositionRoot>(root);
        var sessionRef = new WeakReference<ProjectSessionScope>(sessionA.ProjectSession);

        await root.ProjectSessionRegistry.CloseAllSessionsAsync();
        await root.DisposeAsync();
        await recovery.DrainActiveWritesAsync();

        return (rootRef, sessionRef, reachedStages.ToArray(), gpuLogs.ToArray(), cancelledObserved, recovery.DetectPendingRecovery() == null);
    }

    [Fact]
    public async Task ProjectOpenSwitchMultiTabAndColdRestartRecovery_RehydratesRealFixtureSessionsAndTabs()
    {
        using var temp = new TempDirectoryScope("e2e-project-cold-restart");
        var alphaDir = Path.Combine(temp.Root, "ProjectAlpha");
        var betaDir = Path.Combine(temp.Root, "ProjectBeta");
        Directory.CreateDirectory(alphaDir);
        Directory.CreateDirectory(betaDir);

        var alphaBundle = CopyFixture(Fixture60005BundleRelative, alphaDir, "fixture.bundle");
        var betaAssets = CopyPlayerMonoFixture(betaDir);

        var storePath = Path.Combine(temp.Root, "projects.json");
        var productivityPath = Path.Combine(temp.Root, "workspace-productivity.json");
        var recoveryPath = Path.Combine(temp.Root, "session-recovery.json");

        string alphaProjectKey = WorkspaceProductivityStore.NormalizeProjectKey(alphaDir);
        string savedAssetUniqueId;
        long savedAssetPathId;
        byte[] originalTextBytes;

        using (var store = new ProjectManagerStore(storePath))
        using (var recovery = new SessionRecoveryService(recoveryPath))
        using (var taskCenter = new TaskCenterService())
        using (var root = CreateCompositionRoot(temp.Root, store, new WorkspaceProductivityStore(productivityPath), recovery, taskCenter))
        {
            var alphaProject = new ManagedProject { Name = "Alpha", ProjectRoot = alphaDir, LastLoadPath = alphaBundle };
            var betaProject = new ManagedProject { Name = "Beta", ProjectRoot = betaDir, LastLoadPath = betaAssets };
            store.SaveProject(alphaProject);
            store.SaveProject(betaProject);

            var alphaContext = new ProjectLaunchContext(store, alphaProject, store.LoadProjectSettings(alphaProject));
            var sessionA = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
            {
                ProjectKey = alphaProjectKey,
                ProjectRootPath = alphaDir,
                ProjectContext = alphaContext,
                IndexCacheDirectory = Path.Combine(temp.Root, "cache-a"),
                IsLazyMode = false
            }, activate: true);

            var sessionCoordA = new ProjectSessionCoordinator(
                root.Scope,
                sessionA.ProjectSession,
                sessionA.Workspace,
                sessionA.ProjectSession.SessionCoordinator,
                sessionA.ProjectSession.PreviewCoordinator,
                ImmediateUiDispatcher.Instance);
            _ = sessionCoordA.BeginSessionTransition(alphaProjectKey);

            using var vmA = root.CreateMainWindowViewModel(sessionA.Workspace, sessionA.ProjectSession);
            vmA.ProjectSession.SetLoadedProject(alphaDir, displayName: "Alpha");

            var tabHostA = new TestWorkspaceTabHost(vmA, sessionA.ProjectSession.AssetsManager, sessionA.ProjectSession.SqliteIndexCache, alphaProjectKey);
            using var tabCoordA = new WorkspaceTabCoordinator(tabHostA, () => sessionA.Workspace, ImmediateUiDispatcher.Instance);
            tabCoordA.Initialize();

            using var loadingCoordA = new ProjectLoadingCoordinator();
            var loadHostA = new TestProjectLoadingHost(vmA, sessionA.ProjectSession, alphaContext, sessionCoordA, tabCoordA);
            await loadingCoordA.LoadSingleFilesCoreAsync(loadHostA, [alphaBundle], allowPrompt: false, "Opening Alpha");

            Assert.NotEmpty(sessionA.ProjectSession.AssetsManager.assetsFileList);
            Assert.NotEmpty(loadHostA.EagerExportableAssets);

            var selectedAsset = loadHostA.EagerExportableAssets.First(a => a.Type == ClassIDType.TextAsset);
            var selectedTextAsset = Assert.IsType<TextAsset>(selectedAsset.Asset);
            originalTextBytes = selectedTextAsset.m_Script.ToArray();
            savedAssetPathId = selectedAsset.PathID;
            savedAssetUniqueId = selectedAsset.Handle?.UniqueID
                ?? (selectedAsset.SourceFile != null ? AssetHandle.BuildUniqueID(selectedAsset.SourceFile, selectedAsset.PathID) : selectedAsset.UniqueID);

            var assetTab = vmA.WorkspaceTabs.ActiveTab!;
            assetTab.AssetUniqueId = savedAssetUniqueId;
            assetTab.PathId = selectedAsset.PathID;
            assetTab.AssetType = selectedAsset.DisplayType;
            assetTab.AssetTypeId = (int)selectedAsset.Type;
            assetTab.SerializedFileName = selectedAsset.SourceFile?.fileName ?? "fixture.bundle";
            assetTab.Title = selectedAsset.Name;
            assetTab.ActiveLeftTab = WorkspaceLeftTab.AssetList;
            assetTab.ActiveRightTab = WorkspaceRightTab.Preview;

            var sceneState = new WorkspaceTabScene3DState
            {
                SceneTitle = "Alpha Scene",
                SceneSerializedFileName = sessionA.ProjectSession.AssetsManager.assetsFileList[0].fileName,
                SceneSourcePath = alphaBundle,
                EntireScene = true,
                IsWalkModeEnabled = true,
                HasCameraPose = true,
                CameraPosX = 1.5f,
                CameraPosY = 2.5f,
                CameraPosZ = -4.0f
            };
            var sceneContext = new WorkspaceTabContext
            {
                Title = "Alpha Scene 3D",
                Subtitle = "Scene 3D",
                ContentKind = WorkspaceTabContentKind.Scene3D,
                Scene3DState = sceneState,
                ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
                ActiveRightTab = WorkspaceRightTab.Preview
            };
            var sceneTab = vmA.WorkspaceTabs.OpenNewTab(sceneContext);

            var editorContext = new WorkspaceTabContext
            {
                Title = "Notes Editor",
                AssetUniqueId = savedAssetUniqueId,
                PathId = selectedAsset.PathID,
                AssetType = "TextAsset",
                AssetTypeId = (int)ClassIDType.TextAsset,
                SerializedFileName = selectedAsset.SourceFile?.fileName ?? "fixture.bundle",
                ActiveLeftTab = WorkspaceLeftTab.AssetList,
                ActiveRightTab = WorkspaceRightTab.Dump,
                SearchQuery = "notes"
            };
            _ = vmA.WorkspaceTabs.OpenNewTab(editorContext);

            vmA.WorkspaceTabs.ActivateTab(sceneTab);
            vmA.WorkspaceTabs.SaveToStore();
            vmA.WorkspaceTabs.FlushPendingSave();
            Assert.Equal(3, vmA.WorkspaceTabs.TabCount);

            var sessionB = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
            {
                ProjectKey = WorkspaceProductivityStore.NormalizeProjectKey(betaDir),
                ProjectRootPath = betaDir,
                ProjectContext = new ProjectLaunchContext(store, betaProject, store.LoadProjectSettings(betaProject)),
                IndexCacheDirectory = Path.Combine(temp.Root, "cache-b"),
                IsLazyMode = false
            }, activate: true);

            sessionB.ProjectSession.AssetsManager.LoadFiles(betaAssets);
            Assert.Equal(sessionB.SessionId, root.ProjectSessionRegistry.ActiveSession?.SessionId);
            Assert.Contains(sessionB.ProjectSession.AssetsManager.assetsFileList, sf => string.Equals(sf.fileName, "sharedassets0.assets", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(sessionA.ProjectSession.AssetsManager.assetsFileList, sf => string.Equals(sf.fileName, "sharedassets0.assets", StringComparison.OrdinalIgnoreCase));

            root.ProjectSessionRegistry.ActivateSession(sessionA.SessionId);
            Assert.Equal(sessionA.SessionId, root.ProjectSessionRegistry.ActiveSession?.SessionId);

            // Simulate ungraceful termination by persisting an active checkpoint without clean shutdown.
            recovery.BeginSession(
                projectKey: alphaProjectKey,
                projectId: alphaProject.Id,
                projectName: alphaProject.Name,
                projectRootPath: alphaDir,
                activity: WorkspaceActivityKind.Inspection,
                leftTab: WorkspaceLeftTab.SceneHierarchy,
                rightTab: WorkspaceRightTab.Preview);
            recovery.UpdateCheckpoint(state =>
            {
                state.OpenLoadPaths = [alphaBundle];
                state.IsLazyMode = false;
                state.SelectedAssetUniqueId = savedAssetUniqueId;
                state.SelectedAssetPathId = selectedAsset.PathID;
                state.SelectedAssetName = selectedAsset.Name;
                state.ActiveSearchQuery = "notes";
                state.UncommittedEdits = new UncommittedEditsSummary
                {
                    HasUncommittedEdits = true,
                    DraftCount = 1,
                    Drafts =
                    [
                        new UncommittedDraftDescriptor
                        {
                            AssetUniqueId = savedAssetUniqueId,
                            AssetName = selectedAsset.Name,
                            AssetType = "TextAsset",
                            SourceFile = selectedAsset.SourceFile?.fileName ?? "fixture.bundle",
                            PathId = selectedAsset.PathID,
                            Summary = "Unsaved edit from crashed process"
                        }
                    ]
                };
            });
            vmA.SyncWorkspaceTabsToSessionRecovery();
            recovery.FlushPendingCheckpoint();

            await root.ProjectSessionRegistry.CloseAllSessionsAsync();
        }

        // Cold restart using fresh composition root, stores, ViewModel, and tab coordinator.
        using (var store = new ProjectManagerStore(storePath))
        using (var recovery = new SessionRecoveryService(recoveryPath))
        using (var taskCenter = new TaskCenterService())
        using (var restartedRoot = CreateCompositionRoot(temp.Root, store, new WorkspaceProductivityStore(productivityPath), recovery, taskCenter))
        {
            Assert.NotNull(restartedRoot.SessionRecovery.DetectPendingRecovery());

            var session = restartedRoot.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
            {
                ProjectKey = alphaProjectKey,
                ProjectRootPath = alphaDir,
                IndexCacheDirectory = Path.Combine(temp.Root, "cache-restart"),
                IsLazyMode = false
            }, activate: true);

            using var restartedVm = restartedRoot.CreateMainWindowViewModel(session.Workspace, session.ProjectSession);
            restartedVm.ProjectSession.SetLoadedProject(alphaDir);
            var tabHost = new TestWorkspaceTabHost(restartedVm, session.ProjectSession.AssetsManager, session.ProjectSession.SqliteIndexCache, alphaProjectKey);
            using var restartedTabCoord = new WorkspaceTabCoordinator(tabHost, () => session.Workspace, ImmediateUiDispatcher.Instance);
            restartedTabCoord.Initialize();

            Assert.True(restartedVm.SessionRecovery.CheckForPendingRecovery());
            Assert.True(restartedVm.SessionRecovery.HasPendingRecovery);

            await restartedVm.SessionRecovery.RestoreWorkspaceSessionCommand.ExecuteAsync();

            Assert.True(restartedVm.SessionRecovery.LastRestoreSucceeded);
            Assert.NotNull(restartedVm.SessionRecovery.LastRestorePlan);
            Assert.Equal(1, restartedVm.SessionRecovery.LastRestorePlan!.SkippedUncommittedDraftCount);
            Assert.Single(restartedVm.SessionRecovery.LastRestorePlan.UncommittedDrafts);
            Assert.False(session.Workspace.EditHistory.CanUndo);
            Assert.Empty(session.ProjectSession.ModBatchQueue.GetSnapshot());
            Assert.Equal(3, restartedVm.WorkspaceTabs.TabCount);

            var restoredContexts = restartedVm.WorkspaceTabs.ExportTabContexts();
            var restoredTitles = restoredContexts.Select(static t => t.Title).ToArray();
            Assert.Contains("Alpha Scene 3D", restoredTitles);
            Assert.Contains("Notes Editor", restoredTitles);
            Assert.Contains(restoredContexts, t => string.Equals(t.AssetUniqueId, savedAssetUniqueId, StringComparison.Ordinal));
            Assert.Equal("Alpha Scene 3D", restartedVm.WorkspaceTabs.ActiveTab?.Title);

            var restoredPath = restartedVm.SessionRecovery.LastRestorePlan.OpenLoadPaths.Single();
            session.ProjectSession.AssetsManager.LoadFiles(restoredPath);
            Assert.NotEmpty(session.ProjectSession.AssetsManager.assetsFileList);
            var restoredTextAsset = session.ProjectSession.AssetsManager.assetsFileList
                .SelectMany(static f => f.Objects)
                .OfType<TextAsset>()
                .First(t => t.m_PathID == savedAssetPathId);
            Assert.Equal(originalTextBytes, restoredTextAsset.m_Script);

            restartedRoot.SessionRecovery.MarkCleanShutdown();
            Assert.Null(restartedRoot.SessionRecovery.DetectPendingRecovery());

            await restartedRoot.ProjectSessionRegistry.CloseAllSessionsAsync();
        }
    }

    [Fact]
    public async Task ConcurrentProjectLoadingAndMidOperationCancellation_CancelsOnlyTargetSessionWithoutCorruption()
    {
        using var temp = new TempDirectoryScope("e2e-concurrent-cancel");
        var alphaDir = Path.Combine(temp.Root, "Alpha");
        var betaDir = Path.Combine(temp.Root, "Beta");
        var cacheAlpha = Path.Combine(temp.Root, "CacheAlpha");
        var cacheBeta = Path.Combine(temp.Root, "CacheBeta");
        Directory.CreateDirectory(alphaDir);
        Directory.CreateDirectory(betaDir);
        Directory.CreateDirectory(cacheAlpha);
        Directory.CreateDirectory(cacheBeta);

        var alphaBundle = CopyFixture(Fixture60005BundleRelative, alphaDir, "alpha.bundle");
        var betaAssets = CopyPlayerMonoFixture(betaDir);

        using var store = new ProjectManagerStore(Path.Combine(temp.Root, "projects.json"));
        using var recovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json"));
        using var taskCenter = new TaskCenterService();
        using var root = CreateCompositionRoot(temp.Root, store, new WorkspaceProductivityStore(Path.Combine(temp.Root, "productivity.json")), recovery, taskCenter);

        var sessionA = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "concurrent-alpha",
            ProjectRootPath = alphaDir,
            IndexCacheDirectory = cacheAlpha,
            IsLazyMode = true
        }, activate: true);

        var sessionB = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "concurrent-beta",
            ProjectRootPath = betaDir,
            IndexCacheDirectory = cacheBeta,
            IsLazyMode = true
        }, activate: false);

        using var opCoordA = new OperationCoordinator(ImmediateUiDispatcher.Instance, taskCenter: root.TaskCenter)
        {
            ProjectSessionScope = sessionA.ProjectSession,
            DescriptorOperationScopeFactory = (desc, ct) => sessionA.ProjectSession.CreateOperationScope(desc, ct)
        };
        using var opCoordB = new OperationCoordinator(ImmediateUiDispatcher.Instance, taskCenter: root.TaskCenter)
        {
            ProjectSessionScope = sessionB.ProjectSession,
            DescriptorOperationScopeFactory = (desc, ct) => sessionB.ProjectSession.CreateOperationScope(desc, ct)
        };

        var alphaLoadedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaReleaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var loadTaskA = opCoordA.RunScopedOperationAsync(
            TaskCenterCategory.Loading,
            "Load Alpha",
            async (_, token) =>
            {
                sessionA.ProjectSession.AssetsManager.LoadFiles(alphaBundle);
                alphaLoadedGate.TrySetResult();
                using var _reg = token.Register(() => alphaReleaseGate.TrySetResult());
                await alphaReleaseGate.Task.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return sessionA.ProjectSession.AssetsManager.ProjectIndex.Count;
            },
            detail: alphaBundle,
            canCancel: true);

        var loadTaskB = opCoordB.RunScopedOperationAsync(
            TaskCenterCategory.Loading,
            "Load Beta",
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                sessionB.ProjectSession.AssetsManager.LoadFiles(betaAssets);
                var scan = ProjectScanner.ScanFolder(betaDir);
                var signature = sessionB.ProjectSession.SqliteIndexCache.GetFolderSignature(scan);
                var handles = sessionB.ProjectSession.AssetsManager.ProjectIndex.GetHandles().ToArray();
                Assert.True(sessionB.ProjectSession.SqliteIndexCache.SaveIndexCache(
                    betaDir,
                    signature,
                    scan,
                    sessionB.ProjectSession.AssetsManager.assetsFileList[0].unityVersion,
                    handles,
                    markIndexingCompleted: true));
                return Task.FromResult(handles.Length);
            },
            detail: betaAssets,
            canCancel: true);

        await alphaLoadedGate.Task.WaitAsync(AsyncTimeout);

        var cancelledCount = taskCenter.CancelSessionTasks(sessionA.SessionId);
        Assert.Equal(1, cancelledCount);
        opCoordA.CancelActiveOperations();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loadTaskA.WaitAsync(AsyncTimeout));
        var betaHandleCount = await loadTaskB.WaitAsync(AsyncTimeout);

        Assert.True(betaHandleCount > 0);
        Assert.Equal(0, opCoordA.ActiveScopedOperationCount);
        Assert.Equal(0, opCoordB.ActiveScopedOperationCount);

        var alphaEntries = taskCenter.GetSessionSnapshot(sessionA.SessionId);
        var betaEntries = taskCenter.GetSessionSnapshot(sessionB.SessionId);
        Assert.Contains(alphaEntries, e => e.State == TaskCenterState.Cancelled);
        Assert.Contains(betaEntries, e => e.State == TaskCenterState.Completed);

        // Verify surviving session cache persisted cleanly and reads back in a fresh cache instance.
        var betaScan = ProjectScanner.ScanFolder(betaDir);
        using var verifyCache = new SQLiteProjectIndexCache(cacheBeta);
        var betaSig = verifyCache.GetFolderSignature(betaScan);
        var hydratedIndex = new ProjectIndex();
        Assert.True(verifyCache.LoadIndexCacheIntoProjectIndex(betaDir, betaSig, hydratedIndex, out _));
        Assert.Equal(betaHandleCount, hydratedIndex.Count);

        await root.ProjectSessionRegistry.CloseAllSessionsAsync();
    }

    [Fact]
    public async Task GlobalSearchAndReferenceNavigation_IndexesRealFixtureQueriesAndTraversesHistoryWithIsolation()
    {
        using var temp = new TempDirectoryScope("e2e-search-refs-nav");
        var alphaDir = Path.Combine(temp.Root, "Alpha");
        var betaDir = Path.Combine(temp.Root, "Beta");
        var cacheAlpha = Path.Combine(temp.Root, "CacheAlpha");
        Directory.CreateDirectory(alphaDir);
        Directory.CreateDirectory(betaDir);
        Directory.CreateDirectory(cacheAlpha);

        var alphaBundle = CopyFixture(Fixture60005BundleRelative, alphaDir, "fixture.bundle");
        var betaAssets = CopyPlayerMonoFixture(betaDir);
        var truthNotes = File.ReadAllText(UnityFixtureCorpus.File(Fixture60005NotesTruthRelative), Encoding.UTF8).Trim();
        var contentSnippet = truthNotes.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0];

        using var store = new ProjectManagerStore(Path.Combine(temp.Root, "projects.json"));
        using var recovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json"));
        using var taskCenter = new TaskCenterService();
        using var root = CreateCompositionRoot(temp.Root, store, new WorkspaceProductivityStore(Path.Combine(temp.Root, "productivity.json")), recovery, taskCenter);

        var sessionA = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "search-alpha",
            ProjectRootPath = alphaDir,
            IndexCacheDirectory = cacheAlpha,
            IsLazyMode = false
        }, activate: true);

        var sessionB = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "search-beta",
            ProjectRootPath = betaDir,
            IndexCacheDirectory = Path.Combine(temp.Root, "CacheBeta"),
            IsLazyMode = false
        }, activate: false);

        sessionA.ProjectSession.AssetsManager.LoadFiles(alphaBundle);
        sessionB.ProjectSession.AssetsManager.LoadFiles(betaAssets);

        var loadedFilesA = sessionA.ProjectSession.AssetsManager.assetsFileList;
        Assert.NotEmpty(loadedFilesA);

        var eagerItems = new List<AssetItem>();
        foreach (var sf in loadedFilesA)
        {
            var origin = AssetHandleOrigin.Intern(sf);
            foreach (var obj in sf.Objects)
            {
                var handle = AssetHandle.CreateCanonical(
                    origin,
                    obj.m_PathID,
                    name: ResolveObjectName(obj),
                    type: obj.type,
                    byteSize: obj.byteSize,
                    sourceFile: sf,
                    realObject: obj);
                sessionA.ProjectSession.AssetsManager.ProjectIndex.AddHandle(handle);
                eagerItems.Add(new AssetItem(handle) { Asset = obj, SourceFile = sf });
            }
        }
        Assert.Equal(eagerItems.Count, sessionA.ProjectSession.AssetsManager.ProjectIndex.Count);

        var scanA = ProjectScanner.ScanFolder(alphaDir);
        var sigA = sessionA.ProjectSession.SqliteIndexCache.GetFolderSignature(scanA);
        Assert.True(sessionA.ProjectSession.SqliteIndexCache.SaveIndexCache(
            alphaDir,
            sigA,
            scanA,
            loadedFilesA[0].unityVersion,
            sessionA.ProjectSession.AssetsManager.ProjectIndex.GetHandles(),
            markIndexingCompleted: true));

        // Real GlobalProjectQueryService query against ProjectIndex and TextAsset content.
        var metadataResult = GlobalProjectQueryService.SearchAssets(
            new GlobalSearchQuery { QueryText = "fixture", SearchTextAssetContents = false },
            sessionA.ProjectSession.AssetsManager.ProjectIndex,
            sessionA.ProjectSession.AssetsManager,
            sessionA.ProjectSession.SqliteIndexCache,
            alphaDir,
            sigA);
        Assert.Null(metadataResult.ErrorMessage);
        Assert.NotEmpty(metadataResult.Hits);
        Assert.Equal(GlobalSearchIndexSource.ProjectIndex, metadataResult.Coverage.IndexSource);

        var contentResult = GlobalProjectQueryService.SearchAssets(
            new GlobalSearchQuery { QueryText = contentSnippet, TypeFilter = ClassIDType.TextAsset, SearchTextAssetContents = true },
            sessionA.ProjectSession.AssetsManager.ProjectIndex,
            sessionA.ProjectSession.AssetsManager);
        Assert.Contains(contentResult.Hits, h => h.AssetType == ClassIDType.TextAsset && string.Equals(h.Name, "notes", StringComparison.OrdinalIgnoreCase));

        // Hydrated SQLite cache fallback when caller passes no live ProjectIndex.
        var hydratedResult = GlobalProjectQueryService.SearchAssets(
            new GlobalSearchQuery { QueryText = "fixture" },
            projectIndex: null,
            assetsManager: null,
            sqliteCache: sessionA.ProjectSession.SqliteIndexCache,
            folderPath: alphaDir,
            signature: sigA);
        Assert.Equal(GlobalSearchIndexSource.SqliteCacheHydrated, hydratedResult.Coverage.IndexSource);
        Assert.NotEmpty(hydratedResult.Hits);

        // Exercise AssetSearchCoordinator over real SceneHierarchy built from fixture GameObjects.
        var rootGameObjects = loadedFilesA
            .SelectMany(static f => f.Objects.OfType<GameObject>())
            .Where(static go => go.m_Transform?.m_Father?.TryGet(out _) != true)
            .ToList();
        Assert.NotEmpty(rootGameObjects);
        var sceneTreeRoots = SceneHierarchyBuilderService.BuildGameObjectTreeNodes(rootGameObjects, null, out _, out _);
        Assert.NotEmpty(sceneTreeRoots);

        var sceneHierarchyVm = new SceneHierarchyViewModel(static a => a());
        sceneHierarchyVm.SetEagerSceneRoots(sceneTreeRoots);
        var searchHost = new TestAssetSearchHost(sceneHierarchyVm, sceneTreeRoots);
        var searchCoordinator = new AssetSearchCoordinator(searchHost);

        var firstNodeQuery = sceneTreeRoots[0].Name;
        searchCoordinator.HandleSearchTextChanged(firstNodeQuery);
        await searchCoordinator.ExecuteSearchAsync(firstNodeQuery);
        Assert.NotNull(searchHost.SelectedNode);
        Assert.Contains(firstNodeQuery, searchHost.SelectedNode!.Name, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(searchHost.TreeSearchResults, node => ReferenceEquals(node, sceneTreeRoots[0]));
        await searchCoordinator.ExecuteSearchPreviousAsync(firstNodeQuery);
        Assert.NotNull(searchHost.SelectedNode);
        Assert.Contains(firstNodeQuery, searchHost.SelectedNode!.Name, StringComparison.OrdinalIgnoreCase);

        // Exercise AssetReferenceCoordinator + AssetNavigationCoordinator with real PPtr references and history.
        using var previewVmA = new PreviewSessionViewModel(
            dispatchToUi: static a => a(),
            dialogueCardBuilder: null,
            textureMipmap: null,
            textureArraySlice: null,
            navigationHistory: sessionA.ProjectSession.NavigationHistory);
        var assetListVm = new AssetListViewModel(static a => a());
        assetListVm.SetEagerAssets(eagerItems);

        var refHost = new TestAssetReferenceHost(
            sessionA.ProjectSession.AssetsManager,
            sessionA.ProjectSession.SqliteIndexCache,
            previewVmA,
            assetListVm,
            eagerItems);
        var referenceCoordinator = new AssetReferenceCoordinator(refHost);

        var sourceMaterial = eagerItems.First(i => i.Type == ClassIDType.Material && string.Equals(i.Name, "fixture_mat", StringComparison.OrdinalIgnoreCase));
        refHost.SelectedAssetListItem = sourceMaterial;
        previewVmA.IsReferencesTabActive = true;
        await referenceCoordinator.UpdateReferencesForAssetAsync(sourceMaterial, isSceneTarget: false, pickedItem: null);

        Assert.NotEmpty(previewVmA.FilteredReferencesItems);
        var outgoingTarget = previewVmA.FilteredReferencesItems.FirstOrDefault(r => r.IsNavigable);
        Assert.NotNull(outgoingTarget);

        await referenceCoordinator.NavigateToReferencedAssetAsync(outgoingTarget);
        Assert.NotNull(refHost.SelectedAssetListItem);
        Assert.Equal(outgoingTarget!.PathId, refHost.SelectedAssetListItem!.PathID);
        Assert.True(previewVmA.NavigationHistory.CanGoBack);

        await referenceCoordinator.NavigateBackAsync();
        Assert.NotNull(refHost.SelectedAssetListItem);
        Assert.Equal(sourceMaterial.PathID, refHost.SelectedAssetListItem!.PathID);
        Assert.True(previewVmA.NavigationHistory.CanGoForward);

        await referenceCoordinator.NavigateForwardAsync();
        Assert.NotNull(refHost.SelectedAssetListItem);
        Assert.Equal(outgoingTarget.PathId, refHost.SelectedAssetListItem!.PathID);

        var scene3DVm = new Scene3DPreviewViewModel();
        var navHost = new TestAssetNavigationHost(
            sessionA.ProjectSession.AssetsManager,
            sessionA.ProjectSession.SqliteIndexCache,
            sceneHierarchyVm,
            previewVmA,
            scene3DVm,
            assetListVm,
            eagerItems,
            sceneTreeRoots,
            referenceCoordinator);
        using var navCoordinator = new AssetNavigationCoordinator(navHost, uiDispatcher: ImmediateUiDispatcher.Instance);
        navHost.CacheFolderPath = alphaDir;
        navCoordinator.ApplyEagerSceneHierarchy(sceneTreeRoots);

        sceneHierarchyVm.SelectedNode = null;
        navCoordinator.HandleSceneTreeSelectionChanged(sceneTreeRoots[0]);
        Assert.Same(sceneTreeRoots[0], sceneHierarchyVm.SelectedNode);
        Assert.Contains(sceneTreeRoots[0], navHost.InspectedSceneNodes);

        var containerLeaf = new ContainerTreeNode(
            sourceMaterial.Name,
            $"assets/{sourceMaterial.Name}.mat",
            isFolder: false,
            totalAssetCount: 1,
            typeBadge: sourceMaterial.DisplayType,
            handle: sourceMaterial.Handle,
            eagerAssetItem: null,
            assetType: sourceMaterial.Type,
            pathId: sourceMaterial.PathID,
            serializedFileName: sourceMaterial.SourceFile?.fileName ?? "fixture.bundle",
            uniqueId: sourceMaterial.Handle?.UniqueID ?? sourceMaterial.UniqueID);

        refHost.SelectedAssetListItem = null;
        await navCoordinator.ShowContainerLeafInAssetListAsync(containerLeaf);
        Assert.Single(navHost.NavigatedReferences);
        Assert.Equal(sourceMaterial.PathID, navHost.NavigatedReferences[0].PathId);
        Assert.NotNull(refHost.SelectedAssetListItem);
        Assert.Equal(sourceMaterial.PathID, refHost.SelectedAssetListItem!.PathID);

        navHost.SelectedContainerTreeNode = containerLeaf;
        var previewResolvedTask = navHost.PrepareWaitForPreviewResolved();
        navCoordinator.PreviewContainerLeafAsset(containerLeaf);
        var (previewedItem, previewedAsset) = await previewResolvedTask.WaitAsync(AsyncTimeout);
        Assert.Equal(sourceMaterial.PathID, previewedItem.PathID);
        Assert.Same(sourceMaterial.Asset, previewedAsset);
        Assert.NotEmpty(navHost.PreviewedAssets);

        var previousLazy = sessionA.ProjectSession.AssetsManager.LazyLoading;
        var refreshCallsBefore = navHost.SetSceneTreeItemsSourceCallCount;
        try
        {
            sessionA.ProjectSession.AssetsManager.LazyLoading = true;
            navCoordinator.HandleLeftTabSelected(0);
            var inFlightRefreshes = navCoordinator.GetInFlightTasksSnapshot();
            if (inFlightRefreshes.Count > 0)
            {
                await Task.WhenAll(inFlightRefreshes).WaitAsync(AsyncTimeout);
            }
        }
        finally
        {
            sessionA.ProjectSession.AssetsManager.LazyLoading = previousLazy;
        }
        Assert.True(sceneHierarchyVm.IsLazyMode);
        Assert.True(navHost.SetSceneTreeItemsSourceCallCount > refreshCallsBefore);
        Assert.Empty(navHost.Warnings);

        // Verify zero reference/history leakage into concurrent Session B.
        Assert.False(sessionB.ProjectSession.NavigationHistory.CanGoBack);
        Assert.False(sessionB.ProjectSession.NavigationHistory.CanGoForward);

        await root.ProjectSessionRegistry.CloseAllSessionsAsync();
    }

    [Fact]
    public async Task RapidAssetSelectionAndAllPreviewModalities_DrivesRealFixtureDecodesEndToEnd()
    {
        using var temp = new TempDirectoryScope("e2e-preview-modalities");
        using var mainManager = new AssetsManager { LazyLoading = false };
        using var animManager = new AssetsManager { LazyLoading = false };
        using var videoManager = new AssetsManager { LazyLoading = false };
        using var hdrManager = new AssetsManager { LazyLoading = false };

        mainManager.LoadFiles(UnityFixtureCorpus.File(Fixture60005BundleRelative));
        animManager.LoadFiles(UnityFixtureCorpus.File(Fixture60005AnimatedMeshRelative));
        videoManager.LoadFiles(UnityFixtureCorpus.File(Fixture60000VideoBundleRelative));
        hdrManager.LoadFiles(UnityFixtureCorpus.File(Fixture60000HdrTerrainRelative));

        var allMainObjects = mainManager.assetsFileList.SelectMany(static f => f.Objects).ToArray();
        var realTexture = hdrManager.assetsFileList.SelectMany(static f => f.Objects).OfType<Texture2D>().FirstOrDefault(t => t.m_Width > 0 && t.m_Height > 0)
            ?? allMainObjects.OfType<Texture2D>().First(t => t.m_Width > 0 && t.m_Height > 0);
        var realAudio = allMainObjects.OfType<AudioClip>().First();
        var realMesh = animManager.assetsFileList.SelectMany(static f => f.Objects).OfType<Mesh>().FirstOrDefault()
            ?? allMainObjects.OfType<Mesh>().First();
        var realAnimClip = animManager.assetsFileList.SelectMany(static f => f.Objects).OfType<AnimationClip>().FirstOrDefault()
            ?? allMainObjects.OfType<AnimationClip>().First();
        var realMaterial = allMainObjects.OfType<Material>().First();
        var realShader = allMainObjects.OfType<Shader>().First();
        var realVideoClip = videoManager.assetsFileList.SelectMany(static f => f.Objects).OfType<VideoClip>().First();

        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var lifecycle = new PreviewLifecycleCoordinator();
        using var previewVm = new PreviewSessionViewModel(static a => a());
        using var sharedDevicePool = new SharedPreviewDevicePool();
        var runner = new PreviewPipelineRunner(registry, lifecycle, scopeContextProvider: null, sharedDevicePool);
        var surfaceHost = new TestSurfaceHost();

        var assetListVm = new AssetListViewModel(static a => a());
        var selectionState = new ProjectSelectionState();
        var selectionHost = new AssetSelectionHostContext
        {
            GetAssetsManager = () => mainManager,
            GetAssetListViewModel = () => assetListVm,
            IsClosingOrClosed = static () => false,
            GetPrimarySelectedAsset = static () => null,
            GetGalleryAvailableWidth = static () => AssetSelectionCoordinator.DefaultGalleryAvailableWidth,
            PrioritizeUserInteraction = static () => { },
            UpdateStatus = static _ => { },
            LogError = static (_, _) => { },
            EnsureAssetListItemsSource = static () => { },
            SyncFilterInputsToViewModel = static () => { },
            CaptureSelectionToViewModel = static () => { },
            RestoreSelectionFromViewModel = static () => { },
            UpdateSortHeaderIndicators = static () => { },
            CopyTextToClipboardAsync = static _ => Task.FromResult(true),
            ShowOriginalFile = static _ => { },
            GetProjectSelectionState = () => selectionState
        };
        using var selectionCoordinator = new AssetSelectionCoordinator(selectionHost, ImmediateUiDispatcher.Instance);

        var mixedAssets = new UnityObject[] { realTexture, realAudio, realMesh, realAnimClip, realMaterial, realShader, realVideoClip };
        foreach (var obj in mixedAssets)
        {
            selectionCoordinator.SyncFilterInputs(ResolveObjectName(obj), allTypesChecked: true, Array.Empty<ClassIDType>());
            var identity = BuildAssetIdentity(obj, assetItem: null);
            var result = await runner.ExecuteAsync(
                new PreviewResolutionRequest(identity, AssetObject: obj),
                PreviewCoordinator.BuildCapabilityContext(obj, identity: identity),
                surfaceHost);
            Assert.True(result.IsSuccess, $"Preview failed for {obj.type}: {result.FailureMessage}");
            previewVm.UpdateFromPreviewSession(lifecycle.ActiveSession);
            Assert.Equal(lifecycle.ActiveSession?.ActiveProviderId ?? string.Empty, previewVm.SessionProviderId);
        }

        // Image preview: decode real Texture2D + interactive channel and mip updates.
        var texId = BuildAssetIdentity(realTexture, assetItem: null);
        var texResult = await runner.ExecuteAsync(
            new PreviewResolutionRequest(texId, AssetObject: realTexture),
            PreviewCoordinator.BuildCapabilityContext(realTexture, identity: texId),
            surfaceHost);
        Assert.Equal(PreviewExecutionStatus.Succeeded, texResult.Status);
        Assert.Equal(Texture2DPreviewProvider.DefaultProviderId, texResult.ProviderId);
        var texPayload = Assert.IsType<TexturePreviewPayload>(surfaceHost.LastPresentation!.Payload);
        Assert.NotNull(texPayload.Bitmap);
        Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
            PreviewInteractiveUpdate.ChannelMask,
            new Dictionary<string, object?> { ["ChannelMask"] = PreviewChannelMask.Green })));
        var greenPayload = Assert.IsType<TexturePreviewPayload>(surfaceHost.LastPresentation!.Payload);
        Assert.Equal(PreviewChannelMask.Green, greenPayload.ChannelMask);
        if (texPayload.TotalMipLevels > 1)
        {
            Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
                PreviewInteractiveUpdate.MipLevel,
                new Dictionary<string, object?> { ["MipLevel"] = 1 })));
            var mipPayload = Assert.IsType<TexturePreviewPayload>(surfaceHost.LastPresentation!.Payload);
            Assert.Equal(1, mipPayload.MipLevel);
        }

        // Audio preview: real AudioClip through provider + real WAV through AudioPlaybackService.
        var audioId = BuildAssetIdentity(realAudio, assetItem: null);
        var audioResult = await runner.ExecuteAsync(
            new PreviewResolutionRequest(audioId, AssetObject: realAudio),
            PreviewCoordinator.BuildCapabilityContext(realAudio, identity: audioId),
            surfaceHost);
        Assert.Equal(PreviewExecutionStatus.Succeeded, audioResult.Status);
        Assert.Equal(AudioClipPreviewProvider.DefaultProviderId, audioResult.ProviderId);
        var audioPayload = Assert.IsType<AudioPreviewPayload>(surfaceHost.LastPresentation!.Payload);
        Assert.NotNull(audioPayload.MetadataSummary);
        var audioHandle = Assert.IsAssignableFrom<IPreviewActiveHandle>(lifecycle.ActiveSession!.ActiveHandle);
        const double requestedAudioPosition = 0.05;
        Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
            PreviewInteractiveUpdate.PlaybackSeek,
            new Dictionary<string, object?> { ["PositionSeconds"] = requestedAudioPosition })));
        var expectedAudioPosition = audioPayload.DurationSeconds > 0
            ? Math.Clamp(requestedAudioPosition, 0.0, audioPayload.DurationSeconds)
            : requestedAudioPosition;
        var audioPositionProperty = audioHandle.GetType().GetProperty("PositionSeconds", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(audioPositionProperty);
        Assert.Equal(expectedAudioPosition, (double)audioPositionProperty!.GetValue(audioHandle)!, precision: 6);

        var sineWavBytes = File.ReadAllBytes(UnityFixtureCorpus.File(Fixture60005SineMonoTruthRelative));
        var waveDurationMs = AudioPreviewPreparer.TryGetWaveDurationMs(sineWavBytes);
        Assert.True(waveDurationMs > 0);
        using var pcmGate = new SemaphoreSlim(1, 1);
        IPcmAudioPlayer? pcmPlayer = null;
        var audioFactories = AudioPlaybackService.CreateDefaultFactories(
            getOrCreatePcmPlayer: () => pcmPlayer ??= PlatformAudioBackendFactory.Default.TryCreatePcmPlayer(),
            pcmLoadGate: pcmGate,
            createFFmpegPlayer: static () => null);
        string? ownedTempWavPath = null;
        try
        {
            using var audioService = new AudioPlaybackService(audioFactories, static a => a(), temp.Root);
            var loadResult = await audioService.LoadAsync(
                "sine_mono",
                _ => new AudioPreviewSource(sineWavBytes, ".wav", waveDurationMs, "WAV (PCM)"));
            Assert.True(loadResult.IsSuccess, $"AudioPlaybackService load failed: {loadResult.Status} - {loadResult.Message}");
            ownedTempWavPath = audioService.CurrentTempPath;
            Assert.True(audioService.DurationMs > 0);
            audioService.SetVolume(65);
            Assert.Equal(65, audioService.Volume);
            if (audioService.CanSeek)
            {
                audioService.Seek(audioService.DurationMs / 2);
            }
            var snapshot = audioService.Poll();
            Assert.True(snapshot.HasBackend);
            audioService.Stop();
            Assert.False(audioService.IsPlaying);
        }
        finally
        {
            pcmPlayer?.Dispose();
        }
        if (!string.IsNullOrEmpty(ownedTempWavPath))
        {
            var deleteDeadline = Stopwatch.StartNew();
            while (File.Exists(ownedTempWavPath) && deleteDeadline.Elapsed < TimeSpan.FromSeconds(3))
            {
                await Task.Yield();
            }

            Assert.False(File.Exists(ownedTempWavPath), $"Temporary audio file '{ownedTempWavPath}' was not deleted after AudioPlaybackService disposal.");
        }

        // Video preview: real VideoClip provider + real WebM extraction, coalescing, cancel, cache reuse, and cleanup.
        var videoId = BuildAssetIdentity(realVideoClip, assetItem: null);
        var videoResult = await runner.ExecuteAsync(
            new PreviewResolutionRequest(videoId, AssetObject: realVideoClip),
            PreviewCoordinator.BuildCapabilityContext(realVideoClip, identity: videoId),
            surfaceHost);
        Assert.Equal(PreviewExecutionStatus.Succeeded, videoResult.Status);
        Assert.Equal(VideoPreviewProvider.DefaultProviderId, videoResult.ProviderId);
        Assert.IsType<VideoPreviewPayload>(surfaceHost.LastPresentation!.Payload);

        var realWebmBytes = File.ReadAllBytes(UnityFixtureCorpus.File(Fixture60005VideoTruthRelative));
        var videoTempDir = Path.Combine(temp.Root, "video-temp");
        Directory.CreateDirectory(videoTempDir);
        using (var videoCoordinator = new VideoPreviewSessionCoordinator(videoTempDir, maxCachedTempFiles: 2))
        {
            var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var s1 = videoCoordinator.BeginSession("pending_clip");
            var t1 = videoCoordinator.PrepareOrReuseFileAsync("pending_clip", s1, ct =>
            {
                cancelStarted.TrySetResult();
                ct.WaitHandle.WaitOne(AsyncTimeout);
                cancelObserved.TrySetResult(ct.IsCancellationRequested);
                ct.ThrowIfCancellationRequested();
                return null;
            });
            await cancelStarted.Task.WaitAsync(AsyncTimeout);

            var s2 = videoCoordinator.BeginSession("fixture_video");
            Assert.True(await cancelObserved.Task.WaitAsync(AsyncTimeout));
            Assert.Null(await t1.WaitAsync(AsyncTimeout));

            int extractCount = 0;
            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<CancellationToken, VideoPreviewPreparedFile?> extractWorker = ct =>
            {
                Interlocked.Increment(ref extractCount);
                gateEntered.TrySetResult();
                gateRelease.Task.GetAwaiter().GetResult();
                return VideoPreviewService.PrepareVideoFile("fixture_video", "fixture_video", 1L, ".webm", null, realWebmBytes, videoTempDir, ct);
            };
            var c1 = videoCoordinator.PrepareOrReuseFileAsync("fixture_video", s2, extractWorker);
            var c2 = videoCoordinator.PrepareOrReuseFileAsync("fixture_video", s2, extractWorker);
            await gateEntered.Task.WaitAsync(AsyncTimeout);
            gateRelease.TrySetResult();
            var preparedFiles = await Task.WhenAll(c1, c2).WaitAsync(AsyncTimeout);
            Assert.Equal(1, extractCount);
            Assert.NotNull(preparedFiles[0]);
            Assert.True(File.Exists(preparedFiles[0]!.FilePath));

            var cached = await videoCoordinator.PrepareOrReuseFileAsync("fixture_video", s2, _ =>
                throw new InvalidOperationException("Cached video should not re-extract."));
            Assert.NotNull(cached);
            Assert.True(cached!.FromCache);
        }

        // Model & Animation preview: real Mesh + real AnimationClip interactive transitions.
        var meshId = BuildAssetIdentity(realMesh, assetItem: null);
        var meshResult = await runner.ExecuteAsync(
            new PreviewResolutionRequest(meshId, AssetObject: realMesh),
            PreviewCoordinator.BuildCapabilityContext(realMesh, identity: meshId),
            surfaceHost);
        Assert.Equal(PreviewExecutionStatus.Succeeded, meshResult.Status);
        Assert.Equal(MeshPreviewProvider.DefaultProviderId, meshResult.ProviderId);
        Assert.IsType<MeshPreviewPresentationPayload>(surfaceHost.LastPresentation!.Payload);
        Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
            PreviewInteractiveUpdate.DisplayMode,
            new Dictionary<string, object?> { ["Mode"] = "Wireframe" })));
        var meshHandle = Assert.IsType<MeshPreviewActiveHandle>(lifecycle.ActiveSession!.ActiveHandle);
        Assert.Equal("Wireframe", meshHandle.DisplayMode);

        var animId = BuildAssetIdentity(realAnimClip, assetItem: null);
        var animResult = await runner.ExecuteAsync(
            new PreviewResolutionRequest(animId, AssetObject: realAnimClip),
            PreviewCoordinator.BuildCapabilityContext(realAnimClip, identity: animId),
            surfaceHost);
        Assert.Equal(PreviewExecutionStatus.Succeeded, animResult.Status);
        Assert.Equal(AnimationClipPreviewProvider.DefaultProviderId, animResult.ProviderId);
        Assert.IsType<AnimationClipPresentationPayload>(surfaceHost.LastPresentation!.Payload);
        var animHandle = Assert.IsType<AnimationClipActiveHandle>(lifecycle.ActiveSession!.ActiveHandle);
        const double requestedAnimTime = 0.25;
        Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
            PreviewInteractiveUpdate.PlaybackSeek,
            new Dictionary<string, object?> { ["TimeSeconds"] = requestedAnimTime })));
        var expectedAnimTime = animHandle.DurationSeconds > 0.0
            ? Math.Clamp(requestedAnimTime, 0.0, animHandle.DurationSeconds)
            : requestedAnimTime;
        Assert.Equal(expectedAnimTime, animHandle.CurrentTimeSeconds, precision: 6);
        Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
            PreviewInteractiveUpdate.PlaybackSpeed,
            new Dictionary<string, object?> { ["Speed"] = 1.5 })));
        Assert.Equal(1.5, animHandle.PlaybackSpeed, precision: 6);

        // Material & Shader preview: real Material override + real Shader preparation/diagnostics.
        var matId = BuildAssetIdentity(realMaterial, assetItem: null);
        var matResult = await runner.ExecuteAsync(
            new PreviewResolutionRequest(matId, AssetObject: realMaterial),
            PreviewCoordinator.BuildCapabilityContext(realMaterial, identity: matId),
            surfaceHost);
        Assert.Equal(PreviewExecutionStatus.Succeeded, matResult.Status);
        Assert.Equal(MaterialPreviewProvider.DefaultProviderId, matResult.ProviderId);
        var matPayload = Assert.IsType<MaterialPreviewPresentationPayload>(surfaceHost.LastPresentation!.Payload);
        Assert.NotEmpty(matPayload.FallbackChain);
        Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
            PreviewInteractiveUpdate.LiveMaterialOverride,
            new Dictionary<string, object?> { ["_Metallic"] = 0.75f })));
        var materialHandle = Assert.IsType<PooledShaderSurfaceActiveHandle>(lifecycle.ActiveSession!.ActiveHandle);
        var liveOverridesField = typeof(PooledShaderSurfaceActiveHandle).GetField("_liveOverrides", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(liveOverridesField);
        var liveOverrides = Assert.IsType<Dictionary<string, object?>>(liveOverridesField!.GetValue(materialHandle));
        Assert.True(liveOverrides.TryGetValue("_Metallic", out var metallicOverride));
        Assert.Equal(0.75f, Assert.IsType<float>(metallicOverride));

        var shaderId = BuildAssetIdentity(realShader, assetItem: null);
        var shaderResult = await runner.ExecuteAsync(
            new PreviewResolutionRequest(shaderId, AssetObject: realShader),
            PreviewCoordinator.BuildCapabilityContext(realShader, identity: shaderId),
            surfaceHost);
        Assert.Equal(PreviewExecutionStatus.Succeeded, shaderResult.Status);
        Assert.Equal(ShaderPreviewProvider.DefaultProviderId, shaderResult.ProviderId);
        var shaderPayload = Assert.IsType<ShaderPreviewPresentationPayload>(surfaceHost.LastPresentation!.Payload);
        Assert.NotEmpty(shaderPayload.FallbackChain);

        // Ensure rapid search debounce replacement cancels stale tokens cleanly.
        var filterRan = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleDebounce = selectionCoordinator.ScheduleSearchDebounceAsync(_ =>
        {
            filterRan.TrySetResult("stale");
            return Task.CompletedTask;
        }, delayMilliseconds: 60_000);
        var latestDebounce = selectionCoordinator.ScheduleSearchDebounceAsync(_ =>
        {
            filterRan.TrySetResult("latest");
            return Task.CompletedTask;
        }, delayMilliseconds: 0);
        await Task.WhenAll(staleDebounce, latestDebounce).WaitAsync(AsyncTimeout);
        Assert.Equal("latest", await filterRan.Task.WaitAsync(AsyncTimeout));

        lifecycle.ReleaseActiveSession();
        previewVm.UpdateFromPreviewSession(lifecycle.ActiveSession);
        Assert.Equal(PreviewSessionState.Idle, previewVm.SessionState);
    }

    [Fact]
    public async Task Scene3DAndWalkModeLifecycle_AssemblesRealSceneSuspendsResumesAndClosesCleanly()
    {
        using var temp = new TempDirectoryScope("e2e-scene3d-walk");
        var projectDir = Path.Combine(temp.Root, "SceneProject");
        Directory.CreateDirectory(projectDir);
        var bundlePath = CopyFixture(Fixture60005BundleRelative, projectDir, "scene.bundle");
        var projectKey = WorkspaceProductivityStore.NormalizeProjectKey(projectDir);

        using var store = new ProjectManagerStore(Path.Combine(temp.Root, "projects.json"));
        using var recovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json"));
        using var taskCenter = new TaskCenterService();
        using var root = CreateCompositionRoot(temp.Root, store, new WorkspaceProductivityStore(Path.Combine(temp.Root, "productivity.json")), recovery, taskCenter);

        var session = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = projectKey,
            ProjectRootPath = projectDir,
            IndexCacheDirectory = Path.Combine(temp.Root, "cache"),
            IsLazyMode = false
        }, activate: true);

        session.ProjectSession.AssetsManager.LoadFiles(bundlePath);
        var snapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(session.ProjectSession.AssetsManager.assetsFileList, "Fixture Scene");
        Assert.NotNull(snapshot);

        using var mainVm = root.CreateMainWindowViewModel(session.Workspace, session.ProjectSession);
        mainVm.ProjectSession.SetLoadedProject(projectDir);

        var tabHost = new TestWorkspaceTabHost(mainVm, session.ProjectSession.AssetsManager, session.ProjectSession.SqliteIndexCache, projectKey);
        using var tabCoordinator = new WorkspaceTabCoordinator(tabHost, () => session.Workspace, ImmediateUiDispatcher.Instance);
        tabCoordinator.Initialize();

        mainVm.Scene3DPreview.LoadSnapshot(snapshot, projectDir);
        Assert.Same(snapshot, mainVm.Scene3DPreview.CurrentSnapshot);
        Assert.True(mainVm.Scene3DPreview.CanUseWalkMode);

        var sceneState = new WorkspaceTabScene3DState
        {
            SceneTitle = "Fixture Scene",
            SceneSerializedFileName = session.ProjectSession.AssetsManager.assetsFileList[0].fileName,
            SceneSourcePath = bundlePath,
            EntireScene = true,
            IsWalkModeEnabled = false,
            HasCameraPose = true,
            CameraPosX = 2.0f,
            CameraPosY = 1.8f,
            CameraPosZ = -5.0f,
            CameraYaw = 0.4f,
            CameraPitch = -0.1f
        };
        tabCoordinator.OnScene3DOpened(sceneState, "Fixture Scene");
        var sceneTabId = mainVm.WorkspaceTabs.ActiveTabId;

        var walkTransitions = new List<bool>();
        mainVm.Scene3DPreview.WalkModeChanged += enabled => walkTransitions.Add(enabled);

        mainVm.Scene3DPreview.IsWalkModeEnabled = true;
        Assert.True(mainVm.Scene3DPreview.IsWalkModeEnabled);
        Assert.Equal([true], walkTransitions);

        var initialThirdPerson = mainVm.Scene3DPreview.IsThirdPersonWalkCamera;
        mainVm.Scene3DPreview.ToggleWalkPerspectiveCommand.Execute();
        Assert.NotEqual(initialThirdPerson, mainVm.Scene3DPreview.IsThirdPersonWalkCamera);

        var capturedState = tabCoordinator.CaptureCurrentScene3DState(sceneState);
        Assert.True(capturedState.IsWalkModeEnabled);

        // Open an asset tab and switch away to suspend Scene3D state.
        var assetTab = mainVm.WorkspaceTabs.OpenNewTab(new WorkspaceTabContext
        {
            Title = "Texture Inspector",
            ActiveLeftTab = WorkspaceLeftTab.AssetList,
            ActiveRightTab = WorkspaceRightTab.Preview
        });
        Assert.Equal(assetTab.TabId, mainVm.WorkspaceTabs.ActiveTabId);
        Assert.True(tabHost.SuspendCount > 0);

        // Switch back to Scene3D tab and restore camera pose + Walk Mode from flipped state.
        mainVm.WorkspaceTabs.ActivateTab(sceneTabId);
        mainVm.Scene3DPreview.IsWalkModeEnabled = false;
        mainVm.Scene3DPreview.IsThirdPersonWalkCamera = !capturedState.IsThirdPersonWalkCamera;
        Assert.False(mainVm.Scene3DPreview.IsWalkModeEnabled);
        Assert.NotEqual(capturedState.IsThirdPersonWalkCamera, mainVm.Scene3DPreview.IsThirdPersonWalkCamera);
        tabCoordinator.ApplyRestoredScene3DCameraPoseAndWalkMode(capturedState);
        Assert.True(mainVm.Scene3DPreview.IsWalkModeEnabled);
        Assert.Equal(capturedState.IsThirdPersonWalkCamera, mainVm.Scene3DPreview.IsThirdPersonWalkCamera);

        // Close project session and verify Scene3D Walk Mode resets cleanly.
        mainVm.Scene3DPreview.ClearScene(clearProjectCameras: true);
        Assert.Null(mainVm.Scene3DPreview.CurrentSnapshot);
        Assert.False(mainVm.Scene3DPreview.IsWalkModeEnabled);

        Assert.True(await root.ProjectSessionRegistry.CloseSessionAsync(session.SessionId));
        Assert.True(session.IsDisposed);
        Assert.Equal(0, root.ProjectSessionRegistry.SessionCount);
    }

    [Fact]
    public async Task IsolatedTwoProjectEditingBackupRecoveryAndExport_MaintainsZeroLeakageAndCleansHandles()
    {
        using var temp = new TempDirectoryScope("e2e-edit-backup-export");
        var alphaDir = Path.Combine(temp.Root, "Alpha");
        var betaDir = Path.Combine(temp.Root, "Beta");
        var crashDir = Path.Combine(temp.Root, "Crash");
        var journalDir = Path.Combine(temp.Root, "Journals");
        var backupDir = Path.Combine(temp.Root, "Backups");
        var stagingDir = Path.Combine(temp.Root, "Staging");
        var exportDir = Path.Combine(temp.Root, "Export");
        Directory.CreateDirectory(alphaDir);
        Directory.CreateDirectory(betaDir);
        Directory.CreateDirectory(crashDir);
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(backupDir);
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(exportDir);

        var alphaBundle = CopyFixture(Fixture60005BundleRelative, alphaDir, "alpha.bundle");
        var betaAssets = CopyPlayerMonoFixture(betaDir);
        var crashBundle = CopyFixture(Fixture60005BundleRelative, crashDir, "crash.bundle");
        var betaOriginalSha = ComputeSha256(betaAssets);
        var crashOriginalFp = AssetEditTransaction.CaptureFileFingerprint(crashBundle);

        using var store = new ProjectManagerStore(Path.Combine(temp.Root, "projects.json"));
        using var recovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json"));
        using var taskCenter = new TaskCenterService();
        using var root = CreateCompositionRoot(temp.Root, store, new WorkspaceProductivityStore(Path.Combine(temp.Root, "productivity.json")), recovery, taskCenter);

        var sessionA = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "edit-alpha",
            ProjectRootPath = alphaDir,
            IndexCacheDirectory = Path.Combine(temp.Root, "cache-alpha"),
            IsLazyMode = false
        }, activate: true);

        var sessionB = root.ProjectSessionRegistry.OpenSession(new ProjectSessionScopeOptions
        {
            ProjectKey = "edit-beta",
            ProjectRootPath = betaDir,
            IndexCacheDirectory = Path.Combine(temp.Root, "cache-beta"),
            IsLazyMode = false
        }, activate: false);

        // Isolated UndoRedoHistory attached to Project A leaves Project B untouched.
        var historyA = new UndoRedoHistory();
        var historyB = new UndoRedoHistory();
        sessionA.Workspace.EditHistory.Attach(historyA);
        sessionB.Workspace.EditHistory.Attach(historyB);

        var draftBuffer = "original";
        historyA.Record(new TestUndoableStringEdit(
            "Update TextAsset draft",
            "original",
            "revised",
            v => draftBuffer = v));
        Assert.Equal("revised", draftBuffer);
        Assert.True(sessionA.Workspace.EditHistory.CanUndo);
        Assert.False(sessionB.Workspace.EditHistory.CanUndo);

        Assert.True(sessionA.Workspace.EditHistory.Undo());
        Assert.Equal("original", draftBuffer);
        Assert.True(sessionA.Workspace.EditHistory.Redo());
        Assert.Equal("revised", draftBuffer);

        // Stage and commit a real repacked bundle edit inside Project A via AssetEditTransaction.
        var origAlphaFp = AssetEditTransaction.CaptureFileFingerprint(alphaBundle);
        var stagedAlpha = Path.Combine(stagingDir, "alpha_repacked.bundle");
        var replacementBytes = Encoding.UTF8.GetBytes("Committed integration edit payload");
        BundleTextAssetEditor.WriteRepackedCopy(
            alphaBundle,
            Fixture60005Entry,
            Fixture60005TextAssetPathId,
            replacementBytes,
            stagedAlpha,
            UnityFsCompressionMode.Lz4);

        var txResult = await AssetEditTransaction.ExecuteAsync(
            [
                FileEditOperation.FromStagedFile(
                    alphaBundle,
                    stagedAlpha,
                    expectedOriginalSha256: origAlphaFp.Sha256,
                    label: "Alpha TextAsset commit")
            ],
            new AssetEditTransactionOptions
            {
                JournalDirectory = journalDir,
                BackupDirectory = backupDir,
                RootDirectory = alphaDir,
                BackupPolicy = TransactionBackupPolicy.Default,
                StagedFileVerifier = AssetEditTransaction.VerifyStagedUnityContainer
            });

        Assert.Equal(TransactionStatus.Committed, txResult.Status);
        Assert.Equal(betaOriginalSha, ComputeSha256(betaAssets));
        Assert.Empty(sessionB.ProjectSession.ModBatchQueue.GetSnapshot());

        // Verify committed payload loads cleanly in Project A.
        sessionA.ProjectSession.AssetsManager.LoadFiles(alphaBundle);
        var updatedText = sessionA.ProjectSession.AssetsManager.assetsFileList
            .SelectMany(static f => f.Objects)
            .OfType<TextAsset>()
            .First(t => t.m_PathID == Fixture60005TextAssetPathId);
        Assert.Equal(replacementBytes, updatedText.m_Script);

        // Simulate a hard crash mid-apply on crashBundle and recover cleanly.
        const string crashedTxId = "20261222T060000000Z-e2ecrash001";
        var txBackupDir = Path.Combine(backupDir, crashedTxId);
        Directory.CreateDirectory(txBackupDir);
        var crashBackupFile = Path.Combine(txBackupDir, "0000_crash.bundle.bak");
        File.Copy(crashBundle, crashBackupFile);

        var partialRepack = Path.Combine(stagingDir, "crash_partial.bundle");
        BundleTextAssetEditor.WriteRepackedCopy(
            crashBundle,
            Fixture60005Entry,
            Fixture60005TextAssetPathId,
            Encoding.UTF8.GetBytes("Mid-crash uncommitted bytes"),
            partialRepack,
            UnityFsCompressionMode.Lz4);
        var replacedBytes = File.ReadAllBytes(partialRepack);
        File.WriteAllBytes(crashBundle, replacedBytes);
        var replacedSha = ComputeSha256(crashBundle);

        var orphanTemp = $"{crashBundle}{AssetEditTransaction.StagedTempMarker}{crashedTxId}";
        File.WriteAllText(orphanTemp, "temp", Encoding.UTF8);

        var crashJournalPath = Path.Combine(journalDir, crashedTxId + AssetEditTransaction.JournalFileSuffix);
        var orphanJournalTmp = crashJournalPath + ".tmp.orphan";
        File.WriteAllText(orphanJournalTmp, "{", Encoding.UTF8);

        var crashJournal = new AssetEditTransactionJournal
        {
            SchemaVersion = AssetEditTransaction.CurrentJournalSchemaVersion,
            TransactionId = crashedTxId,
            State = TransactionJournalState.Applying,
            CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
            UpdatedUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
            RootDirectory = crashDir,
            JournalFilePath = crashJournalPath,
            BackupDirectory = backupDir,
            BackupMode = TransactionBackupMode.Required,
            Entries =
            [
                new TransactionFileJournalEntry
                {
                    Index = 0,
                    OriginalPath = crashBundle,
                    TempStagedPath = orphanTemp,
                    BackupPath = crashBackupFile,
                    ExistedBefore = true,
                    OriginalSha256 = crashOriginalFp.Sha256,
                    OriginalLength = crashOriginalFp.Length,
                    OriginalLastWriteTimeUtc = crashOriginalFp.LastWriteTimeUtc,
                    ExpectedNewSha256 = replacedSha,
                    ExpectedNewLength = replacedBytes.Length,
                    StepState = TransactionFileStepState.Replaced
                }
            ]
        };
        File.WriteAllText(crashJournalPath, JsonSerializer.Serialize(crashJournal, JournalJsonOptions), new UTF8Encoding(false));

        var recoveryReport = await AssetEditTransaction.RecoverIncompleteTransactionsAsync(journalDir);
        Assert.Equal(1, recoveryReport.RecoveredCount);
        Assert.False(recoveryReport.HasManualRecoveryRequired);
        Assert.Equal(crashOriginalFp.Sha256, ComputeSha256(crashBundle));
        Assert.False(File.Exists(orphanTemp));
        Assert.False(File.Exists(orphanJournalTmp));
        Assert.Equal(TransactionJournalState.RolledBack, AssetEditTransaction.ReadJournal(crashJournalPath).State);

        var secondRecovery = AssetEditTransaction.RecoverIncompleteTransactions(journalDir);
        Assert.Equal(0, secondRecovery.RecoveredCount);
        Assert.Equal(betaOriginalSha, ComputeSha256(betaAssets));

        // Export deterministic Texture2D, TextAsset, and Mesh assets from Project A while switching tabs and closing Project B concurrently.
        var alphaObjects = sessionA.ProjectSession.AssetsManager.assetsFileList
            .SelectMany(static f => f.Objects)
            .OrderBy(static o => o.m_PathID)
            .ToArray();
        UnityObject[] selectedObjects =
        [
            alphaObjects.First(static o => o is Texture2D tex && tex.m_Width > 0 && tex.m_Height > 0),
            alphaObjects.First(static o => o is TextAsset),
            alphaObjects.First(static o => o is Mesh)
        ];
        var exportTargets = selectedObjects
            .Select(o => new AssetItem(new AssetHandle
            {
                Name = ResolveObjectName(o),
                PathID = o.m_PathID,
                Type = o.type,
                SerializedFileName = o.assetsFile?.fileName ?? "alpha.bundle",
                SourceFile = o.assetsFile,
                RealObject = o
            })
            {
                Asset = o,
                SourceFile = o.assetsFile
            })
            .ToArray();
        Assert.Equal(3, exportTargets.Length);

        var tabTwo = sessionA.Workspace.Tabs.OpenNewTab(new WorkspaceTabContext { Title = "Export Watch" });
        using var context = new AssetStudio.Avalonia.Services.Export.ExportConversionContext(sessionA.ProjectSession.AssetsManager.assetsFileList);
        var exportOptions = new ExportOptionsState();

        var exportTask = Task.Run(() =>
        {
            var exportedCount = 0;
            foreach (var item in exportTargets)
            {
                if (item.Type == ClassIDType.Texture2D && item.Asset is Texture2D tex && (tex.m_Width <= 0 || tex.m_Height <= 0))
                {
                    continue;
                }

                if (AssetExportService.ExportStandardConvertedAsset(item, exportDir, context, exportOptions))
                {
                    exportedCount++;
                }
            }

            return exportedCount;
        });

        sessionA.Workspace.Tabs.ActivateTab(tabTwo);
        var closeBetaTask = root.ProjectSessionRegistry.CloseSessionAsync(sessionB.SessionId);
        var exportedTotal = await exportTask.WaitAsync(AsyncTimeout);
        Assert.True(await closeBetaTask.WaitAsync(AsyncTimeout));

        Assert.Equal(exportTargets.Length, exportedTotal);
        Assert.NotEmpty(Directory.EnumerateFiles(exportDir, "*", SearchOption.AllDirectories));
        Assert.True(sessionB.IsDisposed);

        await root.ProjectSessionRegistry.CloseAllSessionsAsync();
    }

    private static ApplicationCompositionRoot CreateCompositionRoot(
        string rootDir,
        ProjectManagerStore store,
        WorkspaceProductivityStore productivityStore,
        SessionRecoveryService recovery,
        TaskCenterService taskCenter)
    {
        return new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = store,
            ProductivityStore = productivityStore,
            SessionRecovery = recovery,
            TaskCenterService = taskCenter,
            Localization = new LocalizationService(LocalizationService.DefaultCultureName),
            ModHistory = new ModHistoryStore(Path.Combine(rootDir, "mod-history.json")),
            ProjectAnalysis = new ProjectAnalysisService(Path.Combine(rootDir, "project-analysis"))
        });
    }

    private static string CopyFixture(string relativePath, string targetDir, string targetFileName)
    {
        var dest = Path.Combine(targetDir, targetFileName);
        File.Copy(UnityFixtureCorpus.File(relativePath), dest, overwrite: true);
        return dest;
    }

    private static string CopyPlayerMonoFixture(string targetDir)
    {
        var assetsPath = CopyFixture(Fixture20223PlayerAssetsRelative, targetDir, "sharedassets0.assets");
        CopyFixture(Fixture20223PlayerResSRelative, targetDir, "sharedassets0.assets.resS");
        CopyFixture(Fixture20223PlayerResourceRelative, targetDir, "sharedassets0.resource");
        return assetsPath;
    }

    private static PreviewAssetIdentity BuildAssetIdentity(UnityObject? asset, AssetItem? assetItem)
    {
        string serializedFileName = asset?.assetsFile?.fileName
            ?? assetItem?.SourceFile?.fileName
            ?? string.Empty;
        long pathId = asset?.m_PathID ?? assetItem?.PathID ?? 0L;
        ClassIDType classId = asset?.type ?? assetItem?.Type ?? ClassIDType.UnknownType;
        string displayName = !string.IsNullOrWhiteSpace(assetItem?.Name)
            ? assetItem.Name
            : (asset is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name)
                ? named.m_Name
                : (asset is MonoBehaviour mb && !string.IsNullOrWhiteSpace(mb.m_Name)
                    ? mb.m_Name
                    : classId.ToString()));
        string uniqueId = !string.IsNullOrWhiteSpace(assetItem?.UniqueID)
            ? assetItem.UniqueID
            : (asset?.assetsFile != null
                ? AssetHandle.BuildUniqueID(asset.assetsFile, pathId)
                : $"{serializedFileName}#{pathId.ToString(CultureInfo.InvariantCulture)}");

        return new PreviewAssetIdentity(
            ProjectSessionId: null,
            TabId: null,
            AssetUniqueId: uniqueId,
            PathId: pathId,
            SerializedFileName: serializedFileName,
            ClassId: classId,
            DisplayName: displayName,
            ContainerPath: assetItem?.Container);
    }

    private static string ResolveObjectName(UnityObject obj) => obj switch
    {
        GameObject gameObject when !string.IsNullOrWhiteSpace(gameObject.m_Name) => gameObject.m_Name,
        NamedObject named when !string.IsNullOrWhiteSpace(named.m_Name) => named.m_Name,
        _ => obj.type.ToString()
    };

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private sealed class TempDirectoryScope : IDisposable
    {
        public string Root { get; }

        public TempDirectoryScope(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"assetstudio-{prefix}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            if (!Directory.Exists(Root))
            {
                return;
            }

            Exception? lastException = null;
            var deadline = Stopwatch.StartNew();
            while (Directory.Exists(Root))
            {
                try
                {
                    Directory.Delete(Root, recursive: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastException = ex;
                    if (deadline.Elapsed >= TimeSpan.FromSeconds(3))
                    {
                        break;
                    }

                    Thread.Yield();
                }
            }

            if (Directory.Exists(Root) && lastException != null)
            {
                throw new IOException($"Failed to delete temporary test directory '{Root}' after teardown.", lastException);
            }
        }
    }

    private sealed class TestUndoableStringEdit : IUndoableEdit
    {
        private readonly string _before;
        private readonly string _after;
        private readonly Action<string> _apply;

        public TestUndoableStringEdit(string description, string before, string after, Action<string> apply)
        {
            Description = description;
            _before = before;
            _after = after;
            _apply = apply;
            _apply(_after);
        }

        public string Description { get; }

        public void Undo() => _apply(_before);

        public void Redo() => _apply(_after);

        public bool TryMerge(IUndoableEdit next) => false;
    }

    private sealed class TestSurfaceHost : IPreviewSurfaceHost
    {
        public bool IsClosingOrClosed { get; set; }
        public PreviewSurfaceKind ActiveSurfaceKind { get; private set; } = PreviewSurfaceKind.None;
        public PreviewPresentationModel? LastPresentation { get; private set; }
        public bool IsLoading { get; private set; }

        public bool PostIfCurrent(PreviewSession session, Action action)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable)
            {
                return false;
            }

            action();
            return true;
        }

        public ValueTask<bool> InvokeIfCurrentAsync(PreviewSession session, Action action, CancellationToken cancellationToken = default)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromResult(false);
            }

            action();
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> PresentAsync(PreviewSession session, PreviewPresentationModel presentation, CancellationToken cancellationToken = default)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromResult(false);
            }

            ActiveSurfaceKind = presentation.SurfaceKind;
            LastPresentation = presentation;
            return ValueTask.FromResult(true);
        }

        public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null)
        {
            ActiveSurfaceKind = PreviewSurfaceKind.None;
        }

        public void SuspendActiveSurface()
        {
        }

        public void ResumeActiveSurface()
        {
        }

        public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null)
        {
            IsLoading = isLoading;
        }
    }

    private sealed class TestSessionTeardownHost : IResourceLifetimeTeardownHost
    {
        private readonly Action _onReleaseFiles;

        public TestSessionTeardownHost(
            MainWindowViewModel viewModel,
            ProjectSessionScope projectSessionScope,
            WorkspaceScope workspaceScope,
            RenderDeviceScope renderDeviceScope,
            Action onReleaseFiles)
        {
            ViewModel = viewModel;
            LoadingService = projectSessionScope.AssetLoadingService;
            AssetsManager = projectSessionScope.AssetsManager;
            AssemblyLoader = projectSessionScope.AssemblyLoader;
            SqliteCache = projectSessionScope.SqliteIndexCache;
            ProjectSessionCoordinatorService = projectSessionScope.SessionCoordinator;
            PreviewResolutionCoordinatorService = projectSessionScope.PreviewCoordinator;
            ProjectSessionScope = projectSessionScope;
            WorkspaceScope = workspaceScope;
            RenderDeviceScope = renderDeviceScope;
            _onReleaseFiles = onReleaseFiles;
        }

        public AssetLoadingService LoadingService { get; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager { get; }
        public AssemblyLoader AssemblyLoader { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public ProjectSessionCoordinatorService ProjectSessionCoordinatorService { get; }
        public PreviewResolutionCoordinatorService PreviewResolutionCoordinatorService { get; }
        public ProjectSessionScope? ProjectSessionScope { get; }
        public WorkspaceScope? WorkspaceScope { get; }
        public RenderDeviceScope? RenderDeviceScope { get; }
        public ApplicationCompositionRoot? OwnedCompositionRoot => null;
        public bool UsesExplicitTeardownStages => true;

        public void SnapshotAndSaveWorkspaceTabsIfReady() { }
        public void TeardownActiveProjectSession() { }
        public void CancelLazySceneHierarchyOperations() { }
        public void CancelProgressiveScan() { }
        public void CancelProjectAnalysis() { }
        public void CancelPendingArenaCoalescedSort() { }
        public void CancelPendingPreview() { }
        public void CancelRequestCoordinators() { }
        public void CancelPreloader() { }
        public void StopMediaAndTimersForNavigation() { }
        public void FlushAvatarPreviewSettingsSave() { }
        public void ReleaseFilesForTeardown() => _onReleaseFiles();
        public void CancelAdditionalTeardownWork() { }
        public void ClearPreviewAndAnimationCaches() { }
        public void TeardownWorkspaceAndPreviews() { }
        public void DetachUiEventHandlersAndTimers() { }
        public void DisposeMediaAndAudioServices() { }
        public void ClearUiCollectionsAndSessionState() { }
        public void RestoreStaticHooks() { }
        public void ClearAuxiliaryStaticCaches() { }
        public void DisposeAuxiliaryRuntimes() { }
        public void DetachDataContext() { }
    }

    private sealed class TestAssetSearchHost : IAssetSearchHost
    {
        public TestAssetSearchHost(SceneHierarchyViewModel sceneHierarchy, IReadOnlyList<GameObjectNode> fallbackRoots)
        {
            SceneHierarchy = sceneHierarchy;
            FallbackSceneTreeNodes = fallbackRoots;
        }

        public SceneHierarchyViewModel SceneHierarchy { get; }
        public IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes { get; }
        public List<GameObjectNode> TreeSearchResults { get; } = new();
        public int NextGameObjectSearchIndex { get; set; }
        public GameObjectNode? SelectedNode { get; private set; }

        public string? GetCurrentSearchQueryText() => SceneHierarchy.SearchQuery;
        public Task EnsureContainersIndexBuiltAsync(bool forceRebuild) => Task.CompletedTask;
        public void StatusStripUpdate(string text) { }
        public void SelectAndScrollToSceneNode(GameObjectNode node) => SelectedNode = node;
    }

    private sealed class TestAssetReferenceHost : IAssetReferenceHost
    {
        public TestAssetReferenceHost(
            AssetsManager assetsManager,
            SQLiteProjectIndexCache sqliteCache,
            PreviewSessionViewModel previewSession,
            AssetListViewModel assetList,
            List<AssetItem> eagerItems)
        {
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            PreviewSession = previewSession;
            AssetList = assetList;
            EagerExportableAssets = eagerItems;
            EagerVisibleAssets = eagerItems;
            VisibleAssetItems = assetList.VisibleItems;
        }

        public bool IsClosingOrClosed => false;
        public AssetsManager AssetsManager { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public PreviewSessionViewModel PreviewSession { get; }
        public AssetListViewModel AssetList { get; }
        public ProjectScanResult? CurrentScanResult => null;
        public bool DisplayAllOption { get; set; } = true;
        public bool IsArenaAssetListMode => false;
        public List<AssetItem> EagerExportableAssets { get; }
        public List<AssetItem> EagerVisibleAssets { get; }
        public VirtualAssetList VisibleAssetItems { get; }
        public AssetItem? SelectedAssetListItem { get; set; }

        public string? GetCurrentCacheFolderPath() => null;
        public void PrioritizeUserInteraction() { }
        public IReadOnlyList<SerializedFile> GetLoadedFilesSnapshot() => AssetsManager.assetsFileList.ToArray();
        public bool IsInspectionTargetStillCurrent(AssetItem assetItem, bool isSceneTarget, Scene3DRenderItem? pickedItem) => true;
        public bool IsLazyExportableType(ClassIDType type) => true;
        public void ActivateLeftAssetListTab() { }
        public void SelectAndScrollAssetListItem(AssetItem item) => SelectedAssetListItem = item;
        public void ActivateRightPreviewTabOrQueuePreview(AssetItem item) { }
        public void CancelListSearchDebounce() { }
        public void ResetFilterTypeMenuAndSearchBox() { }
        public Task FilterAssetListAsync(CancellationToken token) => Task.CompletedTask;
        public Task BuildAssetStructuresAsync() => Task.CompletedTask;
        public Task ExportAssetsListAsync(List<AssetItem> toExport) => Task.CompletedTask;
        public void StatusStripUpdate(string text) { }
        public void LogWarning(string message) { }
        public void LogVerbose(string message) { }
    }

    private sealed class TestAssetNavigationHost : IAssetNavigationHost
    {
        private readonly AssetReferenceCoordinator _referenceCoordinator;
        private readonly object _previewLock = new();
        private TaskCompletionSource<(AssetItem Item, UnityObject? ResolvedAsset)>? _previewResolvedTcs;

        public TestAssetNavigationHost(
            AssetsManager assetsManager,
            SQLiteProjectIndexCache sqliteCache,
            SceneHierarchyViewModel sceneHierarchy,
            PreviewSessionViewModel previewSession,
            Scene3DPreviewViewModel scene3DPreview,
            AssetListViewModel assetList,
            List<AssetItem> eagerItems,
            List<GameObjectNode> sceneTreeNodes,
            AssetReferenceCoordinator referenceCoordinator)
        {
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            SceneHierarchy = sceneHierarchy;
            PreviewSession = previewSession;
            Scene3DPreview = scene3DPreview;
            AssetList = assetList;
            EagerExportableAssets = eagerItems;
            EagerVisibleAssets = eagerItems;
            VisibleAssetItems = assetList.VisibleItems;
            SceneTreeNodes = sceneTreeNodes;
            _referenceCoordinator = referenceCoordinator;
        }

        public bool IsClosingOrClosed => false;
        public bool IsReturningToProjectManager => false;
        public AssetsManager AssetsManager { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public AssemblyLoader AssemblyLoader { get; } = new();
        public SceneHierarchyViewModel SceneHierarchy { get; }
        public PreviewSessionViewModel PreviewSession { get; }
        public Scene3DPreviewViewModel Scene3DPreview { get; }
        public AssetListViewModel AssetList { get; }
        public IDialogService DialogService => HeadlessDialogService.Instance;
        public long LazyIndexingSessionId => 0;
        public ProjectScanResult? CurrentScanResult => null;
        public bool DisplayAllOption => true;
        public bool EnablePreviewOption => true;
        public bool IsArenaAssetListMode => false;
        public List<AssetItem> EagerExportableAssets { get; }
        public List<AssetItem> EagerVisibleAssets { get; }
        public VirtualAssetList VisibleAssetItems { get; }
        public List<GameObjectNode> SceneTreeNodes { get; }
        public bool IsLeftTabSceneHierarchySelected => true;
        public GameObjectNode? SelectedSceneTreeNode => SceneHierarchy.SelectedNode;
        public ContainerTreeNode? SelectedContainerTreeNode { get; set; }
        public string? CurrentlySelectedUniqueId { get; set; }
        public Scene3DPreviewSnapshot? Scene3DShaderSnapshot => Scene3DPreview.CurrentSnapshot;
        public string? CacheFolderPath { get; set; }
        public int SetSceneTreeItemsSourceCallCount { get; private set; }
        public List<GameObjectNode> InspectedSceneNodes { get; } = new();
        public List<AssetReferenceItem> NavigatedReferences { get; } = new();
        public List<(AssetItem Item, UnityObject? ResolvedAsset)> PreviewedAssets { get; } = new();
        public List<string> Warnings { get; } = new();

        public Task<(AssetItem Item, UnityObject? ResolvedAsset)> PrepareWaitForPreviewResolved()
        {
            var tcs = new TaskCompletionSource<(AssetItem Item, UnityObject? ResolvedAsset)>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_previewLock)
            {
                _previewResolvedTcs = tcs;
            }
            return tcs.Task;
        }

        public string? GetCurrentCacheFolderPath() => CacheFolderPath;
        public bool IsFilePinnedByCurrentPreview(SerializedFile sf) => false;
        public void SetSceneTreeItemsSourceToVisibleNodes(bool onlyIfChanged) => SetSceneTreeItemsSourceCallCount++;
        public void SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView = false, bool focus = false) => SceneHierarchy.SelectedNode = node;
        public void ActivateLeftSceneHierarchyTab() { }
        public void ActivateRightPreviewTabSuppressingSelectionPreview() { }
        public void SelectAssetListItemAndEnsurePreview(AssetItem item) => CurrentlySelectedUniqueId = item.UniqueID;
        public void CancelPendingPreview() { }
        public void PrioritizeUserInteraction() { }
        public void IncrementForegroundLazyLoadCount() { }
        public void DecrementForegroundLazyLoadCount() { }
        public void StatusStripUpdate(string text) { }
        public void LogWarning(string message)
        {
            lock (Warnings)
            {
                Warnings.Add(message);
            }
        }
        public string? ResolveSceneDependencyDiskPath(string serializedFileName) => null;
        public void RemovePendingFileFromProgressiveQueue(string sourcePath) { }
        public bool IsLazyExportableType(ClassIDType type) => true;
        public void ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad() { }
        public List<GameObjectNode> GetSelectedParentNodes() => SceneHierarchy.SelectedNode != null ? [SceneHierarchy.SelectedNode] : [];
        public List<GameObject> HydrateSelectedGameObjectNodesForExport(IReadOnlyList<GameObjectNode> selectedNodes) => [];
        public List<GameObject> HydrateSceneNodeForExport(GameObjectNode? targetNode) => [];
        public bool NodeSubtreeHasUnhydratedCachedNodes(GameObjectNode? node) => false;
        public Task ExportSceneGlbAsync(GameObjectNode? preselectedSceneNode) => Task.CompletedTask;
        public Task ExportSceneToUnityProjectAsync(GameObjectNode? preselectedSceneNode) => Task.CompletedTask;
        public Task ExportSceneToUnityPackageAsync(GameObjectNode? preselectedSceneNode) => Task.CompletedTask;
        public Task ExportSelectedSubtreeGlbAsync(List<GameObject>? preResolvedRoots, GameObjectNode? explicitTargetNode) => Task.CompletedTask;
        public Task ExportAssetsConvertAsync(List<AssetItem> items) => Task.CompletedTask;
        public Task NavigateToReferencedAssetAsync(AssetReferenceItem reference)
        {
            NavigatedReferences.Add(reference);
            return _referenceCoordinator.NavigateToReferencedAssetAsync(reference);
        }
        public UnityObject? ResolveAssetForPreview(AssetItem item) => item.Asset ?? item.Handle?.RealObject;
        public void PreviewResolvedAsset(AssetItem item, UnityObject? resolvedAsset)
        {
            TaskCompletionSource<(AssetItem Item, UnityObject? ResolvedAsset)>? tcs;
            lock (_previewLock)
            {
                PreviewedAssets.Add((item, resolvedAsset));
                tcs = _previewResolvedTcs;
            }
            tcs?.TrySetResult((item, resolvedAsset));
        }
        public void InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab = true)
        {
            InspectedSceneNodes.Add(node);
            SceneHierarchy.SelectedNode = node;
        }
        public void OnWorkspaceTabsSceneHierarchyNodeSelected(GameObjectNode node) { }
        public Dictionary<string, AssetReferenceItem>? BuildSemanticOutgoingLookupBackground(SerializedFile? sourceFile, long pathId, ProjectScanResult? scanResultSnapshot, string? folderPath) => null;
        public AssetReferenceItem? ResolvePPtrMetadataForInspector(SerializedFile? sourceFile, int fileId, long pathId, ClassIDType fallbackType, string relation, Dictionary<string, AssetReferenceItem>? semanticLookup) => null;
    }

    private sealed class TestWorkspaceTabHost : IWorkspaceTabHost
    {
        private readonly string _projectKey;
        private int _leftTabIndex;
        private int _rightTabIndex;
        private string _searchBoxText = string.Empty;
        private AssetItem? _selectedAsset;
        private GameObjectNode? _selectedSceneNode;

        public TestWorkspaceTabHost(
            MainWindowViewModel viewModel,
            AssetsManager assetsManager,
            SQLiteProjectIndexCache sqliteCache,
            string projectKey)
        {
            ViewModel = viewModel;
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            _projectKey = projectKey;
        }

        public bool IsClosingOrClosed => false;
        public bool IsReturningToProjectManager => false;
        public bool IsNavigatingHistory { get; set; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public ProjectScanResult? CurrentScanResult => null;
        public long LazyIndexingSessionId => 0;
        public IReadOnlyList<AssetItem> EagerExportableAssets { get; set; } = Array.Empty<AssetItem>();
        public IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes { get; set; } = Array.Empty<GameObjectNode>();
        public bool HasExplicitAssetContextItem => _selectedAsset != null;
        public int SuspendCount { get; private set; }

        public string GetCurrentProductivityProjectKey() => _projectKey;
        public string? GetCurrentCacheFolderPath() => null;
        public int? GetSelectedLeftTabIndex() => _leftTabIndex;
        public int? GetSelectedRightTabIndex() => _rightTabIndex;
        public void SetSelectedLeftTabIndex(int index) => _leftTabIndex = index;
        public void SetSelectedRightTabIndex(int index) => _rightTabIndex = index;
        public string GetCurrentSearchBoxText() => _searchBoxText;
        public void SetSearchBoxText(string text, bool cancelDebounce) => _searchBoxText = text;
        public AssetItem? GetSelectedAssetItem() => _selectedAsset;
        public AssetItem? GetNewTabTargetAssetItem() => _selectedAsset;
        public GameObjectNode? GetSelectedSceneTreeNode() => _selectedSceneNode;
        public ContainerTreeNode? GetSelectedContainerTreeNode() => null;
        public AssetItem? ResolveAssetItemForContainerNode(ContainerTreeNode node) => null;
        public void SelectAssetItemInList(AssetItem? item, bool scrollIntoView) => _selectedAsset = item;
        public void SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView) => _selectedSceneNode = node;
        public void ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes) { }
        public WorkspaceTabScrollOffsets CaptureScrollOffsets() => default;
        public void RestoreScrollOffsets(WorkspaceTabScrollOffsets offsets) { }
        public WorkspaceTabDockedEditorMetadata CaptureDockedEditorMetadata() => default;
        public void ResetFormCore() { }
        public void CancelPendingPreview() { }
        public void CancelPendingScene3DPreview() { }
        public void SuspendPreviewForHiddenTab() => SuspendCount++;
        public void ResumeGlPreviewAfterHiddenTab() { }
        public void ClearScene3DAndLive2DPreviewState()
        {
            ViewModel.Scene3DPreview.IsWalkModeEnabled = false;
            ViewModel.Scene3DPreview.IsThirdPersonWalkCamera = false;
        }
        public void ClearPreview(string? message = null) { }
        public void QueuePreviewAsset(AssetItem item, bool immediate) { }
        public void InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab) { }
        public void RefreshLazySceneHierarchyNow(long expectedSessionId, bool forceFullScan) { }
        public Task ExpandLazySceneNodeAsync(GameObjectNode sceneRootNode) => Task.CompletedTask;
        public Task FilterAssetListAsync(CancellationToken token) => Task.CompletedTask;
        public Task<AssetItem?> LocateAssetItemInAssetListAsync(AssetReferenceItem target) => Task.FromResult<AssetItem?>(null);
        public Task UpdateDumpForSelectedAssetAsync() => Task.CompletedTask;
        public Task UpdateReferencesForActiveSelectionAsync() => Task.CompletedTask;
        public Task UpdateScriptForActiveSelectionAsync() => Task.CompletedTask;
        public Task PreviewSceneHierarchyNodeIn3DAsync(GameObjectNode? selectedNode, bool entireScene, WorkspaceTabScene3DState? restoreSceneState, bool skipWorkspaceTabUpdate) => Task.CompletedTask;
        public Task NavigateBackFallbackAsync() => Task.CompletedTask;
        public Task NavigateForwardFallbackAsync() => Task.CompletedTask;
        public Task NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory) => Task.CompletedTask;
        public bool TryCaptureScene3DCameraPose(out WorkspaceTabCameraPose pose) { pose = default; return false; }
        public bool TryRestoreScene3DCameraPose(WorkspaceTabCameraPose pose) => false;
        public void SyncScene3DSettingsFromViewModel() { }
        public void ReportStatus(string message) { }
    }

    private sealed class TestProjectLoadingHost : IProjectLoadingHost
    {
        private readonly ProjectSessionCoordinator _sessionCoordinator;
        private readonly WorkspaceTabCoordinator _tabCoordinator;
        private List<AssetItem> _eagerExportableAssets = new();
        private List<AssetClassItem> _assetClassItems = new();

        public TestProjectLoadingHost(
            MainWindowViewModel viewModel,
            ProjectSessionScope projectSessionScope,
            ProjectLaunchContext? projectContext,
            ProjectSessionCoordinator sessionCoordinator,
            WorkspaceTabCoordinator tabCoordinator)
        {
            ViewModel = viewModel;
            ProjectSessionScope = projectSessionScope;
            AssetsManager = projectSessionScope.AssetsManager;
            SqliteCache = projectSessionScope.SqliteIndexCache;
            AppSettings = projectSessionScope.Settings;
            ProjectContext = projectContext;
            _sessionCoordinator = sessionCoordinator;
            _tabCoordinator = tabCoordinator;
        }

        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public AppSettings AppSettings { get; }
        public ProjectLaunchContext? ProjectContext { get; }
        public IUiDispatcher UiDispatcher => ImmediateUiDispatcher.Instance;
        public ProjectScanResult? CurrentScanResult { get; set; }
        public bool IsWindowClosingOrClosed => false;
        public bool IsReturningToProjectManager => false;
        public long LazyIndexingSessionId => _sessionCoordinator.LazyIndexingSessionId;
        public int LastReadableAssetFileCount { get; private set; }
        public int LastEncryptedFileCount { get; private set; }
        public bool IsArenaAssetListMode { get; set; }
        public bool IsBuildingAssetStructures { get; set; }
        public bool IsBuildingLazyConnections { get; set; }
        public IReadOnlyList<AssetItem> EagerExportableAssets => _eagerExportableAssets;
        public int ExportableAssetCount => _eagerExportableAssets.Count;
        public int VisibleAssetCount => _eagerExportableAssets.Count;
        public IReadOnlyList<AssetItem> VisibleAssets => _eagerExportableAssets;
        public VirtualAssetList VisibleAssetItems => ViewModel.AssetList.VisibleItems;
        public IReadOnlyList<AssetClassItem> AssetClassItems => _assetClassItems;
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
        public ProjectSessionScope? ProjectSessionScope { get; }
        public ShaderPreviewSceneCache? SessionShaderSceneCache => ProjectSessionScope?.ShaderSceneCache;

        public HashSet<ClassIDType>? GetSelectedFilterTypesIfNotAll() => null;
        public List<ClassIDType> GetActiveFilterTypesList() => [];
        public Task<IReadOnlyList<string>> PickOpenFilesDialogAsync(string title, bool allowMultiple) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task<string?> PickLoadFolderDialogAsync(string title) => Task.FromResult<string?>(null);
        public Task<string?> PickExportFolderDialogAsync(string title) => Task.FromResult<string?>(null);
        public Task<RiskyLoadChoice> ConfirmFolderLoadIfRiskyAsync(string folderPath) => Task.FromResult(RiskyLoadChoice.EagerLoad);
        public Task<(int ReadableCount, int EncryptedCount, IReadOnlyList<StreamEncryptionBarrier> Barriers)> InspectSingleFilesForEncryptionAsync(string[] filePaths, bool allowPrompt)
            => Task.FromResult<(int, int, IReadOnlyList<StreamEncryptionBarrier>)>((filePaths.Length, 0, Array.Empty<StreamEncryptionBarrier>()));
        public Task<ProjectScanResult> PromptForDecryptionKeyOnScanIfNeededAsync(string folderPath, ProjectScanResult scanResult, string statusPrefix) => Task.FromResult(scanResult);
        public void EnsureLocalDecryptionLoaded(string? projectRoot) { }
        public void RecordLoadedSourcePaths(string[] paths, bool isEager, bool isSingleFiles, string statusPrefix) { }
        public void ApplyManualCoverageToUi(int readableCount, int encryptedCount, IReadOnlyList<StreamEncryptionBarrier> barriers)
        {
            LastReadableAssetFileCount = readableCount;
            LastEncryptedFileCount = encryptedCount;
        }
        public void ApplyScanCoverageToUi(ProjectScanResult? scanResult) { }
        public double ComputeEffectiveLoadingProgress(double stagePercent) => stagePercent;
        public string FormatPartialCoverageSuffix() => string.Empty;
        public void SaveLoadFolder(string path) => ApplicationLifecycleCoordinator.SaveLoadFolder(AppSettings, path, static () => { });
        public void SaveExportFolder(string path) => ApplicationLifecycleCoordinator.SaveExportFolder(AppSettings, path, static () => { });
        public void ResetFormPreservingWorkspaceTabs() => _tabCoordinator.ResetFormPreservingWorkspaceTabs();
        public void PrepareWorkspaceTabsForLoadedProject() => _tabCoordinator.PrepareForLoadedProject();
        public void ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad() => _tabCoordinator.ScheduleRestorePersistedActiveTabAfterProjectLoad();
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
        public Task FilterAssetListAsync(CancellationToken token) => Task.CompletedTask;
        public void FilterAssetClasses() { }
        public void UpdateAssetClassesIncremental(List<AssetClassItem> items) => _assetClassItems = items;
        public void RefreshLazySceneHierarchyAsync(long sessionId) { }
        public void ResetAssetGalleryThumbnails() { }
        public void TriggerAutoRefreshActivePreviewIfNeeded() { }
        public void SaveCurrentProjectAfterLoad(string? productName, int assetCount, int exportableAssetCount)
            => ProjectSessionCoordinator.SaveCurrentProjectAfterLoad(ProjectContext, SqliteCache, CurrentScanResult, productName, assetCount, exportableAssetCount);
        public void ClearObjectToAssetItemCache() { }
        public void ClearPreviewSessionCachesAfterCacheClear() { }
        public void ApplyEagerBuildResult(ProjectAssetStructuresBuildResult result, bool incremental)
        {
            _eagerExportableAssets = result.ExportableAssets;
            _assetClassItems = result.AssetClassItems;
            ViewModel.AssetList.SetEagerAssets(result.ExportableAssets, result.AssetClassItems);
        }
        public void ApplyEagerSceneHierarchy(List<GameObjectNode> eagerRoots) => ViewModel.SceneHierarchy.SetEagerSceneRoots(eagerRoots);
        public bool IsIdentityArenaIndices(int[] indices, int count) => true;
        public bool IsStrictlyIncreasingIndices(int[] indices, int count) => true;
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
        public OperationScope? BeginScopedOperation(TaskCenterCategory category, string title, string? detail = null, bool canCancel = true, CancellationToken externalCancellationToken = default)
            => _sessionCoordinator.BeginScopedOperation(category, title, detail, canCancel, externalCancellationToken);
        public ExecutionContextToken CaptureExecutionContextToken() => _sessionCoordinator.CaptureCurrentExecutionToken();
    }
}
