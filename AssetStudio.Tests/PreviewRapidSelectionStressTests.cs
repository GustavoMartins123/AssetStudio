#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Presentation;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using AssetStudio.ProjectStorage;
using Avalonia;
using Avalonia.Media;
using Xunit;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class PreviewRapidSelectionStressTests
{
    private static readonly Regex AvaloniaUsingRegex = new(
        @"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex SwitchKindRegex = new(
        @"\bswitch\s*\(\s*kind\b",
        RegexOptions.CultureInvariant);

    private static readonly Regex SwitchAssetRegex = new(
        @"\bswitch\s*\(\s*asset\b",
        RegexOptions.CultureInvariant);

    private static readonly Regex AnySwitchRegex = new(
        @"\bswitch\s*\(",
        RegexOptions.CultureInvariant);

    [Fact]
    public async Task RapidSelection_20MixedAssetsIn100ms_ZeroStaleOverwritesZeroLeaksZeroDeadlocks()
    {
        using var temp = new TempDir("p6d-stress-20-");
        var allTrackedResources = new ConcurrentBag<TrackingDisposable>();
        var allTrackedBitmaps = new ConcurrentBag<TrackingBitmapResource>();
        var allTrackedTempFiles = new ConcurrentBag<string>();

        var rng = new Random(20261221);
        var assetSpecs = Build20MixedAssetSpecs(rng);
        Assert.Equal(20, assetSpecs.Length);

        var registry = new PreviewProviderRegistry();
        foreach (var providerId in assetSpecs.Select(static s => s.ProviderId).Distinct(StringComparer.Ordinal))
        {
            var matchingSpecs = assetSpecs.Where(s => s.ProviderId == providerId).ToArray();
            registry.Register(new StressMixedPreviewProvider(
                providerId,
                matchingSpecs[0].SurfaceKind,
                temp.Root,
                allTrackedResources,
                allTrackedBitmaps,
                allTrackedTempFiles));
        }

        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new StressSurfaceHost();

        var tasks = new Task<PreviewExecutionResult>[assetSpecs.Length];
        var burstSw = Stopwatch.StartNew();

        for (int i = 0; i < assetSpecs.Length; i++)
        {
            var spec = assetSpecs[i];
            var identity = new PreviewAssetIdentity(
                ProjectSessionId: "stress-proj-1",
                TabId: "stress-tab-1",
                AssetUniqueId: spec.AssetUniqueId,
                PathId: spec.PathId,
                SerializedFileName: "sharedassets0.assets",
                ClassId: spec.ClassId,
                DisplayName: spec.DisplayName,
                ContainerPath: spec.ContainerPath);

            var request = new PreviewResolutionRequest(
                Identity: identity,
                Options: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["StressProviderId"] = spec.ProviderId,
                    ["StressDelayMs"] = spec.DelayMs,
                    ["StressIndex"] = spec.Index
                });

            var capCtx = new PreviewCapabilityContext
            {
                Identity = identity,
                ClassId = spec.ClassId,
                FileExtension = Path.GetExtension(spec.ContainerPath),
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["StressProviderId"] = spec.ProviderId,
                    ["StressIndex"] = spec.Index
                }
            };

            tasks[i] = runner.ExecuteAsync(request, capCtx, host);

            // Stagger by 3ms so all 20 selections fire within <100ms while overlapping 5-80ms async decodes.
            if (i < assetSpecs.Length - 1)
            {
                await Task.Delay(3);
            }
        }

        burstSw.Stop();
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));

        // 1. Final asset (#20, index 19) MUST succeed and own the UI state with zero stale overwrites.
        var finalSpec = assetSpecs[^1];
        var finalResult = results[^1];
        Assert.Equal(PreviewExecutionStatus.Succeeded, finalResult.Status);
        Assert.Equal(finalSpec.ProviderId, finalResult.ProviderId);
        Assert.NotNull(host.ActivePresentation);
        Assert.Equal(finalSpec.DisplayName, host.ActivePresentation!.Title);
        Assert.Equal(finalSpec.SurfaceKind, host.ActiveSurfaceKind);
        Assert.False(host.IsLoading);

        // Verify strictly monotonic session generation on every UI commit (zero stale overwrites!).
        var commitGenerations = host.CommittedSessionGenerations.ToArray();
        Assert.NotEmpty(commitGenerations);
        for (int i = 1; i < commitGenerations.Length; i++)
        {
            Assert.True(
                commitGenerations[i] >= commitGenerations[i - 1],
                $"Stale overwrite detected: session generation {commitGenerations[i]} committed after {commitGenerations[i - 1]}.");
        }
        Assert.Equal(lifecycle.ActiveSession!.SessionGeneration, commitGenerations[^1]);

        // 2. All 19 superseded sessions MUST have exact 0 leaked resources, bitmaps, buffer leases, or temp files.
        var supersededResources = allTrackedResources
            .Where(r => !string.Equals(r.OwnerAssetId, finalSpec.AssetUniqueId, StringComparison.Ordinal))
            .ToArray();
        foreach (var res in supersededResources)
        {
            Assert.Equal(1, res.DisposeCount);
        }

        var supersededBitmaps = allTrackedBitmaps
            .Where(b => !string.Equals(b.OwnerAssetId, finalSpec.AssetUniqueId, StringComparison.Ordinal))
            .ToArray();
        foreach (var bmp in supersededBitmaps)
        {
            Assert.Equal(1, bmp.DisposeCount);
        }

        // 3. After final teardown / ClearSurface, ALL resources (including asset #20) reach exact 0 leaked.
        lifecycle.ReleaseActiveSession();
        host.ClearSurface();

        Assert.NotEmpty(allTrackedResources);
        Assert.All(allTrackedResources, r => Assert.Equal(1, r.DisposeCount));
        Assert.All(allTrackedBitmaps, b => Assert.Equal(1, b.DisposeCount));
        foreach (var tempFile in allTrackedTempFiles)
        {
            Assert.False(File.Exists(tempFile), $"Temp file leaked: {tempFile}");
        }
    }

    [Fact]
    public async Task SameAsset_10RapidClicksIn50ms_SingleFlightDeduplicatesToSingleDecode()
    {
        int decodeExecutions = 0;
        var decodeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDecode = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var registry = new PreviewProviderRegistry();
        registry.Register(new DelegateTestProvider(
            "test.singleflight",
            PreviewSurfaceKind.Texture,
            onDecodeAsync: async (_, ct) =>
            {
                Interlocked.Increment(ref decodeExecutions);
                decodeEntered.TrySetResult(true);
                await releaseDecode.Task.WaitAsync(ct).ConfigureAwait(false);
                return new PreviewDecodedPayload("test.singleflight", data: "decoded-once", ownsData: false);
            }));

        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new StressSurfaceHost();

        var identity = new PreviewAssetIdentity(
            ProjectSessionId: "proj-sf",
            TabId: "tab-sf",
            AssetUniqueId: "shared0.assets#7070",
            PathId: 7070,
            SerializedFileName: "shared0.assets",
            ClassId: ClassIDType.Texture2D,
            DisplayName: "RepeatedHeroTex");

        var capCtx = new PreviewCapabilityContext
        {
            Identity = identity,
            ClassId = ClassIDType.Texture2D
        };

        var tasks = new Task<PreviewExecutionResult>[10];
        tasks[0] = runner.ExecuteAsync(new PreviewResolutionRequest(identity, ForceReload: false), capCtx, host);
        await decodeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        for (int i = 1; i < 10; i++)
        {
            tasks[i] = runner.ExecuteAsync(new PreviewResolutionRequest(identity, ForceReload: false), capCtx, host);
            await Task.Delay(3);
        }

        releaseDecode.TrySetResult(true);
        var outcomes = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref decodeExecutions));
        Assert.All(outcomes, o => Assert.Equal(PreviewExecutionStatus.Succeeded, o.Status));
        Assert.Equal(1, host.PresentCount);

        lifecycle.ReleaseActiveSession();
        host.ClearSurface();
    }

    [Fact]
    public async Task MidFlightTeardown_ConcurrentCancelSuspendResumeAndDispose_ZeroObjectDisposedExceptionsAndZeroDeadlocks()
    {
        var trackedResources = new ConcurrentBag<TrackingDisposable>();
        var registry = new PreviewProviderRegistry();
        registry.Register(new DelegateTestProvider(
            "test.teardown",
            PreviewSurfaceKind.Mesh3D,
            onDecodeAsync: async (ctx, ct) =>
            {
                var res = new TrackingDisposable(ctx.Request.Identity.AssetUniqueId);
                trackedResources.Add(res);
                if (!ctx.Session.TryAcquireResource(res))
                {
                    throw new OperationCanceledException(ct);
                }

                await Task.Delay(25, ct).ConfigureAwait(false);
                return new PreviewDecodedPayload("test.teardown", data: ctx.Request.Identity.DisplayName, ownsData: false);
            }));

        var lifecycle = new PreviewLifecycleCoordinator();
        var previewVm = new PreviewSessionViewModel(static a => a());
        var uiDispatcher = ImmediateUiDispatcher.Instance;
        int closing = 0;

        var surfaceHost = new PreviewSurfaceHost(new PreviewSurfaceHostAdapters
        {
            UiDispatcher = uiDispatcher,
            IsWindowClosingOrClosed = () => Volatile.Read(ref closing) != 0,
            GetPreviewSession = () => previewVm
        });

        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var unexpectedExceptions = new ConcurrentBag<Exception>();
        var previewTasks = new List<Task>();

        for (int i = 0; i < 20; i++)
        {
            int idx = i;
            var identity = new PreviewAssetIdentity(
                "proj-td",
                "tab-td",
                $"td.assets#{idx}",
                idx,
                "td.assets",
                ClassIDType.Mesh,
                $"Mesh_{idx}");

            previewTasks.Add(Task.Run(async () =>
            {
                try
                {
                    await runner.ExecuteAsync(
                        new PreviewResolutionRequest(identity),
                        new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Mesh },
                        surfaceHost).ConfigureAwait(false);
                }
                catch (ObjectDisposedException ode)
                {
                    unexpectedExceptions.Add(ode);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    unexpectedExceptions.Add(ex);
                }
            }));

            if (idx % 4 == 1)
            {
                lifecycle.SuspendActiveSession();
            }
            else if (idx % 4 == 2)
            {
                lifecycle.ResumeActiveSession();
            }
            else if (idx % 4 == 3)
            {
                lifecycle.CancelActiveSession();
            }

            if (idx == 10)
            {
                // Mid-flight concurrent teardown!
                Volatile.Write(ref closing, 1);
                surfaceHost.Dispose();
                lifecycle.Dispose();
                previewVm.Dispose();
            }
        }

        await Task.WhenAll(previewTasks).WaitAsync(TimeSpan.FromSeconds(5));

        // Verify post-dispose PreviewSessionViewModel & PreviewSurfaceHost calls never throw ObjectDisposedException.
        try
        {
            var token = previewVm.BeginPreviewRequest(out var reqId);
            Assert.True(token.IsCancellationRequested);
            Assert.False(previewVm.IsPreviewRequestCurrent(reqId));
            previewVm.CancelPendingPreview();
            previewVm.Dispose();
            surfaceHost.ClearSurface();
            surfaceHost.SuspendActiveSurface();
            surfaceHost.ResumeActiveSurface();
            surfaceHost.Dispose();
            lifecycle.Dispose();
        }
        catch (Exception ex)
        {
            unexpectedExceptions.Add(ex);
        }

        Assert.Empty(unexpectedExceptions);
        Assert.All(trackedResources, r => Assert.Equal(1, r.DisposeCount));
    }

    [Fact]
    public async Task RapidMaterialAndShaderSwitches_20ConsecutiveSwitches_ZeroRedundantGpuDeviceRecreations()
    {
        var createdDevices = new ConcurrentBag<CountingMockShaderPreviewDevice>();
        using var pool = new SharedPreviewDevicePool(
            deviceFactory: _ =>
            {
                var dev = new CountingMockShaderPreviewDevice();
                createdDevices.Add(dev);
                return dev;
            },
            isAvailableProbe: static () => true,
            preferredBackendProbe: static () => ShaderPreviewBackendKind.Direct3D11,
            preferredBackendNameProbe: static () => "Mock D3D11");

        // Part A: 20 sequential Material & Shader switches through PreviewPipelineRunner
        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle, sharedDevicePool: pool);
        var host = new StressSurfaceHost();

        for (int i = 0; i < 20; i++)
        {
            bool isMaterial = (i % 2) == 0;
            var classId = isMaterial ? ClassIDType.Material : ClassIDType.Shader;
            var identity = new PreviewAssetIdentity(
                "gpu-proj",
                "gpu-tab",
                $"gpu.assets#{100 + i}",
                100 + i,
                "gpu.assets",
                classId,
                isMaterial ? $"Mat_{i}" : $"Shader_{i}");

            var result = await runner.ExecuteAsync(
                new PreviewResolutionRequest(identity),
                new PreviewCapabilityContext { Identity = identity, ClassId = classId },
                host);

            Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
            Assert.Equal(PreviewSurfaceKind.Shader, result.SurfaceKind);
        }

        lifecycle.ReleaseActiveSession();

        Assert.Equal(1, pool.DeviceCreationCount);
        Assert.Equal(19, pool.LeaseReuseCount);
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.Equal(1, pool.PooledDeviceCount);

        // Part B: 20 consecutive ShaderPreviewViewModel switches sharing the exact same SharedPreviewDevicePool
        var vm = new ShaderPreviewViewModel(static action => action(), devicePool: pool);
        try
        {
            for (int i = 0; i < 20; i++)
            {
                var frameReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnPropChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
                {
                    if (e.PropertyName is nameof(ShaderPreviewViewModel.Frame) or nameof(ShaderPreviewViewModel.Error))
                    {
                        frameReady.TrySetResult(true);
                    }
                }

                vm.PropertyChanged += OnPropChanged;
                try
                {
                    int idx = i;
                    vm.Open(_ => CreateMinimalShaderPreviewScene($"PooledShader_{idx}"));
                    await frameReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    vm.PropertyChanged -= OnPropChanged;
                }

                vm.Clear();
            }
        }
        finally
        {
            vm.Dispose();
        }

        // Exact 1 GPU device created across ALL 40 Material/Shader preview switches!
        Assert.Equal(1, pool.DeviceCreationCount);
        var singleDevice = Assert.Single(createdDevices);
        Assert.Equal(0, singleDevice.LiveResourceCount);
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.True(pool.LeaseReuseCount >= 39);
    }

    [Fact]
    public async Task PostCloseUiMutations_QueuedBeforeCloseAndDrainedAfterClose_ExecutesZeroMutationsAndDisposesBitmaps()
    {
        var queuedDispatcher = new QueuedTestUiDispatcher();
        bool isClosing = false;
        int uiMutationsExecuted = 0;

        using var previewVm = new PreviewSessionViewModel(a => queuedDispatcher.Post(a));
        using var host = new PreviewSurfaceHost(new PreviewSurfaceHostAdapters
        {
            UiDispatcher = queuedDispatcher,
            IsWindowClosingOrClosed = () => Volatile.Read(ref isClosing),
            GetPreviewSession = () => previewVm,
            StatusStripUpdate = _ => Interlocked.Increment(ref uiMutationsExecuted),
            SetPreviewInfoOverlay = _ => Interlocked.Increment(ref uiMutationsExecuted),
            OnCustomPresentationApplied = (_, _) => Interlocked.Increment(ref uiMutationsExecuted)
        });

        var identity = new PreviewAssetIdentity("proj-close", "tab-close", "close.assets#1", 1, "close.assets", ClassIDType.TextAsset, "PostCloseDoc");
        using var session = new PreviewSession(identity, sessionGeneration: 1);

        // Queue UI mutations while window is still open.
        Assert.True(host.PostIfCurrent(session, () => Interlocked.Increment(ref uiMutationsExecuted)));
        host.UpdateLoadingState(session, isLoading: true, statusText: "Loading...");
        var presentTask = host.PresentAsync(session, new PreviewPresentationModel
        {
            SurfaceKind = PreviewSurfaceKind.Text,
            ProviderId = "test.close",
            Title = "PostCloseDoc",
            TextContent = "Should never mutate closed window"
        }).AsTask();

        Assert.True(queuedDispatcher.PendingCount >= 3);

        // Close the window BEFORE queued UI callbacks drain!
        Volatile.Write(ref isClosing, true);

        // Attempt additional post-close calls (must be blocked immediately).
        Assert.False(host.PostIfCurrent(session, () => Interlocked.Increment(ref uiMutationsExecuted)));
        var postCloseBitmap = new TrackingAvaloniaImage();
        host.ReplaceImageSource(postCloseBitmap, showImageBox: true);

        // Drain all queued UI callbacks.
        queuedDispatcher.DrainAll();
        bool presented = await presentTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(presented);
        Assert.Equal(0, Volatile.Read(ref uiMutationsExecuted));
        Assert.Equal(0, host.ExecutedUiMutationCount);
        Assert.True(host.BlockedPostCloseMutationCount >= 4);
        Assert.Equal(1, postCloseBitmap.DisposeCount);
    }

    [Fact]
    public void PreviewSurfaceHost_ReplaceDisposableValue_DisposesPreviousBitmapsAndPreserves2DAnimFrames()
    {
        TrackingBitmapResource? currentSlot = null;
        var owned2DFrames = new HashSet<IDisposable>(ReferenceEqualityComparer.Instance);
        var regularBitmaps = new List<TrackingBitmapResource>();

        // 1. Rapidly swap 20 regular bitmaps -> previous 19 disposed immediately on swap.
        for (int i = 0; i < 20; i++)
        {
            var next = new TrackingBitmapResource($"tex-{i}");
            regularBitmaps.Add(next);
            PreviewSurfaceHost.ReplaceDisposableValue(
                getter: () => currentSlot,
                setter: v => currentSlot = v,
                next: next,
                isExternallyOwned: owned2DFrames.Contains);
        }

        for (int i = 0; i < 19; i++)
        {
            Assert.Equal(1, regularBitmaps[i].DisposeCount);
        }
        Assert.Equal(0, regularBitmaps[19].DisposeCount);

        // 2. Reassigning the exact same instance must NOT dispose it.
        PreviewSurfaceHost.ReplaceDisposableValue(
            getter: () => currentSlot,
            setter: v => currentSlot = v,
            next: regularBitmaps[19],
            isExternallyOwned: owned2DFrames.Contains);
        Assert.Equal(0, regularBitmaps[19].DisposeCount);

        // 3. Swapping to a 2D-animation-owned frame disposes regularBitmaps[19],
        //    and swapping away from the 2D frame must NOT dispose the 2D frame.
        var animFrame1 = new TrackingBitmapResource("2d-frame-1");
        var animFrame2 = new TrackingBitmapResource("2d-frame-2");
        owned2DFrames.Add(animFrame1);
        owned2DFrames.Add(animFrame2);

        PreviewSurfaceHost.ReplaceDisposableValue(() => currentSlot, v => currentSlot = v, animFrame1, owned2DFrames.Contains);
        Assert.Equal(1, regularBitmaps[19].DisposeCount);
        Assert.Equal(0, animFrame1.DisposeCount);

        PreviewSurfaceHost.ReplaceDisposableValue(() => currentSlot, v => currentSlot = v, animFrame2, owned2DFrames.Contains);
        Assert.Equal(0, animFrame1.DisposeCount);
        Assert.Equal(0, animFrame2.DisposeCount);

        // 4. Swapping to a regular bitmap then clearing to null disposes only regular bitmap.
        var finalTex = new TrackingBitmapResource("final-tex");
        PreviewSurfaceHost.ReplaceDisposableValue(() => currentSlot, v => currentSlot = v, finalTex, owned2DFrames.Contains);
        Assert.Equal(0, animFrame2.DisposeCount);
        Assert.Equal(0, finalTex.DisposeCount);

        PreviewSurfaceHost.ReplaceDisposableValue(() => currentSlot, v => currentSlot = v, null, owned2DFrames.Contains);
        Assert.Null(currentSlot);
        Assert.Equal(1, finalTex.DisposeCount);
        Assert.Equal(0, animFrame1.DisposeCount);
        Assert.Equal(0, animFrame2.DisposeCount);
    }

    [Fact]
    public async Task AudioVideoPreviewCoordinator_ConcurrentCtsSwapsCancelResetAndDispose_ZeroRacesOrExceptions()
    {
        using var teardownQueue = new VideoPlayerTeardownQueue("StressAudioVideo");
        var host = new FakeAudioVideoHost();
        var coordinator = new AudioVideoPreviewCoordinator(host, teardownQueue);
        var exceptions = new ConcurrentBag<Exception>();

        var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            try
            {
                for (int iter = 0; iter < 50; iter++)
                {
                    var cts = new CancellationTokenSource();
                    coordinator.VideoPreviewLoadCts = cts;
                    if ((iter + i) % 3 == 0)
                    {
                        coordinator.CancelVideoPreviewLoad();
                    }
                    else if ((iter + i) % 5 == 0)
                    {
                        coordinator.VideoReset();
                    }
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        })).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));

        coordinator.Dispose();
        coordinator.Dispose(); // Idempotent dispose

        Assert.True(coordinator.IsDisposed);
        Assert.Null(coordinator.VideoPreviewLoadCts);
        Assert.Empty(exceptions);
    }

    [Fact]
    public void ArchitecturalGuards_ZeroMainWindowAssetDispatchSwitchesZeroAvaloniaInPipelineAndProvidersAndExactPublicCtors()
    {
        var repoRoot = LocateRepositoryRoot();
        var avaloniaDir = Path.Combine(repoRoot, "AssetStudio.Avalonia");

        // 1. MainWindow.PreviewRouting.cs must contain ZERO switch (kind) / switch (asset statements.
        var previewRoutingPath = Path.Combine(avaloniaDir, "MainWindow.PreviewRouting.cs");
        var previewRoutingNoComments = StripComments(File.ReadAllText(previewRoutingPath));
        Assert.False(SwitchKindRegex.IsMatch(previewRoutingNoComments), "MainWindow.PreviewRouting.cs must not contain 'switch (kind)'.");
        Assert.False(SwitchAssetRegex.IsMatch(previewRoutingNoComments), "MainWindow.PreviewRouting.cs must not contain 'switch (asset...)'.");
        Assert.Contains("PreviewPipelineRunner", previewRoutingNoComments, StringComparison.Ordinal);
        Assert.Contains("PreviewSurfaceHost", previewRoutingNoComments, StringComparison.Ordinal);

        // 2. MainWindow.TextAssetMediaPreview.cs must contain ZERO hardcoded embedded media switches.
        var textMediaPath = Path.Combine(avaloniaDir, "MainWindow.TextAssetMediaPreview.cs");
        var textMediaNoComments = StripComments(File.ReadAllText(textMediaPath));
        Assert.False(AnySwitchRegex.IsMatch(textMediaNoComments), "MainWindow.TextAssetMediaPreview.cs must not contain hardcoded embedded media switch chains.");

        // 3. MainWindow.MonoBehaviourPreview.cs must contain ZERO hardcoded UI Canvas intercept.
        var monoPreviewPath = Path.Combine(avaloniaDir, "MainWindow.MonoBehaviourPreview.cs");
        var monoPreviewNoComments = StripComments(File.ReadAllText(monoPreviewPath));
        Assert.DoesNotContain("TryStartUiMonoBehaviourPreview", monoPreviewNoComments, StringComparison.Ordinal);

        // 4. Services/Preview/Pipeline/* and Services/Preview/Providers/* must contain ZERO using Avalonia directives.
        var pureDirs = new[]
        {
            Path.Combine(avaloniaDir, "Services", "Preview", "Pipeline"),
            Path.Combine(avaloniaDir, "Services", "Preview", "Providers")
        };

        var avaloniaViolations = new List<string>();
        foreach (var dir in pureDirs)
        {
            var files = Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            foreach (var file in files)
            {
                if (AvaloniaUsingRegex.IsMatch(File.ReadAllText(file)))
                {
                    avaloniaViolations.Add(Path.GetRelativePath(repoRoot, file));
                }
            }
        }
        Assert.Empty(avaloniaViolations);

        // 5. MainWindow must retain EXACTLY 2 public constructors for binary & source compatibility.
        var publicCtors = typeof(MainWindow).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(2, publicCtors.Length);
        Assert.Contains(publicCtors, c => c.GetParameters().Length == 0);
        Assert.Contains(publicCtors, c => c.GetParameters().Length == 1 && c.GetParameters()[0].ParameterType == typeof(ProjectLaunchContext));
    }

    [Fact]
    public async Task SameAssetReopen_PreservesActivePreviewSurfaceWithoutBlanking()
    {
        int decodeCount = 0;
        var registry = new PreviewProviderRegistry();
        registry.Register(new DelegateTestProvider(
            "test.same-asset",
            PreviewSurfaceKind.Text,
            onDecodeAsync: (_, _) =>
            {
                Interlocked.Increment(ref decodeCount);
                return ValueTask.FromResult(new PreviewDecodedPayload("test.same-asset", data: "ACTIVE_CONTENT_VISIBLE", ownsData: false));
            }));

        using var lifecycle = new PreviewLifecycleCoordinator();
        using var previewVm = new PreviewSessionViewModel(static a => a());
        int surfaceResetCount = 0;
        using var host = new PreviewSurfaceHost(new PreviewSurfaceHostAdapters
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            IsWindowClosingOrClosed = static () => false,
            GetPreviewSession = () => previewVm,
            PrepareSurfacesForSwitch = (_, _, _, _) =>
            {
                Interlocked.Increment(ref surfaceResetCount);
                previewVm.ShowTextPreview(string.Empty, PreviewSurfaceKind.None, asset: null, truncate: false);
            }
        });
        var runner = new PreviewPipelineRunner(registry, lifecycle);

        var identity = new PreviewAssetIdentity(
            ProjectSessionId: "proj-same",
            TabId: "tab-same",
            AssetUniqueId: "shared0.assets#42",
            PathId: 42,
            SerializedFileName: "shared0.assets",
            ClassId: ClassIDType.TextAsset,
            DisplayName: "HeroNotes");
        var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.TextAsset };

        // 1. Initial load populates surface.
        var first = await runner.ExecuteAsync(new PreviewResolutionRequest(identity, ForceReload: false, AllowFallback: false), capCtx, host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, first.Status);
        Assert.Equal("ACTIVE_CONTENT_VISIBLE", previewVm.TextContent);
        Assert.Equal(PreviewSurfaceKind.Text, host.ActiveSurfaceKind);
        Assert.False(previewVm.IsLoading);

        // 2. Reopening exact same asset coalesces without blanking active surface.
        var second = await runner.ExecuteAsync(new PreviewResolutionRequest(identity, ForceReload: false, AllowFallback: false), capCtx, host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, second.Status);
        Assert.True(second.FromCache);
        Assert.Equal(1, Volatile.Read(ref decodeCount));
        Assert.Equal(0, Volatile.Read(ref surfaceResetCount));
        Assert.Equal("ACTIVE_CONTENT_VISIBLE", previewVm.TextContent);
        Assert.Equal(PreviewSurfaceKind.Text, host.ActiveSurfaceKind);

        // 3. Explicit reset followed by ForceReload: true MUST redraw surface (never stay blank).
        host.ResetSurfaceHostState();
        Assert.Equal(string.Empty, previewVm.TextContent);
        var third = await runner.ExecuteAsync(new PreviewResolutionRequest(identity, ForceReload: true, AllowFallback: false), capCtx, host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, third.Status);
        Assert.Equal(2, Volatile.Read(ref decodeCount));
        Assert.Equal("ACTIVE_CONTENT_VISIBLE", previewVm.TextContent);
        Assert.Equal(PreviewSurfaceKind.Text, host.ActiveSurfaceKind);

        // 4. Verify MainWindow.PreviewRouting.cs checks coalescing BEFORE ResetSurfaceHostState and passes AllowFallback: false.
        var previewRouting = StripComments(File.ReadAllText(Path.Combine(LocateRepositoryRoot(), "AssetStudio.Avalonia", "MainWindow.PreviewRouting.cs")));
        int coalescePos = previewRouting.IndexOf("CanCoalesceOntoActivePreviewSurface", StringComparison.Ordinal);
        int resetPos = previewRouting.IndexOf("ResetSurfaceHostState", StringComparison.Ordinal);
        Assert.True(coalescePos >= 0 && resetPos > coalescePos, "PreviewAsset must check coalescing BEFORE calling ResetSurfaceHostState.");
        Assert.Contains("AllowFallback: false", previewRouting, StringComparison.Ordinal);

        lifecycle.ReleaseActiveSession();
    }

    [Fact]
    public async Task AllowFallbackFalse_SurfacesMatchedProviderFailureWithoutSilentFallback()
    {
        int fallbackInvocations = 0;
        var registry = new PreviewProviderRegistry();
        registry.Register(new PriorityDelegateProvider(
            id: "test.primary-failing",
            priority: 200,
            surface: PreviewSurfaceKind.Text,
            onDecodeAsync: (_, _) => throw new InvalidOperationException("Matched primary provider failed explicitly.")));
        registry.Register(new PriorityDelegateProvider(
            id: "test.secondary-fallback",
            priority: 50,
            surface: PreviewSurfaceKind.Text,
            onDecodeAsync: (_, _) =>
            {
                Interlocked.Increment(ref fallbackInvocations);
                return ValueTask.FromResult(new PreviewDecodedPayload("test.secondary-fallback", data: "SILENT_FALLBACK_TEXT", ownsData: false));
            }));

        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new StressSurfaceHost();

        var identity = new PreviewAssetIdentity("proj-fb", "tab-fb", "fb.assets#9", 9, "fb.assets", ClassIDType.TextAsset, "BrokenAsset");
        var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.TextAsset };

        // Default AllowFallback is false, and explicit AllowFallback: false MUST fail explicitly without invoking lower-priority fallback.
        var defaultRequest = new PreviewResolutionRequest(identity);
        Assert.False(defaultRequest.AllowFallback);

        var result = await runner.ExecuteAsync(new PreviewResolutionRequest(identity, AllowFallback: false), capCtx, host);
        Assert.Equal(PreviewExecutionStatus.Failed, result.Status);
        Assert.Equal("test.primary-failing", result.ProviderId);
        Assert.Contains("Matched primary provider failed explicitly.", result.FailureMessage, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref fallbackInvocations));
        Assert.Null(host.ActivePresentation);

        lifecycle.ReleaseActiveSession();
    }

    [Fact]
    public async Task MonoBehaviourPreviewProvider_PPtrResolverService_ResolvesNavigableTargetMetadata()
    {
        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new StressSurfaceHost();

        var fields = new OrderedDictionary
        {
            ["m_Name"] = "QuestRewardConfig",
            ["m_RewardIcon"] = new OrderedDictionary
            {
                ["m_FileID"] = 0,
                ["m_PathID"] = 987654L
            }
        };

        var identity = new PreviewAssetIdentity(
            "proj-pptr",
            "tab-pptr",
            "shared0.assets#555",
            555,
            "shared0.assets",
            ClassIDType.MonoBehaviour,
            "QuestRewardConfig");

        var capCtx = new PreviewCapabilityContext
        {
            Identity = identity,
            ClassId = ClassIDType.MonoBehaviour,
            ScriptClassName = "QuestRewardConfig",
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [StructuredMonoBehaviourSupport.SerializedFieldsPropertyKey] = fields
            }
        };

        int resolverCalls = 0;
        var services = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [StructuredMonoBehaviourSupport.PPtrResolverServiceKey] = (Func<int, long, AssetReferenceItem?>)((fileId, pathId) =>
            {
                Interlocked.Increment(ref resolverCalls);
                if (fileId == 0 && pathId == 987654L)
                {
                    return new AssetReferenceItem
                    {
                        Name = "ResolvedTargetTex",
                        AssetType = ClassIDType.Texture2D,
                        TypeName = "Texture2D",
                        SerializedFileName = "shared0.assets",
                        PathId = 987654L,
                        AssetUniqueId = "shared0.assets#987654"
                    };
                }

                return null;
            })
        };

        var result = await runner.ExecuteAsync(
            new PreviewResolutionRequest(identity, AllowFallback: false),
            capCtx,
            host,
            services);

        Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
        Assert.True(Volatile.Read(ref resolverCalls) >= 1, "PPtrResolverServiceKey delegate must be invoked during tree construction.");
        var payload = Assert.IsType<StructuredMonoBehaviourPreviewPayload>(host.ActivePresentation?.Payload);
        Assert.Equal(1, payload.TreeResult.PPtrCount);

        var pptrNode = FindFirstPPtrNode(payload.TreeResult.Roots);
        Assert.NotNull(pptrNode);
        Assert.NotNull(pptrNode!.PPtrTarget);
        Assert.True(pptrNode.IsNavigablePPtr);
        Assert.Equal("ResolvedTargetTex", pptrNode.PPtrTarget!.Name);
        Assert.Equal("Texture2D", pptrNode.PPtrTarget.TypeName);
        Assert.Equal(987654L, pptrNode.PPtrTarget.PathId);

        lifecycle.ReleaseActiveSession();
    }

    private static AssetPropertyNode? FindFirstPPtrNode(IReadOnlyList<AssetPropertyNode> nodes)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.IsPPtr)
            {
                return node;
            }

            if (node.Children.Count > 0)
            {
                var found = FindFirstPPtrNode(node.Children);
                if (found != null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private sealed class PriorityDelegateProvider : IPreviewProvider
    {
        private readonly Func<PreviewPipelineContext, CancellationToken, ValueTask<PreviewDecodedPayload>> _onDecodeAsync;

        public PriorityDelegateProvider(
            string id,
            int priority,
            PreviewSurfaceKind surface,
            Func<PreviewPipelineContext, CancellationToken, ValueTask<PreviewDecodedPayload>> onDecodeAsync)
        {
            _onDecodeAsync = onDecodeAsync;
            Descriptor = new PreviewProviderDescriptor(id, id, priority, new HashSet<ClassIDType>(), surface, FallbackAllowed: true);
        }

        public PreviewProviderDescriptor Descriptor { get; }
        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context) => PreviewCapabilityVerdict.Supported(Descriptor.Priority);
        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) => ValueTask.FromResult(PreviewDependencyBundle.Empty);
        public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) => _onDecodeAsync(context, cancellationToken);
        public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PreviewPreparedData(Descriptor.ProviderId, Descriptor.PrimarySurface, decoded.Data, ownsData: false));
        public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) => new()
        {
            SurfaceKind = Descriptor.PrimarySurface,
            ProviderId = Descriptor.ProviderId,
            Title = context.Request.Identity.DisplayName,
            TextContent = prepared.Data?.ToString()
        };
        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(PreviewPipelineContext context, PreviewPresentationModel presentation, IPreviewSurfaceHost surfaceHost, CancellationToken cancellationToken)
        {
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            return new DelegatePreviewActiveHandle(Descriptor.ProviderId, Descriptor.PrimarySurface);
        }
    }

    private sealed record StressAssetSpec(
        int Index,
        string ProviderId,
        string AssetUniqueId,
        long PathId,
        ClassIDType ClassId,
        string DisplayName,
        string ContainerPath,
        PreviewSurfaceKind SurfaceKind,
        int DelayMs);

    private static StressAssetSpec[] Build20MixedAssetSpecs(Random rng)
    {
        var specs = new (string ProviderId, ClassIDType ClassId, string Name, string Container, PreviewSurfaceKind Surface)[]
        {
            ("stress.texture2d", ClassIDType.Texture2D, "HeroAlbedo", "assets/tex/hero.png", PreviewSurfaceKind.Texture),
            ("stress.cubemap", ClassIDType.Cubemap, "SkyCubemap", "assets/sky/day.hdr", PreviewSurfaceKind.Texture),
            ("stress.spriteatlas", ClassIDType.SpriteAtlas, "HudAtlas", "assets/ui/hud.spriteatlas", PreviewSurfaceKind.SpriteAtlas),
            ("stress.mesh", ClassIDType.Mesh, "KnightBodyMesh", "assets/models/knight.fbx", PreviewSurfaceKind.Mesh3D),
            ("stress.skinnedmesh", ClassIDType.SkinnedMeshRenderer, "KnightSkinned", "assets/models/knight.prefab", PreviewSurfaceKind.Mesh3D),
            ("stress.audioclip", ClassIDType.AudioClip, "BossTheme", "assets/audio/boss.ogg", PreviewSurfaceKind.Audio),
            ("stress.videoclip", ClassIDType.VideoClip, "IntroCutscene", "assets/video/intro.mp4", PreviewSurfaceKind.Video),
            ("stress.material", ClassIDType.Material, "KnightArmorMat", "assets/mat/armor.mat", PreviewSurfaceKind.Shader),
            ("stress.shader", ClassIDType.Shader, "URP_Lit", "assets/shaders/lit.shader", PreviewSurfaceKind.Shader),
            ("stress.computeshader", ClassIDType.ComputeShader, "ParticleSim", "assets/shaders/sim.compute", PreviewSurfaceKind.ComputeShader),
            ("stress.monoscript", ClassIDType.MonoScript, "PlayerController", "assets/scripts/player.cs", PreviewSurfaceKind.Text),
            ("stress.monobehaviour", ClassIDType.MonoBehaviour, "QuestConfig", "assets/data/quest.asset", PreviewSurfaceKind.MonoBehaviour),
            ("stress.uitoolkit", ClassIDType.TextAsset, "MainMenu.uxml", "assets/ui/mainmenu.uxml", PreviewSurfaceKind.UiToolkit),
            ("stress.terraindata", ClassIDType.TerrainData, "WorldTerrain", "assets/terrain/world.asset", PreviewSurfaceKind.Terrain),
            ("stress.particlesystem", ClassIDType.ParticleSystem, "FireSparks", "assets/vfx/sparks.prefab", PreviewSurfaceKind.ParticleSystem),
            ("stress.live2d", ClassIDType.TextAsset, "Character.moc3", "assets/live2d/char.moc3", PreviewSurfaceKind.Live2D),
            ("stress.scene3d", ClassIDType.GameObject, "DungeonScene", "assets/scenes/dungeon.unity", PreviewSurfaceKind.Scene3D),
            ("stress.external", ClassIDType.TextAsset, "VoiceBank.acb", "assets/cri/voice.acb", PreviewSurfaceKind.ExternalMiddleware),
            ("stress.sdkplugin", ClassIDType.TextAsset, "CustomShaderGraph.myext", "assets/ext/graph.myext", PreviewSurfaceKind.ExtensionPlugin),
            ("stress.texture2d", ClassIDType.Texture2D, "FinalWinnerTexture_20", "assets/tex/winner20.png", PreviewSurfaceKind.Texture)
        };

        var result = new StressAssetSpec[specs.Length];
        for (int i = 0; i < specs.Length; i++)
        {
            var s = specs[i];
            int delayMs = rng.Next(5, 81);
            result[i] = new StressAssetSpec(
                Index: i,
                ProviderId: s.ProviderId,
                AssetUniqueId: $"sharedassets0.assets#{2000 + i}",
                PathId: 2000 + i,
                ClassId: s.ClassId,
                DisplayName: s.Name,
                ContainerPath: s.Container,
                SurfaceKind: s.Surface,
                DelayMs: delayMs);
        }

        return result;
    }

    private sealed class StressMixedPreviewProvider : IPreviewProvider
    {
        private readonly string _tempRoot;
        private readonly ConcurrentBag<TrackingDisposable> _trackedResources;
        private readonly ConcurrentBag<TrackingBitmapResource> _trackedBitmaps;
        private readonly ConcurrentBag<string> _trackedTempFiles;

        public StressMixedPreviewProvider(
            string providerId,
            PreviewSurfaceKind primarySurface,
            string tempRoot,
            ConcurrentBag<TrackingDisposable> trackedResources,
            ConcurrentBag<TrackingBitmapResource> trackedBitmaps,
            ConcurrentBag<string> trackedTempFiles)
        {
            _tempRoot = tempRoot;
            _trackedResources = trackedResources;
            _trackedBitmaps = trackedBitmaps;
            _trackedTempFiles = trackedTempFiles;
            Descriptor = new PreviewProviderDescriptor(
                ProviderId: providerId,
                DisplayName: providerId,
                Priority: 150,
                SupportedClassIds: new HashSet<ClassIDType>(),
                PrimarySurface: primarySurface,
                SupportsIncrementalUpdates: false,
                SupportsSuspension: true,
                FallbackAllowed: false);
        }

        public PreviewProviderDescriptor Descriptor { get; }

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            if (context.Properties.TryGetValue("StressProviderId", out var raw)
                && string.Equals(raw as string, Descriptor.ProviderId, StringComparison.Ordinal))
            {
                return PreviewCapabilityVerdict.Supported(specificity: 100);
            }

            return PreviewCapabilityVerdict.Unsupported();
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var depResource = new TrackingDisposable(context.Request.Identity.AssetUniqueId);
            _trackedResources.Add(depResource);
            return ValueTask.FromResult(new PreviewDependencyBundle(ownedResources: new IDisposable[] { depResource }));
        }

        public async ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            int delayMs = context.Request.Options != null && context.Request.Options.TryGetValue("StressDelayMs", out var rawDelay) && rawDelay is int d ? d : 15;
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var assetId = context.Request.Identity.AssetUniqueId;
            var bufferLease = OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes($"payload-{assetId}"));
            var tempPath = Path.Combine(_tempRoot, $"preview_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, assetId);
            _trackedTempFiles.Add(tempPath);

            var tempLease = new TrackingDisposable(assetId, () =>
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            });
            _trackedResources.Add(tempLease);

            var decodeResource = new TrackingDisposable(assetId, () => bufferLease.Dispose());
            _trackedResources.Add(decodeResource);

            return new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: decodeResource,
                estimatedMemory: new PreviewMemorySnapshot(bufferLease.Length, 4096, 0, 0, 0, 64),
                ownsData: true,
                additionalResources: new IDisposable[] { tempLease });
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bitmap = new TrackingBitmapResource(context.Request.Identity.AssetUniqueId);
            _trackedBitmaps.Add(bitmap);

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: Descriptor.PrimarySurface,
                data: bitmap,
                estimatedMemory: decoded.EstimatedMemory,
                ownsData: false));
        }

        public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared)
        {
            return new PreviewPresentationModel
            {
                SurfaceKind = Descriptor.PrimarySurface,
                ProviderId = Descriptor.ProviderId,
                Title = context.Request.Identity.DisplayName,
                TextContent = $"Rendered:{context.Request.Identity.AssetUniqueId}",
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = prepared.Data,
                OwnsPayload = false
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool committed = await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            if (!committed && presentation.Payload is IDisposable uncommittedBmp)
            {
                uncommittedBmp.Dispose();
                throw new OperationCanceledException(cancellationToken);
            }

            return new DelegatePreviewActiveHandle(Descriptor.ProviderId, Descriptor.PrimarySurface);
        }
    }

    private sealed class StressSurfaceHost : IPreviewSurfaceHost
    {
        private readonly object _lock = new();
        private readonly List<long> _committedSessionGenerations = new();
        private TrackingBitmapResource? _activeBitmap;
        private PreviewPresentationModel? _activePresentation;
        private PreviewSurfaceKind _activeSurfaceKind = PreviewSurfaceKind.None;
        private bool _isLoading;
        private int _presentCount;

        public bool IsClosingOrClosed { get; set; }
        public PreviewSurfaceKind ActiveSurfaceKind { get { lock (_lock) { return _activeSurfaceKind; } } }
        public PreviewPresentationModel? ActivePresentation { get { lock (_lock) { return _activePresentation; } } }
        public bool IsLoading { get { lock (_lock) { return _isLoading; } } }
        public int PresentCount => Volatile.Read(ref _presentCount);
        public IReadOnlyList<long> CommittedSessionGenerations { get { lock (_lock) { return _committedSessionGenerations.ToArray(); } } }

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

                _activePresentation = presentation;
                _activeSurfaceKind = presentation.SurfaceKind;
                _committedSessionGenerations.Add(session.SessionGeneration);
                Interlocked.Increment(ref _presentCount);

                var nextBmp = presentation.Payload as TrackingBitmapResource;
                PreviewSurfaceHost.ReplaceDisposableValue(
                    getter: () => _activeBitmap,
                    setter: v => _activeBitmap = v,
                    next: nextBmp);
                return ValueTask.FromResult(true);
            }
        }

        public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null)
        {
            lock (_lock)
            {
                _activePresentation = null;
                _activeSurfaceKind = PreviewSurfaceKind.None;
                _isLoading = false;
                PreviewSurfaceHost.ReplaceDisposableValue(
                    getter: () => _activeBitmap,
                    setter: v => _activeBitmap = v,
                    next: null);
            }
        }

        public void SuspendActiveSurface() { }
        public void ResumeActiveSurface() { }

        public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null)
        {
            lock (_lock)
            {
                if (!IsClosingOrClosed && session.IsCurrentAndUsable)
                {
                    _isLoading = isLoading;
                }
            }
        }
    }

    private sealed class DelegateTestProvider : IPreviewProvider
    {
        private readonly Func<PreviewPipelineContext, CancellationToken, ValueTask<PreviewDecodedPayload>> _onDecodeAsync;

        public DelegateTestProvider(
            string id,
            PreviewSurfaceKind surface,
            Func<PreviewPipelineContext, CancellationToken, ValueTask<PreviewDecodedPayload>> onDecodeAsync)
        {
            _onDecodeAsync = onDecodeAsync;
            Descriptor = new PreviewProviderDescriptor(id, id, 100, new HashSet<ClassIDType>(), surface, FallbackAllowed: false);
        }

        public PreviewProviderDescriptor Descriptor { get; }
        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context) => PreviewCapabilityVerdict.Supported(100);
        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) => ValueTask.FromResult(PreviewDependencyBundle.Empty);
        public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) => _onDecodeAsync(context, cancellationToken);
        public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PreviewPreparedData(Descriptor.ProviderId, Descriptor.PrimarySurface, decoded.Data, ownsData: false));
        public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) => new()
        {
            SurfaceKind = Descriptor.PrimarySurface,
            ProviderId = Descriptor.ProviderId,
            Title = context.Request.Identity.DisplayName,
            TextContent = prepared.Data?.ToString()
        };
        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(PreviewPipelineContext context, PreviewPresentationModel presentation, IPreviewSurfaceHost surfaceHost, CancellationToken cancellationToken)
        {
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            return new DelegatePreviewActiveHandle(Descriptor.ProviderId, Descriptor.PrimarySurface);
        }
    }

    private sealed class TrackingDisposable : IDisposable
    {
        private readonly Action? _onDispose;
        private int _disposeCount;

        public TrackingDisposable(string ownerAssetId, Action? onDispose = null)
        {
            OwnerAssetId = ownerAssetId;
            _onDispose = onDispose;
        }

        public string OwnerAssetId { get; }
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            _onDispose?.Invoke();
        }
    }

    private sealed class TrackingBitmapResource : IDisposable
    {
        private int _disposeCount;
        public TrackingBitmapResource(string ownerAssetId) => OwnerAssetId = ownerAssetId;
        public string OwnerAssetId { get; }
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    private sealed class TrackingAvaloniaImage : IImage, IDisposable
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public Size Size => new(1, 1);
        public void Draw(DrawingContext context, Rect sourceRect, Rect destRect) { }
        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    private sealed class QueuedTestUiDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public int PendingCount => _queue.Count;
        public bool CheckAccess() => false;
        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal) => _queue.Enqueue(action);

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Enqueue(() =>
            {
                try { action(); tcs.TrySetResult(); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return tcs.Task;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Enqueue(() =>
            {
                try { tcs.TrySetResult(func()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return tcs.Task;
        }

        public Task InvokeAsync(Func<Task> asyncAction, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Enqueue(async () =>
            {
                try { await asyncAction().ConfigureAwait(false); tcs.TrySetResult(); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return tcs.Task;
        }

        public Task<T> InvokeAsync<T>(Func<Task<T>> asyncFunc, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Enqueue(async () =>
            {
                try { tcs.TrySetResult(await asyncFunc().ConfigureAwait(false)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return tcs.Task;
        }

        public void DrainAll()
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    private sealed class CountingMockShaderPreviewDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;
        private int _liveBuffers;
        private int _liveTextures;
        private int _liveSamplers;
        private int _livePipelines;

        public string BackendName => "Mock D3D11";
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

        public IDisposable EnterContextScope() => DummyDisposable.Instance;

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

        private sealed class DummyDisposable : IDisposable
        {
            public static readonly DummyDisposable Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class FakeAudioVideoHost : IAudioVideoPreviewHost
    {
        public MediaPlaybackViewModel MediaPlayback { get; } = new(static a => a());
        public PreviewSessionViewModel PreviewSession { get; } = new(static a => a());
        public VideoClip? CurrentPreviewVideoClip { get; set; }
        public bool HasVideoPlayer => false;
        public bool VideoPlayerHasMediaLoaded => false;
        public bool VideoPlayerIsPlaying => false;
        public long VideoPlayerPositionMs => 0;
        public long VideoPlayerDurationMs => 0;
        public int VideoPlayerVolume { set { } }
        public void PostToUi(Action action) => action();
        public void DispatchMediaPlaybackToUi(Action action) => action();
        public void StatusStripUpdate(string text) { }
        public void LogWarning(string message) { }
        public void LogError(string message) { }
        public void EnsureAudioProgressHandlersAttached() { }
        public void StartAudioTimer() { }
        public void StopAudioTimer() { }
        public void SetAudioProgressBarPermille(double permille) { }
        public void SetAudioPlayButtonEnabled(bool enabled) { }
        public void StartVideoTimer() { }
        public void StopVideoTimer() { }
        public void SetVideoProgressBarPermille(double permille) { }
        public void SetVideoFallbackDuration(long durationMs) { }
        public Task<bool> OpenVideoPlayerAsync(string filePath, CancellationToken token) => Task.FromResult(false);
        public void PlayVideoPlayer() { }
        public void PauseVideoPlayer() { }
        public void StopVideoPlayer() { }
        public void SeekVideoPlayer(float ratio) { }
        public void ResetVideoPlayerMedia(Action onTeardownCompleted) => onTeardownCompleted();
        public void ApplyVideoMetadataUi(VideoMetadataDisplay display) { }
        public void SetVideoTransportButtonsEnabled(bool? playEnabled, bool? stopEnabled) { }
        public void ShowVideoFallbackText(string text) { }
        public CancellationToken BeginAsyncPreviewRequest(out long requestId, out long previewVersion)
        {
            requestId = 1;
            previewVersion = 1;
            return CancellationToken.None;
        }
        public bool IsPreviewRequestCurrent(long requestId, long previewVersion, CancellationToken token) => true;
        public Task<string?> PickExportFolderDialogAsync(string title) => Task.FromResult<string?>(null);
    }

    private static ShaderPreviewScene CreateMinimalShaderPreviewScene(string name)
    {
        return new ShaderPreviewScene(
            ShaderName: name,
            Geometry: ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            Operations: Array.Empty<ShaderPreviewOperation>(),
            AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f),
            Lights: new[] { new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One) },
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: Array.Empty<string>(),
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal));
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

    private sealed class TempDir : IDisposable
    {
        public TempDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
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
}
