#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.ExternalMiddleware;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

public sealed class MvvmAndCompositionRootTests
{
    private static readonly Regex AvaloniaUsingRegex = new(
        @"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex ServiceLocatorRegex = new(
        @"\b(?:Application\.Current|AvaloniaLocator)\b",
        RegexOptions.CultureInvariant);

    private static readonly Regex StorageProviderRegex = new(
        @"\bStorageProvider\b",
        RegexOptions.CultureInvariant);

    [Fact]
    public async Task AllMajorViewModels_HeadlessInstantiationCommandsPropertyNotificationsAndDisposal_WorkWithoutAvalonia()
    {
        using var temp = new TempTestDir("mvvm-comp-all-vms-");

        // 1. MainWindowViewModel
        {
            var store = new WorkspaceProductivityStore(Path.Combine(temp.Root, "main-prod.json"));
            var recovery = new SessionRecoveryService(Path.Combine(temp.Root, "main-recovery.json"));
            using var vm = new MainWindowViewModel(
                dialogService: HeadlessDialogService.Instance,
                dispatchToUi: static a => a(),
                productivityStore: store,
                sessionRecoveryService: recovery);

            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            vm.StatusText = "Headless check";
            Assert.Contains(nameof(MainWindowViewModel.StatusText), changed);

            Assert.True(vm.OpenNewWorkspaceTabCommand.CanExecute());
            vm.OpenNewWorkspaceTabCommand.Execute();
            Assert.Equal(2, vm.WorkspaceTabs.TabCount);
            Assert.NotNull(vm.PreviewSession.TextureMipmap);
            Assert.NotNull(vm.PreviewSession.TextureArraySlice);
        }

        // 2. ProjectSessionViewModel
        {
            var vm = new ProjectSessionViewModel(static a => a());
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            vm.SetLoadedProject(temp.Root, displayName: "SyntheticGame", isLazyMode: true);
            Assert.True(vm.HasLoadedProject);
            Assert.Equal("SyntheticGame", vm.ProjectDisplayName);
            Assert.Contains(nameof(ProjectSessionViewModel.ProjectDisplayName), changed);

            vm.ResetSession();
            Assert.False(vm.HasLoadedProject);
        }

        // 3. PreviewSessionViewModel
        {
            using var vm = new PreviewSessionViewModel(static a => a());
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            vm.ShowTextPreview("Hello preview", PreviewSurfaceKind.Text, title: "Greeting");
            Assert.Equal(PreviewSurfaceKind.Text, vm.ActiveKind);
            Assert.Equal("Hello preview", vm.TextContent);
            Assert.Contains(nameof(PreviewSessionViewModel.TextContent), changed);
            Assert.NotNull(vm.TextureMipmap);
            Assert.NotNull(vm.TextureArraySlice);

            vm.Reset();
            Assert.Equal(PreviewSurfaceKind.None, vm.ActiveKind);
        }

        // 4. AssetListViewModel
        {
            var vm = new AssetListViewModel(static a => a());
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            vm.SearchText = "hero";
            vm.SetViewMode(AssetListViewMode.Gallery);
            vm.ToggleClassType(ClassIDType.Texture2D);
            Assert.Equal("hero", vm.SearchText);
            Assert.True(vm.IsGalleryViewMode);
            Assert.Contains(nameof(AssetListViewModel.SearchText), changed);
            Assert.Contains(nameof(AssetListViewModel.ViewMode), changed);

            vm.SelectAllClassTypes();
            Assert.True(vm.IsAllTypesSelected);
            vm.Reset();
        }

        // 5. SceneHierarchyViewModel
        {
            var vm = new SceneHierarchyViewModel(static a => a());
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            Assert.True(vm.ShowContainersModeCommand.CanExecute());
            vm.ShowContainersModeCommand.Execute();
            Assert.Equal(SceneHierarchyViewMode.Containers, vm.ActiveMode);
            Assert.Contains(nameof(SceneHierarchyViewModel.ActiveMode), changed);

            vm.ShowScenesModeCommand.Execute();
            Assert.Equal(SceneHierarchyViewMode.Scenes, vm.ActiveMode);
            vm.Reset();
        }

        // 6. WorkspaceTabsViewModel
        {
            var store = new WorkspaceProductivityStore(Path.Combine(temp.Root, "tabs-prod.json"));
            using var vm = new WorkspaceTabsViewModel(store, initialProjectKey: "mvvm-comp-tabs");
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            Assert.True(vm.OpenNewTabCommand.CanExecute());
            vm.OpenNewTabCommand.Execute();
            Assert.Equal(2, vm.TabCount);
            Assert.Contains(nameof(WorkspaceTabsViewModel.TabCount), changed);
            Assert.True(vm.CloseActiveTabCommand.CanExecute());
            vm.CloseActiveTabCommand.Execute();
            Assert.Equal(1, vm.TabCount);
        }

        // 7. TaskCenterViewModel
        {
            using var taskService = new TaskCenterService();
            using var vm = new TaskCenterViewModel(taskService, dispatchToUi: static a => a());
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            Assert.False(vm.IsPanelOpen);
            vm.TogglePanelCommand.Execute();
            Assert.True(vm.IsPanelOpen);
            Assert.Contains(nameof(TaskCenterViewModel.IsPanelOpen), changed);

            var handle = taskService.BeginTrackedTask(TaskCenterCategory.Export, "Headless Export");
            handle.Complete("Done");
            vm.FlushPendingUpdates();
            Assert.True(vm.ClearCompletedHistoryCommand.CanExecute());
            vm.ClearCompletedHistoryCommand.Execute();
        }

        // 8. ModdingHubViewModel
        {
            var history = new ModHistoryStore(Path.Combine(temp.Root, "mod-history.json"));
            var queue = new ModBatchQueueService();
            using var vm = new ModdingHubViewModel(
                historyStore: history,
                currentProjectRoot: temp.Root,
                defaultBackupDirectory: Path.Combine(temp.Root, "backups"),
                batchQueue: queue);

            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            vm.SearchText = "character";
            Assert.Contains(nameof(ModdingHubViewModel.SearchText), changed);

            var closed = false;
            vm.RequestClose += () => closed = true;
            vm.CloseCommand.Execute();
            Assert.True(closed);
        }

        // 9. StructuredEditWorkbenchViewModel
        {
            using var vm = new StructuredEditWorkbenchViewModel(journalDirectoryPath: Path.Combine(temp.Root, "journal"));
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            vm.ContainerFilePath = Path.Combine(temp.Root, "sample.assets");
            Assert.Contains(nameof(StructuredEditWorkbenchViewModel.ContainerFilePath), changed);

            var closed = false;
            vm.RequestClose += () => closed = true;
            vm.CloseCommand.Execute();
            Assert.True(closed);
        }

        // 10. MaterialEditorViewModel
        {
            var snapshot = new MaterialEditorSnapshot(
                MaterialName: "HeadlessMat",
                PathId: 1001,
                Colors: new[] { new KeyValuePair<string, Color>("_Color", new Color(1f, 0.5f, 0.25f, 1f)) },
                Floats: new[] { new KeyValuePair<string, float>("_Smoothness", 0.5f) },
                Ints: Array.Empty<KeyValuePair<string, int>>(),
                Textures: Array.Empty<MaterialEditorTextureSnapshot>(),
                ValidKeywords: new[] { "_NORMALMAP" },
                ShaderFileId: 0,
                ShaderPathId: 0,
                CustomRenderQueue: 2000,
                EnableInstancingVariants: true,
                DoubleSidedGI: false);

            var vm = new MaterialEditorViewModel(snapshot);
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            vm.SearchText = "Smooth";
            Assert.Contains(nameof(MaterialEditorViewModel.SearchText), changed);

            bool? cancelResult = null;
            vm.RequestClose += confirmed => cancelResult = confirmed;
            vm.CancelCommand.Execute();
            Assert.False(cancelResult);
        }

        // 11. ExternalMiddlewareViewModel
        {
            using var vm = new ExternalMiddlewareViewModel(initialRootDirectory: temp.Root, dispatchToUi: static a => a());
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            vm.SearchText = "bgm";
            Assert.Contains(nameof(ExternalMiddlewareViewModel.SearchText), changed);

            Assert.True(vm.ClearFiltersCommand.CanExecute());
            vm.ClearFiltersCommand.Execute();
            Assert.Equal(string.Empty, vm.SearchText);

            var closed = false;
            vm.RequestClose += () => closed = true;
            vm.CloseCommand.Execute();
            Assert.True(closed);
        }

        // 12. DecryptionKeyDialogViewModel
        {
            var profilesDir = Path.Combine(temp.Root, "decryption-profiles");
            Directory.CreateDirectory(profilesDir);
            var ctx = new DecryptionDialogContext(
                IsInitialLoadPrompt: false,
                ProjectRoot: temp.Root,
                ReadableAssetFileCount: 5,
                EncryptedFileCount: 1,
                CoveragePercent: 83.3,
                DetectedBarriers: Array.Empty<StreamEncryptionBarrier>());

            var vm = new DecryptionKeyDialogViewModel(
                ctx,
                dialogService: HeadlessDialogService.Instance,
                userProfilesDirectoryOverride: profilesDir);

            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            vm.ProfileId = "headless-profile";
            vm.KeyInput = "00112233445566778899AABBCCDDEEFF";
            Assert.Contains(nameof(DecryptionKeyDialogViewModel.ProfileId), changed);
            Assert.Contains(nameof(DecryptionKeyDialogViewModel.KeyInput), changed);

            Assert.True(vm.NewProfileCommand.CanExecute());
            vm.NewProfileCommand.Execute();

            DecryptionKeyDialogResult? dialogResult = null;
            vm.RequestClose += result => dialogResult = result;
            vm.SecondaryCloseCommand.Execute();
            Assert.NotNull(dialogResult);
        }

        // 13. TextureMipmapViewModel
        {
            var vm = new TextureMipmapViewModel();
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            var mipData = new byte[4 * 4 * 16 + 2 * 2 * 16 + 1 * 1 * 16];
            var hdrTex = CreateSyntheticTexture(4, 4, TextureFormat.RGBAFloat, new ResourceReader(mipData), pathId: 901, mipCount: 3);
            vm.Show(hdrTex, TextureMipmapService.ComputeMipChain(hdrTex));

            Assert.True(vm.IsVisible);
            Assert.Equal(3, vm.MipCount);
            Assert.True(vm.NextMipCommand.CanExecute());
            vm.NextMipCommand.Execute();
            Assert.Equal(1, vm.MipIndex);
            Assert.Contains(nameof(TextureMipmapViewModel.MipIndex), changed);

            var exported = false;
            vm.ExportAllMipsHandler = () =>
            {
                exported = true;
                return Task.CompletedTask;
            };
            await vm.ExportAllMipsCommand.ExecuteAsync();
            Assert.True(exported);

            vm.Hide();
            Assert.False(vm.IsVisible);
        }

        // 14. TextureArraySliceViewModel
        {
            var vm = new TextureArraySliceViewModel();
            var changed = new List<string?>();
            vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            vm.Show(4);
            Assert.True(vm.IsVisible);
            Assert.True(vm.NextSliceCommand.CanExecute());
            vm.NextSliceCommand.Execute();
            Assert.Equal(1, vm.SliceIndex);
            Assert.Equal("Slice 2 / 4", vm.SliceText);
            Assert.Contains(nameof(TextureArraySliceViewModel.SliceIndex), changed);

            vm.PreviousSliceCommand.Execute();
            Assert.Equal(0, vm.SliceIndex);
            vm.Hide();
            Assert.False(vm.IsVisible);
        }
    }

