#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.AnimationPreview;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.BatchExport;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Models;
using AssetStudio.Modding;
using AssetStudio.Multimedia;
using AssetStudio.ProjectStorage;
using AssetStudio.Scheduling;
using AssetStudio.UseCases;
using OpenTK.Mathematics;
using Xunit;

namespace AssetStudio.Tests.Endurance;

public sealed record EnduranceScenarioResult(
    string ScenarioName,
    int CompletedIterations,
    TimeSpan Elapsed,
    EnduranceStabilityVerdict Verdict,
    IReadOnlyList<EnduranceResourceSample> Samples,
    EnduranceResourceSample PostCleanupSample);

internal static class EnduranceScenarioCatalog
{
    public const string ProjectOpenCloseName = "project-open-close";
    public const string TabSwitchName = "tab-switch";
    public const string AssetSelectionName = "asset-selection";
    public const string FilterChangeName = "filter-change";
    public const string GalleryNavigationName = "gallery-navigation";
    public const string HierarchyExpandCollapseName = "hierarchy-expand-collapse";
    public const string AnimationPlaybackName = "animation-playback";
    public const string ModelSwitchingName = "model-switching";
    public const string MaterialSwitchingName = "material-switching";
    public const string SceneSwitchingName = "scene-switching";
    public const string AudioPlaybackName = "audio-playback";
    public const string VideoPlaybackName = "video-playback";
    public const string CancellationName = "cancellation";
    public const string ConsecutiveExportsName = "consecutive-exports";
    public const string ConsecutiveEditsName = "consecutive-edits";
    public const string IndexRebuildReopenName = "index-rebuild-reopen";

    public static IReadOnlyList<string> AllScenarioNames { get; } = new[]
    {
        ProjectOpenCloseName,
        TabSwitchName,
        AssetSelectionName,
        FilterChangeName,
        GalleryNavigationName,
        HierarchyExpandCollapseName,
        AnimationPlaybackName,
        ModelSwitchingName,
        MaterialSwitchingName,
        SceneSwitchingName,
        AudioPlaybackName,
        VideoPlaybackName,
        CancellationName,
        ConsecutiveExportsName,
        ConsecutiveEditsName,
        IndexRebuildReopenName
    };

