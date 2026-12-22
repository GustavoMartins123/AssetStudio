#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;
using Matrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;
using Quaternion = System.Numerics.Quaternion;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class RefactoredSystemStressAndSoakTests
{
    private const string Fixture60005RelativePath = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture70000RelativePath = "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture";
    private const string Fixture60005Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60005TextAssetPathId = 6536223139857824099L;
    private const long Fixture60005MaterialPathId = -7825535138539257437L;
    private const long Fixture60005TexRgbaPathId = -8534923478801789395L;

    private const long MiB = 1024L * 1024L;
    private static readonly TimeSpan AsyncTimeout = TimeSpan.FromSeconds(15);

    private readonly ITestOutputHelper _output;

    public RefactoredSystemStressAndSoakTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task RepeatedProjectOpenClose_SixteenCycles_BoundsMemoryLohHandlesAndUnlocksFoldersImmediately()
    {
        string[] fixtures =
        [
            UnityFixtureCorpus.File(Fixture70000RelativePath),
            UnityFixtureCorpus.File(Fixture60005RelativePath)
        ];

        using var temp = new TempTestDir("project-open-close");

        try
        {
            for (int warm = 0; warm < 2; warm++)
            {
                await RunProjectOpenCloseCycleAsync(temp.Root, fixtures[warm % fixtures.Length], warm - 2);
            }

            ResourceSnapshot baseline = ResourceSnapshot.Capture();
            ResourceSnapshot peak = baseline;

            const int cycles = 16;
            for (int cycle = 0; cycle < cycles; cycle++)
            {
                await RunProjectOpenCloseCycleAsync(temp.Root, fixtures[cycle % fixtures.Length], cycle);

                if ((cycle + 1) % 4 == 0)
                {
                    peak = peak.MaxWith(ResourceSnapshot.Capture());
                }
            }

            ResourceSnapshot final = ResourceSnapshot.Capture();
            LogSnapshotTransition("project-open-close (16 cycles)", baseline, peak, final);

            AssertBoundedGrowth("project-open-close", baseline, final, maxHeapDeltaBytes: 32 * MiB, maxLohDeltaBytes: 24 * MiB, maxWorkingSetDeltaBytes: 192 * MiB, maxHandleDelta: 48);
            Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Root));
        }
        finally
        {
            await CleanupSharedStateAsync();
        }
    }

    [Fact]
    public async Task RapidTabSwitching_SeventyTwoSwitchesAcrossLiveContexts_ZeroRacesOrStaleContamination()
    {
        string fixturePath = UnityFixtureCorpus.File(Fixture60005RelativePath);
        using var temp = new TempTestDir("rapid-tab-switch");

        try
        {
            using var store = new ProjectManagerStore(Path.Combine(temp.Root, "projects"));
            using var recovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json"));
            using var root = CreateIsolatedCompositionRoot(temp.Root, store, recovery);
            string projectDir = Path.Combine(temp.Root, "project");
            string cacheDir = Path.Combine(temp.Root, "cache");
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(cacheDir);
            string localFixture = Path.Combine(projectDir, "fixture.bundle");
            File.Copy(fixturePath, localFixture);

            await using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
            {
                ProjectKey = "rapid-tab-stress",
                ProjectRootPath = projectDir,
                IndexCacheDirectory = cacheDir,
                IsLazyMode = true
            });
            session.AssetsManager.LoadFiles(localFixture);
            var handles = session.AssetsManager.ProjectIndex.GetHandles().ToArray();
            Assert.NotEmpty(handles);

            var textureItem = new AssetItem(handles.First(h => h.Type == ClassIDType.Texture2D));
            var meshItem = new AssetItem(handles.First(h => h.Type == ClassIDType.Mesh));
            var audioItem = new AssetItem(handles.First(h => h.Type == ClassIDType.AudioClip));
            var sceneObjects = session.AssetsManager.assetsFileList
                .SelectMany(f => MaterializeAndCollectSceneRoots(session.AssetsManager, f))
                .ToList();
            var sceneSnapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(session.AssetsManager.assetsFileList, "TabStressScene");

            using var workspace = root.CreateWorkspaceScope(projectSession: session);
            using var vm = root.CreateMainWindowViewModel(workspace, session);
            vm.AssetList.EagerExportableAssets = new List<AssetItem> { textureItem, meshItem, audioItem };
            vm.SceneHierarchy.SetLazySceneRoots(
                [
                    new GameObjectNode
                    {
                        Name = sceneSnapshot.SceneTitle,
                        IsLazySceneRoot = true,
                        LazyScene = new LazySceneDescriptor
                        {
                            Name = sceneSnapshot.SceneTitle,
                            SerializedFileName = session.AssetsManager.assetsFileList[0].fileName,
                            OriginalPath = localFixture,
                            ScenePath = localFixture
                        }
                    }
                ],
                realGeometrySceneCount: 1);

            var host = new StressWorkspaceTabHost(vm, session, workspace);
            using var tabCoordinator = new WorkspaceTabCoordinator(host, () => workspace, ImmediateUiDispatcher.Instance);
            host.Coordinator = tabCoordinator;
            host.SceneSnapshot = sceneSnapshot;
            tabCoordinator.Initialize();

            WorkspaceTabItemViewModel textureTab = vm.WorkspaceTabs.ActiveTab!;
            host.SelectedLeftTabIndex = (int)WorkspaceLeftTab.AssetList;
            host.SelectedRightTabIndex = (int)WorkspaceRightTab.Preview;
            host.SearchBoxText = "tex_alpha";
            host.SelectAssetItemInList(textureItem, scrollIntoView: false);
            tabCoordinator.OnAssetSelected(textureItem);
            vm.PreviewSession.ShowTextPreview($"Texture:{textureItem.Name}", PreviewSurfaceKind.Texture, textureItem, truncate: false);

            WorkspaceTabItemViewModel meshTab = vm.WorkspaceTabs.OpenNewTab(new WorkspaceTabContext
            {
                Title = "MeshInspect",
                AssetUniqueId = meshItem.UniqueID,
                PathId = meshItem.PathID,
                AssetType = ClassIDType.Mesh.ToString(),
                AssetTypeId = (int)ClassIDType.Mesh,
                SerializedFileName = meshItem.SourceFile?.fileName ?? "fixture",
                ActiveLeftTab = WorkspaceLeftTab.AssetList,
                ActiveRightTab = WorkspaceRightTab.Dump,
                SearchQuery = "mesh_beta"
            });
            host.SelectedLeftTabIndex = (int)WorkspaceLeftTab.AssetList;
            host.SelectedRightTabIndex = (int)WorkspaceRightTab.Dump;
            host.SearchBoxText = "mesh_beta";
            host.SelectAssetItemInList(meshItem, scrollIntoView: false);
            tabCoordinator.OnAssetSelected(meshItem);

            var sceneState = new WorkspaceTabScene3DState
            {
                SceneTitle = sceneSnapshot.SceneTitle,
                SceneSerializedFileName = session.AssetsManager.assetsFileList[0].fileName,
                SceneSourcePath = localFixture,
                EntireScene = true,
                HasCameraPose = true,
                CameraPosX = 4.5f,
                CameraPosY = 2.25f,
                CameraPosZ = -9.0f,
                CameraYaw = 0.75f,
                CameraPitch = -0.2f,
                EnableShadows = true,
                EnableSkybox = false,
                IsWalkModeEnabled = true
            };
            WorkspaceTabItemViewModel sceneTab = vm.WorkspaceTabs.OpenNewTab(new WorkspaceTabContext
            {
                Title = "Scene3DTab",
                ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
                ActiveRightTab = WorkspaceRightTab.Preview,
                SearchQuery = "scene_gamma",
                Scene3DState = sceneState.Clone()
            });
            host.CameraPose = new WorkspaceTabCameraPose(new NumericsVector3(4.5f, 2.25f, -9.0f), 0.75f, -0.2f);
            host.HasCameraPose = true;
            host.SelectedLeftTabIndex = (int)WorkspaceLeftTab.SceneHierarchy;
            host.SelectedRightTabIndex = (int)WorkspaceRightTab.Preview;
            host.SearchBoxText = "scene_gamma";
            vm.Scene3DPreview.LoadSnapshot(sceneSnapshot, raiseFiltersChanged: false);
            vm.Scene3DPreview.IsWalkModeEnabled = true;
            tabCoordinator.OnScene3DOpened(sceneState, sceneSnapshot.SceneTitle);

            WorkspaceTabItemViewModel mediaTab = vm.WorkspaceTabs.OpenNewTab(new WorkspaceTabContext
            {
                Title = "MediaTab",
                AssetUniqueId = audioItem.UniqueID,
                PathId = audioItem.PathID,
                AssetType = ClassIDType.AudioClip.ToString(),
                AssetTypeId = (int)ClassIDType.AudioClip,
                SerializedFileName = audioItem.SourceFile?.fileName ?? "fixture",
                ActiveLeftTab = WorkspaceLeftTab.AssetList,
                ActiveRightTab = WorkspaceRightTab.Preview,
                SearchQuery = "audio_delta"
            });
            host.SelectedLeftTabIndex = (int)WorkspaceLeftTab.AssetList;
            host.SelectedRightTabIndex = (int)WorkspaceRightTab.Preview;
            host.SearchBoxText = "audio_delta";
            host.SelectAssetItemInList(audioItem, scrollIntoView: false);
            tabCoordinator.OnAssetSelected(audioItem);

            Assert.NotEmpty(sceneObjects);
            Assert.Equal(4, vm.WorkspaceTabs.TabCount);

            WorkspaceTabItemViewModel[] tabs = [textureTab, meshTab, sceneTab, mediaTab];
            string[] expectedSearches = ["tex_alpha", "mesh_beta", "scene_gamma", "audio_delta"];
            AssetItem?[] expectedAssets = [textureItem, meshItem, null, audioItem];
            int[] expectedLeftTabs =
            [
                (int)WorkspaceLeftTab.AssetList,
                (int)WorkspaceLeftTab.AssetList,
                (int)WorkspaceLeftTab.SceneHierarchy,
                (int)WorkspaceLeftTab.AssetList
            ];
            int[] expectedRightTabs =
            [
                (int)WorkspaceRightTab.Preview,
                (int)WorkspaceRightTab.Dump,
                (int)WorkspaceRightTab.Preview,
                (int)WorkspaceRightTab.Preview
            ];
            var expectedSceneCameraPose = new WorkspaceTabCameraPose(new NumericsVector3(4.5f, 2.25f, -9.0f), 0.75f, -0.2f);

            for (int w = 0; w < 8; w++)
            {
                Assert.True(vm.WorkspaceTabs.ActivateTab(tabs[w % tabs.Length]));
            }

            ResourceSnapshot baseline = ResourceSnapshot.Capture();
            int suspendBefore = host.SuspendCount;
            int resumeBefore = host.ResumeCount;

            const int switchCount = 72;
            for (int i = 0; i < switchCount; i++)
            {
                int targetIdx = (i % 6 == 5)
                    ? (i / 2) % tabs.Length
                    : (i + 1) % tabs.Length;
                if (ReferenceEquals(vm.WorkspaceTabs.ActiveTab, tabs[targetIdx]))
                {
                    targetIdx = (targetIdx + 1) % tabs.Length;
                }

                Assert.True(vm.WorkspaceTabs.ActivateTab(tabs[targetIdx]));
                Assert.Same(tabs[targetIdx], vm.WorkspaceTabs.ActiveTab);
                Assert.Equal(expectedSearches[targetIdx], host.SearchBoxText);
                Assert.Equal(expectedLeftTabs[targetIdx], host.SelectedLeftTabIndex);
                Assert.Equal(expectedRightTabs[targetIdx], host.SelectedRightTabIndex);

                if (targetIdx == 2)
                {
                    Assert.NotNull(tabCoordinator.ActiveScene3DTabState);
                    Assert.Equal("TabStressScene", tabCoordinator.ActiveScene3DTabState!.SceneTitle);
                    Assert.True(tabCoordinator.ActiveScene3DTabState.IsWalkModeEnabled);
                    Assert.True(vm.Scene3DPreview.IsWalkModeEnabled);
                    Assert.True(host.HasCameraPose);
                    Assert.Equal(expectedSceneCameraPose, host.CameraPose);
                    Assert.Null(host.SelectedAsset);
                }
                else
                {
                    Assert.Null(tabCoordinator.ActiveScene3DTabState);
                    Assert.False(vm.Scene3DPreview.IsWalkModeEnabled);
                    Assert.False(host.HasCameraPose);
                    Assert.NotNull(host.SelectedAsset);
                    Assert.Equal(expectedAssets[targetIdx]!.PathID, host.SelectedAsset!.PathID);
                }
            }

            int suspendDelta = host.SuspendCount - suspendBefore;
            int resumeDelta = host.ResumeCount - resumeBefore;
            Assert.Equal(switchCount, suspendDelta);
            Assert.True(resumeDelta > 0, $"Expected hidden-tab preview resume invocations > 0, got {resumeDelta}.");

            vm.WorkspaceTabs.CloseTab(mediaTab);
            vm.WorkspaceTabs.CloseTab(sceneTab);
            vm.WorkspaceTabs.CloseTab(meshTab);
            Assert.Equal(1, vm.WorkspaceTabs.TabCount);

            tabCoordinator.Teardown();
            vm.Dispose();
            workspace.Dispose();
            await session.DisposeAsync();
            root.Dispose();
            await CleanupSharedStateAsync();

            ResourceSnapshot final = ResourceSnapshot.Capture();
            LogSnapshotTransition("rapid-tab-switch (72 switches)", baseline, final, final);
            AssertBoundedGrowth("rapid-tab-switch", baseline, final, maxHeapDeltaBytes: 24 * MiB, maxLohDeltaBytes: 16 * MiB, maxWorkingSetDeltaBytes: 160 * MiB, maxHandleDelta: 32);
        }
        finally
        {
            await CleanupSharedStateAsync();
        }
    }

    [Fact]
    public async Task RapidPreviewSwitching_SixtyFourMixedRealAssetSwitches_LatestWinsAndResourcesPlateau()
    {
        string fixture7Path = UnityFixtureCorpus.File(Fixture70000RelativePath);
        string fixture6Path = UnityFixtureCorpus.File(Fixture60005RelativePath);

        using var mgr7 = new AssetsManager { LazyLoading = true };
        using var mgr6 = new AssetsManager { LazyLoading = true };
        mgr7.LoadFiles(fixture7Path);
        mgr6.LoadFiles(fixture6Path);

        var handles7 = mgr7.ProjectIndex.GetHandles().ToArray();
        var handles6 = mgr6.ProjectIndex.GetHandles().ToArray();

        var managedTexHandle = handles6.FirstOrDefault(h => h.PathID == Fixture60005TexRgbaPathId)
            ?? handles7.First(h => h.Type == ClassIDType.Texture2D);
        var texAsset = Assert.IsType<Texture2D>((managedTexHandle == handles6.FirstOrDefault(h => h.PathID == Fixture60005TexRgbaPathId) ? mgr6 : mgr7).ResolveHandle(managedTexHandle));
        var meshHandle = handles7.First(h => h.Type == ClassIDType.Mesh);
        var meshAsset = Assert.IsType<Mesh>(mgr7.ResolveHandle(meshHandle));
        var audioHandle = handles7.First(h => h.Type == ClassIDType.AudioClip);
        var audioAsset = Assert.IsType<AudioClip>(mgr7.ResolveHandle(audioHandle));
        var materialHandle = handles7.First(h => h.Type == ClassIDType.Material && h.Name == "fixture_mat");
        var materialAsset = Assert.IsType<Material>(mgr7.ResolveHandle(materialHandle));
        var shaderHandle = handles7.First(h => h.Type == ClassIDType.Shader);
        var shaderAsset = Assert.IsType<Shader>(mgr7.ResolveHandle(shaderHandle));

        var mixedAssets = new (AssetHandle Handle, AssetStudio.Object Obj)[]
        {
            (managedTexHandle, texAsset),
            (meshHandle, meshAsset),
            (audioHandle, audioAsset),
            (materialHandle, materialAsset),
            (shaderHandle, shaderAsset)
        };

        var createdDevices = new ConcurrentBag<CountingMockGpuDevice>();
        using var devicePool = new SharedPreviewDevicePool(
            deviceFactory: _ =>
            {
                var dev = new CountingMockGpuDevice();
                createdDevices.Add(dev);
                return dev;
            },
            isAvailableProbe: static () => true,
            preferredBackendProbe: static () => ShaderPreviewBackendKind.Direct3D11,
            preferredBackendNameProbe: static () => "Tracking D3D11");

        var pooledCreatedDevices = new ConcurrentBag<CountingMockGpuDevice>();
        using var pooledDevicePool = new SharedPreviewDevicePool(
            deviceFactory: _ =>
            {
                var dev = new CountingMockGpuDevice();
                pooledCreatedDevices.Add(dev);
                return dev;
            },
            isAvailableProbe: static () => true,
            preferredBackendProbe: static () => ShaderPreviewBackendKind.Direct3D11,
            preferredBackendNameProbe: static () => "Tracking D3D11");

        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var lifecycle = new PreviewLifecycleCoordinator();
        using var pooledLifecycle = new PreviewLifecycleCoordinator();
        using var previewVm = new PreviewSessionViewModel(static a => a());
        var runner = new PreviewPipelineRunner(registry, lifecycle, sharedDevicePool: devicePool);
        var host = new PreviewSessionSurfaceHost(previewVm);
        var pooledRegistry = new PreviewProviderRegistry();
        pooledRegistry.Register(new PooledDeviceExerciseProvider());
        var pooledRunner = new PreviewPipelineRunner(pooledRegistry, pooledLifecycle, sharedDevicePool: pooledDevicePool);
        var pooledHost = new PreviewSessionSurfaceHost(previewVm);

        try
        {
            for (int w = 0; w < mixedAssets.Length; w++)
            {
                var (h, obj) = mixedAssets[w];
                var warmResult = await ExecuteAssetPreviewAsync(runner, host, "warm", h, obj, w);
                Assert.True(warmResult.IsSuccess, $"Warmup preview failed for {h.Type} {h.Name}: {warmResult.FailureMessage}");
            }

            lifecycle.ReleaseActiveSession();
            host.ClearSurface();
            ResourceSnapshot baseline = ResourceSnapshot.Capture();
            host.ResetGenerationTracking();

            const int totalSwitches = 64;
            for (int i = 0; i < totalSwitches; i++)
            {
                var (h, obj) = mixedAssets[i % mixedAssets.Length];
                var res = await ExecuteAssetPreviewAsync(runner, host, $"seq-{i}", h, obj, i);
                Assert.True(res.IsSuccess, $"Sequential preview {i} ({h.Type}) failed: {res.FailureMessage}");
            }

            var expectedLast = mixedAssets[(totalSwitches - 1) % mixedAssets.Length];
            Assert.NotNull(host.LastPresentation);
            Assert.Equal(expectedLast.Handle.Name, host.LastPresentation!.Title);
            Assert.Equal(host.LastPresentation.SurfaceKind, host.ActiveSurfaceKind);
            Assert.False(previewVm.IsLoading);

            long[] seqGenerations = host.CommittedGenerationsSnapshot();
            Assert.Equal(totalSwitches, seqGenerations.Length);
            for (int i = 1; i < seqGenerations.Length; i++)
            {
                Assert.True(seqGenerations[i] > seqGenerations[i - 1], $"Non-monotonic generation commit: {seqGenerations[i]} after {seqGenerations[i - 1]}.");
            }

            const int burstConcurrency = 4;
            var burstTasks = new Task<PreviewExecutionResult>[burstConcurrency];
            for (int i = 0; i < burstTasks.Length; i++)
            {
                var (h, obj) = mixedAssets[i % mixedAssets.Length];
                burstTasks[i] = ExecuteAssetPreviewAsync(runner, host, $"burst-{i}", h, obj, totalSwitches + i);
            }

            var burstResults = await Task.WhenAll(burstTasks).WaitAsync(AsyncTimeout);
            Assert.Contains(burstResults, static r => r.IsSuccess);
            long[] burstGenerations = host.CommittedGenerationsSnapshot();
            for (int i = 1; i < burstGenerations.Length; i++)
            {
                Assert.True(burstGenerations[i] >= burstGenerations[i - 1], $"Stale overwrite during burst: {burstGenerations[i]} after {burstGenerations[i - 1]}.");
            }

            Assert.NotNull(lifecycle.ActiveSession);
            Assert.Equal(lifecycle.ActiveSession!.SessionGeneration, burstGenerations[^1]);

            lifecycle.ReleaseActiveSession();
            host.ClearSurface();

            const int pooledSeqCount = 12;
            for (int i = 0; i < pooledSeqCount; i++)
            {
                var res = await ExecutePooledDevicePreviewAsync(pooledRunner, pooledHost, $"pool-seq-{i}", i);
                Assert.True(res.IsSuccess, $"Pooled device preview {i} failed: {res.FailureMessage}");
                pooledLifecycle.ReleaseActiveSession();
                pooledHost.ClearSurface();
            }

            Assert.Equal(1, pooledDevicePool.DeviceCreationCount);
            Assert.Equal(pooledSeqCount, pooledDevicePool.LeaseAcquireCount);
            Assert.Equal(pooledSeqCount - 1, pooledDevicePool.LeaseReuseCount);
            Assert.Equal(0, pooledDevicePool.ActiveLeaseCount);
            Assert.Single(pooledCreatedDevices);
            Assert.All(pooledCreatedDevices, static d => Assert.Equal(0, d.LiveResourceCount));

            var pooledBurstTasks = new Task<PreviewExecutionResult>[burstConcurrency];
            for (int i = 0; i < pooledBurstTasks.Length; i++)
            {
                pooledBurstTasks[i] = ExecutePooledDevicePreviewAsync(pooledRunner, pooledHost, $"pool-burst-{i}", pooledSeqCount + i);
            }

            var pooledBurstResults = await Task.WhenAll(pooledBurstTasks).WaitAsync(AsyncTimeout);
            Assert.Contains(pooledBurstResults, static r => r.IsSuccess);

            pooledLifecycle.ReleaseActiveSession();
            pooledHost.ClearSurface();
            Assert.InRange(pooledDevicePool.DeviceCreationCount, 1, burstConcurrency);
            Assert.True(pooledDevicePool.LeaseAcquireCount >= pooledSeqCount + 1, $"Expected >= {pooledSeqCount + 1} lease acquisitions, got {pooledDevicePool.LeaseAcquireCount}.");
            Assert.Equal(0, pooledDevicePool.ActiveLeaseCount);
            Assert.NotEmpty(pooledCreatedDevices);
            Assert.All(pooledCreatedDevices, static d => Assert.Equal(0, d.LiveResourceCount));

            ResourceSnapshot final = ResourceSnapshot.Capture();
            LogSnapshotTransition("rapid-preview-switch (64 seq + 4 burst + 12/4 pooled)", baseline, final, final);
            AssertBoundedGrowth("rapid-preview-switch", baseline, final, maxHeapDeltaBytes: 32 * MiB, maxLohDeltaBytes: 24 * MiB, maxWorkingSetDeltaBytes: 160 * MiB, maxHandleDelta: 32);
        }
        finally
        {
            pooledLifecycle.ReleaseActiveSession();
            pooledHost.ClearSurface();
            lifecycle.ReleaseActiveSession();
            host.ClearSurface();
            mgr7.Clear();
            mgr6.Clear();
            await CleanupSharedStateAsync();
        }
    }

    [Fact]
    public async Task RepeatedSceneLoadUnload_SixteenFixtureCycles_ZeroHandleOrMemoryRunaway()
    {
        string[] fixtures =
        [
            UnityFixtureCorpus.File(Fixture60005RelativePath),
            UnityFixtureCorpus.File(Fixture70000RelativePath)
        ];

        try
        {
            for (int warm = 0; warm < 2; warm++)
            {
                RunSceneLoadAssembleResetCycle(fixtures[warm % fixtures.Length], warm - 2);
            }

            ResourceSnapshot baseline = ResourceSnapshot.Capture();
            ResourceSnapshot peak = baseline;

            const int cycles = 16;
            for (int cycle = 0; cycle < cycles; cycle++)
            {
                RunSceneLoadAssembleResetCycle(fixtures[cycle % fixtures.Length], cycle);
                if ((cycle + 1) % 4 == 0)
                {
                    peak = peak.MaxWith(ResourceSnapshot.Capture());
                }
            }

            ResourceSnapshot final = ResourceSnapshot.Capture();
            LogSnapshotTransition("scene-load-unload (16 cycles)", baseline, peak, final);
            AssertBoundedGrowth("scene-load-unload", baseline, final, maxHeapDeltaBytes: 28 * MiB, maxLohDeltaBytes: 20 * MiB, maxWorkingSetDeltaBytes: 160 * MiB, maxHandleDelta: 32);
        }
        finally
        {
            await CleanupSharedStateAsync();
        }
    }

    [Fact]
    public async Task RepeatedGraphicsResourceCreationDisposal_TwentyEightCyclesPerAvailableBackend_ZeroLeaks()
    {
        const int cycles = 28;
        var executedBackends = new List<string>();

        try
        {
            await CleanupSharedStateAsync();

            RunSkiaSoftwareRenderCycles(cycles);
            executedBackends.Add("SkiaSoftware");

            if (OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost())
            {
                RunD3D11ResourceCycles(cycles);
                executedBackends.Add("Direct3D11");
            }

            if (VulkanPreviewDevice.IsAvailable(out string? vkHwReason, forceSoftware: false))
            {
                var (vkIsSoftware, vkAdapter) = RunVulkanResourceCycles(cycles, forceSoftware: false);
                executedBackends.Add(vkIsSoftware ? $"VulkanSoftware ({vkAdapter})" : $"VulkanHardware ({vkAdapter})");
            }
            else if (VulkanPreviewDevice.IsAvailable(out string? vkSwReason, forceSoftware: true))
            {
                var (_, vkAdapter) = RunVulkanResourceCycles(cycles, forceSoftware: true);
                executedBackends.Add($"VulkanSoftware ({vkAdapter}; hw unavailable: {vkHwReason})");
            }
            else
            {
                _output.WriteLine($"Vulkan unavailable on host: hw='{vkHwReason}', sw='{vkSwReason}'.");
            }

            _output.WriteLine($"Graphics resource stress executed backends ({cycles} cycles each): {string.Join(", ", executedBackends)}");
            Assert.Contains("SkiaSoftware", executedBackends);
        }
        finally
        {
            await CleanupSharedStateAsync();
        }
    }

    [Fact]
    public async Task CancellationDuringHeavyTasks_ConcurrentBurstsAcrossIndexingShadersSceneAndExport_CleanAndReusable()
    {
        string fixturePath = UnityFixtureCorpus.File(Fixture70000RelativePath);
        using var temp = new TempTestDir("heavy-cancel-burst");

        try
        {
            ResourceSnapshot baseline;
            using (var store = new ProjectManagerStore(Path.Combine(temp.Root, "projects")))
            using (var recovery = new SessionRecoveryService(Path.Combine(temp.Root, "session-recovery.json")))
            using (var root = CreateIsolatedCompositionRoot(temp.Root, store, recovery))
            {
                string projectDir = Path.Combine(temp.Root, "project");
                string cacheDir = Path.Combine(temp.Root, "cache");
                Directory.CreateDirectory(projectDir);
                Directory.CreateDirectory(cacheDir);
                string localFixture = Path.Combine(projectDir, "fixture.bundle");
                File.Copy(fixturePath, localFixture);

                await using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
                {
                    ProjectKey = "cancel-burst-proj",
                    ProjectRootPath = projectDir,
                    IndexCacheDirectory = cacheDir,
                    IsLazyMode = true
                });
                using var opCoordinator = new OperationCoordinator(taskCenter: root.Scope.TaskCenter)
                {
                    ProjectSessionScope = session
                };

                session.AssetsManager.LoadFiles(localFixture);
                var sf = Assert.Single(session.AssetsManager.assetsFileList);
                var allHandles = session.AssetsManager.ProjectIndex.GetHandles().ToArray();
                var shaderAsset = Assert.IsType<Shader>(session.AssetsManager.ResolveHandle(allHandles.First(h => h.Type == ClassIDType.Shader)));
                var rootGameObjects = MaterializeAndCollectSceneRoots(session.AssetsManager, sf);
                var gameObjects = sf.SnapshotObjects().OfType<GameObject>().ToList();
                Assert.NotEmpty(rootGameObjects);
                var scanResult = ProjectScanner.ScanFolder(projectDir);
                string signature = session.SqliteIndexCache.GetFolderSignature(scanResult);

                var cancelSearchIndex = new ProjectIndex();
                foreach (var h in allHandles)
                {
                    cancelSearchIndex.AddRecord(
                        serializedFileName: h.SerializedFileName,
                        originalPath: h.SourceFile?.originalPath ?? localFixture,
                        pathId: h.PathID,
                        name: h.Name,
                        type: h.Type,
                        container: h.Container,
                        byteStart: h.ByteStart,
                        byteSize: h.ByteSize);
                }
                cancelSearchIndex.AddRecord("synthetic_cancel_a.assets", localFixture, 9_000_001L, "cancel_probe_a", ClassIDType.TextAsset, string.Empty, 0, 128);
                cancelSearchIndex.AddRecord("synthetic_cancel_b.assets", localFixture, 9_000_002L, "cancel_probe_b", ClassIDType.TextAsset, string.Empty, 0, 128);

                baseline = ResourceSnapshot.Capture();

                const int burstRounds = 6;
                for (int round = 0; round < burstRounds; round++)
                {
                    using var indexCts = new CancellationTokenSource();
                    using var shaderCts = new CancellationTokenSource();
                    using var sceneCts = new CancellationTokenSource();
                    using var exportCts = new CancellationTokenSource();
                    using var projCts = new CancellationTokenSource();

                    bool indexCallbackFired = false;
                    bool shaderCallbackFired = false;
                    bool sceneCallbackFired = false;
                    bool glbCallbackFired = false;
                    bool unityProjCallbackFired = false;

                    string roundExportDir = Path.Combine(temp.Root, $"cancel_out_{round}");
                    Directory.CreateDirectory(roundExportDir);

                    var indexTask = CaptureTaskOutcomeAsync(Task.Run(() =>
                    {
                        using var opScope = opCoordinator.BeginOperationScope(TaskCenterCategory.Indexing, $"BurstIndex_{round}", externalCancellationToken: indexCts.Token);
                        Assert.NotNull(opScope);
                        _ = GlobalProjectQueryService.SearchAssetsWithContentReader(
                            new GlobalSearchQuery
                            {
                                QueryText = "nonexistent_content_needle_xyz",
                                SearchTextAssetContents = true,
                                MaxResults = 100
                            },
                            cancelSearchIndex,
                            assetsManager: null,
                            textContentOverride: _ =>
                            {
                                Volatile.Write(ref indexCallbackFired, true);
                                indexCts.Cancel();
                                return "no_match_payload"u8.ToArray();
                            },
                            ct: opScope!.CancellationToken);
                    }));

                    var shaderTask = CaptureTaskOutcomeAsync(Task.Run(() =>
                    {
                        using var shaderMgr = new AssetsManager { LazyLoading = true };
                        shaderMgr.LoadFiles(localFixture);
                        var matHandle = shaderMgr.ProjectIndex.GetHandles().First(h => h.Type == ClassIDType.Material && h.Name == "fixture_mat");
                        var fixtureMat = Assert.IsType<Material>(shaderMgr.ResolveHandle(matHandle));
                        var matShader = ShaderPreviewService.ResolveReference(
                            fixtureMat.m_Shader,
                            fixtureMat.assetsFile,
                            static (_, _) => throw new InvalidDataException("Unexpected external shader source load."),
                            shaderMgr.ResolveHandle,
                            CancellationToken.None);

                        _ = ShaderPreviewService.PrepareForScene3D(
                            matShader,
                            fixtureMat,
                            loadExternalSources: (_, _) =>
                            {
                                Volatile.Write(ref shaderCallbackFired, true);
                                shaderCts.Cancel();
                            },
                            resolveAsset: h =>
                            {
                                Volatile.Write(ref shaderCallbackFired, true);
                                shaderCts.Cancel();
                                return shaderMgr.ResolveHandle(h);
                            },
                            cancellationToken: shaderCts.Token);
                    }));

                    var sceneTask = CaptureTaskOutcomeAsync(Task.Run(() =>
                    {
                        _ = Scene3DSceneBuilder.BuildFromRootGameObjects(
                            rootGameObjects,
                            sceneTitle: $"CancelledScene_{round}",
                            cancellationToken: sceneCts.Token,
                            progressCallback: (_, _, _) =>
                            {
                                Volatile.Write(ref sceneCallbackFired, true);
                                sceneCts.Cancel();
                            });
                    }));

                    var glbCancelTask = CaptureTaskOutcomeAsync(Task.Run(() =>
                    {
                        var exporter = new SceneGlbExportService();
                        _ = exporter.ExportScene(
                            rootGameObjects,
                            new SceneGlbExportOptions
                            {
                                OutputPath = Path.Combine(roundExportDir, "cancelled.glb"),
                                SceneName = $"CancelGlb_{round}",
                                WriteManifest = false,
                                ThrowOnCancellation = true
                            },
                            progressCallback: (_, _, _) =>
                            {
                                Volatile.Write(ref glbCallbackFired, true);
                                exportCts.Cancel();
                            },
                            cancellationToken: exportCts.Token);
                    }));

                    var unityProjCancelTask = CaptureTaskOutcomeAsync(Task.Run(() =>
                    {
                        var exporter = new UnityProjectExporterService();
                        _ = exporter.ExportSceneToUnityProject(
                            rootGameObjects,
                            new UnityProjectExportOptions
                            {
                                OutputDirectory = Path.Combine(roundExportDir, "unity_cancelled"),
                                SceneName = $"CancelProj_{round}",
                                WriteManifest = false,
                                ThrowOnCancellation = true
                            },
                            progressCallback: (_, _, _) =>
                            {
                                Volatile.Write(ref unityProjCallbackFired, true);
                                projCts.Cancel();
                            },
                            cancellationToken: projCts.Token);
                    }));

                    Exception?[] outcomes = await Task.WhenAll(indexTask, shaderTask, sceneTask, glbCancelTask, unityProjCancelTask)
                        .WaitAsync(AsyncTimeout);

                    Assert.True(Volatile.Read(ref indexCallbackFired), $"Round {round}: index cancellation callback did not fire mid-work.");
                    Assert.True(Volatile.Read(ref shaderCallbackFired), $"Round {round}: shader cancellation callback did not fire mid-work.");
                    Assert.True(Volatile.Read(ref sceneCallbackFired), $"Round {round}: scene cancellation callback did not fire mid-work.");
                    Assert.True(Volatile.Read(ref glbCallbackFired), $"Round {round}: GLB export cancellation callback did not fire mid-work.");
                    Assert.True(Volatile.Read(ref unityProjCallbackFired), $"Round {round}: Unity project export cancellation callback did not fire mid-work.");

                    Assert.IsAssignableFrom<OperationCanceledException>(outcomes[0]);
                    Assert.IsAssignableFrom<OperationCanceledException>(outcomes[1]);
                    Assert.IsAssignableFrom<OperationCanceledException>(outcomes[2]);
                    Assert.IsAssignableFrom<OperationCanceledException>(outcomes[3]);
                    Assert.IsAssignableFrom<OperationCanceledException>(outcomes[4]);

                    Assert.Empty(Directory.EnumerateFiles(roundExportDir, "*.tmp", SearchOption.AllDirectories));
                    Directory.Delete(roundExportDir, recursive: true);
                }

                Assert.True(session.SqliteIndexCache.SaveIndexCache(projectDir, signature, scanResult, sf.unityVersion, allHandles, preserveSemanticRelations: false));
                Assert.True(session.SqliteIndexCache.WaitForBackgroundWritesIdle(AsyncTimeout));

                var cleanShaderScene = ShaderPreviewService.Prepare(
                    shaderAsset,
                    material: null,
                    loadExternalSources: static (_, _) => { },
                    resolveAsset: session.AssetsManager.ResolveHandle,
                    cancellationToken: CancellationToken.None);
                Assert.NotEmpty(cleanShaderScene.Operations);

                var cleanSnapshot = Scene3DSceneBuilder.BuildFromGameObjects(gameObjects, "PostCancelScene");
                Assert.True(cleanSnapshot.Items.Count > 0 || cleanSnapshot.UniqueMeshCount > 0);

                string cleanExportDir = Path.Combine(temp.Root, "clean_after_cancel");
                Directory.CreateDirectory(cleanExportDir);
                string cleanGlbPath = Path.Combine(cleanExportDir, "recovered.glb");
                var glbResult = new SceneGlbExportService().ExportScene(
                    rootGameObjects,
                    new SceneGlbExportOptions
                    {
                        OutputPath = cleanGlbPath,
                        SceneName = "PostCancelScene",
                        WriteManifest = false,
                        ThrowOnCancellation = true
                    });
                Assert.True(glbResult.Success, glbResult.ErrorMessage);
                Assert.True(File.Exists(cleanGlbPath));
                Assert.True(new FileInfo(cleanGlbPath).Length > 0);

                var unityProjResult = new UnityProjectExporterService().ExportSceneToUnityProject(
                    rootGameObjects,
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = Path.Combine(cleanExportDir, "unity_recovered"),
                        SceneName = "PostCancelScene",
                        WriteManifest = false,
                        ThrowOnCancellation = true
                    });
                Assert.True(unityProjResult.Success, unityProjResult.ErrorMessage);
                Directory.Delete(cleanExportDir, recursive: true);
            }

            await CleanupSharedStateAsync();

            ResourceSnapshot final = ResourceSnapshot.Capture();
            LogSnapshotTransition("heavy-cancel-burst (6 concurrent rounds + clean recovery)", baseline, final, final);
            AssertBoundedGrowth("heavy-cancel-burst", baseline, final, maxHeapDeltaBytes: 32 * MiB, maxLohDeltaBytes: 24 * MiB, maxWorkingSetDeltaBytes: 192 * MiB, maxHandleDelta: 48);
        }
        finally
        {
            await CleanupSharedStateAsync();
        }
    }

    [Fact]
    public async Task ConsecutiveMultiFormatExports_TwelveCycles_DeterministicOutputsZeroTempFilesAndBoundedLoh()
    {
        string fixturePath = UnityFixtureCorpus.File(Fixture70000RelativePath);
        string fixture6Path = UnityFixtureCorpus.File(Fixture60005RelativePath);
        using var temp = new TempTestDir("multi-format-exports");

        try
        {
            using var mgr = new AssetsManager { LazyLoading = true };
            mgr.LoadFiles(fixturePath);
            var sf = Assert.Single(mgr.assetsFileList);
            var rootGameObjects = MaterializeAndCollectSceneRoots(mgr, sf);
            Assert.NotEmpty(rootGameObjects);
            var handles = mgr.ProjectIndex.GetHandles().ToArray();
            var textItem = new AssetItem(handles.First(h => h.Type == ClassIDType.TextAsset && h.Name == "notes"));
            var convCtx = new ExportConversionContext(mgr.assetsFileList);
            var exportOptions = new ExportOptionsState();

            using var mgr6 = new AssetsManager { LazyLoading = true };
            mgr6.LoadFiles(fixture6Path);
            var texHandle = mgr6.ProjectIndex.GetHandles().First(h => h.PathID == Fixture60005TexRgbaPathId);
            var texItem = new AssetItem(texHandle);
            var convCtx6 = new ExportConversionContext(mgr6.assetsFileList);

            string? expectedGlbSha = null;
            string? expectedTextSha = null;
            string? expectedTexSha = null;
            string[]? expectedUnityProjectFiles = null;

            string warmDir = Path.Combine(temp.Root, "warm");
            (expectedGlbSha, expectedTextSha, expectedTexSha, expectedUnityProjectFiles) =
                RunSingleMultiFormatExportCycle(warmDir, rootGameObjects, textItem, convCtx, texItem, convCtx6, exportOptions);
            Directory.Delete(warmDir, recursive: true);

            ResourceSnapshot baseline = ResourceSnapshot.Capture();
            ResourceSnapshot peak = baseline;

            const int cycles = 12;
            for (int cycle = 0; cycle < cycles; cycle++)
            {
                string cycleDir = Path.Combine(temp.Root, $"exp_{cycle:D2}");
                var (glbSha, textSha, texSha, unityFiles) =
                    RunSingleMultiFormatExportCycle(cycleDir, rootGameObjects, textItem, convCtx, texItem, convCtx6, exportOptions);

                Assert.Equal(expectedGlbSha, glbSha);
                Assert.Equal(expectedTextSha, textSha);
                Assert.Equal(expectedTexSha, texSha);
                Assert.Equal(expectedUnityProjectFiles, unityFiles);

                Assert.Empty(Directory.EnumerateFiles(cycleDir, "*.tmp", SearchOption.AllDirectories));
                Directory.Delete(cycleDir, recursive: true);
                Assert.False(Directory.Exists(cycleDir));

                if ((cycle + 1) % 3 == 0)
                {
                    peak = peak.MaxWith(ResourceSnapshot.Capture());
                }
            }

            mgr.Clear();
            mgr6.Clear();
            await CleanupSharedStateAsync();

            ResourceSnapshot final = ResourceSnapshot.Capture();
            LogSnapshotTransition("multi-format-exports (12 cycles)", baseline, peak, final);
            AssertBoundedGrowth("multi-format-exports", baseline, final, maxHeapDeltaBytes: 32 * MiB, maxLohDeltaBytes: 24 * MiB, maxWorkingSetDeltaBytes: 128 * MiB, maxHandleDelta: 24);
            Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Root));
        }
        finally
        {
            await CleanupSharedStateAsync();
        }
    }

    [Fact]
    public async Task ConsecutiveEditsAndTransactions_TwelveCycles_BitExactIntegrityPruningAndBoundedHeap()
    {
        string sourceBundle = UnityFixtureCorpus.File(Fixture60005RelativePath);
        using var temp = new TempTestDir("edits-and-tx");

        string rootDir = Path.Combine(temp.Root, "project");
        string journalDir = Path.Combine(temp.Root, "journals");
        string backupDir = Path.Combine(temp.Root, "backups");
        string workDir = Path.Combine(temp.Root, "work");
        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(backupDir);
        Directory.CreateDirectory(workDir);

        string liveBundle = Path.Combine(rootDir, "live_6000_5.bundle");
        File.Copy(sourceBundle, liveBundle);

        var sessionEditStore = new Scene3DSessionEditStore(clockMilliseconds: () => 0);
        var backupPolicy = new TransactionBackupPolicy
        {
            Mode = TransactionBackupMode.Required,
            MaxBackupTransactions = 3
        };

        try
        {
            string warmStage = Path.Combine(workDir, "warm.bundle");
            byte[] warmText = Encoding.UTF8.GetBytes("warmup-edit-payload");
            BundleTextAssetEditor.WriteRepackedCopy(
                liveBundle,
                Fixture60005Entry,
                Fixture60005TextAssetPathId,
                warmText,
                warmStage,
                UnityFsCompressionMode.Lz4);
            var warmTx = await AssetEditTransaction.ExecuteAsync(
                [FileEditOperation.FromStagedFile(liveBundle, warmStage, expectedOriginalSha256: ComputeSha256(liveBundle), label: "warm")],
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    BackupPolicy = backupPolicy,
                    AutoPruneBackupsOnCommit = true,
                    StagedFileVerifier = AssetEditTransaction.VerifyStagedUnityContainer
                });
            Assert.Equal(TransactionStatus.Committed, warmTx.Status);
            File.Delete(warmStage);

            ResourceSnapshot baseline = ResourceSnapshot.Capture();
            int committedCount = 1;
            int rolledBackCount = 0;
            BackupPruneReport? lastCommitPruneReport = null;

            const int cycles = 12;
            for (int cycle = 0; cycle < cycles; cycle++)
            {
                string preSha = ComputeSha256(liveBundle);
                string stagedPath = Path.Combine(workDir, $"staged_{cycle:D2}.bundle");
                bool injectRollback = (cycle % 3) == 2;
                bool editMaterial = (cycle % 2) == 1;

                var trackedEdit = sessionEditStore.GetOrAddTransform(
                    $"EditNode_{cycle}",
                    Fixture60005Entry,
                    gameObjectPathId: 100 + cycle,
                    transformPathId: 200 + cycle,
                    sourcePath: "project/live_6000_5.bundle",
                    serializedEntryName: Fixture60005Entry,
                    System.Numerics.Matrix4x4.Identity,
                    new Scene3DTransformEditState(new NumericsVector3(cycle, 0f, 0f), System.Numerics.Quaternion.Identity, NumericsVector3.One, true, 0));
                sessionEditStore.CommitTransformState(
                    trackedEdit,
                    new Scene3DTransformEditState(new NumericsVector3(cycle + 10f, 1f, 0f), System.Numerics.Quaternion.Identity, NumericsVector3.One, true, 0));
                Assert.True(sessionEditStore.History.Undo());
                Assert.True(sessionEditStore.History.Redo());

                byte[] expectedText = Encoding.UTF8.GetBytes($"edit-cycle-{cycle:D2}-" + new string((char)('A' + (cycle % 26)), 128));
                float expectedMetallic = Math.Clamp(0.1f * (cycle % 10), 0f, 1f);

                if (editMaterial)
                {
                    var spec = new MaterialEditSpec
                    {
                        Colors = new Dictionary<string, Color>
                        {
                            ["_Color"] = new Color(0.2f + (cycle % 5) * 0.1f, 0.4f, 0.7f, 1f)
                        },
                        Floats = new Dictionary<string, float>
                        {
                            ["_Metallic"] = expectedMetallic,
                            ["_Glossiness"] = 0.5f
                        },
                        CustomRenderQueue = 2000 + cycle * 10
                    };
                    MaterialEditor.WriteBundleEditedCopy(
                        liveBundle,
                        Fixture60005Entry,
                        Fixture60005MaterialPathId,
                        spec,
                        stagedPath,
                        UnityFsCompressionMode.Lz4);
                }
                else
                {
                    BundleTextAssetEditor.WriteRepackedCopy(
                        liveBundle,
                        Fixture60005Entry,
                        Fixture60005TextAssetPathId,
                        expectedText,
                        stagedPath,
                        UnityFsCompressionMode.Lz4);
                }

                var txOptions = new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    BackupPolicy = backupPolicy,
                    AutoPruneBackupsOnCommit = true,
                    StagedFileVerifier = AssetEditTransaction.VerifyStagedUnityContainer,
                    FaultInjector = injectRollback
                        ? new DelegateTransactionFaultInjector(ctx =>
                        {
                            if (ctx.Stage == TransactionFaultStage.BeforeReplaceFile && ctx.OperationIndex == 0)
                            {
                                throw new IOException($"Simulated edit rollback on cycle {cycle}.");
                            }
                        })
                        : null
                };

                TransactionResult result = await AssetEditTransaction.ExecuteAsync(
                    [FileEditOperation.FromStagedFile(liveBundle, stagedPath, expectedOriginalSha256: preSha, label: $"cycle-{cycle}")],
                    txOptions);

                if (injectRollback)
                {
                    Assert.Equal(TransactionStatus.RolledBack, result.Status);
                    Assert.Equal(preSha, ComputeSha256(liveBundle));
                    rolledBackCount++;
                }
                else
                {
                    Assert.Equal(TransactionStatus.Committed, result.Status);
                    committedCount++;
                    lastCommitPruneReport = result.PruneReport;

                    using var verifyAm = new AssetsManager { LazyLoading = false };
                    verifyAm.LoadFiles(liveBundle);
                    var sf = Assert.Single(verifyAm.assetsFileList);
                    Assert.Equal(43, sf.Objects.Count);

                    if (editMaterial)
                    {
                        var mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == Fixture60005MaterialPathId);
                        var floats = mat.m_SavedProperties.m_Floats.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                        Assert.Equal(expectedMetallic, floats["_Metallic"]);
                    }
                    else
                    {
                        var ta = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == Fixture60005TextAssetPathId);
                        Assert.Equal(expectedText, ta.m_Script);
                    }
                }

                File.Delete(stagedPath);
                Assert.Empty(Directory.EnumerateFiles(rootDir, "*" + AssetEditTransaction.StagedTempMarker + "*"));
                Assert.Empty(Directory.EnumerateFiles(rootDir, "*" + AssetEditTransaction.RestoreTempMarker + "*"));
            }

            Assert.Equal(9, committedCount);
            Assert.Equal(4, rolledBackCount);

            int diskBackupDirsBeforeManualPrune = Directory.GetDirectories(backupDir).Length;
            Assert.True(diskBackupDirsBeforeManualPrune <= backupPolicy.MaxBackupTransactions,
                $"AutoPruneBackupsOnCommit failed to bound backups on disk before manual prune: expected <= {backupPolicy.MaxBackupTransactions}, got {diskBackupDirsBeforeManualPrune}.");
            Assert.NotNull(lastCommitPruneReport);
            Assert.True(lastCommitPruneReport!.RetainedTransactionCount <= backupPolicy.MaxBackupTransactions,
                $"AutoPruneBackupsOnCommit reported {lastCommitPruneReport.RetainedTransactionCount} retained transactions (limit {backupPolicy.MaxBackupTransactions}).");

            var pruneReport = AssetEditTransaction.PruneBackups(journalDir, backupDir, backupPolicy);
            Assert.Equal(0, pruneReport.PrunedTransactionCount);
            Assert.True(pruneReport.RetainedTransactionCount <= backupPolicy.MaxBackupTransactions,
                $"Expected <= {backupPolicy.MaxBackupTransactions} retained backup transactions, got {pruneReport.RetainedTransactionCount}.");

            await CleanupSharedStateAsync();
            ResourceSnapshot final = ResourceSnapshot.Capture();
            LogSnapshotTransition("edits-and-tx (12 cycles, 8 commits, 4 rollbacks)", baseline, final, final);
            AssertBoundedGrowth("edits-and-tx", baseline, final, maxHeapDeltaBytes: 28 * MiB, maxLohDeltaBytes: 20 * MiB, maxWorkingSetDeltaBytes: 160 * MiB, maxHandleDelta: 32);
        }
        finally
        {
            await CleanupSharedStateAsync();
        }
    }

    [Fact]
    public async Task CompoundRecoveryAfterSequentialFailures_SameActiveSession_RemainsUsableForAllWorkflows()
    {
        string sourceBundle = UnityFixtureCorpus.File(Fixture60005RelativePath);
        using var temp = new TempTestDir("compound-recovery");

        string rootDir = Path.Combine(temp.Root, "project");
        string cacheDir = Path.Combine(temp.Root, "cache");
        string journalDir = Path.Combine(temp.Root, "journals");
        string backupDir = Path.Combine(temp.Root, "backups");
        string exportDir = Path.Combine(temp.Root, "exports");
        string storeDir = Path.Combine(temp.Root, "store");
        string recoveryPath = Path.Combine(temp.Root, "recovery", "session-recovery.json");

        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(backupDir);
        Directory.CreateDirectory(exportDir);
        Directory.CreateDirectory(storeDir);

        string liveBundle = Path.Combine(rootDir, "fixture.bundle");
        File.Copy(sourceBundle, liveBundle);

        using var store = new ProjectManagerStore(storeDir);
        using var recovery = new SessionRecoveryService(recoveryPath);
        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = store,
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(temp.Root, "productivity.json")),
            SessionRecovery = recovery,
            ModHistory = new ModHistoryStore(Path.Combine(temp.Root, "mod-history.json")),
            ProjectAnalysis = new ProjectAnalysisService(Path.Combine(temp.Root, "analysis"))
        });

        await using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "compound-recovery-proj",
            ProjectRootPath = rootDir,
            IndexCacheDirectory = cacheDir,
            IsLazyMode = true
        });
        using var workspace = root.CreateWorkspaceScope(projectSession: session);
        using var vm = root.CreateMainWindowViewModel(workspace, session);

        try
        {
            using (var conn = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO GlobalSettings (Key, Value, UpdatedAtUtc)
                    VALUES ('app_settings_json', '{not-valid-json', '2026-12-01T00:00:00Z')
                    ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value, UpdatedAtUtc = excluded.UpdatedAtUtc;
                    """;
                cmd.ExecuteNonQuery();
            }
            Directory.CreateDirectory(Path.GetDirectoryName(recoveryPath)!);
            File.WriteAllText(recoveryPath, "{truncated-checkpoint", Encoding.UTF8);

            var recoveredSettings = store.LoadGlobalSettings();
            Assert.NotNull(recoveredSettings);
            Assert.Null(recovery.DetectPendingRecovery());

            var faultRegistry = new PreviewProviderRegistry();
            faultRegistry.Register(new FaultingPreviewProvider("fault.provider", PreviewSurfaceKind.Text));
            using var lifecycle = new PreviewLifecycleCoordinator();
            var faultRunner = new PreviewPipelineRunner(faultRegistry, lifecycle);
            var surfaceHost = new PreviewSessionSurfaceHost(vm.PreviewSession);

            var badIdentity = new PreviewAssetIdentity("compound-recovery-proj", "tab-1", "bad#1", 1, "bad.assets", ClassIDType.TextAsset, "BrokenItem");
            var failedPreview = await faultRunner.ExecuteAsync(
                new PreviewResolutionRequest(badIdentity, AllowFallback: false),
                new PreviewCapabilityContext { Identity = badIdentity, ClassId = ClassIDType.TextAsset },
                surfaceHost);
            Assert.Equal(PreviewExecutionStatus.Failed, failedPreview.Status);
            Assert.Contains("Injected preview provider failure", failedPreview.FailureMessage, StringComparison.Ordinal);

            string invalidExportPath = Path.Combine(exportDir, "existing_dir_not_file");
            Directory.CreateDirectory(invalidExportPath);
            var failedExport = new SceneGlbExportService().ExportScene(
                Array.Empty<GameObject>(),
                new SceneGlbExportOptions { OutputPath = invalidExportPath, SceneName = "BrokenExport", WriteManifest = false });
            Assert.False(failedExport.Success);

            string originalSha = ComputeSha256(liveBundle);
            string rollbackStage = Path.Combine(temp.Root, "rollback_stage.bundle");
            BundleTextAssetEditor.WriteRepackedCopy(
                liveBundle,
                Fixture60005Entry,
                Fixture60005TextAssetPathId,
                Encoding.UTF8.GetBytes("should-roll-back"),
                rollbackStage,
                UnityFsCompressionMode.Lz4);
            var rollbackResult = await AssetEditTransaction.ExecuteAsync(
                [FileEditOperation.FromStagedFile(liveBundle, rollbackStage, expectedOriginalSha256: originalSha, label: "rollback-fault")],
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    FaultInjector = new DelegateTransactionFaultInjector(ctx =>
                    {
                        if (ctx.Stage == TransactionFaultStage.AfterReplaceFile && ctx.OperationIndex == 0)
                        {
                            throw new IOException("Simulated mid-commit fault.");
                        }
                    })
                });
            File.Delete(rollbackStage);
            Assert.Equal(TransactionStatus.RolledBack, rollbackResult.Status);
            Assert.Equal(originalSha, ComputeSha256(liveBundle));

            Assert.False(session.IsDisposed);
            Assert.False(workspace.IsDisposed);

            session.AssetsManager.LoadFiles(liveBundle);
            var sf = Assert.Single(session.AssetsManager.assetsFileList);
            var handles = session.AssetsManager.ProjectIndex.GetHandles().ToArray();
            var scan = ProjectScanner.ScanFolder(rootDir);
            string sig = session.SqliteIndexCache.GetFolderSignature(scan);
            Assert.True(session.SqliteIndexCache.SaveIndexCache(rootDir, sig, scan, sf.unityVersion, handles, preserveSemanticRelations: false));
            Assert.True(session.SqliteIndexCache.WaitForBackgroundWritesIdle(AsyncTimeout));

            var textHandle = handles.First(h => h.PathID == Fixture60005TextAssetPathId);
            var textAsset = Assert.IsType<TextAsset>(session.AssetsManager.ResolveHandle(textHandle));
            var cleanRegistry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
            var cleanRunner = new PreviewPipelineRunner(cleanRegistry, lifecycle);
            var goodIdentity = new PreviewAssetIdentity("compound-recovery-proj", "tab-1", textHandle.UniqueID, textHandle.PathID, textHandle.SerializedFileName, ClassIDType.TextAsset, textHandle.Name);
            var goodPreview = await cleanRunner.ExecuteAsync(
                new PreviewResolutionRequest(goodIdentity, AssetObject: textAsset, AllowFallback: false),
                new PreviewCapabilityContext { Identity = goodIdentity, AssetObject = textAsset, ClassId = ClassIDType.TextAsset },
                surfaceHost);
            Assert.True(goodPreview.IsSuccess, goodPreview.FailureMessage);

            var rootGameObjects = MaterializeAndCollectSceneRoots(session.AssetsManager, sf);
            Assert.NotEmpty(rootGameObjects);
            string goodGlb = Path.Combine(exportDir, "recovered_scene.glb");
            var goodExport = new SceneGlbExportService().ExportScene(
                rootGameObjects,
                new SceneGlbExportOptions { OutputPath = goodGlb, SceneName = "Recovered", WriteManifest = false });
            Assert.True(goodExport.Success, goodExport.ErrorMessage);
            Assert.True(File.Exists(goodGlb));
            Assert.True(new FileInfo(goodGlb).Length > 0);

            session.AssetsManager.Clear();

            string commitStage = Path.Combine(temp.Root, "commit_stage.bundle");
            byte[] expectedPayload = Encoding.UTF8.GetBytes("post-fault-recovered-payload");
            BundleTextAssetEditor.WriteRepackedCopy(
                liveBundle,
                Fixture60005Entry,
                Fixture60005TextAssetPathId,
                expectedPayload,
                commitStage,
                UnityFsCompressionMode.Lz4);
            var commitResult = await AssetEditTransaction.ExecuteAsync(
                [FileEditOperation.FromStagedFile(liveBundle, commitStage, expectedOriginalSha256: originalSha, label: "post-fault-commit")],
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = rootDir,
                    StagedFileVerifier = AssetEditTransaction.VerifyStagedUnityContainer
                });
            File.Delete(commitStage);
            Assert.Equal(TransactionStatus.Committed, commitResult.Status);

            using (var verifyAm = new AssetsManager())
            {
                verifyAm.LoadFiles(liveBundle);
                var reloadedText = verifyAm.assetsFileList.Single().Objects.OfType<TextAsset>().Single(t => t.m_PathID == Fixture60005TextAssetPathId);
                Assert.Equal(expectedPayload, reloadedText.m_Script);
            }

            lifecycle.ReleaseActiveSession();
            surfaceHost.ClearSurface();
        }
        finally
        {
            await CleanupSharedStateAsync();
        }
    }

    [Fact]
    public async Task ProlongedMixedWorkflowSoak_SustainedMultiIterationSession_PlateausMemoryLohHandlesAndTempArtifacts()
    {
        string sourceBundle = UnityFixtureCorpus.File(Fixture60005RelativePath);
        using var temp = new TempTestDir("mixed-soak");

        try
        {
            for (int warm = 0; warm < 2; warm++)
            {
                await RunMixedWorkflowIterationAsync(temp.Root, sourceBundle, warm - 2);
            }

            ResourceSnapshot baseline = ResourceSnapshot.Capture();
            ResourceSnapshot peak = baseline;

            const int iterations = 10;
            for (int iter = 0; iter < iterations; iter++)
            {
                await RunMixedWorkflowIterationAsync(temp.Root, sourceBundle, iter);
                peak = peak.MaxWith(ResourceSnapshot.Capture());
            }

            ResourceSnapshot final = ResourceSnapshot.Capture();
            LogSnapshotTransition("mixed-workflow-soak (10 iterations after 2 warmup)", baseline, peak, final);

            AssertBoundedGrowth("mixed-workflow-soak", baseline, final, maxHeapDeltaBytes: 48 * MiB, maxLohDeltaBytes: 32 * MiB, maxWorkingSetDeltaBytes: 192 * MiB, maxHandleDelta: 48);
            Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Root));
        }
        finally
        {
            await CleanupSharedStateAsync();
        }
    }

    private static async Task RunProjectOpenCloseCycleAsync(string tempRoot, string sourceFixturePath, int cycle)
    {
        string cycleDir = Path.Combine(tempRoot, $"cycle_{cycle + 10}");
        string projectDir = Path.Combine(cycleDir, "project");
        string cacheDir = Path.Combine(cycleDir, "cache");
        string metaDir = Path.Combine(cycleDir, "meta");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(metaDir);

        string localBundle = Path.Combine(projectDir, "fixture.bundle");
        File.Copy(sourceFixturePath, localBundle);

        using (var store = new ProjectManagerStore(Path.Combine(metaDir, "projects")))
        using (var recovery = new SessionRecoveryService(Path.Combine(metaDir, "session-recovery.json")))
        using (var root = CreateIsolatedCompositionRoot(metaDir, store, recovery))
        {
            await using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
            {
                ProjectKey = $"open-close-{cycle}",
                ProjectRootPath = projectDir,
                IndexCacheDirectory = cacheDir,
                IsLazyMode = true
            });
            using var workspace = root.CreateWorkspaceScope(projectSession: session);
            using var vm = root.CreateMainWindowViewModel(workspace, session);
            var host = new StressWorkspaceTabHost(vm, session, workspace);
            using var tabCoordinator = new WorkspaceTabCoordinator(host, () => workspace, ImmediateUiDispatcher.Instance);
            host.Coordinator = tabCoordinator;
            tabCoordinator.Initialize();

            root.SessionRecovery.BeginSession(
                projectKey: session.ProjectKey,
                projectName: $"Cycle_{cycle}",
                projectRootPath: projectDir);

            var scan = ProjectScanner.ScanFolder(projectDir);
            session.AssetsManager.LoadFiles(localBundle);
            Assert.NotEmpty(session.AssetsManager.assetsFileList);

            var handles = session.AssetsManager.ProjectIndex.GetHandles().ToArray();
            Assert.NotEmpty(handles);
            string sig = session.SqliteIndexCache.GetFolderSignature(scan);
            Assert.True(session.SqliteIndexCache.SaveIndexCache(
                projectDir,
                sig,
                scan,
                session.AssetsManager.assetsFileList[0].unityVersion,
                handles,
                preserveSemanticRelations: false));

            foreach (var h in handles.Take(8))
            {
                Assert.NotNull(session.AssetsManager.ResolveHandle(h));
            }

            var firstItem = new AssetItem(handles[0]);
            host.SelectAssetItemInList(firstItem, scrollIntoView: false);
            tabCoordinator.OnAssetSelected(firstItem);

            root.SessionRecovery.ScheduleCheckpoint(state => state.ActiveSearchQuery = $"cycle-{cycle}", debounceMilliseconds: 0);
            root.SessionRecovery.MarkCleanShutdown();
            root.SessionRecovery.FlushPendingCheckpoint();

            Assert.True(session.SqliteIndexCache.WaitForBackgroundWritesIdle(AsyncTimeout));
            tabCoordinator.Teardown();
            session.AssetsManager.Clear();
            Assert.Equal(0, session.AssetsManager.TypeTreePool.PooledTreeCount);
            Assert.Empty(session.AssetsManager.assetsFileList);
        }

        await CleanupSharedStateAsync();

        Directory.Delete(projectDir, recursive: true);
        Directory.Delete(cacheDir, recursive: true);
        Directory.Delete(cycleDir, recursive: true);
        Assert.False(Directory.Exists(projectDir));
        Assert.False(Directory.Exists(cacheDir));
        Assert.False(Directory.Exists(cycleDir));
    }

    private static async Task RunMixedWorkflowIterationAsync(string tempRoot, string sourceBundle, int iteration)
    {
        string iterDir = Path.Combine(tempRoot, $"soak_{iteration + 10}");
        string projectDir = Path.Combine(iterDir, "project");
        string cacheDir = Path.Combine(iterDir, "cache");
        string metaDir = Path.Combine(iterDir, "meta");
        string journalDir = Path.Combine(iterDir, "journals");
        string backupDir = Path.Combine(iterDir, "backups");
        string exportDir = Path.Combine(iterDir, "exports");

        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(metaDir);
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(backupDir);
        Directory.CreateDirectory(exportDir);

        string liveBundle = Path.Combine(projectDir, "fixture.bundle");
        File.Copy(sourceBundle, liveBundle);

        using (var store = new ProjectManagerStore(Path.Combine(metaDir, "projects")))
        using (var recovery = new SessionRecoveryService(Path.Combine(metaDir, "session-recovery.json")))
        using (var root = CreateIsolatedCompositionRoot(metaDir, store, recovery))
        {
            await using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
            {
                ProjectKey = $"soak-proj-{iteration}",
                ProjectRootPath = projectDir,
                IndexCacheDirectory = cacheDir,
                IsLazyMode = true
            });
            using var workspace = root.CreateWorkspaceScope(projectSession: session);
            using var vm = root.CreateMainWindowViewModel(workspace, session);
            var host = new StressWorkspaceTabHost(vm, session, workspace);
            using var tabCoordinator = new WorkspaceTabCoordinator(host, () => workspace, ImmediateUiDispatcher.Instance);
            host.Coordinator = tabCoordinator;
            tabCoordinator.Initialize();

            root.SessionRecovery.BeginSession(projectKey: session.ProjectKey, projectName: "SoakSession", projectRootPath: projectDir);

            var scan = ProjectScanner.ScanFolder(projectDir);
            session.AssetsManager.LoadFiles(liveBundle);
            var sf = Assert.Single(session.AssetsManager.assetsFileList);
            var handles = session.AssetsManager.ProjectIndex.GetHandles().ToArray();
            string sig = session.SqliteIndexCache.GetFolderSignature(scan);
            Assert.True(session.SqliteIndexCache.SaveIndexCache(projectDir, sig, scan, sf.unityVersion, handles, preserveSemanticRelations: false));

            var searchRes = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "fixture", MaxResults = 50 },
                session.AssetsManager.ProjectIndex);
            Assert.NotEmpty(searchRes.Hits);

            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(BuiltInPreviewProviderRegistration.CreateDefaultRegistry(), lifecycle);
            var surfaceHost = new PreviewSessionSurfaceHost(vm.PreviewSession);

            AssetHandle[] previewTargets =
            [
                handles.First(h => h.PathID == Fixture60005TexRgbaPathId),
                handles.First(h => h.Type == ClassIDType.Mesh),
                handles.First(h => h.PathID == Fixture60005MaterialPathId),
                handles.First(h => h.PathID == Fixture60005TextAssetPathId)
            ];
            for (int p = 0; p < previewTargets.Length; p++)
            {
                var h = previewTargets[p];
                var obj = session.AssetsManager.ResolveHandle(h);
                Assert.NotNull(obj);
                var previewRes = await ExecuteAssetPreviewAsync(runner, surfaceHost, $"soak-{iteration}-{p}", h, obj!, p);
                Assert.True(previewRes.IsSuccess, previewRes.FailureMessage);
            }

            var rootGameObjects = MaterializeAndCollectSceneRoots(session.AssetsManager, sf);
            Assert.NotEmpty(rootGameObjects);
            var snapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(session.AssetsManager.assetsFileList, $"SoakScene_{iteration}");
            vm.Scene3DPreview.LoadSnapshot(snapshot, raiseFiltersChanged: false);
            vm.Scene3DPreview.IsWalkModeEnabled = true;
            vm.Scene3DPreview.IsWalkModeEnabled = false;

            var firstTab = vm.WorkspaceTabs.ActiveTab!;
            var secondTab = vm.WorkspaceTabs.OpenNewTab(new WorkspaceTabContext
            {
                Title = "SoakSecondTab",
                ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
                ActiveRightTab = WorkspaceRightTab.Preview,
                SearchQuery = "soak_query"
            });
            Assert.True(vm.WorkspaceTabs.ActivateTab(firstTab));
            Assert.True(vm.WorkspaceTabs.ActivateTab(secondTab));
            Assert.True(vm.WorkspaceTabs.ActivateTab(firstTab));
            vm.WorkspaceTabs.CloseTab(secondTab);

            var editStore = new Scene3DSessionEditStore(clockMilliseconds: () => 0);
            var edit = editStore.GetOrAddTransform("Root", Fixture60005Entry, 1, 2, "project/fixture.bundle", Fixture60005Entry, System.Numerics.Matrix4x4.Identity,
                new Scene3DTransformEditState(NumericsVector3.Zero, System.Numerics.Quaternion.Identity, NumericsVector3.One, true, 0));
            editStore.CommitTransformState(edit, new Scene3DTransformEditState(NumericsVector3.UnitX, System.Numerics.Quaternion.Identity, NumericsVector3.One, true, 0));
            Assert.True(editStore.History.Undo());
            Assert.True(editStore.History.Redo());

            string glbPath = Path.Combine(exportDir, "soak.glb");
            var glbRes = new SceneGlbExportService().ExportScene(
                rootGameObjects,
                new SceneGlbExportOptions { OutputPath = glbPath, SceneName = "SoakScene", WriteManifest = false });
            Assert.True(glbRes.Success, glbRes.ErrorMessage);
            Assert.True(File.Exists(glbPath));

            using (var cancelCts = new CancellationTokenSource())
            {
                var soakCancelIndex = new ProjectIndex();
                soakCancelIndex.AddRecord("soak_cancel_a.assets", liveBundle, 9_100_001L, "soak_probe_a", ClassIDType.TextAsset, string.Empty, 0, 128);
                soakCancelIndex.AddRecord("soak_cancel_b.assets", liveBundle, 9_100_002L, "soak_probe_b", ClassIDType.TextAsset, string.Empty, 0, 128);
                bool soakCancelFired = false;

                Assert.ThrowsAny<OperationCanceledException>(() =>
                    GlobalProjectQueryService.SearchAssetsWithContentReader(
                        new GlobalSearchQuery
                        {
                            QueryText = "nonexistent_soak_needle_xyz",
                            SearchTextAssetContents = true
                        },
                        soakCancelIndex,
                        assetsManager: null,
                        textContentOverride: _ =>
                        {
                            soakCancelFired = true;
                            cancelCts.Cancel();
                            return "no_match_soak_payload"u8.ToArray();
                        },
                        ct: cancelCts.Token));
                Assert.True(soakCancelFired, "Soak cancellation callback did not fire mid-scan.");
            }

            lifecycle.ReleaseActiveSession();
            surfaceHost.ClearSurface();
            session.AssetsManager.Clear();

            string preSha = ComputeSha256(liveBundle);
            string stagedPath = Path.Combine(iterDir, "staged.bundle");
            BundleTextAssetEditor.WriteRepackedCopy(
                liveBundle,
                Fixture60005Entry,
                Fixture60005TextAssetPathId,
                Encoding.UTF8.GetBytes($"soak-commit-{iteration}"),
                stagedPath,
                UnityFsCompressionMode.Lz4);
            var txRes = await AssetEditTransaction.ExecuteAsync(
                [FileEditOperation.FromStagedFile(liveBundle, stagedPath, expectedOriginalSha256: preSha, label: "soak-edit")],
                new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupDirectory = backupDir,
                    RootDirectory = projectDir,
                    BackupPolicy = new TransactionBackupPolicy { Mode = TransactionBackupMode.Disabled }
                });
            Assert.Equal(TransactionStatus.Committed, txRes.Status);
            File.Delete(stagedPath);

            Assert.True(session.SqliteIndexCache.WaitForBackgroundWritesIdle(AsyncTimeout));
            root.SessionRecovery.MarkCleanShutdown();
            root.SessionRecovery.FlushPendingCheckpoint();
            tabCoordinator.Teardown();
        }

        await CleanupSharedStateAsync();
        Assert.Empty(Directory.EnumerateFiles(iterDir, "*.tmp", SearchOption.AllDirectories));
        Directory.Delete(iterDir, recursive: true);
        Assert.False(Directory.Exists(iterDir));
    }

    private static List<GameObject> MaterializeAndCollectSceneRoots(AssetsManager assetsManager, SerializedFile serializedFile)
    {
        var requiredTypes = SceneGlbExportService.GetRequiredSceneObjectTypes(
            includeAnimations: false,
            exportCamerasAndLights: true,
            resolveStaticScriptSpawns: false);
        requiredTypes.Add(ClassIDType.Texture2D);
        SceneGlbExportService.MaterializeSceneObjectsForFile(assetsManager, serializedFile, requiredTypes);
        return SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(serializedFile, includeInactive: true);
    }

    private static void RunSceneLoadAssembleResetCycle(string fixturePath, int cycle)
    {
        var sceneVm = new Scene3DPreviewViewModel();
        using var mgr = new AssetsManager { LazyLoading = true };
        mgr.LoadFiles(fixturePath);
        Assert.NotEmpty(mgr.assetsFileList);

        var snapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(mgr.assetsFileList, $"SceneCycle_{cycle}");
        sceneVm.LoadSnapshot(snapshot, raiseFiltersChanged: false);
        sceneVm.IsWalkModeEnabled = (cycle & 1) == 0;
        sceneVm.IsWalkModeEnabled = false;

        foreach (var handle in mgr.ProjectIndex.GetHandles().Where(h => h.Type == ClassIDType.Mesh).Take(4))
        {
            if (mgr.ResolveHandle(handle) is Mesh mesh)
            {
                _ = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh);
            }
        }

        sceneVm.LoadSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "Empty" }, raiseFiltersChanged: false);
        mgr.Clear();
        Assert.Equal(0, mgr.TypeTreePool.PooledTreeCount);
        Assert.Empty(mgr.assetsFileList);
    }

    private void RunSkiaSoftwareRenderCycles(int cycles)
    {
        for (int warm = 0; warm < 4; warm++)
        {
            RenderSingleSkiaFrame(warm);
        }

        ResourceSnapshot baseline = ResourceSnapshot.Capture();
        int half = cycles / 2;
        for (int i = 0; i < half; i++)
        {
            RenderSingleSkiaFrame(i);
        }

        ResourceSnapshot midpoint = ResourceSnapshot.Capture();
        for (int i = half; i < cycles; i++)
        {
            RenderSingleSkiaFrame(i);
        }

        ResourceSnapshot final = ResourceSnapshot.Capture();
        LogSnapshotTransition($"SkiaSoftware ({cycles} cycles)", baseline, midpoint, final);
        AssertBoundedGrowth("SkiaSoftware", baseline, final, maxHeapDeltaBytes: 24 * MiB, maxLohDeltaBytes: 16 * MiB, maxWorkingSetDeltaBytes: 128 * MiB, maxHandleDelta: 32);
        AssertBoundedGrowth("SkiaSoftware-plateau", midpoint, final, maxHeapDeltaBytes: 8 * MiB, maxLohDeltaBytes: 8 * MiB, maxWorkingSetDeltaBytes: 64 * MiB, maxHandleDelta: 8);
    }

    private static void RenderSingleSkiaFrame(int index)
    {
        var info = new SKImageInfo(128, 128, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        Assert.NotNull(surface);
        var canvas = surface!.Canvas;
        byte r = (byte)((index * 23) & 0xFF);
        byte g = (byte)((index * 47 + 64) & 0xFF);
        byte b = (byte)((index * 71 + 128) & 0xFF);
        canvas.Clear(new SKColor(r, g, b, 255));

        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(0f, 0f),
            new SKPoint(128f, 128f),
            [new SKColor(r, g, b, 255), new SKColor(255, 255, 255, 255)],
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, Shader = shader };
        using var path = new SKPath();
        path.AddCircle(64f, 64f, 32f);
        canvas.DrawPath(path, paint);

        using var snapshot = surface.Snapshot();
        using var bitmap = new SKBitmap(info);
        Assert.True(snapshot.ReadPixels(info, bitmap.GetPixels(), info.RowBytes, 0, 0));
        SKColor corner = bitmap.GetPixel(2, 2);
        Assert.Equal(r, corner.Red);
        Assert.Equal(g, corner.Green);
        Assert.Equal(b, corner.Blue);

        using var png = snapshot.Encode(SKEncodedImageFormat.Png, 80);
        Assert.NotNull(png);
        Assert.True(png!.Size > 0);
    }

    private void RunD3D11ResourceCycles(int cycles)
    {
        D3D11PreviewDevice? disposedDevice = null;
        using (var device = new D3D11PreviewDevice())
        {
            disposedDevice = device;
            using var scope = device.EnterContextScope();
            ResourceSnapshot before = ResourceSnapshot.Capture();
            ExecuteDeviceResourceCycles(device, cycles, () => device.CaptureMemoryMetrics(), out PreviewMemoryMetrics baseline, out PreviewMemoryMetrics final);
            ResourceSnapshot after = ResourceSnapshot.Capture();
            LogSnapshotTransition($"Direct3D11 resource cycles ({cycles})", before, after, after);
            Assert.Equal(0, baseline.BufferBytes);
            Assert.Equal(0, baseline.TextureBytes);
            Assert.Equal(baseline.BufferBytes, final.BufferBytes);
            Assert.Equal(baseline.TextureBytes, final.TextureBytes);
            Assert.Equal(baseline.StagingBytes, final.StagingBytes);
            Assert.Equal(baseline.DeviceResourceBytes, final.DeviceResourceBytes);
        }
        Assert.Equal(0, disposedDevice.TrackedGpuMemoryBytes);
        Assert.Equal(0, disposedDevice.ReportedMemoryPressureBytes);

        int handlesBefore = ResourceSnapshot.Capture().HandleCount;
        for (int i = 0; i < 6; i++)
        {
            using var transient = new D3D11PreviewDevice();
            using var transientScope = transient.EnterContextScope();
            var tex = transient.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            transient.ClearColor(tex, new NumericsVector4(0.1f, 0.7f, 0.2f, 1f));
            transient.DestroyTexture(tex);
            transient.Flush();
        }
        int handlesAfter = ResourceSnapshot.Capture().HandleCount;
        if (handlesBefore > 0 && handlesAfter > 0)
        {
            Assert.True(handlesAfter - handlesBefore <= 24, $"Direct3D11 device churn handle leak: {handlesBefore} -> {handlesAfter}");
        }
    }

    private (bool IsSoftware, string AdapterName) RunVulkanResourceCycles(int cycles, bool forceSoftware)
    {
        using var device = new VulkanPreviewDevice(forceSoftware: forceSoftware);
        using var scope = device.EnterContextScope();
        bool isSoftware = forceSoftware || device.Capabilities.IsSoftwareRenderer;
        string adapterName = device.AdapterName;
        string modeLabel = isSoftware ? "software" : "hardware";

        int osHandlesBefore = -1;
        ExecuteDeviceResourceCycles(
            device,
            cycles,
            () => device.CaptureMemoryMetrics(),
            out PreviewMemoryMetrics baseline,
            out PreviewMemoryMetrics final,
            afterWarmup: () => osHandlesBefore = VulkanZeroCopyHandleTracker.GetCurrentProcessOsHandleCount());

        if (device.ZeroCopyCapabilities.IsSupported)
        {
            var zeroCopyBefore = VulkanZeroCopyHandleTracker.CaptureSnapshot();
            for (int i = 0; i < 5; i++)
            {
                var exportTex = device.CreateExportablePresentTexture(32, 32, PreviewTextureFormat.Rgba8Unorm);
                Assert.True(device.TryExportTextureZeroCopy(exportTex, out var exportInfo));
                Assert.True(exportInfo.IsValid);
                VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
                device.DestroyTexture(exportTex);
                device.Flush();
                if (i == 0)
                {
                    osHandlesBefore = VulkanZeroCopyHandleTracker.GetCurrentProcessOsHandleCount();
                }
            }
            var zeroCopyAfter = VulkanZeroCopyHandleTracker.CaptureSnapshot();
            Assert.True(zeroCopyAfter.TotalExported > zeroCopyBefore.TotalExported,
                "Expected Vulkan zero-copy export cycles to export at least one OS handle.");
            Assert.Equal(zeroCopyBefore.ActiveUnclosed, zeroCopyAfter.ActiveUnclosed);
        }
        else
        {
            _output.WriteLine($"Vulkan ({modeLabel}, {adapterName}) zero-copy unavailable: {device.ZeroCopyCapabilities.UnavailableReason}");
        }

        _ = device.TrimUnusedMemory();

        Assert.Equal(0, device.DeferredDestroyPendingCount);
        Assert.Equal(baseline.BufferBytes, final.BufferBytes);
        Assert.Equal(baseline.TextureBytes, final.TextureBytes);
        Assert.Equal(baseline.DeviceResourceBytes, final.DeviceResourceBytes);

        int osHandlesAfter = VulkanZeroCopyHandleTracker.GetCurrentProcessOsHandleCount();
        if (osHandlesBefore > 0 && osHandlesAfter > 0)
        {
            Assert.True(osHandlesAfter - osHandlesBefore <= 16,
                $"Vulkan ({modeLabel}, {adapterName}) OS handle leak: {osHandlesBefore} -> {osHandlesAfter}.");
        }
        _output.WriteLine($"Vulkan ({modeLabel}, {adapterName}) {cycles} cycles clean: bufferBytes={final.BufferBytes}, textureBytes={final.TextureBytes}, handles={osHandlesBefore}->{osHandlesAfter}");
        return (isSoftware, adapterName);
    }

    private static void ExecuteDeviceResourceCycles(
        IShaderPreviewDevice device,
        int cycles,
        Func<PreviewMemoryMetrics> captureMetrics,
        out PreviewMemoryMetrics baseline,
        out PreviewMemoryMetrics final,
        Action? afterWarmup = null)
    {
        byte[] vbPayload = new byte[4096];
        for (int i = 0; i < vbPayload.Length; i++)
        {
            vbPayload[i] = (byte)(i & 0xFF);
        }

        void RunOne(int step)
        {
            var vb = device.CreateBuffer(vbPayload, PreviewBufferKind.Vertex, mutable: false);
            var rtA = device.CreateTexture(new PreviewTextureDesc(32, 32, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var rtB = device.CreateTexture(new PreviewTextureDesc(32, 32, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var sampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 0));

            device.ClearColor(rtA, new NumericsVector4(0.25f, 0.5f, 0.75f, 1f));
            device.CopyColor(rtA, rtB, resolveMultisample: false);
            if ((step & 3) == 0)
            {
                byte[] px = device.ReadPixels(rtB, 32, 32, PreviewTextureFormat.Rgba8Unorm);
                Assert.InRange(px[0], (byte)60, (byte)68);
                Assert.InRange(px[1], (byte)124, (byte)132);
                Assert.InRange(px[2], (byte)188, (byte)196);
                Assert.Equal((byte)255, px[3]);
            }

            device.DestroySampler(sampler);
            device.DestroyTexture(rtB);
            device.DestroyTexture(rtA);
            device.DestroyBuffer(vb);
            device.Flush();
        }

        // Use step 0 so warmup executes ReadPixels and populates the device-lifetime staging cache before baseline.
        RunOne(0);
        afterWarmup?.Invoke();
        baseline = captureMetrics();

        for (int i = 0; i < cycles; i++)
        {
            RunOne(i);
        }

        final = captureMetrics();
    }

    private static (string GlbSha, string TextSha, string TexSha, string[] UnityProjectFiles) RunSingleMultiFormatExportCycle(
        string cycleDir,
        IReadOnlyList<GameObject> rootGameObjects,
        AssetItem textItem,
        ExportConversionContext convCtx7,
        AssetItem texItem,
        ExportConversionContext convCtx6,
        ExportOptionsState exportOptions)
    {
        string glbPath = Path.Combine(cycleDir, "scene.glb");
        string unityDir = Path.Combine(cycleDir, "unity_project");
        string assetsDir = Path.Combine(cycleDir, "typed_assets");
        string texDir = Path.Combine(cycleDir, "tex_assets");
        Directory.CreateDirectory(unityDir);
        Directory.CreateDirectory(assetsDir);
        Directory.CreateDirectory(texDir);

        var glbResult = new SceneGlbExportService().ExportScene(
            rootGameObjects,
            new SceneGlbExportOptions
            {
                OutputPath = glbPath,
                SceneName = "StressExportScene",
                WriteManifest = false,
                IncludeAnimations = false
            });
        Assert.True(glbResult.Success, glbResult.ErrorMessage);
        Assert.True(File.Exists(glbPath));

        var unityResult = new UnityProjectExporterService().ExportSceneToUnityProject(
            rootGameObjects,
            new UnityProjectExportOptions
            {
                OutputDirectory = unityDir,
                SceneName = "StressExportScene",
                WriteManifest = false
            });
        Assert.True(unityResult.Success, unityResult.ErrorMessage);

        Assert.True(AssetExportService.ExportStandardConvertedAsset(textItem, assetsDir, convCtx7, exportOptions));
        string textFile = Assert.Single(Directory.GetFiles(assetsDir));

        Assert.True(AssetExportService.ExportStandardConvertedAsset(texItem, texDir, convCtx6, exportOptions));
        string texFile = Assert.Single(Directory.GetFiles(texDir, "*.png"));

        string[] unityFiles = Directory.EnumerateFiles(unityDir, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(unityDir, p).Replace('\\', '/'))
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(unityFiles);

        return (ComputeSha256(glbPath), ComputeSha256(textFile), ComputeSha256(texFile), unityFiles);
    }

    private static async Task<Exception?> CaptureTaskOutcomeAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static Task<PreviewExecutionResult> ExecutePooledDevicePreviewAsync(
        PreviewPipelineRunner runner,
        IPreviewSurfaceHost host,
        string tag,
        int index)
    {
        var identity = new PreviewAssetIdentity(
            ProjectSessionId: "stress-pooled-proj",
            TabId: "stress-pooled-tab",
            AssetUniqueId: $"pooled#{tag}#{index}",
            PathId: 800_000L + index,
            SerializedFileName: "pooled.assets",
            ClassId: ClassIDType.Shader,
            DisplayName: $"PooledExercise_{index}");

        var request = new PreviewResolutionRequest(
            Identity: identity,
            ForceReload: true,
            AllowFallback: false);

        var capability = new PreviewCapabilityContext
        {
            Identity = identity,
            ClassId = ClassIDType.Shader
        };

        return runner.ExecuteAsync(request, capability, host);
    }

    private static Task<PreviewExecutionResult> ExecuteAssetPreviewAsync(
        PreviewPipelineRunner runner,
        IPreviewSurfaceHost host,
        string tag,
        AssetHandle handle,
        AssetStudio.Object obj,
        int index)
    {
        var identity = new PreviewAssetIdentity(
            ProjectSessionId: "stress-preview-proj",
            TabId: "stress-preview-tab",
            AssetUniqueId: $"{handle.UniqueID}#{tag}#{index}",
            PathId: handle.PathID,
            SerializedFileName: handle.SerializedFileName,
            ClassId: handle.Type,
            DisplayName: handle.Name);

        var request = new PreviewResolutionRequest(
            Identity: identity,
            AssetItem: new AssetItem(handle),
            AssetObject: obj,
            ForceReload: true,
            AllowFallback: true);

        var capability = new PreviewCapabilityContext
        {
            Identity = identity,
            AssetItem = request.AssetItem,
            AssetObject = obj,
            ClassId = handle.Type
        };

        return runner.ExecuteAsync(request, capability, host);
    }

    private static ApplicationCompositionRoot CreateIsolatedCompositionRoot(
        string rootPath,
        ProjectManagerStore store,
        SessionRecoveryService recovery)
        => new(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = store,
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(rootPath, "workspace-productivity.json")),
            SessionRecovery = recovery,
            ModHistory = new ModHistoryStore(Path.Combine(rootPath, "mod-history.json")),
            ProjectAnalysis = new ProjectAnalysisService(Path.Combine(rootPath, "analysis"))
        });

    private static async Task CleanupSharedStateAsync()
    {
        await ProjectSessionMemoryReclaimer.CancelAndDrainPendingReclaimAsync().WaitAsync(AsyncTimeout);
        ShaderPreviewSceneCache.Shared.Clear(clearSharedSegmentCache: false);
        OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions();
        SqliteConnection.ClearAllPools();
    }

    private void LogSnapshotTransition(string label, ResourceSnapshot baseline, ResourceSnapshot peak, ResourceSnapshot final)
    {
        _output.WriteLine(
            $"{label}: " +
            $"WS {baseline.WorkingSetBytes / (double)MiB:F1} -> peak {peak.WorkingSetBytes / (double)MiB:F1} -> final {final.WorkingSetBytes / (double)MiB:F1} MiB | " +
            $"Heap {baseline.ManagedHeapBytes / (double)MiB:F1} -> final {final.ManagedHeapBytes / (double)MiB:F1} MiB | " +
            $"LOH {baseline.LohBytes / (double)MiB:F1} -> final {final.LohBytes / (double)MiB:F1} MiB | " +
            $"Handles {baseline.HandleCount} -> final {final.HandleCount}");
    }

    private static void AssertBoundedGrowth(
        string scenario,
        ResourceSnapshot baseline,
        ResourceSnapshot final,
        long maxHeapDeltaBytes,
        long maxLohDeltaBytes,
        long maxWorkingSetDeltaBytes,
        int maxHandleDelta)
    {
        long heapDelta = final.ManagedHeapBytes - baseline.ManagedHeapBytes;
        long lohDelta = final.LohBytes - baseline.LohBytes;
        long wsDelta = final.WorkingSetBytes - baseline.WorkingSetBytes;
        int handleDelta = final.HandleCount - baseline.HandleCount;

        Assert.True(
            heapDelta <= maxHeapDeltaBytes,
            $"{scenario}: managed heap grew by {heapDelta / (double)MiB:F2} MiB (limit {maxHeapDeltaBytes / (double)MiB:F2} MiB).");

        Assert.True(
            lohDelta <= maxLohDeltaBytes,
            $"{scenario}: LOH grew by {lohDelta / (double)MiB:F2} MiB (limit {maxLohDeltaBytes / (double)MiB:F2} MiB).");

        if (baseline.WorkingSetBytes > 0 && final.WorkingSetBytes > 0)
        {
            Assert.True(
                wsDelta <= maxWorkingSetDeltaBytes,
                $"{scenario}: working set grew by {wsDelta / (double)MiB:F2} MiB (limit {maxWorkingSetDeltaBytes / (double)MiB:F2} MiB).");
        }

        if (baseline.HandleCount > 0 && final.HandleCount > 0)
        {
            Assert.True(
                handleDelta <= maxHandleDelta,
                $"{scenario}: handle count grew by {handleDelta} ({baseline.HandleCount} -> {final.HandleCount}, limit {maxHandleDelta}).");
        }
    }

    private static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static void ForceCompactingGc()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private readonly record struct ResourceSnapshot(
        long WorkingSetBytes,
        long ManagedHeapBytes,
        long LohBytes,
        int HandleCount)
    {
        public static ResourceSnapshot Capture()
        {
            ForceCompactingGc();
            var gcInfo = GC.GetGCMemoryInfo();
            long lohBytes = gcInfo.GenerationInfo.Length > 3
                ? gcInfo.GenerationInfo[3].SizeAfterBytes
                : 0L;
            long managedHeap = GC.GetTotalMemory(forceFullCollection: false);
            long workingSet = 0L;
            int handles = 0;
            try
            {
                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                workingSet = proc.WorkingSet64;
            }
            catch
            {
            }

            handles = VulkanZeroCopyHandleTracker.GetCurrentProcessOsHandleCount();
            return new ResourceSnapshot(workingSet, managedHeap, lohBytes, handles);
        }

        public ResourceSnapshot MaxWith(ResourceSnapshot other) => new(
            Math.Max(WorkingSetBytes, other.WorkingSetBytes),
            Math.Max(ManagedHeapBytes, other.ManagedHeapBytes),
            Math.Max(LohBytes, other.LohBytes),
            Math.Max(HandleCount, other.HandleCount));
    }

    private sealed class TempTestDir : IDisposable
    {
        public string Root { get; }

        public TempTestDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"AssetStudio_Stress_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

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

    private sealed class PreviewSessionSurfaceHost : IPreviewSurfaceHost
    {
        private readonly object _lock = new();
        private readonly PreviewSessionViewModel _previewVm;
        private readonly List<long> _committedGenerations = new();
        private PreviewPresentationModel? _lastPresentation;
        private PreviewSurfaceKind _activeSurfaceKind = PreviewSurfaceKind.None;

        public PreviewSessionSurfaceHost(PreviewSessionViewModel previewVm)
        {
            _previewVm = previewVm;
        }

        public bool IsClosingOrClosed { get; set; }

        public PreviewSurfaceKind ActiveSurfaceKind
        {
            get { lock (_lock) { return _activeSurfaceKind; } }
        }

        public PreviewPresentationModel? LastPresentation
        {
            get { lock (_lock) { return _lastPresentation; } }
        }

        public void ResetGenerationTracking()
        {
            lock (_lock)
            {
                _committedGenerations.Clear();
            }
        }

        public long[] CommittedGenerationsSnapshot()
        {
            lock (_lock)
            {
                return _committedGenerations.ToArray();
            }
        }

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
            if (IsClosingOrClosed || cancellationToken.IsCancellationRequested || !session.IsCurrentAndUsable)
            {
                return ValueTask.FromResult(false);
            }

            action();
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> PresentAsync(PreviewSession session, PreviewPresentationModel presentation, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (IsClosingOrClosed || cancellationToken.IsCancellationRequested || !session.IsCurrentAndUsable)
                {
                    return ValueTask.FromResult(false);
                }

                _lastPresentation = presentation;
                _activeSurfaceKind = presentation.SurfaceKind;
                _committedGenerations.Add(session.SessionGeneration);
            }

            _previewVm.ShowTextPreview(
                presentation.TextContent ?? presentation.Title,
                presentation.SurfaceKind,
                asset: null,
                title: presentation.Title,
                truncate: true);
            return ValueTask.FromResult(true);
        }

        public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null)
        {
            lock (_lock)
            {
                _lastPresentation = null;
                _activeSurfaceKind = PreviewSurfaceKind.None;
            }

            _previewVm.ShowTextPreview(string.Empty, PreviewSurfaceKind.None, asset: null, title: placeholderTitle ?? string.Empty, truncate: false);
        }

        public void SuspendActiveSurface() { }
        public void ResumeActiveSurface() { }

        public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null)
        {
            if (!IsClosingOrClosed && session.IsCurrentAndUsable && !isLoading)
            {
                _previewVm.IsLoading = false;
            }
        }
    }

    private sealed class PooledDeviceExerciseProvider : IPreviewProvider
    {
        public PooledDeviceExerciseProvider()
        {
            Descriptor = new PreviewProviderDescriptor(
                ProviderId: "test.pooled-device-exercise",
                DisplayName: "Pooled Device Exercise",
                Priority: 300,
                SupportedClassIds: new HashSet<ClassIDType> { ClassIDType.Shader },
                PrimarySurface: PreviewSurfaceKind.Shader,
                FallbackAllowed: false);
        }

        public PreviewProviderDescriptor Descriptor { get; }
        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context) => PreviewCapabilityVerdict.Supported(300);
        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(PreviewDependencyBundle.Empty);
        public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PreviewDecodedPayload(Descriptor.ProviderId, data: context.Request.Identity.DisplayName, formatName: "PooledTest"));
        public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PreviewPreparedData(Descriptor.ProviderId, PreviewSurfaceKind.Shader, data: decoded.Data));
        public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) =>
            new()
            {
                ProviderId = Descriptor.ProviderId,
                SurfaceKind = PreviewSurfaceKind.Shader,
                Title = context.Request.Identity.DisplayName,
                TextContent = context.Request.Identity.DisplayName
            };

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            SharedPreviewDeviceLease lease = context.SharedDevicePool!.AcquireLease();
            GpuBufferHandle buffer = default;
            GpuTextureHandle texture = default;
            GpuSamplerHandle sampler = default;
            try
            {
                var device = lease.Device;
                using var scope = device.EnterContextScope();
                byte[] vb = [1, 2, 3, 4];
                buffer = device.CreateBuffer(vb, PreviewBufferKind.Vertex, mutable: false);
                texture = device.CreateTexture(new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                sampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 0));

                bool presented = await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
                if (!presented)
                {
                    ReleaseResources(lease, buffer, texture, sampler);
                    return new DelegatePreviewActiveHandle(Descriptor.ProviderId, PreviewSurfaceKind.Shader);
                }

                return new PooledGpuExerciseHandle(Descriptor.ProviderId, PreviewSurfaceKind.Shader, lease, buffer, texture, sampler);
            }
            catch
            {
                ReleaseResources(lease, buffer, texture, sampler);
                throw;
            }
        }

        private static void ReleaseResources(
            SharedPreviewDeviceLease lease,
            GpuBufferHandle buffer,
            GpuTextureHandle texture,
            GpuSamplerHandle sampler)
        {
            try
            {
                var device = lease.Device;
                using var scope = device.EnterContextScope();
                if (sampler.IsValid) device.DestroySampler(sampler);
                if (texture.IsValid) device.DestroyTexture(texture);
                if (buffer.IsValid) device.DestroyBuffer(buffer);
            }
            finally
            {
                lease.Dispose();
            }
        }

        private sealed class PooledGpuExerciseHandle : IPreviewActiveHandle
        {
            private SharedPreviewDeviceLease? _lease;
            private GpuBufferHandle _buffer;
            private GpuTextureHandle _texture;
            private GpuSamplerHandle _sampler;

            public PooledGpuExerciseHandle(
                string providerId,
                PreviewSurfaceKind surfaceKind,
                SharedPreviewDeviceLease lease,
                GpuBufferHandle buffer,
                GpuTextureHandle texture,
                GpuSamplerHandle sampler)
            {
                ProviderId = providerId;
                SurfaceKind = surfaceKind;
                _lease = lease;
                _buffer = buffer;
                _texture = texture;
                _sampler = sampler;
            }

            public string ProviderId { get; }
            public PreviewSurfaceKind SurfaceKind { get; }
            public void Suspend() { }
            public void Resume() { }
            public PreviewMemorySnapshot CaptureMemorySnapshot() => PreviewMemorySnapshot.Zero;

            public void Dispose()
            {
                var lease = Interlocked.Exchange(ref _lease, null);
                if (lease == null)
                {
                    return;
                }

                var buffer = _buffer;
                var texture = _texture;
                var sampler = _sampler;
                _buffer = default;
                _texture = default;
                _sampler = default;
                ReleaseResources(lease, buffer, texture, sampler);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FaultingPreviewProvider : IPreviewProvider
    {
        public FaultingPreviewProvider(string providerId, PreviewSurfaceKind surfaceKind)
        {
            Descriptor = new PreviewProviderDescriptor(providerId, providerId, 250, new HashSet<ClassIDType>(), surfaceKind, FallbackAllowed: false);
        }

        public PreviewProviderDescriptor Descriptor { get; }
        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context) => PreviewCapabilityVerdict.Supported(250);
        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) => ValueTask.FromResult(PreviewDependencyBundle.Empty);
        public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Injected preview provider failure.");
        public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) =>
            throw new NotSupportedException();
        public ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(PreviewPipelineContext context, PreviewPresentationModel presentation, IPreviewSurfaceHost surfaceHost, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class CountingMockGpuDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;
        private int _liveBuffers;
        private int _liveTextures;
        private int _liveSamplers;
        private int _livePipelines;

        public string BackendName => "Tracking D3D11";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities => new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: false);

        public int LiveResourceCount =>
            Volatile.Read(ref _liveBuffers)
            + Volatile.Read(ref _liveTextures)
            + Volatile.Read(ref _liveSamplers)
            + Volatile.Read(ref _livePipelines);

        public IDisposable EnterContextScope() => NoopScope.Instance;

        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
        {
            Interlocked.Increment(ref _liveBuffers);
            return new GpuBufferHandle(Interlocked.Increment(ref _nextId));
        }

        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public void DestroyBuffer(GpuBufferHandle buffer)
        {
            if (buffer.IsValid) Interlocked.Decrement(ref _liveBuffers);
        }

        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(Interlocked.Increment(ref _nextId));
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(Interlocked.Increment(ref _nextId));

        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default)
        {
            Interlocked.Increment(ref _liveTextures);
            return new GpuTextureHandle(Interlocked.Increment(ref _nextId));
        }

        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public void DestroyTexture(GpuTextureHandle texture)
        {
            if (texture.IsValid) Interlocked.Decrement(ref _liveTextures);
        }

        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
        {
            Interlocked.Increment(ref _liveSamplers);
            return new GpuSamplerHandle(Interlocked.Increment(ref _nextId));
        }

        public void DestroySampler(GpuSamplerHandle sampler)
        {
            if (sampler.IsValid) Interlocked.Decrement(ref _liveSamplers);
        }

        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
        {
            Interlocked.Increment(ref _livePipelines);
            return new GpuGraphicsPipelineHandle(Interlocked.Increment(ref _nextId));
        }

        public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline)
        {
            if (pipeline.IsValid) Interlocked.Decrement(ref _livePipelines);
        }

        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(Interlocked.Increment(ref _nextId));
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
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => new byte[width * height * 4];
        public void Dispose() { }

        private sealed class NoopScope : IDisposable
        {
            public static readonly NoopScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class StressWorkspaceTabHost : IWorkspaceTabHost
    {
        private readonly ProjectSessionScope _session;
        private readonly WorkspaceScope _workspace;

        public StressWorkspaceTabHost(MainWindowViewModel viewModel, ProjectSessionScope session, WorkspaceScope workspace)
        {
            ViewModel = viewModel;
            _session = session;
            _workspace = workspace;
        }

        public bool IsClosingOrClosed { get; set; }
        public bool IsReturningToProjectManager { get; set; }
        public bool IsNavigatingHistory { get; set; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager => _session.AssetsManager;
        public SQLiteProjectIndexCache SqliteCache => _session.SqliteIndexCache;
        public ProjectScanResult? CurrentScanResult => null;
        public long LazyIndexingSessionId => 1;
        public IReadOnlyList<AssetItem> EagerExportableAssets => ViewModel.AssetList.EagerExportableAssets;
        public IReadOnlyList<GameObjectNode> FallbackSceneTreeNodes { get; } = Array.Empty<GameObjectNode>();
        public bool HasExplicitAssetContextItem => false;

        public int SelectedLeftTabIndex { get; set; } = (int)WorkspaceLeftTab.AssetList;
        public int SelectedRightTabIndex { get; set; } = (int)WorkspaceRightTab.Preview;
        public string SearchBoxText { get; set; } = string.Empty;
        public AssetItem? SelectedAsset { get; set; }
        public GameObjectNode? SelectedSceneNode { get; set; }
        public ContainerTreeNode? SelectedContainerNode { get; set; }
        public WorkspaceTabCameraPose CameraPose { get; set; }
        public bool HasCameraPose { get; set; }
        public WorkspaceTabCoordinator? Coordinator { get; set; }
        public Scene3DPreviewSnapshot? SceneSnapshot { get; set; }
        public int SuspendCount { get; private set; }
        public int ResumeCount { get; private set; }

        public string GetCurrentProductivityProjectKey() => _session.ProjectKey;
        public string? GetCurrentCacheFolderPath() => _session.ProjectRootPath;
        public int? GetSelectedLeftTabIndex() => SelectedLeftTabIndex;
        public int? GetSelectedRightTabIndex() => SelectedRightTabIndex;
        public void SetSelectedLeftTabIndex(int index) => SelectedLeftTabIndex = index;
        public void SetSelectedRightTabIndex(int index) => SelectedRightTabIndex = index;
        public string GetCurrentSearchBoxText() => SearchBoxText;
        public void SetSearchBoxText(string text, bool cancelDebounce) => SearchBoxText = text;
        public AssetItem? GetSelectedAssetItem() => SelectedAsset;
        public AssetItem? GetNewTabTargetAssetItem() => SelectedAsset;
        public GameObjectNode? GetSelectedSceneTreeNode() => SelectedSceneNode;
        public ContainerTreeNode? GetSelectedContainerTreeNode() => SelectedContainerNode;
        public AssetItem? ResolveAssetItemForContainerNode(ContainerTreeNode node) => null;
        public void SelectAssetItemInList(AssetItem? item, bool scrollIntoView) => SelectedAsset = item;
        public void SelectSceneTreeNode(GameObjectNode? node, bool scrollIntoView) => SelectedSceneNode = node;
        public void ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes) => ViewModel.AssetList.SetSelectedClassTypes(selectedTypes);
        public WorkspaceTabScrollOffsets CaptureScrollOffsets() => default;
        public void RestoreScrollOffsets(WorkspaceTabScrollOffsets offsets) { }
        public WorkspaceTabDockedEditorMetadata CaptureDockedEditorMetadata() => default;
        public void ResetFormCore() { }
        public void CancelPendingPreview() { }
        public void CancelPendingScene3DPreview() { }
        public void SuspendPreviewForHiddenTab()
        {
            SuspendCount++;
            SelectedLeftTabIndex = -1;
            SelectedRightTabIndex = -1;
            SearchBoxText = string.Empty;
            SelectedAsset = null;
            HasCameraPose = false;
            CameraPose = default;
            ViewModel.Scene3DPreview.IsWalkModeEnabled = false;
        }
        public void ResumeGlPreviewAfterHiddenTab() => ResumeCount++;
        public void ResumePreviewAfterHiddenTab() => ResumeCount++;
        public void ClearScene3DAndLive2DPreviewState()
        {
            if (Coordinator != null)
            {
                Coordinator.ActiveScene3DTabState = null;
            }
            if (ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading)
            {
                ViewModel.Scene3DPreview.ClearScene();
            }
            HasCameraPose = false;
            CameraPose = default;
        }
        public void ClearPreview(string? message = null) { }
        public void QueuePreviewAsset(AssetItem item, bool immediate) { }
        public void InspectSceneHierarchyNode(GameObjectNode node, bool updateWorkspaceTab) { }
        public void RefreshLazySceneHierarchyNow(long expectedSessionId, bool forceFullScan) { }
        public Task ExpandLazySceneNodeAsync(GameObjectNode sceneRootNode) => Task.CompletedTask;
        public Task FilterAssetListAsync(CancellationToken token) => Task.CompletedTask;
        public Task<AssetItem?> LocateAssetItemInAssetListAsync(AssetReferenceItem target)
            => Task.FromResult(EagerExportableAssets.FirstOrDefault(a => a.PathID == target.PathId));
        public Task UpdateDumpForSelectedAssetAsync() => Task.CompletedTask;
        public Task UpdateReferencesForActiveSelectionAsync() => Task.CompletedTask;
        public Task UpdateScriptForActiveSelectionAsync() => Task.CompletedTask;
        public Task PreviewSceneHierarchyNodeIn3DAsync(GameObjectNode? selectedNode, bool entireScene, WorkspaceTabScene3DState? restoreSceneState, bool skipWorkspaceTabUpdate)
        {
            if (restoreSceneState != null && Coordinator != null)
            {
                if (SceneSnapshot != null)
                {
                    ViewModel.Scene3DPreview.LoadSnapshot(SceneSnapshot, raiseFiltersChanged: false);
                }
                Coordinator.ApplyRestoredScene3DCameraPoseAndWalkMode(restoreSceneState);
                Coordinator.SyncActiveScene3DTabStateAfterLoad(restoreSceneState, restoreSceneState.SceneTitle, persist: false);
            }
            return Task.CompletedTask;
        }
        public Task NavigateBackFallbackAsync() => Task.CompletedTask;
        public Task NavigateForwardFallbackAsync() => Task.CompletedTask;
        public Task NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory) => Task.CompletedTask;

        public bool TryCaptureScene3DCameraPose(out WorkspaceTabCameraPose pose)
        {
            pose = CameraPose;
            return HasCameraPose;
        }

        public bool TryRestoreScene3DCameraPose(WorkspaceTabCameraPose pose)
        {
            CameraPose = pose;
            HasCameraPose = true;
            return true;
        }

        public void SyncScene3DSettingsFromViewModel() { }
        public void ReportStatus(string message) { }

        public ExecutionContextToken CaptureCurrentExecutionToken()
        {
            var activeTab = _workspace.ActiveTabScope;
            return _session.CreateExecutionToken(
                tabId: activeTab?.TabId ?? ViewModel.WorkspaceTabs.ActiveTabId,
                tabGeneration: activeTab?.TabGeneration ?? 0L);
        }
    }
}