    [Fact]
    public void PreviewSessionViewModel_ComposesTextureMipmapAndArraySlice_AndDelegatesFormattingAndStatistics()
    {
        using var preview = new PreviewSessionViewModel(static a => a());

        var mipData = new byte[4 * 4 * 4 + 2 * 2 * 4];
        var tex = CreateSyntheticTexture(4, 4, TextureFormat.RGBA32, new ResourceReader(mipData), pathId: 77, mipCount: 2);
        preview.TextureMipmap.Show(tex, TextureMipmapService.ComputeMipChain(tex));
        preview.TextureArraySlice.Show(3);

        Assert.True(preview.TextureMipmap.IsVisible);
        Assert.True(preview.TextureArraySlice.IsVisible);

        preview.ShowTextPreview("Sample payload", PreviewSurfaceKind.Text, title: "Sample");
        var stats = preview.GetStatistics();
        Assert.Equal(PreviewSurfaceKind.Text, stats.ActiveKind);
        Assert.Equal(4, stats.ActiveChannelCount);
        Assert.Contains("Text", stats.SummaryLine, StringComparison.Ordinal);

        var hex = PreviewSessionViewModel.FormatHexPreview(new byte[] { 0x55, 0x6E, 0x69, 0x74, 0x79, 0x00, 0xFF });
        Assert.Contains("55 6E 69 74 79 00 FF", hex, StringComparison.Ordinal);
        Assert.Contains("|Unity..|", hex, StringComparison.Ordinal);

        // ClearPreview hides composed TextureMipmap and TextureArraySlice child ViewModels cleanly.
        preview.ClearPreview();
        Assert.False(preview.TextureMipmap.IsVisible);
        Assert.False(preview.TextureArraySlice.IsVisible);
    }