    public static Task<EnduranceScenarioResult> RunByNameAsync(
        string scenarioName,
        int iterations,
        int seed,
        EnduranceOwnershipTracker? sharedTracker = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scenarioName);
        int count = Math.Max(1, iterations);
        return scenarioName.Trim().ToLowerInvariant() switch
        {
            ProjectOpenCloseName => RunProjectOpenCloseStressAsync(count, seed, sharedTracker),
            TabSwitchName => RunTabSwitchStressAsync(count, seed, sharedTracker),
            AssetSelectionName => RunAssetSelectionStressAsync(count, seed),
            FilterChangeName => RunFilterChangeStressAsync(count, seed),
            GalleryNavigationName => RunGalleryNavigationStressAsync(count, seed),
            HierarchyExpandCollapseName => RunHierarchyExpandCollapseStressAsync(count, seed),
            AnimationPlaybackName => RunAnimationPlaybackStressAsync(count, seed, sharedTracker),
            ModelSwitchingName => RunModelSwitchingStressAsync(count, seed, sharedTracker),
            MaterialSwitchingName => RunMaterialSwitchingStressAsync(count, seed),
            SceneSwitchingName => RunSceneSwitchingStressAsync(count, seed),
            AudioPlaybackName => RunAudioPlaybackStressAsync(count, seed),
            VideoPlaybackName => RunVideoPlaybackStressAsync(count, seed),
            CancellationName => RunCancellationStressAsync(count, seed, sharedTracker),
            ConsecutiveExportsName => RunConsecutiveExportsStressAsync(count, seed),
            ConsecutiveEditsName => RunConsecutiveEditsStressAsync(count, seed),
            IndexRebuildReopenName => RunIndexRebuildAndReopenStressAsync(count, seed, sharedTracker),
            _ => throw new ArgumentException($"Unknown endurance scenario '{scenarioName}'.", nameof(scenarioName))
        };
    }

    public static int GetDefaultSoakSliceIterations(string scenarioName)
        => scenarioName.Trim().ToLowerInvariant() switch
        {
            ProjectOpenCloseName => 2,
            TabSwitchName => 25,
            AssetSelectionName => 100,
            FilterChangeName => 100,
            GalleryNavigationName => 12,
            HierarchyExpandCollapseName => 12,
            AnimationPlaybackName => 24,
            ModelSwitchingName => 3,
            MaterialSwitchingName => 6,
            SceneSwitchingName => 3,
            AudioPlaybackName => 4,
            VideoPlaybackName => 4,
            CancellationName => 8,
            ConsecutiveExportsName => 2,
            ConsecutiveEditsName => 4,
            IndexRebuildReopenName => 2,
            _ => 1
        };

    public static async Task<EnduranceScenarioResult> RunProjectOpenCloseStressAsync(
        int cycles = 100,
        int seed = 42,
        EnduranceOwnershipTracker? externalTracker = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(ProjectOpenCloseName);
        string sourceDir = Path.GetDirectoryName(UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets"))!;
        var tracker = externalTracker ?? new EnduranceOwnershipTracker();
        long openedConnections = 0;
        int residualWalShm = 0;

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            SqliteProvider = () => (Interlocked.Read(ref openedConnections), Volatile.Read(ref residualWalShm), 0),
            BufferBytesProvider = static () => BigArrayPool<byte>.RetainedLargeBufferBytes
        };

        var samples = new List<EnduranceResourceSample>();
        int sampleInterval = Math.Max(1, cycles / 8);

        using (var root = CreateIsolatedCompositionRoot(workspace.RootDir))
        {
            if (cycles >= 4 && externalTracker == null)
            {
                _ = await RunSingleProjectOpenCloseCycleAsync(
                    root,
                    sourceDir,
                    workspace.IsolatedTempRoot,
                    cycleIndex: -1,
                    seed,
                    tracker);
                ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(clearSharedCaches: true, trimOsWorkingSet: false);
                BigArrayPool<byte>.TrimLargeBuffers();
                Assert.Empty(tracker.VerifyAndPruneCollectedAfterGc());
            }

            samples.Add(EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true));

            for (int i = 0; i < cycles; i++)
            {
                var (cycleConnections, cycleWal) = await RunSingleProjectOpenCloseCycleAsync(
                    root,
                    sourceDir,
                    workspace.IsolatedTempRoot,
                    i,
                    seed,
                    tracker);

                Interlocked.Add(ref openedConnections, cycleConnections);
                Volatile.Write(ref residualWalShm, cycleWal);

                if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
                {
                    samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"cycle-{i + 1}", monitorContext));
                }
            }
        }

        ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(clearSharedCaches: true, trimOsWorkingSet: false);
        BigArrayPool<byte>.TrimLargeBuffers();
        IReadOnlyList<string> survivors = externalTracker == null ? tracker.VerifyAllCollectedAfterGc() : Array.Empty<string>();
        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post, survivors);
        return new EnduranceScenarioResult(ProjectOpenCloseName, cycles, sw.Elapsed, verdict, samples, post);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(long OpenedConnections, int ResidualWalShm)> RunSingleProjectOpenCloseCycleAsync(
        ApplicationCompositionRoot root,
        string sourceDir,
        string isolatedTempRoot,
        int cycleIndex,
        int seed,
        EnduranceOwnershipTracker tracker)
    {
        string projectDir = Path.Combine(isolatedTempRoot, $"proj_{seed}_{cycleIndex}");
        string cacheDir = Path.Combine(isolatedTempRoot, $"sqlite_{seed}_{cycleIndex}");
        CopyDirectoryFiles(sourceDir, projectDir);
        Directory.CreateDirectory(cacheDir);

        string dbPath;
        long openedConnections;
        ProjectSessionScope session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = $"endur-proj-{seed}-{cycleIndex}",
            ProjectRootPath = projectDir,
            IndexCacheDirectory = cacheDir,
            IsLazyMode = false
        });

        try
        {
            session.AssetsManager.LoadFolder(projectDir);
            Assert.NotEmpty(session.AssetsManager.assetsFileList);

            var scan = ProjectScanner.ScanFolder(projectDir);
            string signature = session.SqliteIndexCache.GetFolderSignature(scan);
            List<AssetHandle> handles = BuildHandlesFromLoadedFiles(session.AssetsManager, projectDir);
            Assert.True(session.SqliteIndexCache.SaveIndexCache(projectDir, signature, scan, "2022.3.0f1", handles, markIndexingCompleted: true));
            List<AssetHandle>? loaded = session.SqliteIndexCache.LoadIndexCache(projectDir, signature);
            Assert.NotNull(loaded);
            Assert.Equal(handles.Count, loaded!.Count);

            dbPath = session.SqliteIndexCache.GetDbPath(projectDir);
            openedConnections = session.SqliteIndexCache.PhysicalReadConnectionsOpened;

            tracker.Track($"ProjectSessionScope#{cycleIndex}", session);
            tracker.Track($"AssetsManager#{cycleIndex}", session.AssetsManager);
            tracker.Track($"SQLiteProjectIndexCache#{cycleIndex}", session.SqliteIndexCache);
        }
        finally
        {
            await session.TeardownAsync();
            session.Dispose();
        }

        SQLiteProjectIndexCache.ClearConnectionPoolsForDb(dbPath);
        int residual = EnduranceResourceMonitor.CountSqliteWalShmFiles(cacheDir);
        Assert.Equal(0, residual);
        EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(projectDir);
        EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(cacheDir);
        return (openedConnections, residual);
    }

    public static Task<EnduranceScenarioResult> RunTabSwitchStressAsync(
        int cycles = 1000,
        int seed = 42,
        EnduranceOwnershipTracker? externalTracker = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(TabSwitchName);
        var tracker = externalTracker ?? new EnduranceOwnershipTracker();
        var rng = new Random(seed);
        var samples = new List<EnduranceResourceSample>();
        int sampleInterval = Math.Max(1, cycles / 8);

        using var root = CreateIsolatedCompositionRoot(workspace.RootDir, ImmediateUiDispatcher.Instance);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = $"tab-stress-{seed}",
            ProjectRootPath = workspace.RootDir,
            IndexCacheDirectory = Path.Combine(workspace.RootDir, "sqlite"),
            IsLazyMode = false
        });
        using var wsScope = root.CreateWorkspaceScope(session);
        using var mainVm = root.CreateMainWindowViewModel(wsScope, session);
        var host = new HeadlessWorkspaceTabHost(mainVm, session, wsScope);
        using var coordinator = new WorkspaceTabCoordinator(host, () => wsScope, ImmediateUiDispatcher.Instance);
        coordinator.Initialize();

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            EventSubscriptionsProvider = () =>
            {
                int count = EnduranceResourceMonitor.CountEventSubscribers(
                    mainVm.WorkspaceTabs,
                    "BeforeActiveTabDeactivating",
                    "ActiveTabChanged",
                    "TabClosed",
                    "TabsStateChanged");
                WorkspaceTabScope? scope = wsScope.ActiveTabScope;
                if (scope != null)
                {
                    count += EnduranceResourceMonitor.CountEventSubscribers(scope, "LifecycleStateChanged");
                }

                return count;
            }
        };

        int baselineSubscribers = monitorContext.EventSubscriptionsProvider();
        samples.Add(EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true));

        for (int i = 0; i < cycles; i++)
        {
            int action = rng.Next(7);
            switch (action)
            {
                case 0:
                    if (mainVm.WorkspaceTabs.TabCount < 6)
                    {
                        mainVm.WorkspaceTabs.OpenOrActivateTab(new WorkspaceTabContext
                        {
                            ContentKind = WorkspaceTabContentKind.Asset,
                            AssetUniqueId = $"uid-tab-{i % 12}",
                            PathId = 1000 + (i % 12),
                            AssetType = "Texture2D",
                            Title = $"Tex_{i % 12}",
                            SerializedFileName = "sharedassets0.assets"
                        });
                    }
                    else
                    {
                        mainVm.WorkspaceTabs.ActivateNextTab();
                    }
                    break;
                case 1:
                    if (mainVm.WorkspaceTabs.TabCount < 6)
                    {
                        mainVm.WorkspaceTabs.OpenNewTab(new WorkspaceTabContext
                        {
                            ContentKind = WorkspaceTabContentKind.Asset,
                            AssetUniqueId = $"uid-new-{i}",
                            PathId = 2000 + i,
                            AssetType = "Mesh",
                            Title = $"Mesh_{i}",
                            SerializedFileName = "sharedassets0.assets"
                        });
                    }
                    else
                    {
                        CloseOldestTabAndTrack(mainVm.WorkspaceTabs, wsScope, tracker, i);
                    }
                    break;
                case 2:
                    if (mainVm.WorkspaceTabs.TabCount > 0)
                    {
                        int idx = rng.Next(mainVm.WorkspaceTabs.TabCount);
                        mainVm.WorkspaceTabs.ActivateTab(mainVm.WorkspaceTabs.Tabs[idx]);
                    }
                    break;
                case 3:
                    mainVm.WorkspaceTabs.ActivateNextTab();
                    break;
                case 4:
                    mainVm.WorkspaceTabs.ActivatePreviousTab();
                    break;
                case 5:
                    if (mainVm.WorkspaceTabs.TabCount > 1)
                    {
                        CloseOldestTabAndTrack(mainVm.WorkspaceTabs, wsScope, tracker, i);
                    }
                    break;
                case 6:
                    if (i % 50 == 0)
                    {
                        ResetTabsAndTrack(mainVm.WorkspaceTabs, wsScope, tracker, i);
                    }
                    else
                    {
                        mainVm.WorkspaceTabs.ActivateNextTab();
                    }
                    break;
            }

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"switch-{i + 1}", monitorContext));
            }
        }

        Assert.True(monitorContext.EventSubscriptionsProvider() <= baselineSubscribers + 1);
        ResetTabsAndTrack(mainVm.WorkspaceTabs, wsScope, tracker, cycles);
        coordinator.Dispose();
        mainVm.WorkspaceTabs.FlushPendingSave();
        Assert.Equal(2, EnduranceResourceMonitor.CountEventSubscribers(
            mainVm.WorkspaceTabs,
            "BeforeActiveTabDeactivating",
            "ActiveTabChanged",
            "TabClosed",
            "TabsStateChanged"));
        mainVm.Dispose();
        Assert.Equal(0, EnduranceResourceMonitor.CountEventSubscribers(
            mainVm.WorkspaceTabs,
            "BeforeActiveTabDeactivating",
            "ActiveTabChanged",
            "TabClosed",
            "TabsStateChanged"));

        IReadOnlyList<string> survivors = externalTracker == null ? tracker.VerifyAllCollectedAfterGc() : Array.Empty<string>();
        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post, survivors);
        return Task.FromResult(new EnduranceScenarioResult(TabSwitchName, cycles, sw.Elapsed, verdict, samples, post));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CloseOldestTabAndTrack(
        WorkspaceTabsViewModel tabs,
        WorkspaceScope wsScope,
        EnduranceOwnershipTracker tracker,
        int index)
    {
        WorkspaceTabItemViewModel target = tabs.Tabs[0];
        string tabId = target.TabId;
        WorkspaceTabScope? scope = wsScope.ActiveTabScope != null && string.Equals(wsScope.ActiveTabScope.TabId, tabId, StringComparison.OrdinalIgnoreCase)
            ? wsScope.ActiveTabScope
            : null;
        tabs.CloseTab(target);
        if (scope != null && scope.IsDisposed)
        {
            tracker.Track($"WorkspaceTabScope#{index}", scope);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ResetTabsAndTrack(
        WorkspaceTabsViewModel tabs,
        WorkspaceScope wsScope,
        EnduranceOwnershipTracker tracker,
        int index)
    {
        WorkspaceTabScope? active = wsScope.ActiveTabScope;
        tabs.ResetToSingleDefaultTab(persist: false, clearClosedHistory: true);
        if (active != null && active.IsDisposed)
        {
            tracker.Track($"WorkspaceTabScopeReset#{index}", active);
        }
    }

    public static Task<EnduranceScenarioResult> RunAssetSelectionStressAsync(int cycles = 10000, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(AssetSelectionName);
        var rng = new Random(seed);
        var items = BuildSyntheticAssetItems(120);
        using var assetList = new AssetListViewModel(static a => a());
        using var preview = new PreviewSessionViewModel(static a => a());
        var selectionState = new ProjectSelectionState();
        assetList.SetEagerAssets(items);

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            EventSubscriptionsProvider = () =>
                EnduranceResourceMonitor.CountEventSubscribers(assetList, "PropertyChanged")
                + EnduranceResourceMonitor.CountEventSubscribers(preview, "PropertyChanged")
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);

        for (int i = 0; i < cycles; i++)
        {
            int op = rng.Next(5);
            switch (op)
            {
                case 0:
                case 1:
                    AssetItem item = items[rng.Next(items.Count)];
                    assetList.SelectItem(item);
                    selectionState.SelectedAssetUniqueId = item.UniqueID;
                    selectionState.SelectedAssetPathId = item.PathID;
                    break;
                case 2:
                    int start = rng.Next(items.Count - 3);
                    var batch = new[] { items[start], items[start + 1], items[start + 2] };
                    assetList.SetSelection(batch, batch[0]);
                    break;
                case 3:
                    _ = preview.BeginPreviewRequest(out _, out _, "Loading preview");
                    if ((i & 1) == 0)
                    {
                        preview.CancelPendingPreview();
                    }
                    break;
                case 4:
                    assetList.ClearSelection();
                    selectionState.Clear();
                    preview.CancelPendingPreview();
                    break;
            }

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"select-{i + 1}", monitorContext));
            }
        }

        preview.CancelPendingPreview();
        preview.ClearPreview();
        assetList.ClearSelection();
        selectionState.Clear();

        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return Task.FromResult(new EnduranceScenarioResult(AssetSelectionName, cycles, sw.Elapsed, verdict, samples, post));
    }

    public static Task<EnduranceScenarioResult> RunFilterChangeStressAsync(int cycles = 10000, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(FilterChangeName);
        var rng = new Random(seed);

        var classTypes = new[]
        {
            ClassIDType.Texture2D,
            ClassIDType.Mesh,
            ClassIDType.Material,
            ClassIDType.Shader,
            ClassIDType.AudioClip,
            ClassIDType.TextAsset,
            ClassIDType.AnimationClip,
            ClassIDType.MonoBehaviour
        };

        var index = new ProjectIndex();
        var items = new List<AssetItem>(240);
        for (int i = 0; i < 240; i++)
        {
            ClassIDType type = classTypes[i % classTypes.Length];
            string sfName = $"sharedassets{i % 4}.assets";
            string name = $"{(i % 2 == 0 ? "Hero" : "Prop")}_{type}_{i}";
            string container = $"assets/{type.ToString().ToLowerInvariant()}/{name.ToLowerInvariant()}";
            index.AddRecord(sfName, $"/synthetic/{sfName}", 1000 + i, name, type, container, 0, 512 + i);
            var handle = new AssetHandle
            {
                Name = name,
                PathID = 1000 + i,
                Type = type,
                SerializedFileName = sfName
            };
            items.Add(new AssetItem(handle) { TypeString = type.ToString(), Container = container });
        }

        var classes = classTypes.Select(t => new AssetClassItem
        {
            ClassID = (int)t,
            Name = t.ToString(),
            UnityVersion = "6000.5",
            SourceFile = "sharedassets0.assets",
            SourceKind = "Serialized",
            ObjectCount = 30
        }).ToArray();

        using var assetList = new AssetListViewModel(static a => a());
        assetList.SetEagerAssets(items, classes);

        string[] queryTerms =
        {
            "Hero",
            "Prop",
            "type:Texture2D",
            "type:Mesh Hero",
            "file:sharedassets0",
            "type:Material -Prop",
            "pathid:1010",
            string.Empty
        };

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            EventSubscriptionsProvider = () => EnduranceResourceMonitor.CountEventSubscribers(assetList, "PropertyChanged")
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);

        for (int i = 0; i < cycles; i++)
        {
            int op = rng.Next(6);
            switch (op)
            {
                case 0:
                    assetList.SetSelectedClassTypes(new[] { classTypes[rng.Next(classTypes.Length)] });
                    break;
                case 1:
                    assetList.SetClassTypeSelected(classTypes[rng.Next(classTypes.Length)], rng.Next(2) == 0);
                    break;
                case 2:
                    assetList.SetClassFilterOverride(classes[rng.Next(classes.Length)]);
                    break;
                case 3:
                    assetList.ClearClassFilterOverride();
                    break;
                case 4:
                    assetList.SetClassSearchTextWithoutFiltering(i % 2 == 0 ? "Tex" : string.Empty);
                    assetList.FilterAssetClasses();
                    break;
                case 5:
                    string queryText = queryTerms[rng.Next(queryTerms.Length)];
                    GlobalSearchResult result = GlobalProjectQueryService.SearchAssets(
                        new GlobalSearchQuery { QueryText = queryText },
                        index);
                    Assert.Null(result.ErrorMessage);
                    break;
            }

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"filter-{i + 1}", monitorContext));
            }
        }

        assetList.ClearClassFilterOverride();
        assetList.SetSelectedClassTypes(null);
        assetList.SetClassSearchTextWithoutFiltering(string.Empty);
        assetList.FilterAssetClasses();
        assetList.Clear();

        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return Task.FromResult(new EnduranceScenarioResult(FilterChangeName, cycles, sw.Elapsed, verdict, samples, post));
    }

    public static async Task<EnduranceScenarioResult> RunGalleryNavigationStressAsync(int cycles = 250, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(GalleryNavigationName);
        string thumbDir = Path.Combine(workspace.IsolatedTempRoot, "thumbnails");
        Directory.CreateDirectory(thumbDir);

        byte[] pngTemplate = File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));
        var pngCache = new AssetGalleryThumbnailCache(maxEntries: 64);
        using var diskCache = new PersistentThumbnailCache(thumbDir, maxDiskBytes: 32L * 1024 * 1024, maintenanceWriteInterval: 32);
        using var store = new MultiLevelThumbnailStore(
            maxL1MetadataBytes: 2L * 1024 * 1024,
            maxL3CompressedBytes: 4L * 1024 * 1024,
            maxResidentBytes: 4L * 1024 * 1024);
        store.AttachDiskCache(diskCache, ownsDiskCache: false);
        using var scheduler = new GalleryThumbnailScheduler(maxConcurrency: 2, settleDelayMs: 10);

        long estimatedPngBytes = 0;
        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            TrackedCacheBytesProvider = () => store.MetadataBytes + store.CompressedBytes + Interlocked.Read(ref estimatedPngBytes),
            SqliteProvider = () => (0L, EnduranceResourceMonitor.CountSqliteWalShmFiles(thumbDir), diskCache.PendingWriteCount)
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);

        for (int i = 0; i < cycles; i++)
        {
            int firstRow = i;
            int lastRow = i + 8;
            scheduler.ReportScroll(firstRow, lastRow, i * 96.0, 640.0, 96.0, Stopwatch.GetTimestamp(), totalRows: cycles + 64);
            scheduler.UpdateActiveWindows(firstRow, lastRow, Math.Max(0, firstRow - 2), lastRow + 4);

            var key = new ThumbnailCacheKey(
                projectKey: $"gallery-{seed}",
                sourceFileKey: "sharedassets0.assets",
                sourceFingerprint: "fp-v1",
                assetUniqueId: $"thumb-asset-{i}",
                assetRevision: 1,
                targetSideBucket: 96,
                fitMode: ThumbnailFitMode.Contain,
                decoderVersion: 1,
                transformFlags: ThumbnailTransformFlags.None,
                colorFlags: ThumbnailColorFlags.Srgb);

            byte[]? payload = await scheduler.EnqueueAsync(
                key,
                rowIndex: firstRow,
                priority: ThumbnailWorkPriority.Visible,
                workFactory: ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult<byte[]?>(pngTemplate);
                });

            if (payload != null)
            {
                pngCache.Put(key.AssetUniqueId, new AssetGalleryThumbnailResult(payload, "64x64", "#FFFFFF"));
                Interlocked.Exchange(ref estimatedPngBytes, (long)pngCache.Count * pngTemplate.LongLength);
                store.PutCompressed(
                    key,
                    new ThumbnailMetadataEntry(SourceWidth: 64, SourceHeight: 64, DecodedWidth: 64, DecodedHeight: 64, Subtitle: "64x64"),
                    payload,
                    writeToDisk: true);
            }

            if (i > 0 && i % 40 == 0)
            {
                pngCache.TrimToCount(24);
                Interlocked.Exchange(ref estimatedPngBytes, (long)pngCache.Count * pngTemplate.LongLength);
            }
            else if (i > 0 && i % 60 == 0)
            {
                pngCache.TrimToFraction(0.5);
                Interlocked.Exchange(ref estimatedPngBytes, (long)pngCache.Count * pngTemplate.LongLength);
            }

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"gallery-{i + 1}", monitorContext));
            }
        }

        scheduler.CancelAll();
        scheduler.Dispose();
        pngCache.Clear();
        Interlocked.Exchange(ref estimatedPngBytes, 0);
        store.ClearCaches(clearDisk: true, resetRevisionsAndDependencies: true);
        await diskCache.FlushAsync();
        diskCache.Dispose();
        Assert.Equal(0, EnduranceResourceMonitor.CountSqliteWalShmFiles(thumbDir));
        store.Dispose();
        Assert.Empty(Directory.EnumerateFiles(thumbDir, "*.tmp", SearchOption.AllDirectories));
        EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(thumbDir);

        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return new EnduranceScenarioResult(GalleryNavigationName, cycles, sw.Elapsed, verdict, samples, post);
    }

    public static Task<EnduranceScenarioResult> RunHierarchyExpandCollapseStressAsync(int cycles = 200, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(HierarchyExpandCollapseName);
        var rng = new Random(seed);
        var roots = BuildHierarchyRoots(4, 5, 4);
        var flatNodes = FlattenHierarchy(roots);
        var containerRoots = BuildContainerRoots(4, 6);

        using var hierarchy = new SceneHierarchyViewModel(static a => a());
        hierarchy.SetRootNodes(roots);
        hierarchy.ContainerNodes.ReplaceAll(containerRoots);

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            EventSubscriptionsProvider = () =>
                EnduranceResourceMonitor.CountEventSubscribers(
                    hierarchy,
                    "VisibleNodesRebuilding",
                    "VisibleNodesRebuilt",
                    "VisibleContainerNodesRebuilding",
                    "VisibleContainerNodesRebuilt")
                + EnduranceResourceMonitor.CountEventSubscribers(
                    roots[0],
                    "PropertyChanged",
                    "Expanded",
                    "ExpansionChanged",
                    "ChildrenChanged")
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);

        for (int i = 0; i < cycles; i++)
        {
            int op = rng.Next(6);
            switch (op)
            {
                case 0:
                    hierarchy.SelectNode(flatNodes[rng.Next(flatNodes.Count)], expandAncestors: true);
                    break;
                case 1:
                    hierarchy.SelectNode(roots[rng.Next(roots.Count)], expandAncestors: false);
                    hierarchy.ExpandSelectedSubtree();
                    break;
                case 2:
                    hierarchy.SelectNode(roots[rng.Next(roots.Count)], expandAncestors: false);
                    hierarchy.CollapseSelectedSubtree();
                    break;
                case 3:
                    hierarchy.SearchQuery = i % 2 == 0 ? "Child_" : "Leaf_";
                    hierarchy.ClearSearch();
                    break;
                case 4:
                    hierarchy.SetActiveMode(i % 2 == 0 ? SceneHierarchyViewMode.Containers : SceneHierarchyViewMode.Scenes);
                    break;
                case 5:
                    if (i % 40 == 0)
                    {
                        hierarchy.Reset();
                        hierarchy.SetRootNodes(roots);
                        hierarchy.ContainerNodes.ReplaceAll(containerRoots);
                    }
                    else
                    {
                        hierarchy.ExpandSelectedSubtree();
                    }
                    break;
            }

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"hierarchy-{i + 1}", monitorContext));
            }
        }

        hierarchy.ClearSearch();
        hierarchy.Reset();
        hierarchy.Dispose();

        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return Task.FromResult(new EnduranceScenarioResult(HierarchyExpandCollapseName, cycles, sw.Elapsed, verdict, samples, post));
    }

    public static Task<EnduranceScenarioResult> RunAnimationPlaybackStressAsync(
        int ticks = 600,
        int seed = 42,
        EnduranceOwnershipTracker? externalTracker = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ticks, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(AnimationPlaybackName);
        var tracker = externalTracker ?? new EnduranceOwnershipTracker();
        var animCache = new AnimationTargetPreviewCache<byte[]>(maxEntries: 32, maxEstimatedBytes: 1L * 1024 * 1024);
        var meshVm = new MeshPreviewViewModel(static a => a());
        var sceneVm = new Scene3DPreviewViewModel(static () => false);
        string sailPath = UnityFixtureCorpus.File("6000.5/animated-mesh/sail.bundle");

        var (clipName, durationSeconds, totalFrames) = LoadSailAnimationSummaryAndTrack(sailPath, tracker);
        var choices = new[] { new Scene3DAnimationChoice(clipName, 0) };
        sceneVm.SetAnimationChoices(choices, choices[0]);
        sceneVm.AnimationDuration = durationSeconds;
        sceneVm.IsAnimationPlaying = true;
        meshVm.SetAnimationState(
            isLoaded: true,
            clipName: clipName,
            avatarName: "SailAvatar",
            durationSeconds: durationSeconds,
            currentTimeSeconds: 0.0,
            isPlaying: true,
            isLooping: true,
            playbackSpeed: 1.0,
            totalFrames: totalFrames,
            sampleRate: 30.0);

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            TrackedCacheBytesProvider = () => animCache.GetStats().CurrentEstimatedBytes
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, ticks / 8);
        var rng = new Random(seed);

        for (int i = 0; i < ticks; i++)
        {
            meshVm.Play();
            double pos = meshVm.AdvanceTime(1.0 / 60.0);
            if (i % 15 == 0)
            {
                pos = meshVm.Seek(rng.NextDouble() * Math.Max(0.1, durationSeconds));
            }
            if (i % 25 == 0)
            {
                meshVm.SeekFrame(i % Math.Max(1, totalFrames), totalFrames);
            }
            if (i % 40 == 0)
            {
                meshVm.Pause();
                meshVm.Play();
            }

            sceneVm.SetAnimationPosition(pos);
            var key = new AnimationTargetCacheKey(clipName, $"cand-{i % 16}", false, default);
            _ = animCache.GetOrAdd(key, static k => Encoding.UTF8.GetBytes(k.ClipId + k.CandidateId), estimatedBytes: 64L);

            if ((i + 1) % sampleInterval == 0 || i == ticks - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"tick-{i + 1}", monitorContext));
            }
        }

        meshVm.Pause();
        meshVm.Reset();
        sceneVm.IsAnimationPlaying = false;
        sceneVm.ClearScene();
        animCache.Clear();

        IReadOnlyList<string> survivors = externalTracker == null ? tracker.VerifyAllCollectedAfterGc() : Array.Empty<string>();
        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(ticks, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post, survivors);
        return Task.FromResult(new EnduranceScenarioResult(AnimationPlaybackName, ticks, sw.Elapsed, verdict, samples, post));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string ClipName, double DurationSeconds, int TotalFrames) LoadSailAnimationSummaryAndTrack(
        string bundlePath,
        EnduranceOwnershipTracker tracker)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(bundlePath);
        Assert.NotEmpty(manager.assetsFileList);

        GameObject? rootGo = null;
        var clips = new List<AnimationClip>();
        foreach (SerializedFile sf in manager.assetsFileList)
        {
            foreach (Object obj in sf.Objects)
            {
                if (rootGo == null && obj is GameObject go)
                {
                    rootGo = go;
                }
                else if (obj is AnimationClip clip)
                {
                    clips.Add(clip);
                }
            }
        }

        Assert.NotNull(rootGo);
        using var converter = new ModelConverter(rootGo!, ImageFormat.Png, clips.ToArray());
        tracker.Track("SailModelConverter", converter);
        string name = converter.AnimationList.Count > 0 ? converter.AnimationList[0].Name : "SailIdle";
        double duration = clips.Count > 0 && clips[0].m_MuscleClip is { } muscleClip
            ? Math.Max(0.5, muscleClip.m_StopTime - muscleClip.m_StartTime)
            : 1.0;
        int frames = Math.Max(15, (int)Math.Round(duration * 30.0));
        return (name, duration, frames);
    }

    public static Task<EnduranceScenarioResult> RunModelSwitchingStressAsync(
        int cycles = 60,
        int seed = 42,
        EnduranceOwnershipTracker? externalTracker = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(ModelSwitchingName);
        var tracker = externalTracker ?? new EnduranceOwnershipTracker();
        var rng = new Random(seed);
        string[] bundles =
        {
            UnityFixtureCorpus.File("6000.5/animated-mesh/sail.bundle"),
            UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture"),
            UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture")
        };

        var meshVm = new MeshPreviewViewModel(static a => a());
        var sceneVm = new Scene3DPreviewViewModel(static () => false);
        var monitorContext = new EnduranceMonitorContext { IsolatedTempRoot = workspace.IsolatedTempRoot };
        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);

        for (int i = 0; i < cycles; i++)
        {
            string bundlePath = bundles[rng.Next(bundles.Length)];
            SwitchModelOnceAndTrack(bundlePath, meshVm, sceneVm, tracker, i);

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"model-{i + 1}", monitorContext));
            }
        }

        meshVm.Reset();
        sceneVm.ClearScene();

        IReadOnlyList<string> survivors = externalTracker == null ? tracker.VerifyAllCollectedAfterGc() : Array.Empty<string>();
        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post, survivors);
        return Task.FromResult(new EnduranceScenarioResult(ModelSwitchingName, cycles, sw.Elapsed, verdict, samples, post));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SwitchModelOnceAndTrack(
        string bundlePath,
        MeshPreviewViewModel meshVm,
        Scene3DPreviewViewModel sceneVm,
        EnduranceOwnershipTracker tracker,
        int index)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(bundlePath);
        GameObject? rootGo = null;
        var clips = new List<AnimationClip>();
        foreach (SerializedFile sf in manager.assetsFileList)
        {
            foreach (Object obj in sf.Objects)
            {
                if (rootGo == null && obj is GameObject go)
                {
                    rootGo = go;
                }
                else if (obj is AnimationClip clip)
                {
                    clips.Add(clip);
                }
            }
        }

        if (rootGo != null)
        {
            using var converter = new ModelConverter(rootGo, ImageFormat.Png, clips.ToArray());
            tracker.Track($"ModelConverter#{index}", converter);
            meshVm.SetMaterialSlots(new[]
            {
                new MeshMaterialPreviewSlot
                {
                    SlotIndex = 0,
                    MaterialName = converter.MaterialList.Count > 0 ? converter.MaterialList[0].Name : "DefaultMat",
                    MaterialSourceFileName = Path.GetFileName(bundlePath),
                    MaterialPathId = index + 1
                }
            });
            sceneVm.LoadSnapshot(new Scene3DPreviewSnapshot
            {
                SceneTitle = Path.GetFileName(bundlePath),
                RendererItemCount = converter.MeshList.Count
            });
        }
        else
        {
            meshVm.ClearMaterialSlots();
        }
    }

    public static Task<EnduranceScenarioResult> RunMaterialSwitchingStressAsync(int cycles = 120, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(MaterialSwitchingName);
        string shaderDiskDir = Path.Combine(workspace.IsolatedTempRoot, "shader-cache");
        Directory.CreateDirectory(shaderDiskDir);

        using var manager = new AssetsManager();
        manager.LoadFiles(
            UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture"),
            UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"));

        var shaders = new List<Shader>();
        var materials = new List<Material>();
        foreach (SerializedFile sf in manager.assetsFileList)
        {
            foreach (Object obj in sf.Objects)
            {
                if (obj is Shader shader)
                {
                    shaders.Add(shader);
                }
                else if (obj is Material mat)
                {
                    materials.Add(mat);
                }
            }
        }

        Assert.NotEmpty(shaders);
        Assert.NotEmpty(materials);

        var shaderCache = new ShaderPreviewSceneCache(
            maxReaderEntries: 64,
            maxTextureEntries: 128,
            maxTextureBytes: 8L * 1024 * 1024,
            maxReaderBytes: 8L * 1024 * 1024);
        using var shareHub = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(
            CacheDirectory: shaderDiskDir,
            Enabled: true,
            CodeFingerprintOverride: "endurance-fp-v1"));
        var meshVm = new MeshPreviewViewModel(static a => a());

        using var gpuTelemetryHub = new GpuMemoryTelemetryHub();
        using var devicePool = new SharedPreviewDevicePool();
        devicePool.AttachTelemetryHub(gpuTelemetryHub);
        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            VramProvider = () => ReadGpuTelemetrySnapshot(gpuTelemetryHub),
            GraphicsProvider = () => (
                devicePool.ActiveLeaseCount,
                devicePool.PooledDeviceCount,
                devicePool.DeviceDiscardCount,
                shaderCache.TextureCount,
                shaderCache.TextureBytes),
            TrackedCacheBytesProvider = () => shaderCache.TextureBytes + shaderCache.ReaderBytes + shareHub.SpirVTranslations.ApproximateBytes
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);
        var rng = new Random(seed);
        byte[] compressiblePixels = CreateCompressibleRgbaPixels(64, 64);

        for (int i = 0; i < cycles; i++)
        {
            Shader shader = shaders[rng.Next(shaders.Count)];
            Material mat = materials[rng.Next(materials.Count)];
            _ = shaderCache.GetOrAddReader(shader);

            var texKey = new ShaderPreviewSceneCache.TextureCacheKey(
                mat.assetsFile.fileName,
                mat.m_PathID + (i % 8),
                LinearColorSpace: (i & 1) == 0);
            _ = shaderCache.GetOrAddTexture(texKey, () => new ShaderPreviewTexture(
                64, 64, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, (byte[])compressiblePixels.Clone(),
                Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f,
                Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: true));

            ShaderContentDigest digest = ShaderContentDigest.ComputeUtf8($"{shader.m_ParsedForm?.m_Name ?? shader.m_Name}-{i % 16}");
            var translationKey = new ShaderTranslationCacheKey(
                SourceDigest: digest,
                SourceFormat: 1,
                Stage: 0,
                EntryPoint: "main",
                SpecializationMode: ShaderTranslationSpecializationMode.Standard,
                Bindless: false,
                EnableDynamicDescriptorIndexing: false,
                EnableTypedBuffers: false,
                EffectiveCapabilityDigest: ShaderContentDigest.Zero,
                TranslatorVersion: "v1",
                ExternalToolFingerprint: "none",
                CodeFingerprint: shareHub.CodeFingerprint);
            var stamp = ShaderCacheInvalidationStamp.Create(
                "v1",
                ShaderCacheBackendKind.CpuFallback,
                ShaderContentDigest.Zero,
                ShaderContentDigest.Zero,
                ShaderContentDigest.Zero,
                "none",
                shareHub.CodeFingerprint);
            ImmutableArray<byte> spv = shareHub.GetOrTranslateSpirV(
                translationKey,
                stamp,
                ShaderPipelineStage.DxbcToSpirV,
                () => new byte[] { 0x03, 0x02, 0x23, 0x07, (byte)(i & 0xFF), 0, 0, 0 });
            Assert.False(spv.IsEmpty);

            meshVm.SetMaterialSlots(new[]
            {
                new MeshMaterialPreviewSlot
                {
                    SlotIndex = 0,
                    MaterialName = mat.m_Name,
                    MaterialSourceFileName = mat.assetsFile.fileName,
                    MaterialPathId = mat.m_PathID,
                    BaseColor = OpenTK.Mathematics.Vector4.One,
                    CurrentColor = OpenTK.Mathematics.Vector4.One
                }
            });

            if (i > 0 && i % 40 == 0)
            {
                _ = shareHub.TrimToFraction(0.5);
                meshVm.ClearMaterialSlots();
            }

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"material-{i + 1}", monitorContext));
            }
        }

        meshVm.ClearMaterialSlots();
        meshVm.Reset();
        shareHub.ClearMemoryCaches();
        shareHub.FlushDiskCache();
        shareHub.Dispose();
        shaderCache.Clear(clearSharedSegmentCache: true);
        Assert.Empty(Directory.EnumerateFiles(shaderDiskDir, "*.tmp", SearchOption.AllDirectories));
        Directory.Delete(shaderDiskDir, recursive: true);

        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return Task.FromResult(new EnduranceScenarioResult(MaterialSwitchingName, cycles, sw.Elapsed, verdict, samples, post));
    }

    public static Task<EnduranceScenarioResult> RunSceneSwitchingStressAsync(int cycles = 40, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(SceneSwitchingName);
        string sceneCopyA = Path.Combine(workspace.RootDir, "scene_a.bundle");
        string sceneCopyB = Path.Combine(workspace.RootDir, "scene_b.bundle");
        File.Copy(UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture"), sceneCopyA, overwrite: true);
        File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"), sceneCopyB, overwrite: true);
        string[] scenePaths = { sceneCopyA, sceneCopyB };

        using var manager = new AssetsManager();
        var resolver = new AssetDiskPathResolver(manager, static _ => null);
        var outcomes = new Scene3DShaderOutcomeTracker();
        using var bundleStore = new EphemeralBundleStore(
            manager,
            resolver,
            outcomes,
            maxOpenBundles: 2,
            maxOpenBundleBytes: 4L * 1024 * 1024,
            onActiveManagerChanged: static _ => { });
        var shaderCache = new ShaderPreviewSceneCache(
            maxReaderEntries: 32,
            maxTextureEntries: 64,
            maxTextureBytes: 4L * 1024 * 1024,
            maxReaderBytes: 4L * 1024 * 1024);
        var sceneVm = new Scene3DPreviewViewModel(static () => false);

        using var gpuTelemetryHub = new GpuMemoryTelemetryHub();
        using var devicePool = new SharedPreviewDevicePool();
        devicePool.AttachTelemetryHub(gpuTelemetryHub);
        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            VramProvider = () => ReadGpuTelemetrySnapshot(gpuTelemetryHub),
            GraphicsProvider = () => (
                devicePool.ActiveLeaseCount,
                devicePool.PooledDeviceCount,
                devicePool.DeviceDiscardCount,
                shaderCache.TextureCount,
                shaderCache.TextureBytes),
            TrackedCacheBytesProvider = () => bundleStore.OpenBundleEstimatedBytes + shaderCache.TextureBytes + shaderCache.ReaderBytes
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);
        var rng = new Random(seed);

        for (int i = 0; i < cycles; i++)
        {
            string scenePath = scenePaths[rng.Next(scenePaths.Length)];
            EphemeralBundleStore.CachedBundleEntry? loaded = bundleStore.EnsureDiskFileLoaded(scenePath, CancellationToken.None);
            Assert.NotNull(loaded);
            bundleStore.SetProtectedBundlePaths(new[] { scenePath });

            sceneVm.LoadSnapshot(new Scene3DPreviewSnapshot
            {
                SceneTitle = $"Scene_{i}_{Path.GetFileName(scenePath)}",
                RendererItemCount = loaded!.SerializedFiles.Count
            }, workspace.RootDir);
            sceneVm.ResetShaderViewForNewScene();
            bundleStore.SetProtectedBundlePaths(Array.Empty<string>());
            bundleStore.TrimToCapacity();
            bundleStore.ReleaseIdleStandaloneFileHeaders();
            sceneVm.ClearScene();

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"scene-{i + 1}", monitorContext));
            }
        }

        bundleStore.Dispose();
        Assert.Equal(0, bundleStore.OpenBundleCount);
        shaderCache.Clear(clearSharedSegmentCache: true);
        manager.Dispose(resetSharedState: false);

        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return Task.FromResult(new EnduranceScenarioResult(SceneSwitchingName, cycles, sw.Elapsed, verdict, samples, post));
    }

    public static async Task<EnduranceScenarioResult> RunAudioPlaybackStressAsync(int cycles = 80, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(AudioPlaybackName);
        string audioTempDir = Path.Combine(workspace.IsolatedTempRoot, "audio-temp");
        Directory.CreateDirectory(audioTempDir);

        string monoWavPath = UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav");
        string stereoWavPath = UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_stereo.wav");
        string decodedClipPath = Path.Combine(workspace.RootDir, "decoded_clip.wav");
        byte[] monoBytes = File.ReadAllBytes(monoWavPath);
        byte[] stereoBytes = File.ReadAllBytes(stereoWavPath);
        byte[] decodedClipBytes = ExtractFirstAudioClipWav(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"));
        File.WriteAllBytes(decodedClipPath, decodedClipBytes);

        var sources = new (string Id, string Path, byte[] Bytes, string Ext)[]
        {
            ("mono", monoWavPath, monoBytes, ".wav"),
            ("stereo", stereoWavPath, stereoBytes, ".wav"),
            ("clip", decodedClipPath, decodedClipBytes, ".wav")
        };

        int createdSinks = 0;
        int disposedSinks = 0;
        using var pcmPlayer = new BufferedPcmAudioPlayer(
            "SilentHeadlessSink",
            fmt =>
            {
                Interlocked.Increment(ref createdSinks);
                return new SilentPcmStreamSink(fmt, () => Interlocked.Increment(ref disposedSinks));
            });

        var factory = new DelegateAudioPreviewBackendFactory(
            "SilentHeadlessBackend",
            "Silent backend failed",
            static _ => true,
            static () => new SilentAudioPreviewBackend());
        using var audioService = new AudioPlaybackService(
            new[] { factory },
            dispatchToUi: static a => a(),
            tempDirectory: audioTempDir);

        var monitorContext = new EnduranceMonitorContext { IsolatedTempRoot = workspace.IsolatedTempRoot };
        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);
        var rng = new Random(seed);
        var pcmData = new PcmWaveData(new PcmWaveFormat(8000, 1, 16), new byte[3200]);

        for (int i = 0; i < cycles; i++)
        {
            var src = sources[rng.Next(sources.Length)];
            AudioPreviewResult loadRes = await audioService.LoadAsync(
                $"{src.Id}-{i}",
                _ => new AudioPreviewSource(src.Bytes, src.Ext, 250, src.Id)
                {
                    ExistingFilePath = src.Path,
                    OwnsExistingFilePath = false
                });
            Assert.Equal(AudioPreviewResultStatus.Ready, loadRes.Status);
            AudioPreviewResult playRes = await audioService.PlayFromStartAsync();
            Assert.Equal(AudioPreviewResultStatus.Started, playRes.Status);
            audioService.Seek(50);
            audioService.Pause();
            audioService.Resume();
            audioService.Stop();
            audioService.Reset();

            Assert.True(pcmPlayer.Load(pcmData));
            pcmPlayer.Play(0);
            pcmPlayer.Seek(100);
            pcmPlayer.Pause();
            pcmPlayer.Resume();
            pcmPlayer.Stop();

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"audio-{i + 1}", monitorContext));
            }
        }

        audioService.Reset();
        audioService.Dispose();
        pcmPlayer.Dispose();
        Assert.Equal(Volatile.Read(ref createdSinks), Volatile.Read(ref disposedSinks));
        Assert.Empty(Directory.EnumerateFiles(audioTempDir, "*.tmp", SearchOption.AllDirectories));
        Directory.Delete(audioTempDir, recursive: true);

        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return new EnduranceScenarioResult(AudioPlaybackName, cycles, sw.Elapsed, verdict, samples, post);
    }

    private static byte[] ExtractFirstAudioClipWav(string bundlePath)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(bundlePath);
        foreach (SerializedFile sf in manager.assetsFileList)
        {
            foreach (Object obj in sf.Objects)
            {
                if (obj is AudioClip clip)
                {
                    byte[]? raw = clip.m_AudioData?.GetData();
                    if (raw != null && raw.Length > 0 && UnityAudioDecoder.TryDecode(raw, 0, out byte[] decoded, out _))
                    {
                        return decoded;
                    }
                }
            }
        }

        return File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav"));
    }

    public static async Task<EnduranceScenarioResult> RunVideoPlaybackStressAsync(int cycles = 60, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(VideoPlaybackName);
        string videoTempDir = Path.Combine(workspace.IsolatedTempRoot, "video-temp");
        Directory.CreateDirectory(videoTempDir);

        byte[] webmBytes = File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/fixture_video.webm"));
        using (var videoManager = new AssetsManager())
        {
            videoManager.LoadFiles(UnityFixtureCorpus.File("2022.3/StandaloneWindows64/video"));
            Assert.NotEmpty(videoManager.assetsFileList);
        }

        using var bufferPool = new VideoFrameBufferPool(maxCachedBytes: 8L * 1024 * 1024);
        using var teardownQueue = new VideoPlayerTeardownQueue();
        using var coordinator = new VideoPreviewSessionCoordinator(videoTempDir, maxCachedTempFiles: 2, teardownQueue: teardownQueue);

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            BufferBytesProvider = () => bufferPool.CachedBytes
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);
        int teardownsCompleted = 0;

        for (int i = 0; i < cycles; i++)
        {
            VideoCodecContainerInfo info = VideoPreviewService.InspectBytesAndExtension(webmBytes, ".webm", webmBytes.Length);
            Assert.NotNull(info);

            long sessionId = coordinator.BeginSession($"vid-{i % 8}");
            Assert.True(sessionId > 0);
            coordinator.CancelInFlightPreparation();

            using (PooledVideoFrame frame = bufferPool.Rent(64, 64, 256, i * 0.033))
            {
                frame.WritableSpan[0] = (byte)(i & 0xFF);
            }

            await teardownQueue.EnqueueTeardownAsync(() => Interlocked.Increment(ref teardownsCompleted));
            if (i % 10 == 0)
            {
                coordinator.ResetAndClearCache();
            }

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"video-{i + 1}", monitorContext));
            }
        }

        Assert.Equal(cycles, Volatile.Read(ref teardownsCompleted));
        Assert.Equal(0, bufferPool.ActiveCount);
        Assert.Equal(0, coordinator.CachedTempFileCount);

        coordinator.ResetAndClearCache();
        coordinator.Dispose();
        await teardownQueue.DrainAndDisposeAsync();
        bufferPool.Clear();
        bufferPool.Dispose();
        Assert.Empty(Directory.EnumerateFiles(videoTempDir, "*.tmp", SearchOption.AllDirectories));
        Directory.Delete(videoTempDir, recursive: true);

        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return new EnduranceScenarioResult(VideoPlaybackName, cycles, sw.Elapsed, verdict, samples, post);
    }

    public static async Task<EnduranceScenarioResult> RunCancellationStressAsync(
        int cycles = 100,
        int seed = 42,
        EnduranceOwnershipTracker? externalTracker = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(CancellationName);
        string scanSourceDir = Path.Combine(workspace.RootDir, "scan-src");
        CopyDirectoryFiles(Path.GetDirectoryName(UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets"))!, scanSourceDir);
        var tracker = externalTracker ?? new EnduranceOwnershipTracker();

        using var taskCenter = new TaskCenterService(maxConcurrency: 2);
        var taskCenterAdapter = new TaskCenterServiceAdapter(taskCenter, ownsInner: false);
        using var workloadCoordinator = new GlobalWorkloadCoordinator(effectiveCpuCores: 2);
        using var exportManager = new AssetsManager();
        string exportBundlePath = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
        exportManager.LoadFiles(exportBundlePath);
        var preset = ExportPreset.CreateDefault();
        preset.Filter.IncludeTypes.Add(ClassIDType.TextAsset);
        preset.Filter.IncludeTypes.Add(ClassIDType.Mesh);
        preset.Filter.IncludeTypes.Add(ClassIDType.Texture2D);
        var exportEngine = new BatchExportEngine(exportManager, preset);

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            PendingTasksProvider = () => workloadCoordinator.GetTelemetrySnapshot().TotalQueuedOperations
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);

        for (int i = 0; i < cycles; i++)
        {
            switch (i % 5)
            {
                case 0:
                    CancelOperationScopeOnce(taskCenterAdapter, tracker, i);
                    break;
                case 1:
                    using (var cts = new CancellationTokenSource())
                    {
                        cts.Cancel();
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                            taskCenter.RunOperationAsync<int>(
                                new OperationDescriptor
                                {
                                    Category = TaskCenterCategory.General,
                                    Title = $"CancelTask-{i}",
                                    OperationKind = "endurance-cancel",
                                    ExternalCancellationToken = cts.Token
                                },
                                async (_, token) =>
                                {
                                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                                    return 1;
                                }));
                    }
                    break;
                case 2:
                    using (var cts = new CancellationTokenSource())
                    {
                        cts.Cancel();
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                            workloadCoordinator.RunAsync(
                                new WorkloadDescriptor(WorkloadKind.Background, WorkloadPriority.Normal, Source: "EnduranceCancel"),
                                async token => await Task.Delay(TimeSpan.FromSeconds(10), token),
                                cts.Token));
                    }
                    break;
                case 3:
                    using (var cts = new CancellationTokenSource())
                    {
                        cts.Cancel();
                        Assert.ThrowsAny<OperationCanceledException>(() => ProjectScanner.ScanFolder(scanSourceDir, cts.Token));
                    }
                    break;
                case 4:
                    string cancelOutDir = Path.Combine(workspace.IsolatedTempRoot, $"cancel-export-{i}");
                    using (var cts = new CancellationTokenSource())
                    {
                        cts.Cancel();
                        BatchExportResult res = exportEngine.Execute(new BatchExportRequest
                        {
                            InputPath = exportBundlePath,
                            OutputDirectory = cancelOutDir,
                            CancellationToken = cts.Token
                        });
                        Assert.True(res.WasCancelled);
                    }
                    if (Directory.Exists(cancelOutDir))
                    {
                        Assert.Empty(Directory.EnumerateFiles(cancelOutDir, "*.tmp", SearchOption.AllDirectories));
                        Directory.Delete(cancelOutDir, recursive: true);
                    }
                    break;
            }

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"cancel-{i + 1}", monitorContext));
            }
        }

        _ = taskCenter.CancelAllActive();
        Assert.Equal(0, workloadCoordinator.GetTelemetrySnapshot().TotalQueuedOperations);
        Assert.Equal(0, workloadCoordinator.GetTelemetrySnapshot().GlobalActiveWorkers);
        IReadOnlyList<string> survivors = externalTracker == null ? tracker.VerifyAllCollectedAfterGc() : Array.Empty<string>();
        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post, survivors);
        return new EnduranceScenarioResult(CancellationName, cycles, sw.Elapsed, verdict, samples, post);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CancelOperationScopeOnce(
        TaskCenterServiceAdapter adapter,
        EnduranceOwnershipTracker tracker,
        int index)
    {
        using var cts = new CancellationTokenSource();
        using var opScope = new OperationScope(
            adapter,
            SystemFileSystemService.Instance,
            TaskCenterCategory.General,
            $"Op-{index}",
            index + 1,
            externalCancellationToken: cts.Token);
        cts.Cancel();
        tracker.Track($"OperationScope#{index}", opScope);
    }

    public static Task<EnduranceScenarioResult> RunConsecutiveExportsStressAsync(int cycles = 25, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(ConsecutiveExportsName);
        string playerDir = Path.Combine(workspace.RootDir, "player-src");
        CopyDirectoryFiles(Path.GetDirectoryName(UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets"))!, playerDir);
        string bundlePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

        using var playerManager = new AssetsManager();
        playerManager.LoadFolder(playerDir);
        using var bundleManager = new AssetsManager();
        bundleManager.LoadFiles(bundlePath);

        ExportObjectReference? firstTextRef = FindFirstObjectRef(bundleManager, ClassIDType.TextAsset)
            ?? FindFirstObjectRef(playerManager, ClassIDType.TextAsset);
        Assert.NotNull(firstTextRef);

        var preset = ExportPreset.CreateDefault();
        preset.Filter.IncludeTypes.Add(ClassIDType.TextAsset);
        preset.Filter.IncludeTypes.Add(ClassIDType.Texture2D);
        var exportEngine = new BatchExportEngine(bundleManager, preset);
        using var sharedExportCache = new SharedExportAssetCache(maxBytes: 4L * 1024 * 1024);

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            TrackedCacheBytesProvider = () => sharedExportCache.CurrentEstimatedBytes
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);

        for (int i = 0; i < cycles; i++)
        {
            string outDir = Path.Combine(workspace.IsolatedTempRoot, $"export_{seed}_{i}");
            if ((i & 1) == 0)
            {
                BatchExportResult batchRes = exportEngine.Execute(new BatchExportRequest
                {
                    InputPath = bundlePath,
                    OutputDirectory = outDir
                });
                Assert.False(batchRes.WasCancelled);
            }
            else
            {
                ExportReport objReport = ObjectExportService.ExportWithReport(
                    bundleManager,
                    firstTextRef!.Value,
                    "raw",
                    outDir,
                    new ObjectExportOptions());
                Assert.Equal(ExportOutcomeStatus.Completed, objReport.Status);
            }

            var cacheKey = new SharedAssetCacheKey(firstTextRef!.Value.File, firstTextRef.Value.PathID + (i % 8), "raw");
            _ = sharedExportCache.GetOrAdd(cacheKey, static () => new byte[2048], static v => v.LongLength);

            if (Directory.Exists(outDir))
            {
                Assert.Empty(Directory.EnumerateFiles(outDir, "*.tmp", SearchOption.AllDirectories));
                Directory.Delete(outDir, recursive: true);
            }

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"export-{i + 1}", monitorContext));
            }
        }

        sharedExportCache.Clear();
        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return Task.FromResult(new EnduranceScenarioResult(ConsecutiveExportsName, cycles, sw.Elapsed, verdict, samples, post));
    }

    private static ExportObjectReference? FindFirstObjectRef(AssetsManager manager, ClassIDType type)
    {
        foreach (SerializedFile sf in manager.assetsFileList)
        {
            foreach (Object obj in sf.Objects)
            {
                if (obj.type == type)
                {
                    return new ExportObjectReference(sf, obj.m_PathID);
                }
            }
        }

        return null;
    }

    public static Task<EnduranceScenarioResult> RunConsecutiveEditsStressAsync(int cycles = 40, int seed = 42)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(ConsecutiveEditsName);
        byte[] sourceBytes = File.ReadAllBytes(UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets"));
        string sourceSha = ComputeSha256Hex(sourceBytes);
        var batchQueue = new ModBatchQueueService();

        var monitorContext = new EnduranceMonitorContext { IsolatedTempRoot = workspace.IsolatedTempRoot };
        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);

        for (int i = 0; i < cycles; i++)
        {
            string txRoot = Path.Combine(workspace.IsolatedTempRoot, $"tx_{seed}_{i}");
            string journalDir = Path.Combine(txRoot, "journals");
            string backupDir = Path.Combine(txRoot, "backups");
            string targetPath = Path.Combine(txRoot, "sharedassets0.assets");
            string stagedPath = targetPath + ".staged.tmp";
            string backupPath = Path.Combine(backupDir, "orig.bak");
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(backupDir);
            File.WriteAllBytes(targetPath, sourceBytes);
            File.WriteAllBytes(backupPath, sourceBytes);

            byte[] mutatedBytes = (byte[])sourceBytes.Clone();
            mutatedBytes[^1] ^= (byte)(i + 1);
            File.WriteAllBytes(stagedPath, mutatedBytes);

            WriteJournalRecord record = TransactionalWriteJournal.BeginPreparing(
                journalDir,
                backupDir,
                new[]
                {
                    new WriteJournalFileRecord
                    {
                        Index = 0,
                        TargetPath = targetPath,
                        StagedTempPath = stagedPath,
                        BackupPath = backupPath,
                        ExistedBefore = true,
                        SourcePreSha256 = sourceSha,
                        SourcePreLength = sourceBytes.LongLength,
                        ExpectedNewSha256 = ComputeSha256Hex(mutatedBytes),
                        ExpectedNewLength = mutatedBytes.LongLength
                    }
                },
                rootDirectory: txRoot,
                transactionId: $"tx-endur-{i:D4}");

            record = TransactionalWriteJournal.Transition(record, WriteJournalState.Staged);
            record = TransactionalWriteJournal.Transition(record, WriteJournalState.Applying);
            File.Copy(stagedPath, targetPath, overwrite: true);
            File.Delete(stagedPath);
            record = TransactionalWriteJournal.Transition(record, WriteJournalState.Verifying);

            if ((i & 1) == 0)
            {
                record = TransactionalWriteJournal.Transition(record, WriteJournalState.Committed);
                Assert.Equal(WriteJournalState.Committed, record.State);
                Assert.Equal(ComputeSha256Hex(mutatedBytes), ComputeSha256Hex(File.ReadAllBytes(targetPath)));
            }
            else
            {
                WriteJournalRecoveryEntry rollback = TransactionalWriteJournal.RollbackJournalRecord(record, journalDir);
                Assert.Equal(WriteJournalState.RolledBack, rollback.FinalState);
                Assert.Equal(sourceSha, ComputeSha256Hex(File.ReadAllBytes(targetPath)));
            }

            ModBatchQueuedItem queued = batchQueue.Enqueue(ModBatchQueuedItem.Create(
                sourceFilePath: targetPath,
                serializedEntryName: "sharedassets0.assets",
                assetType: "TextAsset",
                assetName: $"Asset_{i}",
                pathId: i + 1,
                summary: "Endurance edit",
                operation: new BatchTextAssetEdit("sharedassets0.assets", i + 1, Encoding.UTF8.GetBytes($"v{i}"))));
            Assert.True(batchQueue.Remove(queued.Id));
            Assert.Equal(0, batchQueue.Count);

            EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(txRoot);

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"edit-{i + 1}", monitorContext));
            }
        }

        batchQueue.Clear();
        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post);
        return Task.FromResult(new EnduranceScenarioResult(ConsecutiveEditsName, cycles, sw.Elapsed, verdict, samples, post));
    }

    public static Task<EnduranceScenarioResult> RunIndexRebuildAndReopenStressAsync(
        int cycles = 25,
        int seed = 42,
        EnduranceOwnershipTracker? externalTracker = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        var sw = Stopwatch.StartNew();
        using var workspace = new TempScenarioWorkspace(IndexRebuildReopenName);
        string projectDir = Path.Combine(workspace.RootDir, "index-proj");
        CopyDirectoryFiles(Path.GetDirectoryName(UnityFixtureCorpus.File("2022.3/player-mono/sharedassets0.assets"))!, projectDir);
        ProjectScanResult scan = ProjectScanner.ScanFolder(projectDir);
        List<AssetHandle> handles;
        using (var manager = new AssetsManager())
        {
            manager.LoadFolder(projectDir);
            handles = BuildHandlesFromLoadedFiles(manager, projectDir);
        }
        Assert.True(handles.Count >= 2);

        var tracker = externalTracker ?? new EnduranceOwnershipTracker();
        long openedConnections = 0;
        int residualWalShm = 0;

        var monitorContext = new EnduranceMonitorContext
        {
            IsolatedTempRoot = workspace.IsolatedTempRoot,
            SqliteProvider = () => (Interlocked.Read(ref openedConnections), Volatile.Read(ref residualWalShm), 0)
        };

        var samples = new List<EnduranceResourceSample>
        {
            EnduranceResourceMonitor.CaptureSample(0, "baseline", monitorContext, forceFullGc: true)
        };
        int sampleInterval = Math.Max(1, cycles / 8);

        for (int i = 0; i < cycles; i++)
        {
            var (opened, wal) = RunSingleIndexRebuildCycle(projectDir, scan, handles, workspace.IsolatedTempRoot, i, seed, tracker);
            Interlocked.Add(ref openedConnections, opened);
            Volatile.Write(ref residualWalShm, wal);

            if ((i + 1) % sampleInterval == 0 || i == cycles - 1)
            {
                samples.Add(EnduranceResourceMonitor.CaptureSample(i + 1, $"index-{i + 1}", monitorContext));
            }
        }

        IReadOnlyList<string> survivors = externalTracker == null ? tracker.VerifyAllCollectedAfterGc() : Array.Empty<string>();
        EnduranceResourceSample post = EnduranceResourceMonitor.CaptureSample(cycles, "post-cleanup", monitorContext, forceFullGc: true);
        EnduranceStabilityVerdict verdict = EnduranceLeakClassifier.Analyze(samples, post, survivors);
        return Task.FromResult(new EnduranceScenarioResult(IndexRebuildReopenName, cycles, sw.Elapsed, verdict, samples, post));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long OpenedConnections, int ResidualWalShm) RunSingleIndexRebuildCycle(
        string projectDir,
        ProjectScanResult scan,
        List<AssetHandle> handles,
        string isolatedTempRoot,
        int cycleIndex,
        int seed,
        EnduranceOwnershipTracker tracker)
    {
        string cacheDir = Path.Combine(isolatedTempRoot, $"idx_{seed}_{cycleIndex}");
        Directory.CreateDirectory(cacheDir);
        string dbPath;
        long opened;

        var cache = new SQLiteProjectIndexCache(cacheDir);
        try
        {
            dbPath = cache.GetDbPath(projectDir);
            string sig = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(projectDir, sig, scan, "2022.3.0f1", handles, markIndexingCompleted: true));
            List<AssetHandle>? loaded = cache.LoadIndexCache(projectDir, sig);
            Assert.NotNull(loaded);
            Assert.Equal(handles.Count, loaded!.Count);

            var relations = new SemanticAssetRelations();
            relations.SourceFiles.Add(new SemanticSourceFileEntry("sharedassets0.assets", handles[0].OriginalPath, "2022.3.0f1", handles.Count));
            relations.AssetEdges.Add(new SemanticAssetEdgeRelation(
                sourceAssetId: handles[0].UniqueID,
                edgeKind: "asset_ref",
                slotName: "m_Ref",
                slotIndex: 0,
                targetAssetId: handles[1].UniqueID,
                sourceFileId: 0,
                sourcePathId: handles[0].PathID,
                targetFileId: 0,
                targetPathId: handles[1].PathID,
                isResolved: true));
            Assert.True(cache.SaveSemanticRelations(projectDir, sig, relations, replaceExisting: true));
            Assert.True(CompactSemanticGraphSidecar.TryLoadOrBuild(cache, projectDir, sig, out CompactSemanticGraphSidecar? graphSidecar));
            Assert.NotNull(graphSidecar);

            _ = cache.InvalidateSourceFiles(projectDir, sig, Array.Empty<string>(), updatedScanResult: scan);
            cache.ClearSemanticRelations(projectDir, sig);

            string idxPath = MmapProjectIndexSidecar.GetSidecarPath(dbPath);
            if (File.Exists(idxPath))
            {
                var targetIndex = new ProjectIndex();
                _ = MmapProjectIndexSidecar.TryLoadIntoArena(idxPath, sig, SQLiteProjectIndexCache.SemanticSchemaVersion, targetIndex, out _);
                targetIndex.Arena.Clear();
                targetIndex.Arena.TrimExcess();
            }

            opened = cache.PhysicalReadConnectionsOpened;
            tracker.Track($"SQLiteProjectIndexCache#{cycleIndex}", cache);
        }
        finally
        {
            cache.Dispose();
        }

        SQLiteProjectIndexCache.ClearConnectionPoolsForDb(dbPath);
        int residual = EnduranceResourceMonitor.CountSqliteWalShmFiles(cacheDir);
        Assert.Equal(0, residual);
        EnduranceDirectoryUnlockVerifier.AssertImmediatelyMovableAndDeletable(cacheDir);
        return (opened, residual);
    }

    private static ApplicationCompositionRoot CreateIsolatedCompositionRoot(string rootDir, IUiDispatcher? uiDispatcher = null)
        => new(new ApplicationCompositionOptions
        {
            UiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance,
            ProjectManagerStore = new ProjectManagerStore(Path.Combine(rootDir, "projects.json")),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(rootDir, "workspace-productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(rootDir, "session-recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(rootDir, "mod-history.json")),
            ProjectAnalysis = new ProjectAnalysisService(Path.Combine(rootDir, "project-analysis"))
        });

    private static void CopyDirectoryFiles(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }
    }

    private static List<AssetHandle> BuildHandlesFromLoadedFiles(AssetsManager manager, string projectDir)
    {
        var handles = new List<AssetHandle>();
        foreach (SerializedFile sf in manager.assetsFileList)
        {
            string diskPath = Path.Combine(projectDir, sf.fileName);
            foreach (Object obj in sf.Objects)
            {
                handles.Add(new AssetHandle
                {
                    UniqueID = $"{sf.fileName}#{obj.m_PathID}",
                    Name = $"{obj.type}_{obj.m_PathID}",
                    PathID = obj.m_PathID,
                    Type = obj.type,
                    SerializedFileName = sf.fileName,
                    OriginalPath = File.Exists(diskPath) ? diskPath : sf.originalPath,
                    ByteSize = obj.byteSize
                });
            }
        }

        return handles;
    }

    private static List<AssetItem> BuildSyntheticAssetItems(int count)
    {
        var types = new[]
        {
            ClassIDType.Texture2D,
            ClassIDType.Mesh,
            ClassIDType.Material,
            ClassIDType.Shader,
            ClassIDType.AudioClip,
            ClassIDType.TextAsset,
            ClassIDType.AnimationClip,
            ClassIDType.MonoBehaviour
        };
        var items = new List<AssetItem>(count);
        for (int i = 0; i < count; i++)
        {
            ClassIDType type = types[i % types.Length];
            var handle = new AssetHandle
            {
                Name = $"Item_{type}_{i}",
                PathID = 100 + i,
                Type = type,
                SerializedFileName = "sharedassets0.assets"
            };
            items.Add(new AssetItem(handle) { TypeString = type.ToString() });
        }

        return items;
    }

    private static List<GameObjectNode> BuildHierarchyRoots(int rootCount, int childrenPerRoot, int leavesPerChild)
    {
        var roots = new List<GameObjectNode>(rootCount);
        long pathId = 1;
        for (int r = 0; r < rootCount; r++)
        {
            var root = new GameObjectNode { Name = $"Root_{r}", CachedGameObjectPathId = pathId++, CachedSerializedFileName = "scene0" };
            for (int c = 0; c < childrenPerRoot; c++)
            {
                var child = new GameObjectNode { Name = $"Child_{r}_{c}", CachedGameObjectPathId = pathId++, CachedSerializedFileName = "scene0" };
                for (int l = 0; l < leavesPerChild; l++)
                {
                    child.AddChild(new GameObjectNode { Name = $"Leaf_{r}_{c}_{l}", CachedGameObjectPathId = pathId++, CachedSerializedFileName = "scene0" });
                }

                root.AddChild(child);
            }

            roots.Add(root);
        }

        return roots;
    }

    private static List<GameObjectNode> FlattenHierarchy(IReadOnlyList<GameObjectNode> roots)
    {
        var list = new List<GameObjectNode>();
        var stack = new Stack<GameObjectNode>(roots);
        while (stack.Count > 0)
        {
            GameObjectNode node = stack.Pop();
            list.Add(node);
            for (int i = 0; i < node.Children.Count; i++)
            {
                stack.Push(node.Children[i]);
            }
        }

        return list;
    }

    private static List<ContainerTreeNode> BuildContainerRoots(int folderCount, int leavesPerFolder)
    {
        var roots = new List<ContainerTreeNode>(folderCount);
        for (int f = 0; f < folderCount; f++)
        {
            var folder = new ContainerTreeNode($"Folder_{f}", $"assets/folder_{f}", isFolder: true);
            for (int l = 0; l < leavesPerFolder; l++)
            {
                folder.Children.Add(new ContainerTreeNode($"leaf_{l}.asset", $"assets/folder_{f}/leaf_{l}.asset", isFolder: false));
            }

            roots.Add(folder);
        }

        return roots;
    }

    private static byte[] CreateCompressibleRgbaPixels(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int px = i >> 2;
            pixels[i] = (byte)((px >> 2) & 0xFF);
            pixels[i + 1] = (byte)((px >> 4) & 0xFF);
            pixels[i + 2] = (byte)((px & 0x0F) * 16);
            pixels[i + 3] = 255;
        }

        return pixels;
    }

    internal static (bool Available, long UsedBytes, long ResidentCount) ReadGpuTelemetrySnapshot(GpuMemoryTelemetryHub hub)
    {
        GpuAggregatedMemoryReport report = hub.CaptureAggregatedReport();
        bool available = report.EffectiveUsageBytes.HasValue || report.EffectiveBudgetBytes.HasValue;
        long usedBytes = Math.Max(0L, report.EffectiveUsageBytes ?? 0L);
        long residentCount = report.Devices.Count;
        return (available, usedBytes, residentCount);
    }

    private static string ComputeSha256Hex(byte[] bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed class TempScenarioWorkspace : IDisposable
    {
        public TempScenarioWorkspace(string prefix)
        {
            RootDir = Path.Combine(Path.GetTempPath(), $"as_endur_{prefix}_{Guid.NewGuid():N}");
            IsolatedTempRoot = Path.Combine(RootDir, "ephemeral");
            Directory.CreateDirectory(RootDir);
            Directory.CreateDirectory(IsolatedTempRoot);
        }

        public string RootDir { get; }
        public string IsolatedTempRoot { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootDir))
                {
                    Directory.Delete(RootDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class SilentPcmStreamSink : IPcmStreamSink
    {
        private readonly Action _onDisposed;
        private int _disposed;

        public SilentPcmStreamSink(PcmWaveFormat format, Action onDisposed)
        {
            Format = format;
            _onDisposed = onDisposed;
        }

        public string SinkName => "SilentHeadlessSink";
        public PcmWaveFormat Format { get; }
        public bool SupportsNativeVolume => true;
        public bool SupportsNativePause => true;
        public void SetVolume(float volume) { }
        public bool Write(ReadOnlySpan<byte> pcmBytes) => Volatile.Read(ref _disposed) == 0;
        public void Pause() { }
        public void Resume() { }
        public void Flush() { }
        public void Drain() { }
        public long GetLatencyMs() => 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _onDisposed();
            }
        }
    }

    private sealed class SilentAudioPreviewBackend : IAudioPreviewBackend
    {
        public string BackendName => "SilentHeadlessBackend";
        public string PlaybackFailureMessage => "Silent failure";
        public bool CanSeek => true;
        public bool IsPlaying { get; private set; }
        public bool IsEnded => false;
        public double PositionSeconds { get; private set; }
        public double DurationSeconds => 1.0;
        public event EventHandler? EndReached { add { } remove { } }

        public Task<bool> LoadAsync(AudioPreviewMedia media, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PlayFromStartAsync(CancellationToken cancellationToken) { IsPlaying = true; PositionSeconds = 0.0; return Task.FromResult(true); }
        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Stop() { IsPlaying = false; PositionSeconds = 0.0; }
        public void Restart() { IsPlaying = true; PositionSeconds = 0.0; }
        public void Seek(double seconds) => PositionSeconds = seconds;
        public void SetVolume(int volume) { }
        public void Dispose() { }
    }

    private sealed class HeadlessWorkspaceTabHost : IWorkspaceTabHost
    {
        private readonly ProjectSessionScope _session;
        private readonly WorkspaceScope _workspace;
        private int _leftTab = 1;
        private int _rightTab;
        private string _searchBoxText = string.Empty;
        private AssetItem? _selectedAsset;
        private GameObjectNode? _selectedSceneNode;
        private readonly ContainerTreeNode? _selectedContainerNode = null;

        public HeadlessWorkspaceTabHost(MainWindowViewModel viewModel, ProjectSessionScope session, WorkspaceScope workspace)
        {
            ViewModel = viewModel;
            _session = session;
            _workspace = workspace;
        }

        public bool IsClosingOrClosed => false;
        public bool IsReturningToProjectManager => false;
        public bool IsNavigatingHistory { get; set; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager => _session.AssetsManager;
        public SQLiteProjectIndexCache SqliteCache => _session.SqliteIndexCache;
        public ProjectScanResult? CurrentScanResult => null;
        public long LazyIndexingSessionId => 1;
        public IReadOnlyList<AssetItem> EagerExportableAssets => ViewModel.AssetList.EagerExportableAssets;
        public IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes => Array.Empty<GameObjectNode>();
        public bool HasExplicitAssetContextItem => false;

        public string GetCurrentProductivityProjectKey() => _session.ProjectKey;
        public string? GetCurrentCacheFolderPath() => _session.ProjectRootPath;
        public int? GetSelectedLeftTabIndex() => _leftTab;
        public int? GetSelectedRightTabIndex() => _rightTab;
        public void SetSelectedLeftTabIndex(int index) => _leftTab = index;
        public void SetSelectedRightTabIndex(int index) => _rightTab = index;
        public string GetCurrentSearchBoxText() => _searchBoxText;
        public void SetSearchBoxText(string text, bool cancelDebounce) => _searchBoxText = text;
        public AssetItem? GetSelectedAssetItem() => _selectedAsset;
        public AssetItem? GetNewTabTargetAssetItem() => _selectedAsset;
        public GameObjectNode? GetSelectedSceneTreeNode() => _selectedSceneNode;
        public ContainerTreeNode? GetSelectedContainerTreeNode() => _selectedContainerNode;
        public AssetItem? ResolveAssetItemForContainerNode(ContainerTreeNode node) => null;
        public void SelectAssetItemInList(AssetItem? item, bool scrollIntoView) => _selectedAsset = item;
        public void SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView) => _selectedSceneNode = node;
        public void ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes) => ViewModel.AssetList.SetSelectedClassTypes(selectedTypes);
        public WorkspaceTabScrollOffsets CaptureScrollOffsets() => new(0, 0, 0);
        public void RestoreScrollOffsets(WorkspaceTabScrollOffsets offsets) { }
        public WorkspaceTabDockedEditorMetadata CaptureDockedEditorMetadata() => default;
        public void ResetFormCore() { }
        public void CancelPendingPreview() { }
        public void CancelPendingScene3DPreview() { }
        public void SuspendPreviewForHiddenTab() { }
        public void ResumeGlPreviewAfterHiddenTab() { }
        public void ClearScene3DAndLive2DPreviewState() { }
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
        public ExecutionContextToken CaptureCurrentExecutionToken()
        {
            WorkspaceTabScope? activeTab = _workspace.ActiveTabScope;
            return _session.CreateExecutionToken(
                tabId: activeTab?.TabId ?? ViewModel.WorkspaceTabs.ActiveTabId,
                tabGeneration: activeTab?.TabGeneration ?? 0L);
        }
    }
}
