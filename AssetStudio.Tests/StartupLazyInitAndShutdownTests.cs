#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Settings;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.BatchExport;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using AssetStudio.Indexing;
using AssetStudio.Models;
using AssetStudio.Processes;
using AssetStudio.ProjectStorage;
using Microsoft.Data.Sqlite;
using Xunit;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class StartupLazyInitAndShutdownTests
{
    private static readonly string PlayerMono2022Fixture =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "Unity", "2022.3", "player-mono"));

    [Fact]
    public void ApplicationCompositionRoot_CtorAndDispose_DoNotEagerlyCreateLazyServices()
    {
        var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance
        });

        try
        {
            Assert.False(root.Scope.IsProjectManagerStoreCreated);
            Assert.False(root.Scope.IsProductivityStoreCreated);
            Assert.False(root.Scope.IsSessionRecoveryCreated);
            Assert.False(root.Scope.IsSettingsCreated);
            Assert.False(GetLazyIsValueCreated(root.Scope, "_externalMiddlewareLazy"));
            Assert.False(GetLazyIsValueCreated(root.Scope, "_projectAnalysisLazy"));
            Assert.False(GetLazyIsValueCreated(root.Scope, "_modHistoryLazy"));
            Assert.False(GetLazyIsValueCreated(root, "_previewProviderRegistryLazy"));
            Assert.Null(root.UpdateCoordinator);
        }
        finally
        {
            root.Dispose();
        }

        Assert.False(root.Scope.IsProjectManagerStoreCreated);
        Assert.False(root.Scope.IsProductivityStoreCreated);
        Assert.False(root.Scope.IsSessionRecoveryCreated);
        Assert.False(root.Scope.IsSettingsCreated);
        Assert.False(GetLazyIsValueCreated(root.Scope, "_externalMiddlewareLazy"));
        Assert.False(GetLazyIsValueCreated(root.Scope, "_projectAnalysisLazy"));
        Assert.False(GetLazyIsValueCreated(root.Scope, "_modHistoryLazy"));
        Assert.False(GetLazyIsValueCreated(root, "_previewProviderRegistryLazy"));
        Assert.Null(root.UpdateCoordinator);
    }

    [Fact]
    public void ShaderPreviewRendererFactory_StartupProbeSkipsDeviceCreationAndFallsBackCleanly()
    {
        var created = new List<ShaderPreviewBackendKind>();
        var d3d11 = new ShaderPreviewBackendRegistration(
            ShaderPreviewBackendKind.Direct3D11,
            "Direct3D 11",
            static () => ShaderPreviewBackendSupport.HardwarePresentation,
            () =>
            {
                created.Add(ShaderPreviewBackendKind.Direct3D11);
                throw new InvalidOperationException("Simulated D3D11 init failure.");
            });
        var vulkan = new ShaderPreviewBackendRegistration(
            ShaderPreviewBackendKind.Vulkan,
            "Vulkan",
            static () => ShaderPreviewBackendSupport.HardwarePresentation,
            () =>
            {
                created.Add(ShaderPreviewBackendKind.Vulkan);
                throw new PlatformNotSupportedException("Simulated Vulkan init failure.");
            });
        var openGl = new ShaderPreviewBackendRegistration(
            ShaderPreviewBackendKind.OpenGL,
            "OpenGL",
            static () => ShaderPreviewBackendSupport.HardwarePresentation,
            () =>
            {
                created.Add(ShaderPreviewBackendKind.OpenGL);
                return new StubPreviewDevice(ShaderPreviewBackendKind.OpenGL, "OpenGL");
            });

        var builtInFactory = new ShaderPreviewRendererFactory();
        _ = builtInFactory.ResolveStartupPreferredBackend();
        _ = builtInFactory.ResolveStartupPreferredBackendName();
        var builtInCache = GetAvailabilityCache(builtInFactory);
        Assert.Empty(builtInCache);

        var fallbackFactory = new ShaderPreviewRendererFactory(
            () => [d3d11, vulkan, openGl],
            static () => null,
            static () => true);

        _ = fallbackFactory.ResolveStartupPreferredBackend();
        Assert.Empty(created);

        using (var device = fallbackFactory.CreateDevice())
        {
            Assert.Equal(ShaderPreviewBackendKind.OpenGL, device.BackendKind);
        }

        Assert.Equal(
            [ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.OpenGL],
            created);

        var allFailOpenGl = openGl with
        {
            CreateDevice = () =>
            {
                created.Add(ShaderPreviewBackendKind.OpenGL);
                throw new InvalidOperationException("Simulated OpenGL init failure.");
            }
        };
        created.Clear();
        var allFailFactory = new ShaderPreviewRendererFactory(
            () => [d3d11, vulkan, allFailOpenGl],
            static () => null,
            static () => true);
        Assert.Throws<PlatformNotSupportedException>(() => allFailFactory.CreateDevice());
        Assert.Equal(
            [ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.OpenGL],
            created);

        var luidFactory = new ShaderPreviewRendererFactory(
            () => [d3d11, vulkan, openGl],
            static () => null,
            static () => true);
        using (var luidDevice = luidFactory.CreateDevice(preferredAdapterLuid: 42))
        {
            Assert.Equal(ShaderPreviewBackendKind.OpenGL, luidDevice.BackendKind);
        }

        var luidCache = GetAvailabilityCache(luidFactory);
        Assert.NotEqual(
            ShaderPreviewBackendSupport.Unavailable,
            luidCache.GetValueOrDefault(ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendSupport.HardwarePresentation));

        var usesBuiltInField = typeof(ShaderPreviewRendererFactory)
            .GetField("_usesBuiltInBackends", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(usesBuiltInField);
        Assert.True((bool)usesBuiltInField.GetValue(builtInFactory)!);
        Assert.False((bool)usesBuiltInField.GetValue(luidFactory)!);
        Assert.Empty(GetAvailabilityCache(builtInFactory));
    }

    [Fact]
    public void PersistentThumbnailCache_DelaysDirectoryAndWriterUntilFirstWrite()
    {
        var tempRoot = CreateTempDir("thumb-lazy");
        try
        {
            var cacheDir = Path.Combine(tempRoot, "thumbs");
            using var cache = new PersistentThumbnailCache(cacheDir);

            Assert.False(Directory.Exists(cacheDir));
            var writerField = typeof(PersistentThumbnailCache).GetField("_writerTask", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(writerField);
            Assert.Null(writerField.GetValue(cache));

            var key = new ThumbnailCacheKey("lazy-proj", "sharedassets0.assets", "sig-1", "asset-1", 1, 128, ThumbnailFitMode.Contain, 1, ThumbnailTransformFlags.None, ThumbnailColorFlags.None);
            cache.EnqueueWrite(key, new ThumbnailMetadataEntry(32, 32, 32, 32), [1, 2, 3, 4]);

            var writerTask = writerField.GetValue(cache) as Task;
            Assert.NotNull(writerTask);
            cache.Dispose();
            Assert.True(Directory.Exists(cacheDir));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void SQLiteIndexCacheAndDecompressedBundleCache_DoNotCreateDirectoriesOnCtor()
    {
        var tempRoot = CreateTempDir("cache-lazy-dirs");
        try
        {
            var sqliteDir = Path.Combine(tempRoot, "sqlite-index");
            var bundleDir = Path.Combine(tempRoot, "decompressed-bundles");

            using var sqlite = new SQLiteProjectIndexCache(sqliteDir);
            var bundles = new DecompressedBundleCache(bundleDir);
            Assert.Equal(Path.GetFullPath(bundleDir), bundles.CacheBaseDirectory);
            Assert.False(Directory.Exists(sqliteDir));
            Assert.False(Directory.Exists(bundleDir));

            var scan = ProjectScanner.ScanFolder(PlayerMono2022Fixture);
            var sig = sqlite.GetFolderSignature(scan);
            using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = PlayerMono2022Fixture };
            manager.LoadFolder(PlayerMono2022Fixture);
            sqlite.SaveIndexCache(PlayerMono2022Fixture, sig, scan, "2022.3", manager.ProjectIndex.Arena, preserveSemanticRelations: false, markIndexingCompleted: true);

            Assert.True(Directory.Exists(sqliteDir));
            Assert.False(Directory.Exists(bundleDir));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void WorkspaceProductivityStore_DoesNotReadDiskUntilFirstAccess()
    {
        var tempRoot = CreateTempDir("productivity-lazy");
        try
        {
            var storePath = Path.Combine(tempRoot, "workspace-productivity.json");
            var seeded = new WorkspaceProductivityStore(storePath);
            seeded.ToggleBookmark("proj-a", "cab:101", "Hero", "Texture2D", "cab", 101);
            seeded.Flush();

            var loadedField = typeof(WorkspaceProductivityStore).GetField("_loaded", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(loadedField);

            var lazyStore = new WorkspaceProductivityStore(storePath);
            Assert.False((bool)loadedField.GetValue(lazyStore)!);

            var bookmarks = lazyStore.GetBookmarks("proj-a");
            Assert.True((bool)loadedField.GetValue(lazyStore)!);
            Assert.Single(bookmarks);
            Assert.Equal("Hero", bookmarks[0].Name);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void ExternalMiddlewareRegistry_CreateDefault_MatchesAllBuiltInModulesDeterministically()
    {
        var registry = ExternalMiddlewareRegistry.CreateDefault();
        var expectedTypes = typeof(ExternalMiddlewareRegistry).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IExternalMiddlewareModule).IsAssignableFrom(t))
            .Select(t => t.FullName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        var actualTypes = registry.Modules
            .Select(m => m.GetType().FullName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(5, actualTypes.Length);
        Assert.Equal(expectedTypes, actualTypes);
    }

    [Fact]
    public void PluginRuntimeManager_InitializesLazilyOnEnableAndDisable()
    {
        var tempRoot = CreateTempDir("plugin-lazy");
        try
        {
            var initializedField = typeof(PluginRuntimeManager).GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic);
            var registryField = typeof(PluginRuntimeManager).GetField("_registry", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(initializedField);
            Assert.NotNull(registryField);

            var emptyDir = Path.Combine(tempRoot, "plugins");
            Directory.CreateDirectory(emptyDir);
            var configPathEnable = Path.Combine(tempRoot, "plugins-enable.json");

            using (var enableManager = new PluginRuntimeManager(
                configurationPath: configPathEnable,
                middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
                includeDefaultDirectories: false,
                includeLegacyDecryptionDirectories: false,
                transientPluginDirectories: [emptyDir]))
            {
                Assert.False((bool)initializedField.GetValue(enableManager)!);
                Assert.Null(registryField.GetValue(enableManager));
                Assert.False(File.Exists(configPathEnable));

                var result = enableManager.EnablePlugin("missing-plugin");
                Assert.False(result.Success);
                Assert.True((bool)initializedField.GetValue(enableManager)!);
                Assert.NotNull(registryField.GetValue(enableManager));
            }

            var configPathDisable = Path.Combine(tempRoot, "plugins-disable.json");
            using (var disableManager = new PluginRuntimeManager(
                configurationPath: configPathDisable,
                middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
                includeDefaultDirectories: false,
                includeLegacyDecryptionDirectories: false,
                transientPluginDirectories: [emptyDir]))
            {
                Assert.False((bool)initializedField.GetValue(disableManager)!);
                Assert.Null(registryField.GetValue(disableManager));

                var result = disableManager.DisablePlugin("missing-plugin");
                Assert.False(result.Success);
                Assert.True((bool)initializedField.GetValue(disableManager)!);
                Assert.NotNull(registryField.GetValue(disableManager));
            }
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void DecryptionHelper_EnsureLocalProfilesAndPluginsLoaded_IsIdempotentAndPreservesRootSeparators()
    {
        var tempRoot = CreateTempDir("decrypt-lazy");
        try
        {
            var normalize = typeof(DecryptionHelper).GetMethod("NormalizeProjectRootKey", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(normalize);

            var currentRoot = Path.GetPathRoot(tempRoot);
            Assert.False(string.IsNullOrEmpty(currentRoot));
            Assert.Equal(currentRoot, (string)normalize.Invoke(null, [currentRoot])!);

            var nested = Path.Combine(tempRoot, "sub");
            Directory.CreateDirectory(nested);
            Assert.Equal(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(nested)),
                (string)normalize.Invoke(null, [nested + Path.DirectorySeparatorChar])!);

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal("/", (string)normalize.Invoke(null, ["/"])!);
            }

            DecryptionHelper.EnsureLocalProfilesAndPluginsLoaded(nested);
            DecryptionHelper.EnsureLocalProfilesAndPluginsLoaded(nested + Path.DirectorySeparatorChar);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void CliStartupIsolation_CommandsSucceedWithValidOutput()
    {
        var tempRoot = CreateTempDir("cli-isolation");
        try
        {
            var batchOut = Path.Combine(tempRoot, "batch-out");

            var (versionExit, versionStdout, versionStderr) = RunCli("--version");
            Assert.True(versionExit == 0, $"--version failed ({versionExit}): {versionStderr}");
            Assert.False(string.IsNullOrWhiteSpace(versionStdout));

            var (helpExit, helpStdout, helpStderr) = RunCli("--help");
            Assert.True(helpExit == 0, $"--help failed ({helpExit}): {helpStderr}");
            Assert.Contains("scan", helpStdout, StringComparison.OrdinalIgnoreCase);

            var (scanExit, scanStdout, scanStderr) = RunCli("scan", PlayerMono2022Fixture, "--format", "json");
            Assert.True(scanExit == 0, $"scan failed ({scanExit}): {scanStderr}");
            using (var scanDoc = JsonDocument.Parse(scanStdout))
            {
                Assert.Equal(JsonValueKind.Object, scanDoc.RootElement.ValueKind);
            }

            var (listExit, listStdout, listStderr) = RunCli("list", PlayerMono2022Fixture, "--format", "json");
            Assert.True(listExit == 0, $"list failed ({listExit}): {listStderr}");
            using (var listDoc = JsonDocument.Parse(listStdout))
            {
                Assert.True(listDoc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array);
            }

            var (batchExit, batchStdout, batchStderr) = RunCli("batch-export", PlayerMono2022Fixture, "--output", batchOut, "--dry-run", "--json");
            Assert.True(batchExit == 0, $"batch-export --dry-run failed ({batchExit}): {batchStderr}");
            using (var batchDoc = JsonDocument.Parse(batchStdout))
            {
                Assert.Equal(JsonValueKind.Object, batchDoc.RootElement.ValueKind);
            }
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void SkiaGraphicsLifecycle_PurgeAllCachesIfUsed_IsSafeNoOpWhenUnused()
    {
        var usedField = typeof(SkiaGraphicsLifecycle).GetField("s_used", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(usedField);

        int previous = (int)usedField.GetValue(null)!;
        try
        {
            usedField.SetValue(null, 0);
            Assert.False(SkiaGraphicsLifecycle.HasUsed);
            SkiaGraphicsLifecycle.PurgeAllCachesIfUsed();
            Assert.False(SkiaGraphicsLifecycle.HasUsed);
        }
        finally
        {
            usedField.SetValue(null, previous);
        }
    }

    [Fact]
    public void ProgressiveTabRestore_AllocatesOnlyActiveScopeAndMaterializesOnActivation()
    {
        var tempRoot = CreateTempDir("progressive-tabs");
        try
        {
            using var env = CreateIsolatedRoot(tempRoot);
            const string projectKey = "prog-tabs-proj";
            var tabContexts = new List<WorkspaceTabContext>();
            for (int i = 1; i <= 5; i++)
            {
                tabContexts.Add(new WorkspaceTabContext
                {
                    TabId = $"tab-{i}",
                    ContentKind = WorkspaceTabContentKind.Asset,
                    Title = $"Asset_{i}",
                    AssetUniqueId = $"sharedassets0.assets:{100 + i}",
                    PathId = 100 + i,
                    AssetType = "Texture2D",
                    AssetTypeId = 28,
                    SerializedFileName = "sharedassets0.assets",
                    ActiveRightTab = WorkspaceRightTab.Preview,
                    ActiveLeftTab = WorkspaceLeftTab.AssetList,
                    SearchQuery = $"query-{i}",
                    IsActive = i == 2
                });
            }

            env.Root.ProductivityStore.SaveProjectWorkspaceTabsState(projectKey, tabContexts, activeTabId: "tab-2");

            using var session = env.Root.CreateProjectSessionScope(new ProjectSessionScopeOptions
            {
                ProjectKey = projectKey,
                ProjectRootPath = PlayerMono2022Fixture,
                IndexCacheDirectory = Path.Combine(tempRoot, "session-cache")
            });
            using var ws = env.Root.CreateWorkspaceScope(session);
            using var mainVm = env.Root.CreateMainWindowViewModel(ws, session);
            var host = new StubWorkspaceTabHost(mainVm, session.AssetsManager, session.SqliteIndexCache, projectKey);
            using var coordinator = new WorkspaceTabCoordinator(host, () => ws, ImmediateUiDispatcher.Instance);

            coordinator.Initialize();

            Assert.Equal(5, ws.Tabs.TabCount);
            Assert.Equal("tab-2", ws.Tabs.ActiveTabId);
            Assert.Single(ws.OpenTabScopes);
            Assert.Equal("tab-2", ws.OpenTabScopes.Single().TabId);

            foreach (var tab in ws.Tabs.Tabs)
            {
                bool expectedMaterialized = string.Equals(tab.TabId, "tab-2", StringComparison.OrdinalIgnoreCase);
                Assert.Equal(expectedMaterialized, tab.IsMaterialized);
            }

            Assert.True(ws.Tabs.ActivateTab("tab-4"));

            var tab4 = ws.Tabs.Tabs.Single(t => t.TabId == "tab-4");
            var tab4Context = tab4.ToContext();
            Assert.True(tab4.IsMaterialized);
            Assert.Equal("Asset_4", tab4.Title);
            Assert.Equal("sharedassets0.assets:104", tab4Context.AssetUniqueId);
            Assert.Equal("query-4", tab4Context.SearchQuery);
            Assert.Contains(ws.OpenTabScopes, s => s.TabId == "tab-4");
            Assert.Equal(2, ws.OpenTabScopes.Count);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public async Task RestoreSessionsProgressivelyAsync_DefersInactiveSessionsAndMaterializesOnDemand()
    {
        var tempRoot = CreateTempDir("progressive-sessions");
        try
        {
            using var env = CreateIsolatedRoot(tempRoot);
            var entries = new List<SessionRecoveryEntry>();
            for (int s = 1; s <= 3; s++)
            {
                var tabs = new List<WorkspaceTabContext>();
                for (int t = 1; t <= 4; t++)
                {
                    tabs.Add(new WorkspaceTabContext
                    {
                        TabId = $"s{s}-t{t}",
                        ContentKind = WorkspaceTabContentKind.Asset,
                        Title = $"S{s}_Asset_{t}",
                        AssetUniqueId = $"sharedassets0.assets:{s * 1000 + t}",
                        PathId = s * 1000 + t,
                        AssetType = "Texture2D",
                        AssetTypeId = 28,
                        SerializedFileName = "sharedassets0.assets",
                        ActiveRightTab = WorkspaceRightTab.Preview,
                        ActiveLeftTab = WorkspaceLeftTab.AssetList,
                        IsActive = t == 1
                    });
                }

                entries.Add(new SessionRecoveryEntry
                {
                    SessionId = $"sess-{s}",
                    ProjectKey = $"prog-sess-{s}",
                    ProjectId = $"proj-{s}",
                    ProjectName = $"Project {s}",
                    ProjectRootPath = PlayerMono2022Fixture,
                    OpenLoadPaths = [PlayerMono2022Fixture],
                    IsLazyMode = true,
                    SessionOrder = s - 1,
                    IsActive = s == 1,
                    ActiveTabId = $"s{s}-t1",
                    OpenTabs = tabs
                });
            }

            var snapshot = new MultiSessionRecoverySnapshot
            {
                SchemaVersion = 1,
                CapturedUtc = DateTime.UtcNow,
                ActiveSessionId = "sess-1",
                IsCleanShutdown = false,
                Sessions = entries
            }.Normalize();

            using var wsTemp = env.Root.CreateWorkspaceScope();
            using var assetList = new AssetListViewModel();
            using var locVm = new LocalizationViewModel(env.Root.Localization, env.Root.KeyboardShortcuts);
            using var coordinator = new SessionRecoveryCoordinator(
                env.Root.SessionRecovery,
                wsTemp.SessionRecovery,
                wsTemp.Layout,
                assetList,
                locVm);

            ProjectSessionScopeOptions BuildOptions(SessionRecoveryEntry e) => new()
            {
                ProjectKey = e.ProjectKey,
                ProjectRootPath = e.ProjectRootPath,
                IsLazyMode = e.IsLazyMode,
                IndexCacheDirectory = Path.Combine(tempRoot, $"cache-{e.ProjectKey}")
            };

            var restored = await coordinator.RestoreSessionsProgressivelyAsync(
                env.Root.ProjectSessionRegistry,
                snapshot,
                BuildOptions);

            Assert.Single(restored);
            Assert.Single(env.Root.ProjectSessionRegistry.Sessions);
            Assert.Single(restored[0].Workspace.OpenTabScopes);
            Assert.Equal("s1-t1", restored[0].Workspace.OpenTabScopes.Single().TabId);
            Assert.Equal(2, coordinator.DeferredSessions.Count);
            Assert.False(Directory.Exists(Path.Combine(tempRoot, "cache-prog-sess-2")));
            Assert.False(Directory.Exists(Path.Combine(tempRoot, "cache-prog-sess-3")));

            var session2 = coordinator.MaterializeDeferredSession("sess-2", env.Root.ProjectSessionRegistry, BuildOptions, activate: false);
            Assert.NotNull(session2);
            Assert.Single(coordinator.DeferredSessions);
            Assert.Equal(2, env.Root.ProjectSessionRegistry.Sessions.Count);

            var session3 = coordinator.ActivateOrMaterializeSession("prog-sess-3", env.Root.ProjectSessionRegistry, BuildOptions);
            Assert.NotNull(session3);
            Assert.Empty(coordinator.DeferredSessions);
            Assert.Equal(3, env.Root.ProjectSessionRegistry.Sessions.Count);
            Assert.Same(session3, env.Root.ProjectSessionRegistry.ActiveSession);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void PersistentThumbnailCache_ImmediateDisposePersistsAllWritesWithoutWalResiduals()
    {
        var tempRoot = CreateTempDir("thumb-shutdown");
        try
        {
            var cacheDir = Path.Combine(tempRoot, "thumbs");
            var payload = new byte[2048];
            Array.Fill(payload, (byte)0x3C);

            using (var cache = new PersistentThumbnailCache(cacheDir))
            {
                for (int i = 0; i < 10; i++)
                {
                    var key = new ThumbnailCacheKey("proj-t", "sharedassets0.assets", "sig-t", $"t-{i}", 1, 256, ThumbnailFitMode.Contain, 1, ThumbnailTransformFlags.None, ThumbnailColorFlags.None);
                    cache.EnqueueWrite(key, new ThumbnailMetadataEntry(64, 64, 64, 64), payload);
                }
            }

            Assert.Empty(FindWalShmFiles(cacheDir));

            using (var reopened = new PersistentThumbnailCache(cacheDir))
            {
                for (int i = 0; i < 10; i++)
                {
                    var key = new ThumbnailCacheKey("proj-t", "sharedassets0.assets", "sig-t", $"t-{i}", 1, 256, ThumbnailFitMode.Contain, 1, ThumbnailTransformFlags.None, ThumbnailColorFlags.None);
                    Assert.True(reopened.TryRead(key, out var record));
                    Assert.NotNull(record);
                    Assert.Equal(payload.Length, record.CompressedBytes.Length);
                }
            }

            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(cacheDir, "thumbnails.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM ThumbnailEntries;";
            Assert.Equal(10L, Convert.ToInt64(cmd.ExecuteScalar()));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void SQLiteProjectIndexCache_ImmediatePrepareAndDispose_PersistsPreviewAndSemanticWritesAndUnlocks()
    {
        var tempRoot = CreateTempDir("sqlite-shutdown");
        try
        {
            var projDir = Path.Combine(tempRoot, "project");
            var cacheDir = Path.Combine(tempRoot, "cache");
            CopyDirectory(PlayerMono2022Fixture, projDir);

            var scan = ProjectScanner.ScanFolder(projDir);
            string sig;
            using (var cache = new SQLiteProjectIndexCache(cacheDir))
            {
                sig = cache.GetFolderSignature(scan);
                using var manager = new AssetsManager { LazyLoading = true, ProjectRoot = projDir };
                manager.LoadFolder(projDir);
                cache.SaveIndexCache(projDir, sig, scan, "2022.3", manager.ProjectIndex.Arena, preserveSemanticRelations: false, markIndexingCompleted: true);

                var previewBytes = new byte[128 * 1024];
                Array.Fill(previewBytes, (byte)0x55);
                for (int i = 0; i < 10; i++)
                {
                    cache.EnqueuePreviewCachePayload(projDir, sig, $"asset-{i}", "thumb", 1, "256", previewBytes, payloadHash: null);
                }

                var semanticDelta = new SemanticAssetRelations();
                semanticDelta.SourceFiles.Add(new SemanticSourceFileEntry("sharedassets0.assets", "sharedassets0.assets", "2022.3", 1));
                semanticDelta.AssetEdges.Add(new SemanticAssetEdgeRelation(
                    "sharedassets0.assets:10",
                    "Reference",
                    "slot0",
                    0,
                    "sharedassets0.assets:20",
                    1,
                    10,
                    1,
                    20,
                    isResolved: true));
                cache.EnqueueLazySemanticUpsert(projDir, sig, semanticDelta);

                cache.PrepareForShutdown();
            }

            Assert.Empty(FindWalShmFiles(cacheDir));

            var movedCacheDir = cacheDir + "_moved";
            Directory.Move(cacheDir, movedCacheDir);

            using (var verify = new SQLiteProjectIndexCache(movedCacheDir))
            {
                Assert.Equal(10, verify.GetPreviewCacheStats(projDir).EntryCount);
                var dbPath = Directory.GetFiles(movedCacheDir, "*.db").Single();
                using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString());
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM AssetEdges WHERE SourceAssetUniqueID = 'sharedassets0.assets:10' AND TargetAssetUniqueID = 'sharedassets0.assets:20';";
                var edgeCount = Convert.ToInt64(cmd.ExecuteScalar());
                Assert.Equal(1, edgeCount);
            }

            Directory.Delete(movedCacheDir, recursive: true);
            Assert.False(Directory.Exists(movedCacheDir));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public async Task SessionRecoveryAndCompositionRoot_PersistCheckpointOnDisposeAndGateCleanShutdown()
    {
        var tempRoot = CreateTempDir("recovery-shutdown");
        try
        {
            var recoveryPath = Path.Combine(tempRoot, "session-recovery.json");
            const string marker = "queued-shutdown-marker";
            using (var recovery = new SessionRecoveryService(recoveryPath))
            {
                await recovery.BeginSessionAsync(PlayerMono2022Fixture, "TestProj");
                recovery.ScheduleCheckpoint(st => st.ActiveSearchQuery = marker, debounceMilliseconds: 5000);
            }

            Assert.True(File.Exists(recoveryPath));
            var json = File.ReadAllText(recoveryPath);
            Assert.Contains(marker, json, StringComparison.Ordinal);

            var sharedRecoveryPath = Path.Combine(tempRoot, "shared-recovery.json");
            using (var sharedRecovery = new SessionRecoveryService(sharedRecoveryPath))
            {
                sharedRecovery.BeginSession("proj-shared", "id-1", "Shared", PlayerMono2022Fixture);
                using (var nonExitRoot = new ApplicationCompositionRoot(new ApplicationCompositionOptions
                {
                    UiDispatcher = ImmediateUiDispatcher.Instance,
                    SessionRecovery = sharedRecovery
                }))
                {
                    _ = nonExitRoot.SessionRecovery;
                }

                var afterNonExit = File.ReadAllText(sharedRecoveryPath);
                Assert.Contains("\"isCleanShutdown\": false", afterNonExit, StringComparison.OrdinalIgnoreCase);

                var exitRoot = new ApplicationCompositionRoot(new ApplicationCompositionOptions
                {
                    UiDispatcher = ImmediateUiDispatcher.Instance,
                    SessionRecovery = sharedRecovery
                });
                _ = exitRoot.SessionRecovery;
                exitRoot.ShutdownForApplicationExit();
            }

            var afterExit = File.ReadAllText(sharedRecoveryPath);
            Assert.Contains("\"isCleanShutdown\": true", afterExit, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void BatchExportManifestJournal_ImmediateDisposeFlushesPendingEntries()
    {
        var tempRoot = CreateTempDir("journal-shutdown");
        try
        {
            var manifestPath = Path.Combine(tempRoot, "manifest.json");
            using (var journal = new BatchExportManifestJournal(manifestPath, "fp-test", resetExistingJournal: true))
            {
                journal.Append(new BatchExportManifestEntry
                {
                    SourceKey = "sharedassets0.assets:1",
                    SerializedFileName = "sharedassets0.assets",
                    PathId = 1,
                    AssetType = "Texture2D",
                    AssetName = "TexA",
                    OutputRelativePath = "Textures/TexA.png",
                    Status = BatchEntryStatus.Exported
                });
                journal.Append(new BatchExportManifestEntry
                {
                    SourceKey = "sharedassets0.assets:2",
                    SerializedFileName = "sharedassets0.assets",
                    PathId = 2,
                    AssetType = "TextAsset",
                    AssetName = "Notes",
                    OutputRelativePath = "Text/Notes.txt",
                    Status = BatchEntryStatus.Exported
                });
            }

            var replayed = new BatchExportManifest
            {
                OptionsFingerprint = "fp-test"
            };
            int count = BatchExportManifestJournal.TryReplayInto(manifestPath, replayed);
            Assert.Equal(2, count);
            Assert.Equal(2, replayed.Entries.Count);
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public async Task VulkanPipelineCacheStorage_QueueWriteAndFlushPendingWritesAsync_PersistsAtomically()
    {
        var tempRoot = CreateTempDir("vulkan-cache-flush");
        try
        {
            var cachePath = Path.Combine(tempRoot, "pipeline.cache");
            var expected = new byte[4096];
            for (int i = 0; i < expected.Length; i++)
            {
                expected[i] = (byte)((i * 31) & 0xFF);
            }

            VulkanPipelineCacheStorage.QueueWrite(expected, cachePath);
            await VulkanPipelineCacheStorage.FlushPendingWritesAsync();

            Assert.True(File.Exists(cachePath));
            Assert.Equal(expected, File.ReadAllBytes(cachePath));
            Assert.Empty(Directory.GetFiles(tempRoot, "*.tmp"));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void ManagedChildProcessRegistry_RegisterAndKillAll_TerminatesChildPromptly()
    {
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 30 127.0.0.1 >nul",
                UseShellExecute = false,
                CreateNoWindow = true
            }
            : new ProcessStartInfo
            {
                FileName = "sleep",
                Arguments = "30",
                UseShellExecute = false,
                CreateNoWindow = true
            };

        using var proc = Process.Start(startInfo);
        Assert.NotNull(proc);
        try
        {
            using var lease = ManagedChildProcessRegistry.Register(proc);
            Assert.True(ManagedChildProcessRegistry.ActiveCount >= 1);

            ManagedChildProcessRegistry.KillAll();

            Assert.True(proc.WaitForExit(5000));
            Assert.Equal(0, ManagedChildProcessRegistry.ActiveCount);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
            }
            catch
            {
            }
        }
    }

    private static IsolatedCompositionEnv CreateIsolatedRoot(string rootTempDir)
    {
        var pmCache = new SQLiteProjectIndexCache(Path.Combine(rootTempDir, "pm-index-cache"));
        var analysis = new ProjectAnalysisService(Path.Combine(rootTempDir, "analysis"));
        var pmStore = new ProjectManagerStore(Path.Combine(rootTempDir, "pm"), pmCache, analysis);
        var prodStore = new WorkspaceProductivityStore(Path.Combine(rootTempDir, "workspace-productivity.json"));
        var recovery = new SessionRecoveryService(Path.Combine(rootTempDir, "session-recovery.json"));
        var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = pmStore,
            ProductivityStore = prodStore,
            SessionRecovery = recovery,
            ProjectAnalysis = analysis
        });
        return new IsolatedCompositionEnv(root, pmCache);
    }

    private static bool GetLazyIsValueCreated(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var lazy = field.GetValue(target);
        Assert.NotNull(lazy);
        var prop = lazy.GetType().GetProperty("IsValueCreated", BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(prop);
        return (bool)prop.GetValue(lazy)!;
    }

    private static ConcurrentDictionary<ShaderPreviewBackendKind, ShaderPreviewBackendSupport> GetAvailabilityCache(
        ShaderPreviewRendererFactory factory)
    {
        var field = typeof(ShaderPreviewRendererFactory).GetField("_availabilityCache", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (ConcurrentDictionary<ShaderPreviewBackendKind, ShaderPreviewBackendSupport>)field.GetValue(factory)!;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] args)
    {
        var cliExe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "AssetStudio.CLI.exe" : "AssetStudio.CLI");
        var cliDll = Path.Combine(AppContext.BaseDirectory, "AssetStudio.CLI.dll");

        ProcessStartInfo psi;
        if (File.Exists(cliExe))
        {
            psi = new ProcessStartInfo { FileName = cliExe };
        }
        else
        {
            Assert.True(File.Exists(cliDll), $"AssetStudio.CLI.dll not found under {AppContext.BaseDirectory}");
            psi = new ProcessStartInfo { FileName = "dotnet" };
            psi.ArgumentList.Add(cliDll);
        }

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        Task.WaitAll(stdoutTask, stderrTask);
        return (proc.ExitCode, stdoutTask.Result, stderrTask.Result);
    }

    private static string[] FindWalShmFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return Array.Empty<string>();
        }

        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"assetstudio-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
        {
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var sub in Directory.EnumerateDirectories(src))
        {
            CopyDirectory(sub, Path.Combine(dst, Path.GetFileName(sub)));
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class IsolatedCompositionEnv : IDisposable
    {
        public IsolatedCompositionEnv(ApplicationCompositionRoot root, SQLiteProjectIndexCache pmCache)
        {
            Root = root;
            PmCache = pmCache;
        }

        public ApplicationCompositionRoot Root { get; }
        public SQLiteProjectIndexCache PmCache { get; }

        public void Dispose()
        {
            Root.Dispose();
            PmCache.Dispose();
        }
    }

    private sealed class StubPreviewDevice(ShaderPreviewBackendKind backendKind, string backendName) : IShaderPreviewDevice
    {
        private int _nextId = 1;

        public string BackendName => backendName;
        public ShaderPreviewBackendKind BackendKind => backendKind;
        public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true);

        public IDisposable EnterContextScope() => NoopScope.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => new(_nextId++);
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(_nextId++);
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => Array.Empty<byte>();
        public void Dispose() { }

        private sealed class NoopScope : IDisposable
        {
            public static readonly NoopScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class StubWorkspaceTabHost : IWorkspaceTabHost
    {
        private readonly string _projectKey;
        private int _leftTabIndex;
        private int _rightTabIndex;
        private string _searchBoxText = string.Empty;
        private AssetItem? _selectedAsset;
        private GameObjectNode? _selectedSceneNode;

        public StubWorkspaceTabHost(MainWindowViewModel viewModel, AssetsManager assetsManager, SQLiteProjectIndexCache sqliteCache, string projectKey)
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
        public IReadOnlyList<AssetItem> EagerExportableAssets => Array.Empty<AssetItem>();
        public IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes => Array.Empty<GameObjectNode>();
        public bool HasExplicitAssetContextItem => _selectedAsset != null;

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
    }
}