    [Fact]
    public void WorkspaceTabsViewModel_PersistenceServiceJsonRoundTripDiffMergeAndRecoveryMapping_WorkHeadlessly()
    {
        using var temp = new TempTestDir("mvvm-comp-tabs-svc-");
        var store = new WorkspaceProductivityStore(Path.Combine(temp.Root, "tabs.json"));
        using var persistence = new WorkspaceTabPersistenceService(store);
        using var tabs = new WorkspaceTabsViewModel(persistence, initialProjectKey: "proj-di-tabs");

        var tab1 = tabs.ActiveTab!;
        tab1.ApplyAssetIdentity("shared0.assets#1", 1, "HeroTex", "Texture2D", (int)ClassIDType.Texture2D, "shared0.assets");
        tabs.TogglePinTab(tab1);

        var baselineContexts = tabs.ExportTabContexts();
        var baselineActiveId = tabs.ActiveTabId;

        var tab2 = tabs.OpenNewTab(new WorkspaceTabContext
        {
            ContentKind = WorkspaceTabContentKind.Asset,
            Title = "HeroMesh",
            AssetUniqueId = "shared0.assets#2",
            PathId = 2,
            AssetType = "Mesh",
            AssetTypeId = (int)ClassIDType.Mesh,
            SerializedFileName = "shared0.assets"
        });

        var diff = tabs.ComputeDiffFrom(baselineContexts, baselineActiveId);
        Assert.True(diff.HasChanges);
        Assert.Single(diff.Added);
        Assert.Equal(tab2.TabId, diff.Added[0].TabId);
        Assert.True(diff.ActiveTabChanged);

        // JSON snapshot export/import round-trip.
        var json = tabs.ExportSnapshotJson();
        using var importedTabs = new WorkspaceTabsViewModel(store: null);
        Assert.True(importedTabs.ImportSnapshotJson(json, persist: false));
        Assert.Equal(2, importedTabs.TabCount);
        Assert.Equal(1, importedTabs.PinnedTabCount);
        Assert.Equal(tab2.TabId, importedTabs.ActiveTabId);

        // Snapshot merge preserves pinned-first ordering and adds new tabs without losing existing ones.
        var incoming = new[]
        {
            new WorkspaceTabContext
            {
                TabId = "incoming-tab-3",
                ContentKind = WorkspaceTabContentKind.Asset,
                Title = "HeroAudio",
                AssetUniqueId = "shared0.assets#3",
                PathId = 3,
                AssetType = "AudioClip",
                AssetTypeId = (int)ClassIDType.AudioClip,
                SerializedFileName = "shared0.assets"
            }
        };
        Assert.True(importedTabs.MergeWithSnapshot(incoming, preferredActiveTabId: "incoming-tab-3", persist: false));
        Assert.Equal(3, importedTabs.TabCount);
        Assert.Equal("incoming-tab-3", importedTabs.ActiveTabId);
        Assert.True(importedTabs.Tabs[0].IsPinned);

        // Session recovery mapping round-trip.
        var recoveryState = new SessionRecoveryState();
        WorkspaceTabPersistenceService.ApplyToSessionRecoveryState(recoveryState, importedTabs.ExportTabContexts(), importedTabs.ActiveTabId);
        var extracted = WorkspaceTabPersistenceService.ExtractFromSessionRecoveryState(recoveryState);
        Assert.NotNull(extracted);
        Assert.Equal(3, extracted!.Value.Tabs.Count);
        Assert.Equal("incoming-tab-3", extracted.Value.ActiveTabId);
    }

    [Fact]
    public async Task ApplicationCompositionRoot_TwoConcurrentProjectSessionScopes_AreCompletelyIsolated()
    {
        using var temp = new TempTestDir("mvvm-comp-sessions-");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        var sessionADir = Path.Combine(temp.Root, "ProjectA");
        var sessionBDir = Path.Combine(temp.Root, "ProjectB");
        var cacheADir = Path.Combine(temp.Root, "CacheA");
        var cacheBDir = Path.Combine(temp.Root, "CacheB");
        Directory.CreateDirectory(sessionADir);
        Directory.CreateDirectory(sessionBDir);
        Directory.CreateDirectory(cacheADir);
        Directory.CreateDirectory(cacheBDir);

        var sessionA = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "project-a",
            ProjectRootPath = sessionADir,
            IndexCacheDirectory = cacheADir,
            IsLazyMode = true
        });
        var sessionB = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "project-b",
            ProjectRootPath = sessionBDir,
            IndexCacheDirectory = cacheBDir,
            IsLazyMode = false
        });

        try
        {
            // All per-project instances are distinct between Session A and Session B.
            Assert.NotEqual(sessionA.SessionGenerationId, sessionB.SessionGenerationId);
            Assert.NotSame(sessionA.AssetsManager, sessionB.AssetsManager);
            Assert.NotSame(sessionA.SqliteIndexCache, sessionB.SqliteIndexCache);
            Assert.NotSame(sessionA.AssemblyLoader, sessionB.AssemblyLoader);
            Assert.NotSame(sessionA.AssetLoadingService, sessionB.AssetLoadingService);
            Assert.NotSame(sessionA.Selection, sessionB.Selection);
            Assert.NotSame(sessionA.NavigationHistory, sessionB.NavigationHistory);
            Assert.NotSame(sessionA.ModBatchQueue, sessionB.ModBatchQueue);

            sessionA.Selection.SelectedAssetUniqueId = "a.assets#10";
            sessionB.Selection.SelectedAssetUniqueId = "b.assets#20";
            sessionA.LazySourcePathBySerializedFile["a.assets"] = Path.Combine(sessionADir, "a.assets");
            sessionB.LazySourcePathBySerializedFile["b.assets"] = Path.Combine(sessionBDir, "b.assets");

            var cacheResA = sessionA.GetOrCreateCache("mesh-cache", () => new TrackingDisposable("cache-a"));
            var cacheResB = sessionB.GetOrCreateCache("mesh-cache", () => new TrackingDisposable("cache-b"));
            Assert.NotSame(cacheResA, cacheResB);

            var previewA = sessionA.CreatePreviewScope("preview-a", "a.assets#10", PreviewSurfaceKind.Mesh3D);
            var previewResA = previewA.AcquireResource(new TrackingDisposable("preview-res-a"));
            var previewB = sessionB.CreatePreviewScope("preview-b", "b.assets#20", PreviewSurfaceKind.Texture);
            var previewResB = previewB.AcquireResource(new TrackingDisposable("preview-res-b"));

            var opA = sessionA.CreateOperationScope(TaskCenterCategory.Indexing, "Index A");
            var opB = sessionB.CreateOperationScope(TaskCenterCategory.Indexing, "Index B");

            // Disposing Session A tears down ONLY Session A; Session B stays completely isolated and operational.
            await sessionA.DisposeAsync();

            Assert.True(sessionA.IsDisposed);
            Assert.True(sessionA.CancellationToken.IsCancellationRequested);
            Assert.True(previewA.IsDisposed);
            Assert.Equal(1, previewResA.DisposeCount);
            Assert.Equal(1, cacheResA.DisposeCount);
            Assert.True(opA.IsDisposed);
            Assert.True(opA.CancellationToken.IsCancellationRequested);

            // Session B is untouched and can still allocate scopes and read its caches/state.
            Assert.False(sessionB.IsDisposed);
            Assert.False(sessionB.CancellationToken.IsCancellationRequested);
            Assert.Equal("b.assets#20", sessionB.Selection.SelectedAssetUniqueId);
            Assert.True(sessionB.LazySourcePathBySerializedFile.ContainsKey("b.assets"));
            Assert.False(previewB.IsDisposed);
            Assert.Equal(0, previewResB.DisposeCount);
            Assert.Equal(0, cacheResB.DisposeCount);
            Assert.False(opB.IsDisposed);

            using var extraPreviewB = sessionB.CreatePreviewScope("preview-b2", "b.assets#21", PreviewSurfaceKind.Audio);
            Assert.False(extraPreviewB.IsDisposed);
        }
        finally
        {
            await sessionB.DisposeAsync();
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public void ApplicationCompositionRoot_WorkspaceTabScopeDisposal_PreservesSharedWorkspaceAndProjectResources()
    {
        using var temp = new TempTestDir("mvvm-comp-tab-scope-");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        var sharedAppResource = new TrackingDisposable("shared-app");
        root.Scope.TrackResource(sharedAppResource);

        using var projectSession = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "tab-isolation",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "idx")
        });
        var sharedProjectResource = new TrackingDisposable("shared-project");
        projectSession.TrackResource(sharedProjectResource);

        using var workspace = root.CreateWorkspaceScope(projectSession: projectSession);
        var sharedWorkspaceResource = new TrackingDisposable("shared-workspace");
        workspace.TrackResource(sharedWorkspaceResource);

        using var renderScope = root.CreateRenderDeviceScope("shared-gpu");
        var sharedGpuDevice = new TrackingDisposable("shared-gpu-device");
        renderScope.AttachDevice(sharedGpuDevice, ShaderPreviewBackendKind.Direct3D11, "D3D11");

        var tab1 = workspace.CreateTabScope("tab-1");
        var tab1LocalRes = new TrackingDisposable("tab1-local");
        tab1.TrackResource(tab1LocalRes);
        var tab1Preview = tab1.BeginPreview("tab1-preview", "asset#1", PreviewSurfaceKind.Texture);
        var tab1PreviewRes = tab1Preview.AcquireResource(new TrackingDisposable("tab1-preview-res"));

        var tab2 = workspace.CreateTabScope("tab-2");
        var tab2LocalRes = new TrackingDisposable("tab2-local");
        tab2.TrackResource(tab2LocalRes);
        var tab2Preview = tab2.BeginPreview("tab2-preview", "asset#2", PreviewSurfaceKind.Mesh3D);
        var tab2PreviewRes = tab2Preview.AcquireResource(new TrackingDisposable("tab2-preview-res"));

        // Closing Tab 1 disposes ONLY Tab 1's local & preview resources.
        Assert.True(workspace.CloseTabScope("tab-1"));

        Assert.True(tab1.IsDisposed);
        Assert.True(tab1Preview.IsDisposed);
        Assert.Equal(1, tab1LocalRes.DisposeCount);
        Assert.Equal(1, tab1PreviewRes.DisposeCount);

        // Sibling Tab 2, WorkspaceScope, ProjectSessionScope, RenderDeviceScope, and ApplicationScope remain intact.
        Assert.False(tab2.IsDisposed);
        Assert.False(tab2Preview.IsDisposed);
        Assert.Equal(0, tab2LocalRes.DisposeCount);
        Assert.Equal(0, tab2PreviewRes.DisposeCount);
        Assert.False(workspace.IsDisposed);
        Assert.Equal(0, sharedWorkspaceResource.DisposeCount);
        Assert.False(projectSession.IsDisposed);
        Assert.Equal(0, sharedProjectResource.DisposeCount);
        Assert.False(renderScope.IsDisposed);
        Assert.Equal(0, sharedGpuDevice.DisposeCount);
        Assert.False(root.IsDisposed);
        Assert.Equal(0, sharedAppResource.DisposeCount);

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void ApplicationCompositionRoot_OperationScope_CleansUpOwnedTempFilesAndDirectoriesOnCancelAndDispose()
    {
        using var temp = new TempTestDir("mvvm-comp-op-scope-");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        // Case 1: OperationScope cancelled explicitly, then disposed -> temp file & temp dir deleted and task marked Cancelled.
        var op1 = root.CreateOperationScope(TaskCenterCategory.Export, "Cancellable Export");
        var tempFile1 = op1.CreateOwnedTempFile("mvvm-comp-op1", ".tmp");
        var tempDir1 = Path.Combine(temp.Root, "op1-staging");
        Directory.CreateDirectory(tempDir1);
        File.WriteAllText(tempFile1, "temporary export payload");
        File.WriteAllText(Path.Combine(tempDir1, "nested.bin"), "nested");
        op1.RegisterTempDirectory(tempDir1);

        Assert.True(File.Exists(tempFile1));
        Assert.True(Directory.Exists(tempDir1));

        op1.Cancel();
        Assert.True(op1.CancellationToken.IsCancellationRequested);
        op1.Dispose();

        Assert.True(op1.IsDisposed);
        Assert.False(File.Exists(tempFile1));
        Assert.False(Directory.Exists(tempDir1));
        var entry1 = root.TaskCenter.GetTask(op1.OperationId);
        Assert.NotNull(entry1);
        Assert.Equal(TaskCenterState.Cancelled, entry1!.State);

        // Case 2: OperationScope disposed while active without calling Complete() -> cleans temp artifacts and marks Cancelled.
        var op2 = root.CreateOperationScope(TaskCenterCategory.Indexing, "Interrupted Indexing");
        var tempFile2 = op2.CreateOwnedTempFile("mvvm-comp-op2", ".dat");
        File.WriteAllText(tempFile2, "partial index data");
        Assert.True(File.Exists(tempFile2));

        op2.Dispose();
        op2.Dispose(); // Idempotent dispose.

        Assert.False(File.Exists(tempFile2));
        var entry2 = root.TaskCenter.GetTask(op2.OperationId);
        Assert.NotNull(entry2);
        Assert.Equal(TaskCenterState.Cancelled, entry2!.State);

        // Case 3: ApplicationCompositionRoot disposal cascades to all registered child scopes (7-scope lifecycle).
        var projectSession = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "cascade-root",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "cascade-idx")
        });
        var workspace = root.CreateWorkspaceScope(projectSession: projectSession);
        var tab = workspace.CreateTabScope("cascade-tab");
        var preview = tab.BeginPreview("cascade-preview", "a#1", PreviewSurfaceKind.Shader);
        var render = root.CreateRenderDeviceScope("cascade-render");
        var op3 = projectSession.CreateOperationScope(TaskCenterCategory.General, "Cascaded Op");
        var tempFile3 = op3.CreateOwnedTempFile("mvvm-comp-op3", ".tmp");
        File.WriteAllText(tempFile3, "cascaded");

        root.Dispose();

        Assert.True(root.IsDisposed);
        Assert.True(root.Scope.IsDisposed);
        Assert.True(projectSession.IsDisposed);
        Assert.True(workspace.IsDisposed);
        Assert.True(tab.IsDisposed);
        Assert.True(preview.IsDisposed);
        Assert.True(render.IsDisposed);
        Assert.True(op3.IsDisposed);
        Assert.False(File.Exists(tempFile3));

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void ApplicationCompositionRoot_CreateMainWindowViewModel_WiresWorkspaceScopeAndInjectedServicesWithoutDuplicates()
    {
        using var temp = new TempTestDir("mvvm-comp-main-di-");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        using var projectSession = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "di-wiring",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "di-idx")
        });
        using var workspace = root.CreateWorkspaceScope(projectSession: projectSession);
        using var mainVm = root.CreateMainWindowViewModel(workspace, projectSession);

        Assert.Same(projectSession.AssetLoadingService, mainVm.LoadingService);
        Assert.Same(workspace.Options, mainVm.Options);
        Assert.Same(workspace.DialogService, mainVm.DialogService);
        Assert.Same(workspace.Tabs, mainVm.WorkspaceTabs);
        Assert.Same(workspace.Layout, mainVm.WorkspaceLayout);
        Assert.Same(workspace.SessionRecovery, mainVm.SessionRecovery);
        Assert.Same(workspace.EditHistory, mainVm.EditHistory);
        Assert.Same(root.Localization, mainVm.LocalizationService);
        Assert.Same(root.TaskCenterService, mainVm.TaskCenterService);
        Assert.Same(root.SessionRecovery, mainVm.SessionRecoveryService);
        Assert.Same(root.KeyboardShortcuts, mainVm.KeyboardShortcuts);
        Assert.Same(root.UnexpectedErrors.Errors, mainVm.UnexpectedErrors);
        Assert.Same(root.EnsureUpdateViewModel(), mainVm.UpdateState);

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void StaticArchitectureGuard_ZeroServiceLocatorOrAvaloniaLeaksInViewModelsPureServicesAndSecondaryWindows()
    {
        var repoRoot = LocateRepositoryRoot();
        var appRoot = Path.Combine(repoRoot, "AssetStudio.Avalonia");

        // 1. Zero Application.Current / AvaloniaLocator leaks in ViewModels/ and Services/
        var vmFiles = Directory.GetFiles(Path.Combine(appRoot, "ViewModels"), "*.cs", SearchOption.AllDirectories)
            .Where(static p => !IsBuildOutputPath(p))
            .ToArray();
        var serviceFiles = Directory.GetFiles(Path.Combine(appRoot, "Services"), "*.cs", SearchOption.AllDirectories)
            .Where(static p => !IsBuildOutputPath(p))
            .ToArray();

        Assert.NotEmpty(vmFiles);
        Assert.NotEmpty(serviceFiles);

        var locatorViolations = new List<string>();
        var avaloniaViolations = new List<string>();

        foreach (var file in vmFiles.Concat(serviceFiles))
        {
            var content = File.ReadAllText(file);
            var rel = Path.GetRelativePath(repoRoot, file);
            if (ServiceLocatorRegex.IsMatch(content))
            {
                locatorViolations.Add(rel);
            }

            if (!string.Equals(Path.GetFileName(file), "AvaloniaDialogService.cs", StringComparison.OrdinalIgnoreCase)
                && AvaloniaUsingRegex.IsMatch(content))
            {
                avaloniaViolations.Add(rel);
            }
        }

        Assert.Empty(locatorViolations);
        Assert.Empty(avaloniaViolations);

        // 2. Zero Application.Current / AvaloniaLocator / raw StorageProvider in cleaned secondary windows & dialogs
        var secondaryWindows = new[]
        {
            "ProjectManagerWindow.axaml.cs",
            "ProjectEditorWindow.axaml.cs",
            "AppUpdateDialog.axaml.cs",
            "ModdingHubWindow.axaml.cs",
            "StructuredEditWorkbenchWindow.axaml.cs",
            "BuildDiffDialog.axaml.cs",
            "PluginManagerWindow.axaml.cs",
            "StructuredInspectorWindow.axaml.cs",
            "AnimatorGraphDialog.axaml.cs",
            "UnexpectedErrorWindow.axaml.cs",
            "UnreadableFilesWindow.axaml.cs",
            "UnexpectedErrorDialog.cs",
            Path.Combine("Controls", "MaterialEditorPanel.axaml.cs"),
            Path.Combine("Controls", "MeshEditorPanel.axaml.cs"),
            Path.Combine("Controls", "MonoBehaviourEditorPanel.axaml.cs"),
            Path.Combine("Controls", "Texture2DEditorPanel.axaml.cs")
        };

        var secondaryLocatorViolations = new List<string>();
        var secondaryStorageViolations = new List<string>();

        foreach (var relName in secondaryWindows)
        {
            var fullPath = Path.Combine(appRoot, relName);
            Assert.True(File.Exists(fullPath), $"Expected secondary view file not found: {fullPath}");
            var content = File.ReadAllText(fullPath);

            if (ServiceLocatorRegex.IsMatch(content))
            {
                secondaryLocatorViolations.Add(relName);
            }

            if (StorageProviderRegex.IsMatch(content))
            {
                secondaryStorageViolations.Add(relName);
            }
        }

        Assert.Empty(secondaryLocatorViolations);
        Assert.Empty(secondaryStorageViolations);

        // 3. Zero hidden .Shared / .Default singleton fallbacks in MainWindowViewModel.cs and WorkspaceTabsViewModel.cs
        var mainVmSource = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainWindowViewModel.cs"));
        var tabsVmSource = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "WorkspaceTabsViewModel.cs"));
        Assert.DoesNotContain(".Shared", mainVmSource, StringComparison.Ordinal);
        Assert.DoesNotContain("LocalizationService.Default", tabsVmSource, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("complete", TaskCenterState.Completed)]
    [InlineData("cancel", TaskCenterState.Cancelled)]
    [InlineData("fail", TaskCenterState.Failed)]
    [InlineData("dispose-active", TaskCenterState.Cancelled)]
    public void TaskCenterService_AndMainWindowViewModel_ReleaseCancelCallbacksAndAllowGcCollection(
        string terminalMode,
        TaskCenterState expectedState)
    {
        using var temp = new TempTestDir("mvvm-comp-gc-retain-");
        using var sharedTaskCenter = new TaskCenterService();
        var sharedLocalization = new LocalizationService("en-US");
        var sharedStore = new WorkspaceProductivityStore(Path.Combine(temp.Root, "prod.json"));
        var sharedRecovery = new SessionRecoveryService(Path.Combine(temp.Root, "recovery.json"));
        var sharedShortcuts = new KeyboardShortcutRegistry();

        var (weakVm, taskId) = RunIndexingSessionAndDisposeMainWindowViewModel(
            sharedTaskCenter,
            sharedLocalization,
            sharedStore,
            sharedRecovery,
            sharedShortcuts,
            terminalMode);

        for (var i = 0; i < 3 && weakVm.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        Assert.False(weakVm.IsAlive, $"MainWindowViewModel remained rooted after '{terminalMode}' and Dispose().");

        var retainedEntry = sharedTaskCenter.GetTask(taskId);
        Assert.NotNull(retainedEntry);
        Assert.Equal(expectedState, retainedEntry!.State);
        Assert.False(retainedEntry.CanCancel);
        Assert.False(sharedTaskCenter.HasCancelCallback(taskId));

        GC.KeepAlive(sharedTaskCenter);
        GC.KeepAlive(sharedLocalization);
        GC.KeepAlive(sharedStore);
        GC.KeepAlive(sharedRecovery);
        GC.KeepAlive(sharedShortcuts);
    }

    [Fact]
    public void PublicConstructors_PreserveBinaryAndSourceCompatibility_AgainstBaselineCommit()
    {
        // MainWindow: exact original public ctors and no ambiguous public ApplicationCompositionRoot sibling
        AssertPublicConstructorCount(typeof(MainWindow), 2);
        AssertPublicConstructor(typeof(MainWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(MainWindow), new[] { typeof(ProjectLaunchContext) });
        AssertNoPublicConstructorWithParameterType(typeof(MainWindow), typeof(ApplicationCompositionRoot));

        // MainWindowViewModel: exact 1-param and exact 20-param public ctors
        AssertPublicConstructorCount(typeof(MainWindowViewModel), 2);
        AssertPublicConstructor(typeof(MainWindowViewModel), new[] { typeof(Action<Action>) });
        var mainVm20 = AssertPublicConstructor(
            typeof(MainWindowViewModel),
            new[]
            {
                typeof(AssetLoadingService),
                typeof(AssetListViewModel),
                typeof(IndexingProgressViewModel),
                typeof(PreviewSessionViewModel),
                typeof(MeshPreviewViewModel),
                typeof(ExportViewModel),
                typeof(SceneHierarchyViewModel),
                typeof(ProjectSessionViewModel),
                typeof(MediaPlaybackViewModel),
                typeof(WindowOptionsViewModel),
                typeof(IDialogService),
                typeof(Action<Action>),
                typeof(AppUpdateViewModel),
                typeof(UnexpectedErrorViewModel),
                typeof(LocalizationService),
                typeof(WorkspaceProductivityStore),
                typeof(TaskCenterService),
                typeof(SessionRecoveryService),
                typeof(KeyboardShortcutRegistry),
                typeof(WorkspaceTabsViewModel)
            });
        Assert.All(mainVm20.GetParameters(), static p => Assert.True(p.IsOptional));

        // PreviewSessionViewModel: exact 1-param optional ctor
        AssertPublicConstructorCount(typeof(PreviewSessionViewModel), 1);
        var previewCtor = AssertPublicConstructor(typeof(PreviewSessionViewModel), new[] { typeof(Action<Action>) });
        Assert.True(previewCtor.GetParameters()[0].IsOptional);

        // WorkspaceTabsViewModel: exact 4-param optional ctor and no ambiguous public WorkspaceTabPersistenceService overload
        AssertPublicConstructorCount(typeof(WorkspaceTabsViewModel), 1);
        var tabsCtor = AssertPublicConstructor(
            typeof(WorkspaceTabsViewModel),
            new[] { typeof(WorkspaceProductivityStore), typeof(LocalizationService), typeof(string), typeof(bool) });
        Assert.All(tabsCtor.GetParameters(), static p => Assert.True(p.IsOptional));
        AssertNoPublicConstructorWithParameterType(typeof(WorkspaceTabsViewModel), typeof(WorkspaceTabPersistenceService));

        // MaterialEditorViewModel & row ViewModels: exact original public ctors
        AssertPublicConstructorCount(typeof(MaterialEditorViewModel), 2);
        AssertPublicConstructor(
            typeof(MaterialEditorViewModel),
            new[] { typeof(Material), typeof(IReadOnlyList<MaterialTextureChoice>), typeof(string) });
        AssertPublicConstructor(
            typeof(MaterialEditorViewModel),
            new[] { typeof(MaterialEditorSnapshot), typeof(IReadOnlyList<MaterialTextureChoice>) });
        AssertPublicConstructorCount(typeof(MaterialColorRowViewModel), 1);
        AssertPublicConstructor(
            typeof(MaterialColorRowViewModel),
            new[] { typeof(string), typeof(Color), typeof(bool), typeof(Action), typeof(string), typeof(bool), typeof(bool) });
        AssertPublicConstructorCount(typeof(MaterialScalarRowViewModel), 2);
        AssertPublicConstructor(
            typeof(MaterialScalarRowViewModel),
            new[] { typeof(string), typeof(float), typeof(bool), typeof(Action), typeof(string), typeof(bool), typeof(bool) });
        AssertPublicConstructor(
            typeof(MaterialScalarRowViewModel),
            new[] { typeof(string), typeof(int), typeof(bool), typeof(Action), typeof(string), typeof(bool), typeof(bool) });
        AssertPublicConstructorCount(typeof(MaterialTextureRowViewModel), 1);
        AssertPublicConstructor(
            typeof(MaterialTextureRowViewModel),
            new[]
            {
                typeof(string), typeof(int), typeof(long), typeof(Vector2), typeof(Vector2),
                typeof(IReadOnlyList<MaterialTextureChoice>), typeof(bool), typeof(Action),
                typeof(string), typeof(bool), typeof(bool)
            });

        // StructuredEditWorkbenchViewModel: exact 5-param optional ctor
        AssertPublicConstructorCount(typeof(StructuredEditWorkbenchViewModel), 1);
        var workbenchCtor = AssertPublicConstructor(
            typeof(StructuredEditWorkbenchViewModel),
            new[] { typeof(string), typeof(long?), typeof(string), typeof(string), typeof(AssetEditCapabilityRegistry) });
        Assert.All(workbenchCtor.GetParameters(), static p => Assert.True(p.IsOptional));

        // ExternalMiddlewareViewModel: exact 3-param optional ctor
        AssertPublicConstructorCount(typeof(ExternalMiddlewareViewModel), 1);
        var extVmCtor = AssertPublicConstructor(
            typeof(ExternalMiddlewareViewModel),
            new[] { typeof(ExternalMiddlewareRegistry), typeof(string), typeof(Action<Action>) });
        Assert.All(extVmCtor.GetParameters(), static p => Assert.True(p.IsOptional));

        // DecryptionKeyDialogViewModel: exact 3-param ctor
        AssertPublicConstructorCount(typeof(DecryptionKeyDialogViewModel), 1);
        var decryptCtor = AssertPublicConstructor(
            typeof(DecryptionKeyDialogViewModel),
            new[] { typeof(DecryptionDialogContext), typeof(IDialogService), typeof(string) });
        Assert.True(decryptCtor.GetParameters()[1].IsOptional);
        Assert.True(decryptCtor.GetParameters()[2].IsOptional);

        // ProjectManagerWindow: exact 4 original public ctors and no public ApplicationCompositionRoot ctor
        AssertPublicConstructorCount(typeof(ProjectManagerWindow), 4);
        AssertPublicConstructor(typeof(ProjectManagerWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(ProjectManagerWindow), new[] { typeof(string), typeof(bool) });
        AssertPublicConstructor(typeof(ProjectManagerWindow), new[] { typeof(ProjectManagerViewModel) });
        var pm4Ctor = AssertPublicConstructor(
            typeof(ProjectManagerWindow),
            new[] { typeof(ProjectManagerViewModel), typeof(string), typeof(bool) });
        Assert.True(pm4Ctor.GetParameters()[2].IsOptional);
        AssertNoPublicConstructorWithParameterType(typeof(ProjectManagerWindow), typeof(ApplicationCompositionRoot));

        // GUILogger: exact original public ctor (Action<string>, Window? = null)
        AssertPublicConstructorCount(typeof(GUILogger), 1);
        var loggerCtor = AssertPublicConstructor(
            typeof(GUILogger),
            new[] { typeof(Action<string>), typeof(global::Avalonia.Controls.Window) });
        Assert.True(loggerCtor.GetParameters()[1].IsOptional);
        Assert.Null(loggerCtor.GetParameters()[1].DefaultValue);

        // Secondary windows & dialogs: exact original public ctors and zero public ApplicationCompositionRoot ambiguity
        AssertPublicConstructorCount(typeof(UnexpectedErrorWindow), 2);
        AssertPublicConstructor(typeof(UnexpectedErrorWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(UnexpectedErrorWindow), new[] { typeof(UnexpectedErrorViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(UnexpectedErrorWindow), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(ProjectEditorWindow), 3);
        AssertPublicConstructor(typeof(ProjectEditorWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(ProjectEditorWindow), new[] { typeof(ProjectManagerStore), typeof(ManagedProject) });
        AssertPublicConstructor(typeof(ProjectEditorWindow), new[] { typeof(ProjectEditorViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(ProjectEditorWindow), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(AppUpdateDialog), 2);
        AssertPublicConstructor(typeof(AppUpdateDialog), Type.EmptyTypes);
        AssertPublicConstructor(typeof(AppUpdateDialog), new[] { typeof(AppUpdateViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(AppUpdateDialog), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(AnimatorGraphDialog), 2);
        AssertPublicConstructor(typeof(AnimatorGraphDialog), Type.EmptyTypes);
        AssertPublicConstructor(typeof(AnimatorGraphDialog), new[] { typeof(AnimatorGraphViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(AnimatorGraphDialog), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(BuildDiffDialog), 2);
        AssertPublicConstructor(typeof(BuildDiffDialog), Type.EmptyTypes);
        AssertPublicConstructor(typeof(BuildDiffDialog), new[] { typeof(BuildDiffDialogViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(BuildDiffDialog), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(ModdingHubWindow), 2);
        AssertPublicConstructor(typeof(ModdingHubWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(ModdingHubWindow), new[] { typeof(ModdingHubViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(ModdingHubWindow), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(PluginManagerWindow), 2);
        AssertPublicConstructor(typeof(PluginManagerWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(PluginManagerWindow), new[] { typeof(PluginManagerViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(PluginManagerWindow), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(StructuredEditWorkbenchWindow), 2);
        AssertPublicConstructor(typeof(StructuredEditWorkbenchWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(StructuredEditWorkbenchWindow), new[] { typeof(StructuredEditWorkbenchViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(StructuredEditWorkbenchWindow), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(StructuredInspectorWindow), 2);
        AssertPublicConstructor(typeof(StructuredInspectorWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(StructuredInspectorWindow), new[] { typeof(StructuredInspectorViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(StructuredInspectorWindow), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(UnreadableFilesWindow), 2);
        AssertPublicConstructor(typeof(UnreadableFilesWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(UnreadableFilesWindow), new[] { typeof(UnreadableFilesViewModel) });
        AssertNoPublicConstructorWithParameterType(typeof(UnreadableFilesWindow), typeof(ApplicationCompositionRoot));

        AssertPublicConstructorCount(typeof(ExternalMiddlewareWindow), 2);
        AssertPublicConstructor(typeof(ExternalMiddlewareWindow), Type.EmptyTypes);
        AssertPublicConstructor(typeof(ExternalMiddlewareWindow), new[] { typeof(ExternalMiddlewareViewModel), typeof(bool) });
    }

    [Fact]
    public void UnexpectedErrorWindow_OpenLogUsesOpenFileWithDefaultApp_AndClearsViewModelOpenFileOnClose()
    {
        var launcher = new RecordingProcessLauncher();
        var env = new UnexpectedErrorEnvironment("1.0.0-test", "TestOS", "X64", ".NET 11");
        var vm = new UnexpectedErrorViewModel(env, Array.Empty<string>());
        const string logPath = @"C:\temp\assetstudio-crash.log";
        vm.AddError(new UnexpectedErrorEntry(new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc), "Test", "Boom"), logPath);

        var weakOwner = AttachInvokeAndDetachUnexpectedErrorCallbacks(vm, launcher, logPath);

        for (var i = 0; i < 3 && weakOwner.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        Assert.Single(launcher.OpenedWithDefaultAppFiles);
        Assert.Equal(logPath, launcher.OpenedWithDefaultAppFiles[0]);
        Assert.Empty(launcher.OpenedExplorerPaths);
        Assert.Empty(launcher.RevealedFiles);
        Assert.Null(vm.OpenFile);
        Assert.Null(vm.CopyToClipboardAsync);
        Assert.Null(vm.PickSaveReportPathAsync);
        Assert.False(weakOwner.IsAlive, "UnexpectedErrorViewModel must not retain window callbacks after close.");

        // Pre-existing external OpenFile delegate must be preserved across attach/detach.
        string? customOpened = null;
        Action<string> customOpenFile = path => customOpened = path;
        vm.OpenFile = customOpenFile;
        var secondOwner = new UnexpectedErrorCallbackOwner(launcher);
        UnexpectedErrorWindow.AttachHandlers(
            vm,
            secondOwner.CopyToClipboardAsync,
            secondOwner.PickSaveReportPathAsync,
            secondOwner.OpenFile,
            secondOwner.OnRequestClose);
        Assert.Same(customOpenFile, vm.OpenFile);
        vm.OpenLogCommand.Execute(null);
        Assert.Equal(logPath, customOpened);
        UnexpectedErrorWindow.DetachHandlers(
            vm,
            secondOwner.CopyToClipboardAsync,
            secondOwner.PickSaveReportPathAsync,
            secondOwner.OpenFile,
            secondOwner.OnRequestClose);
        Assert.Same(customOpenFile, vm.OpenFile);

        // Guard against regressions back to OpenPathInExplorer in UnexpectedErrorWindow.axaml.cs.
        var repoRoot = LocateRepositoryRoot();
        var windowSource = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "UnexpectedErrorWindow.axaml.cs"));
        Assert.DoesNotContain("OpenPathInExplorer", windowSource, StringComparison.Ordinal);
        Assert.Contains("OpenFileWithDefaultApp", windowSource, StringComparison.Ordinal);

        GC.KeepAlive(vm);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference WeakVm, string TaskId) RunIndexingSessionAndDisposeMainWindowViewModel(
        TaskCenterService sharedTaskCenter,
        LocalizationService sharedLocalization,
        WorkspaceProductivityStore sharedStore,
        SessionRecoveryService sharedRecovery,
        KeyboardShortcutRegistry sharedShortcuts,
        string terminalMode)
    {
        var vm = new MainWindowViewModel(
            dialogService: HeadlessDialogService.Instance,
            dispatchToUi: static a => a(),
            localizationService: sharedLocalization,
            productivityStore: sharedStore,
            taskCenterService: sharedTaskCenter,
            sessionRecoveryService: sharedRecovery,
            keyboardShortcuts: sharedShortcuts);

        vm.IndexingProgress.BeginIndexing(totalFiles: 10, currentFile: "bundle0.assets");
        var snapshot = sharedTaskCenter.GetSnapshot();
        Assert.NotEmpty(snapshot);
        var taskId = snapshot[snapshot.Count - 1].Id;
        Assert.True(sharedTaskCenter.HasCancelCallback(taskId));

        switch (terminalMode)
        {
            case "complete":
                vm.IndexingProgress.MarkCompleted(10, 10, "Completed indexing");
                Assert.False(sharedTaskCenter.HasCancelCallback(taskId));
                break;
            case "cancel":
                vm.IndexingProgress.MarkCancelled(4, 10, "bundle0.assets");
                Assert.False(sharedTaskCenter.HasCancelCallback(taskId));
                break;
            case "fail":
                vm.IndexingProgress.MarkFailed("Simulated indexing failure");
                Assert.False(sharedTaskCenter.HasCancelCallback(taskId));
                break;
            case "dispose-active":
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(terminalMode), terminalMode, null);
        }

        vm.Dispose();
        Assert.False(sharedTaskCenter.HasCancelCallback(taskId));
        return (new WeakReference(vm), taskId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AttachInvokeAndDetachUnexpectedErrorCallbacks(
        UnexpectedErrorViewModel vm,
        RecordingProcessLauncher launcher,
        string expectedLogPath)
    {
        var owner = new UnexpectedErrorCallbackOwner(launcher);
        UnexpectedErrorWindow.AttachHandlers(
            vm,
            owner.CopyToClipboardAsync,
            owner.PickSaveReportPathAsync,
            owner.OpenFile,
            owner.OnRequestClose);

        Assert.Same(owner.OpenFile, vm.OpenFile);
        Assert.True(vm.OpenLogCommand.CanExecute(null));
        vm.OpenLogCommand.Execute(null);
        Assert.Contains(expectedLogPath, launcher.OpenedWithDefaultAppFiles);

        UnexpectedErrorWindow.DetachHandlers(
            vm,
            owner.CopyToClipboardAsync,
            owner.PickSaveReportPathAsync,
            owner.OpenFile,
            owner.OnRequestClose);

        vm.CloseCommand.Execute(null);
        Assert.Equal(0, owner.CloseRequestCount);

        return new WeakReference(owner);
    }

    private static ConstructorInfo AssertPublicConstructor(Type type, Type[] expectedParameterTypes)
    {
        var ctor = type.GetConstructor(
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            types: expectedParameterTypes,
            modifiers: null);
        Assert.NotNull(ctor);
        return ctor!;
    }

    private static void AssertPublicConstructorCount(Type type, int expectedCount)
    {
        var ctors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(expectedCount, ctors.Length);
    }

    private static void AssertNoPublicConstructorWithParameterType(Type type, Type forbiddenParameterType)
    {
        var ctors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.DoesNotContain(
            ctors,
            ctor => ctor.GetParameters().Any(p => p.ParameterType == forbiddenParameterType));
    }

    private static ApplicationCompositionRoot CreateIsolatedCompositionRoot(string tempRoot)
    {
        var storeDir = Path.Combine(tempRoot, "ProjectStore");
        Directory.CreateDirectory(storeDir);

        return new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            Clock = SystemClock.Instance,
            FileSystem = SystemFileSystemService.Instance,
            ProcessLauncher = SystemProcessLauncher.Instance,
            UiDispatcher = ImmediateUiDispatcher.Instance,
            Localization = new LocalizationService("en-US"),
            KeyboardShortcuts = new KeyboardShortcutRegistry(),
            ProjectManagerStore = new ProjectManagerStore(storeDir),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(tempRoot, "productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(tempRoot, "recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(tempRoot, "mod-history.json")),
            UnexpectedErrors = new UnexpectedErrorPresenter(
                uiDispatcher: ImmediateUiDispatcher.Instance,
                clock: SystemClock.Instance,
                openWindow: static _ => false,
                activateWindow: static () => { },
                writeCrashLog: static (_, _) => { }),
            Notifications = new RecordingNotificationService(),
            DialogServiceFactory = static _ => HeadlessDialogService.Instance
        });
    }

    private static Texture2D CreateSyntheticTexture(
        int width,
        int height,
        TextureFormat format,
        ResourceReader imageData,
        long pathId,
        int mipCount = 1)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.m_Name = $"Synthetic_{format}_{pathId}";
        tex.m_PathID = pathId;
        tex.version = new[] { 2021, 3, 0, 1 };
        tex.platform = BuildTarget.StandaloneWindows64;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = format;
        tex.m_MipCount = mipCount;
        tex.image_data = imageData;
        return tex;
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

    private static bool IsBuildOutputPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TempTestDir : IDisposable
    {
        public TempTestDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class TrackingDisposable : IDisposable
    {
        private int _disposeCount;

        public TrackingDisposable(string name)
        {
            Name = name;
        }

        public string Name { get; }

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
        }
    }

    private sealed class RecordingNotificationService : INotificationService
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

    private sealed class RecordingProcessLauncher : IProcessLauncher
    {
        public List<string> OpenedUrls { get; } = new();
        public List<string> OpenedExplorerPaths { get; } = new();
        public List<string> RevealedFiles { get; } = new();
        public List<string> OpenedWithDefaultAppFiles { get; } = new();
        public List<string> LaunchedExecutables { get; } = new();

        public bool OpenUrl(string url)
        {
            OpenedUrls.Add(url);
            return true;
        }

        public bool OpenPathInExplorer(string path)
        {
            OpenedExplorerPaths.Add(path);
            return true;
        }

        public bool RevealFileInExplorer(string filePath)
        {
            RevealedFiles.Add(filePath);
            return true;
        }

        public bool OpenFileWithDefaultApp(string filePath)
        {
            OpenedWithDefaultAppFiles.Add(filePath);
            return true;
        }

        public bool LaunchExecutable(string filePath, IReadOnlyList<string>? arguments = null, string? workingDirectory = null)
        {
            LaunchedExecutables.Add(filePath);
            return true;
        }
    }

    private sealed class UnexpectedErrorCallbackOwner
    {
        private readonly IProcessLauncher _processLauncher;

        public UnexpectedErrorCallbackOwner(IProcessLauncher processLauncher)
        {
            _processLauncher = processLauncher;
            CopyToClipboardAsync = _ => Task.CompletedTask;
            PickSaveReportPathAsync = _ => Task.FromResult<string?>(null);
            OpenFile = path => UnexpectedErrorWindow.OpenLogWithLauncher(_processLauncher, path);
            OnRequestClose = () => CloseRequestCount++;
        }

        public Func<string, Task> CopyToClipboardAsync { get; }
        public Func<string, Task<string?>> PickSaveReportPathAsync { get; }
        public Action<string> OpenFile { get; }
        public Action OnRequestClose { get; }
        public int CloseRequestCount { get; private set; }
    }
}
