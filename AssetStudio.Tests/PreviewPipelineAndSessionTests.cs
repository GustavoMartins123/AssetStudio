#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests
{
    public sealed class PreviewPipelineAndSessionTests
    {
        [Fact]
        public void Registry_ResolveCandidates_OrdersByPinPrioritySpecificityOrdinalAndIsolatesFaultingEvaluators()
        {
            var registry = new PreviewProviderRegistry();
            var changeReasons = new List<string>();
            registry.RegistryChanged += (_, e) => changeReasons.Add($"{e.Reason}:{e.ProviderId}");

            var pLow = new StubPreviewProvider("provider.low", priority: 50, specificity: 100);
            var pMidB = new StubPreviewProvider("provider.mid.b", priority: 100, specificity: 10);
            var pMidA = new StubPreviewProvider("provider.mid.a", priority: 100, specificity: 10);
            var pMidHighSpec = new StubPreviewProvider("provider.mid.spec", priority: 100, specificity: 25);
            var pHigh = new StubPreviewProvider("provider.high", priority: 200, specificity: 1);
            var pFaulting = new StubPreviewProvider("provider.fault", priority: 300, specificity: 999)
            {
                OnEvaluateCapability = _ => throw new InvalidOperationException("Broken evaluator")
            };
            var pWrongClass = new StubPreviewProvider(
                "provider.audio",
                priority: 500,
                specificity: 100,
                supportedClassIds: new HashSet<ClassIDType> { ClassIDType.AudioClip });

            registry.Register(pLow);
            registry.Register(pMidB);
            registry.Register(pMidA);
            registry.Register(pMidHighSpec);
            registry.Register(pHigh);
            registry.Register(pFaulting);
            registry.Register(pWrongClass);

            Assert.Equal(7, registry.Count);
            Assert.True(registry.TryGetProvider("provider.high", out var fetched));
            Assert.Same(pHigh, fetched);

            var identity = CreateIdentity("asset#1", ClassIDType.Texture2D, "HeroTex");
            var request = new PreviewResolutionRequest(identity, CapabilityPinKey: "cap.texture");
            var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Texture2D };

            var resolved = registry.ResolveCandidates(request, capCtx);
            Assert.Equal(
                new[] { "provider.high", "provider.mid.spec", "provider.mid.a", "provider.mid.b", "provider.low" },
                resolved.Select(c => c.Provider.Descriptor.ProviderId).ToArray());
            Assert.All(resolved, c => Assert.False(c.IsPinned));

            // Explicit pin overrides highest priority.
            registry.SetPinnedProvider("cap.texture", "provider.low");
            Assert.Equal("provider.low", registry.GetPinnedProvider("cap.texture"));
            var pinnedResolved = registry.ResolveCandidates(request, capCtx);
            Assert.Equal("provider.low", pinnedResolved[0].Provider.Descriptor.ProviderId);
            Assert.True(pinnedResolved[0].IsPinned);
            Assert.Equal("provider.high", pinnedResolved[1].Provider.Descriptor.ProviderId);

            // Clearing pin restores natural priority order.
            registry.SetPinnedProvider("cap.texture", null);
            Assert.Null(registry.GetPinnedProvider("cap.texture"));
            var unpinned = registry.ResolveCandidates(request, capCtx);
            Assert.Equal("provider.high", unpinned[0].Provider.Descriptor.ProviderId);

            // ReplaceByPrefix replaces matching providers atomically.
            var pReplaced = new StubPreviewProvider("provider.mid.replaced", priority: 150, specificity: 5);
            registry.ReplaceByPrefix("provider.mid.", new[] { pReplaced });
            var afterReplace = registry.ResolveCandidates(request, capCtx);
            Assert.Equal(
                new[] { "provider.high", "provider.mid.replaced", "provider.low" },
                afterReplace.Select(c => c.Provider.Descriptor.ProviderId).ToArray());

            // Unregister removes dynamically.
            Assert.True(registry.Unregister("provider.high"));
            Assert.False(registry.Unregister("provider.nonexistent"));
            var afterUnregister = registry.ResolveCandidates(request, capCtx);
            Assert.Equal(
                new[] { "provider.mid.replaced", "provider.low" },
                afterUnregister.Select(c => c.Provider.Descriptor.ProviderId).ToArray());
            Assert.NotEmpty(changeReasons);
        }

        [Fact]
        public async Task Registry_LockFreeConcurrentReadsDuringDynamicMutations_NeverThrowOrCorrupt()
        {
            var registry = new PreviewProviderRegistry();
            for (int i = 0; i < 8; i++)
            {
                registry.Register(new StubPreviewProvider($"base.{i}", priority: 100 + i));
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var identity = CreateIdentity("asset#concurrent", ClassIDType.Mesh, "StressMesh");
            var request = new PreviewResolutionRequest(identity);
            var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Mesh };

            var writerTask = Task.Run(() =>
            {
                for (int iter = 0; iter < 150 && !cts.IsCancellationRequested; iter++)
                {
                    registry.ReplaceByPrefix("sdk.", new[]
                    {
                        new StubPreviewProvider($"sdk.p{iter % 5}", priority: 200 + (iter % 10)),
                        new StubPreviewProvider($"sdk.q{iter % 5}", priority: 180 + (iter % 10))
                    });
                    registry.SetPinnedProvider("Mesh", iter % 2 == 0 ? $"sdk.p{iter % 5}" : null);
                }
            }, cts.Token);

            var readerTasks = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            {
                for (int r = 0; r < 250 && !cts.IsCancellationRequested; r++)
                {
                    var candidates = registry.ResolveCandidates(request, capCtx);
                    Assert.True(candidates.Count >= 8);
                    // Verify deterministic ordering on every single read snapshot.
                    for (int i = 1; i < candidates.Count; i++)
                    {
                        var prev = candidates[i - 1];
                        var curr = candidates[i];
                        if (prev.IsPinned == curr.IsPinned)
                        {
                            Assert.True(prev.Provider.Descriptor.Priority >= curr.Provider.Descriptor.Priority);
                        }
                    }
                }
            }, cts.Token)).ToArray();

            await Task.WhenAll(readerTasks.Append(writerTask)).WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task PipelineRunner_ExecutesAll13StagesInStrictOrderAndSupportsSuspendResumeDispose()
        {
            var stages = new List<string>();
            var stateTransitions = new List<(PreviewSessionState From, PreviewSessionState To)>();
            var host = new FakeSurfaceHost(onPresent: () => stages.Add("Render"));

            var provider = new RecordingIncrementalProvider("stage.ordered", stages);
            var registry = new PreviewProviderRegistry();
            registry.Register(provider);

            using var lifecycle = new PreviewLifecycleCoordinator();
            lifecycle.ActiveSessionChanged += session =>
            {
                if (session != null)
                {
                    session.StateChanged += (_, from, to) => stateTransitions.Add((from, to));
                }
            };

            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var identity = CreateIdentity("mesh#42", ClassIDType.Mesh, "KnightMesh");
            var request = new PreviewResolutionRequest(identity);
            var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Mesh };

            var result = await runner.ExecuteAsync(request, capCtx, host);

            Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
            Assert.Equal("stage.ordered", result.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Mesh3D, result.SurfaceKind);
            Assert.False(host.IsLoading);

            var activeSession = lifecycle.ActiveSession;
            Assert.NotNull(activeSession);
            Assert.Equal(PreviewSessionState.Active, activeSession!.State);
            Assert.Equal(100.0, activeSession.Progress.Percent, 2);

            // Exercise interactive update, suspend, resume, and dispose.
            var updated = await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(PreviewInteractiveUpdate.Camera));
            Assert.True(updated);

            Assert.True(lifecycle.SuspendActiveSession());
            Assert.Equal(PreviewSessionState.Suspended, activeSession.State);

            Assert.True(lifecycle.ResumeActiveSession());
            Assert.Equal(PreviewSessionState.Active, activeSession.State);

            lifecycle.ReleaseActiveSession();
            Assert.True(activeSession.IsDisposed);
            Assert.Equal(PreviewSessionState.Disposed, activeSession.State);

            Assert.Equal(
                new[]
                {
                    "EvaluateCapability",
                    "LoadDependencies",
                    "Decode",
                    "PrepareData",
                    "BuildPresentationModel",
                    "InitResources",
                    "Render",
                    "IncrementalUpdates",
                    "InteractiveUpdate",
                    "Suspend",
                    "Resume",
                    "Dispose"
                },
                stages);

            // Verify state machine progressed cleanly through key stages.
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.Resolving);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.VerifyingCapabilities);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.LoadingDependencies);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.Decoding);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.PreparingData);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.BuildingPresentation);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.InitializingResources);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.Active);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.Updating);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.Suspended);
            Assert.Contains(stateTransitions, t => t.To == PreviewSessionState.Disposed);
        }

        [Fact]
        public async Task PreviewSession_AllNineProperties_StateMachineLifoDisposalScopeSyncAndHierarchicalCancel()
        {
            using var parentCts = new CancellationTokenSource();
            var identity = new PreviewAssetIdentity(
                ProjectSessionId: "proj-1",
                TabId: "tab-2",
                AssetUniqueId: "shared0.assets#777",
                PathId: 777,
                SerializedFileName: "shared0.assets",
                ClassId: ClassIDType.Texture2D,
                DisplayName: "AlbedoMap",
                ContainerPath: "assets/textures/albedo.png",
                OptionsSignature: "rgba");

            using var scope = new PreviewScope("AlbedoMap", identity.AssetUniqueId, generationId: 1, PreviewSurfaceKind.Texture, parentCts.Token);
            var session = new PreviewSession(
                identity,
                sessionGeneration: 10,
                attachedPreviewScope: scope,
                ownsAttachedScope: true,
                parentCancellationToken: parentCts.Token);

            // 1) Identity & SessionGeneration
            Assert.Equal(identity, session.Identity);
            Assert.Equal(10, session.SessionGeneration);

            // 2) State transitions & StateChanged event
            var transitions = new List<(PreviewSessionState From, PreviewSessionState To)>();
            session.StateChanged += (_, from, to) => transitions.Add((from, to));
            Assert.Equal(PreviewSessionState.Idle, session.State);
            Assert.True(session.TryTransitionState(PreviewSessionState.Decoding));
            Assert.True(session.TryTransitionState(PreviewSessionState.Active));

            // 3) Progress & IOperationProgressSink adapter
            session.ProgressSink.Report(OperationProgressSnapshot.Create(2, 4, "Decoding", "Halfway"));
            Assert.Equal(50.0, session.Progress.Percent, 2);
            Assert.Equal("Decoding", session.Progress.Stage);
            Assert.Equal("Halfway", session.Progress.Detail);

            // 5) AcquiredResources LIFO disposal & scope bridge
            var disposalOrder = new List<string>();
            var r1 = session.AcquireResource(new TrackingDisposable("res-1", () => disposalOrder.Add("res-1")), estimatedManagedBytes: 1000, estimatedGpuBytes: 2000);
            var r2 = session.AcquireResource(new TrackingDisposable("res-2", () => disposalOrder.Add("res-2")), estimatedManagedBytes: 500, estimatedGpuBytes: 4000);
            session.TrackCleanup(() => disposalOrder.Add("cleanup-3"));
            Assert.Equal(3, session.AcquiredResourceCount);
            Assert.Equal(3, scope.AcquiredResourceCount);

            // 6) MemoryMetrics & PreviewScope synchronization
            session.RecordMemoryMetrics(new PreviewMemorySnapshot(
                ManagedBytes: 1500,
                UnmanagedBitmapBytes: 8192,
                GpuBufferBytes: 2048,
                GpuTextureBytes: 4096,
                StagingBytes: 1024,
                TempFileBytes: 512));
            Assert.Equal(7168, session.MemoryMetrics.TotalGpuBytes);
            Assert.Equal(17372, session.MemoryMetrics.TotalEstimatedBytes);
            Assert.Equal(1500 + 8192 + 512, scope.EstimatedManagedBytes);
            Assert.Equal(7168, scope.EstimatedGpuBytes);

            // 7) Diagnostics snapshot
            session.AddDiagnostic(new PreviewDiagnostic("D1", PreviewDiagnosticSeverity.Warning, "Decoding", "prov.a", "Downscaled"));
            Assert.Single(session.Diagnostics);
            Assert.Equal(1, session.DiagnosticCount);

            // 8) Result envelope (atomic TrySetResult)
            var result1 = new PreviewExecutionResult(PreviewExecutionStatus.Succeeded, "prov.a", PreviewSurfaceKind.Texture, TimeSpan.FromMilliseconds(12), false, "cpu", session.Diagnostics);
            var result2 = new PreviewExecutionResult(PreviewExecutionStatus.Failed, "prov.b", PreviewSurfaceKind.None, TimeSpan.Zero, false, null, Array.Empty<PreviewDiagnostic>());
            Assert.True(session.TrySetResult(result1));
            Assert.False(session.TrySetResult(result2));
            Assert.Same(result1, session.Result);

            // 4) Hierarchical cancellation from parent token cancels session & rejects late resource acquisitions
            Assert.False(session.CancellationToken.IsCancellationRequested);
            parentCts.Cancel();
            Assert.True(session.CancellationToken.IsCancellationRequested);
            Assert.False(session.IsCurrentAndUsable);

            var lateWhileCancelled = new TrackingDisposable("late-cancelled");
            Assert.False(session.TryAcquireResource(lateWhileCancelled));
            Assert.Equal(1, lateWhileCancelled.DisposeCount);

            var lateHandle = new DelegatePreviewActiveHandle("prov.a", PreviewSurfaceKind.Texture, onDispose: () => disposalOrder.Add("late-handle"));
            Assert.False(session.AttachActiveHandle(lateHandle));
            Assert.True(lateHandle.IsDisposed);

            // 9) Idempotent Dispose / DisposeAsync, LIFO resource disposal, zeroed metrics, never leaves Disposed
            await session.DisposeAsync();
            session.Dispose();

            Assert.True(session.IsDisposed);
            Assert.True(scope.IsDisposed);
            Assert.Equal(PreviewSessionState.Disposed, session.State);
            Assert.False(session.TryTransitionState(PreviewSessionState.Active));
            Assert.Equal(PreviewSessionState.Disposed, session.State);
            Assert.Equal(0L, session.MemoryMetrics.TotalEstimatedBytes);
            Assert.Equal(0L, scope.EstimatedManagedBytes);
            Assert.Equal(0L, scope.EstimatedGpuBytes);
            Assert.Equal(1, r1.DisposeCount);
            Assert.Equal(1, r2.DisposeCount);
            Assert.Equal(new[] { "late-handle", "cleanup-3", "res-2", "res-1" }, disposalOrder);

            var lateAfterDispose = new TrackingDisposable("late-disposed");
            Assert.Throws<ObjectDisposedException>(() => session.AcquireResource(lateAfterDispose));
            Assert.Equal(1, lateAfterDispose.DisposeCount);
        }

        [Fact]
        public async Task PipelineRunner_SingleFlightDeduplicationAndSuspendedResume_PreventsDuplicateDecodes()
        {
            int decodeCount = 0;
            var decodeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decodeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var provider = new StubPreviewProvider("provider.dedup", priority: 100)
            {
                OnDecodeAsync = async (ctx, deps, ct) =>
                {
                    Interlocked.Increment(ref decodeCount);
                    decodeEntered.TrySetResult(true);
                    await decodeGate.Task.WaitAsync(ct).ConfigureAwait(false);
                    return new PreviewDecodedPayload("provider.dedup", data: "payload");
                }
            };

            var registry = new PreviewProviderRegistry();
            registry.Register(provider);
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new FakeSurfaceHost();

            var identity = CreateIdentity("tex#same", ClassIDType.Texture2D, "SameTex");
            var request = new PreviewResolutionRequest(identity);
            var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Texture2D };

            // Fire 10 concurrent selections for the exact same asset.
            var firstTask = runner.ExecuteAsync(request, capCtx, host);
            await decodeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var concurrentTasks = Enumerable.Range(0, 9)
                .Select(_ => runner.ExecuteAsync(request, capCtx, host))
                .ToArray();

            decodeGate.TrySetResult(true);
            var results = await Task.WhenAll(concurrentTasks.Prepend(firstTask)).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, Volatile.Read(ref decodeCount));
            Assert.All(results, r => Assert.Equal(PreviewExecutionStatus.Succeeded, r.Status));

            // Subsequent click while Active returns cached coalesced result without re-decoding.
            var again = await runner.ExecuteAsync(request, capCtx, host);
            Assert.Equal(1, Volatile.Read(ref decodeCount));
            Assert.True(again.FromCache);

            // Suspend and re-select same asset -> resumes cleanly without re-decoding.
            Assert.True(lifecycle.SuspendActiveSession());
            Assert.Equal(PreviewSessionState.Suspended, lifecycle.ActiveSession!.State);
            var resumedResult = await runner.ExecuteAsync(request, capCtx, host);
            Assert.Equal(1, Volatile.Read(ref decodeCount));
            Assert.Equal(PreviewSessionState.Active, lifecycle.ActiveSession!.State);
            Assert.True(resumedResult.FromCache);
            Assert.Equal(1, host.ResumeCount);

            // ForceReload=true bypasses single-flight dedup and decodes fresh.
            var forced = await runner.ExecuteAsync(request with { ForceReload = true }, capCtx, host);
            Assert.Equal(2, Volatile.Read(ref decodeCount));
            Assert.Equal(PreviewExecutionStatus.Succeeded, forced.Status);
        }

        [Fact]
        public async Task PipelineRunner_FailureRecoveryChain_FallsBackCleanlyAndDisposesFailedPayloads()
        {
            var leakedPayloads = new ConcurrentBag<TrackingDisposable>();
            var primary = new StubPreviewProvider("provider.primary", priority: 200)
            {
                OnLoadDependenciesAsync = (_, _) =>
                {
                    var depRes = new TrackingDisposable("primary-dep");
                    leakedPayloads.Add(depRes);
                    return ValueTask.FromResult(new PreviewDependencyBundle(ownedResources: new[] { depRes }));
                },
                OnDecodeAsync = (_, _, _) => throw new InvalidOperationException("Primary codec failure")
            };

            var fallback = new StubPreviewProvider("provider.fallback", priority: 100, primarySurface: PreviewSurfaceKind.Text);

            var registry = new PreviewProviderRegistry();
            registry.Register(primary);
            registry.Register(fallback);

            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new FakeSurfaceHost();
            var identity = CreateIdentity("asset#fallback", ClassIDType.TextAsset, "BrokenPrimary");
            var request = new PreviewResolutionRequest(identity, AllowFallback: true);
            var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.TextAsset };

            var result = await runner.ExecuteAsync(request, capCtx, host);

            Assert.Equal(PreviewExecutionStatus.SucceededWithFallback, result.Status);
            Assert.Equal("provider.fallback", result.ProviderId);
            Assert.Equal(PreviewSessionState.DegradedFallback, lifecycle.ActiveSession!.State);
            Assert.False(host.IsLoading);
            Assert.Contains(result.Diagnostics, d => d.Code == "PREVIEW_STAGE_FAILED" && d.ProviderId == "provider.primary");
            Assert.Contains(result.Diagnostics, d => d.Code == "PREVIEW_FALLBACK" && d.ProviderId == "provider.primary");
            Assert.All(leakedPayloads, d => Assert.Equal(1, d.DisposeCount));

            // All providers fail -> Failed state, IsLoading cleared, zero leaked resources.
            var allFailRegistry = new PreviewProviderRegistry();
            var fail1 = new StubPreviewProvider("fail.1", priority: 200)
            {
                OnDecodeAsync = (_, _, _) =>
                {
                    var d = new TrackingDisposable("fail1-payload");
                    leakedPayloads.Add(d);
                    return ValueTask.FromResult(new PreviewDecodedPayload("fail.1", data: d));
                },
                OnPrepareDataAsync = (_, _, _) => throw new InvalidOperationException("Prepare boom 1")
            };
            var fail2 = new StubPreviewProvider("fail.2", priority: 100)
            {
                OnDecodeAsync = (_, _, _) => throw new InvalidOperationException("Decode boom 2")
            };
            allFailRegistry.Register(fail1);
            allFailRegistry.Register(fail2);

            using var failLifecycle = new PreviewLifecycleCoordinator();
            var failRunner = new PreviewPipelineRunner(allFailRegistry, failLifecycle);
            var failHost = new FakeSurfaceHost();

            var failResult = await failRunner.ExecuteAsync(request, capCtx, failHost);

            Assert.Equal(PreviewExecutionStatus.Failed, failResult.Status);
            Assert.Equal(PreviewSessionState.Failed, failLifecycle.ActiveSession!.State);
            Assert.False(failHost.IsLoading);
            Assert.Contains("Decode boom 2", failResult.FailureMessage ?? string.Empty, StringComparison.Ordinal);
            Assert.All(leakedPayloads, d => Assert.Equal(1, d.DisposeCount));

            // In-provider TryRecoverAsync produces DegradedFallback without stepping to next candidate.
            var recoverRegistry = new PreviewProviderRegistry();
            var recoverable = new RecoveringPreviewProvider("provider.recover", priority: 200);
            var unusedBackup = new StubPreviewProvider("provider.unused", priority: 100);
            recoverRegistry.Register(recoverable);
            recoverRegistry.Register(unusedBackup);
            using var recoverLifecycle = new PreviewLifecycleCoordinator();
            var recoverRunner = new PreviewPipelineRunner(recoverRegistry, recoverLifecycle);
            var recoverHost = new FakeSurfaceHost();

            var recovered = await recoverRunner.ExecuteAsync(request, capCtx, recoverHost);
            Assert.Equal(PreviewExecutionStatus.SucceededWithFallback, recovered.Status);
            Assert.Equal("provider.recover", recovered.ProviderId);
            Assert.Equal(PreviewSessionState.DegradedFallback, recoverLifecycle.ActiveSession!.State);
            Assert.False(recoverHost.IsLoading);

            // Empty registry returns Unsupported cleanly with IsLoading cleared.
            var emptyRegistry = new PreviewProviderRegistry();
            using var emptyLifecycle = new PreviewLifecycleCoordinator();
            var emptyRunner = new PreviewPipelineRunner(emptyRegistry, emptyLifecycle);
            var emptyHost = new FakeSurfaceHost();
            var unsupported = await emptyRunner.ExecuteAsync(request, capCtx, emptyHost);
            Assert.Equal(PreviewExecutionStatus.Unsupported, unsupported.Status);
            Assert.False(emptyHost.IsLoading);

            // Cancellation during PrepareDataAsync disposes unowned PreviewDecodedPayload immediately.
            var cancelDecodedPayload = new TrackingDisposable("unowned-decoded-payload");
            var prepareEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelRegistry = new PreviewProviderRegistry();
            cancelRegistry.Register(new StubPreviewProvider("provider.cancel.prepare", priority: 100)
            {
                OnDecodeAsync = (_, _, _) => ValueTask.FromResult(new PreviewDecodedPayload("provider.cancel.prepare", data: cancelDecodedPayload, ownsData: true)),
                OnPrepareDataAsync = async (_, _, ct) =>
                {
                    prepareEntered.TrySetResult(true);
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    return new PreviewPreparedData("provider.cancel.prepare", PreviewSurfaceKind.Texture);
                }
            });
            using var cancelLifecycle = new PreviewLifecycleCoordinator();
            var cancelRunner = new PreviewPipelineRunner(cancelRegistry, cancelLifecycle);
            var cancelHost = new FakeSurfaceHost();
            var execTask = cancelRunner.ExecuteAsync(request, capCtx, cancelHost);
            await prepareEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancelLifecycle.CancelActiveSession();
            var cancelled = await execTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(PreviewExecutionStatus.Cancelled, cancelled.Status);
            Assert.Equal(1, cancelDecodedPayload.DisposeCount);
        }

        [Fact]
        public async Task PipelineRunner_Rapid20Selections_CancelsSupersededWithZeroLeaksAndZeroStaleCommits()
        {
            var allocatedDisposables = new ConcurrentDictionary<int, TrackingDisposable>();
            var presentedTitles = new ConcurrentQueue<string>();

            var provider = new StubPreviewProvider("provider.rapid", priority: 100)
            {
                OnDecodeAsync = async (ctx, _, ct) =>
                {
                    int idx = int.Parse(ctx.Request.Identity.DisplayName.Split('_')[1]);
                    var res = new TrackingDisposable($"rapid-{idx}");
                    allocatedDisposables[idx] = res;
                    ctx.Session.AcquireResource(res);
                    if (idx < 19)
                    {
                        await Task.Delay(120, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await Task.Delay(5, ct).ConfigureAwait(false);
                    }

                    ct.ThrowIfCancellationRequested();
                    return new PreviewDecodedPayload("provider.rapid", data: res, ownsData: false);
                }
            };

            var registry = new PreviewProviderRegistry();
            registry.Register(provider);
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new FakeSurfaceHost(onPresentModel: m => presentedTitles.Enqueue(m.Title));

            var tasks = new Task<PreviewExecutionResult>[20];
            for (int i = 0; i < 20; i++)
            {
                var identity = CreateIdentity($"rapid#{i}", ClassIDType.Texture2D, $"Asset_{i}");
                tasks[i] = runner.ExecuteAsync(
                    new PreviewResolutionRequest(identity),
                    new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Texture2D },
                    host);
            }

            var outcomes = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(PreviewExecutionStatus.Succeeded, outcomes[19].Status);
            for (int i = 0; i < 19; i++)
            {
                Assert.Equal(PreviewExecutionStatus.Cancelled, outcomes[i].Status);
                if (allocatedDisposables.TryGetValue(i, out var superseded))
                {
                    Assert.Equal(1, superseded.DisposeCount);
                }
            }

            var winnerTitle = Assert.Single(presentedTitles);
            Assert.Equal("Asset_19", winnerTitle);
            Assert.Equal(0, allocatedDisposables[19].DisposeCount);

            lifecycle.ReleaseActiveSession();
            Assert.Equal(1, allocatedDisposables[19].DisposeCount);
        }

        [Fact]
        public void PreviewSessionViewModel_IsDisposedSafety_SurfaceEnumCompatibility_SessionSyncAndLockFreeNotifications()
        {
            // 1) Binary/source compatibility: PreviewSurfaceKind 0..18 unchanged, 19..25 appended
            Assert.Equal(0, (int)PreviewSurfaceKind.None);
            Assert.Equal(18, (int)PreviewSurfaceKind.ComputeShader);
            Assert.Equal(19, (int)PreviewSurfaceKind.SpriteAtlas);
            Assert.Equal(20, (int)PreviewSurfaceKind.Terrain);
            Assert.Equal(21, (int)PreviewSurfaceKind.UiToolkit);
            Assert.Equal(22, (int)PreviewSurfaceKind.Live2D);
            Assert.Equal(23, (int)PreviewSurfaceKind.Scene3D);
            Assert.Equal(24, (int)PreviewSurfaceKind.ExternalMiddleware);
            Assert.Equal(25, (int)PreviewSurfaceKind.ExtensionPlugin);

            // 2) Exactly 1 public constructor (Action<Action>? dispatchToUi = null)
            var publicCtors = typeof(PreviewSessionViewModel).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            Assert.Single(publicCtors);
            var ctorParams = publicCtors[0].GetParameters();
            Assert.Single(ctorParams);
            Assert.Equal(typeof(Action<Action>), ctorParams[0].ParameterType);
            Assert.True(ctorParams[0].IsOptional);

            // 3) Internal ctor accepts injected AssetNavigationHistory for session isolation
            var customHistory = new AssetNavigationHistory();
            using var vm = new PreviewSessionViewModel(
                dispatchToUi: static a => a(),
                dialogueCardBuilder: null,
                textureMipmap: null,
                textureArraySlice: null,
                navigationHistory: customHistory);
            Assert.Same(customHistory, vm.NavigationHistory);
            Assert.False(vm.IsDisposed);

            // 4) Additive session properties sync from PreviewSession
            using var session = new PreviewSession(CreateIdentity("sync#1", ClassIDType.Mesh, "SyncMesh"), sessionGeneration: 1);
            session.TryTransitionState(PreviewSessionState.Decoding);
            session.ReportProgress(4, 8, "Decoding", "Half");
            session.SetActiveProvider(new StubPreviewProvider("provider.sync"));
            session.RecordMemoryMetrics(new PreviewMemorySnapshot(1024, 0, 2048, 0, 0, 0));
            session.AddDiagnostic(new PreviewDiagnostic("INFO", PreviewDiagnosticSeverity.Info, "Decoding", "provider.sync", "Note"));

            vm.UpdateFromPreviewSession(session);
            Assert.Equal(PreviewSessionState.Decoding, vm.SessionState);
            Assert.Equal(50.0, vm.SessionProgressPercent, 2);
            Assert.Equal("Decoding", vm.SessionStage);
            Assert.Equal("provider.sync", vm.SessionProviderId);
            Assert.Equal(3072L, vm.SessionEstimatedMemoryBytes);
            Assert.Equal(1, vm.SessionDiagnosticCount);

            // 5) PropertyChanged NEVER fires while holding _stateLock (cross-thread reentry must not deadlock)
            var candidate1 = new PreviewCandidateItem { MeshId = "m1", Label = "Mesh 1" };
            var candidate2 = new PreviewCandidateItem { MeshId = "m2", Label = "Mesh 2" };
            vm.SetCandidates(new[] { candidate1, candidate2 }, selectedCandidate: candidate1);

            bool reenteredFromBackground = false;
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(PreviewSessionViewModel.SelectedPreviewCandidate) && !reenteredFromBackground)
                {
                    reenteredFromBackground = true;
                    var task = Task.Run(() =>
                    {
                        vm.RecordNavigation(new AssetNavigationEntry
                        {
                            AssetUniqueId = "nav#1",
                            Name = "NavAsset",
                            TypeName = "Mesh"
                        });
                    });
                    Assert.True(task.Wait(TimeSpan.FromSeconds(3)), "Deadlock detected: PropertyChanged fired while holding _stateLock.");
                }
            };
            Assert.True(vm.SelectCandidateAt(1));
            Assert.True(reenteredFromBackground);

            // 6) Post-dispose safety: zero ObjectDisposedException across all request/cancel/dispose methods
            vm.Dispose();
            vm.Dispose();
            Assert.True(vm.IsDisposed);

            var previewToken = vm.BeginPreviewRequest(out var reqId);
            Assert.True(previewToken.IsCancellationRequested);
            Assert.Equal(0L, reqId);
            Assert.False(vm.IsPreviewRequestCurrent(1));

            Assert.True(vm.BeginDumpRequest(out _).IsCancellationRequested);
            Assert.True(vm.BeginReferencesRequest(out _).IsCancellationRequested);
            Assert.True(vm.BeginScriptRequest(out _).IsCancellationRequested);
            Assert.True(vm.BeginAssemblyExplorerLoad(out _).IsCancellationRequested);
            Assert.True(vm.BeginScriptUsageRequest(out _).IsCancellationRequested);
            Assert.True(vm.BeginGameObjectInspectorRequest(out _).IsCancellationRequested);

            vm.CancelPendingPreview();
            vm.CancelPendingDump();
            vm.CancelPendingReferences();
            vm.CancelPendingScript();
            vm.CancelPending();
            vm.ClearPreview();
            vm.Reset();
            vm.UpdateFromPreviewSession(session);
            Assert.False(vm.SelectCandidateAt(0));
        }

        [Fact]
        public async Task ShaderPreviewViewModel_Sequential20Shaders_ReusesSinglePooledGpuDeviceAndFixesBaseSceneRace()
        {
            var createdDevices = new ConcurrentBag<FakePooledGpuDevice>();
            using var pool = new SharedPreviewDevicePool(() =>
            {
                var dev = new FakePooledGpuDevice();
                createdDevices.Add(dev);
                return dev;
            });

            var customCache = new ShaderPreviewSceneCache(maxReaderEntries: 16, maxTextureEntries: 16, maxTextureBytes: 1024 * 1024, maxReaderBytes: 1024 * 1024);
            using var vm = new ShaderPreviewViewModel(static a => a(), rendererFactory: null, devicePool: pool, sceneCache: customCache);
            Assert.Same(customCache, vm.SceneCache);
            Assert.NotSame(ShaderPreviewSceneCache.Shared, vm.SceneCache);

            // 1) 20 sequential shader previews -> EXACTLY 1 GPU device created & reused 19 times!
            for (int i = 0; i < 20; i++)
            {
                string shaderName = $"Shader_{i:D2}";
                var renderReady = new TaskCompletionSource<ShaderPreviewFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Handler(object? _, System.ComponentModel.PropertyChangedEventArgs e)
                {
                    if (e.PropertyName == nameof(ShaderPreviewViewModel.Error) && vm.Error != null)
                    {
                        renderReady.TrySetException(new InvalidOperationException(vm.Error));
                    }
                    else if (e.PropertyName == nameof(ShaderPreviewViewModel.Status) && vm.Status == shaderName && vm.Frame != null)
                    {
                        renderReady.TrySetResult(vm.Frame);
                    }
                }

                vm.PropertyChanged += Handler;
                try
                {
                    vm.Open(_ => CreateMinimalShaderScene(shaderName));
                    var frame = await renderReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.NotNull(frame);
                    Assert.Equal(shaderName, vm.Status);
                }
                finally
                {
                    vm.PropertyChanged -= Handler;
                }
            }

            Assert.Equal(1L, pool.DeviceCreationCount);
            Assert.Equal(19L, pool.LeaseReuseCount);
            Assert.Single(createdDevices);
            var singleDevice = createdDevices.Single();
            Assert.Equal(0, singleDevice.DisposeCount);

            // 2) _baseScene background race: stale Open #1 finishing late must NEVER overwrite winner Open #2's _baseScene!
            var staleEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStale = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var winnerReady = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ShaderPreviewViewModel.Status) && vm.Status == "WinnerShader")
                {
                    winnerReady.TrySetResult(vm.Status);
                }
            };

            vm.Open(_ =>
            {
                staleEntered.TrySetResult(true);
                releaseStale.Task.GetAwaiter().GetResult();
                return CreateMinimalShaderScene("StaleShader");
            });

            await staleEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            vm.Open(_ => CreateMinimalShaderScene("WinnerShader"));
            Assert.Equal("WinnerShader", await winnerReady.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            releaseStale.TrySetResult(true);
            await Task.Delay(40);

            var baseSceneField = typeof(ShaderPreviewViewModel).GetField("_baseScene", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(baseSceneField);
            var currentBaseScene = baseSceneField!.GetValue(vm) as ShaderPreviewScene;
            Assert.NotNull(currentBaseScene);
            Assert.Equal("WinnerShader", currentBaseScene!.ShaderName);
            Assert.Equal("WinnerShader", vm.Status);

            // 3) SetSuspended(true, cancelInFlight: true) cancels in-flight render and resumes cleanly on SetSuspended(false)
            var suspendRenderCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var suspendRenderEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int prepareAttempts = 0;

            vm.Open(ct =>
            {
                int attempt = Interlocked.Increment(ref prepareAttempts);
                if (attempt == 1)
                {
                    using var cancelGate = new ManualResetEventSlim(false);
                    using var cancelRegistration = ct.Register(() => cancelGate.Set());
                    suspendRenderEntered.TrySetResult(true);
                    cancelGate.Wait(TimeSpan.FromSeconds(5));
                    if (ct.IsCancellationRequested)
                    {
                        suspendRenderCancelled.TrySetResult(true);
                        ct.ThrowIfCancellationRequested();
                    }
                }

                return CreateMinimalShaderScene("ResumedAfterSuspend");
            });

            await suspendRenderEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.SetSuspended(true, cancelInFlight: true);
            Assert.True(await suspendRenderCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            var resumedReady = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ShaderPreviewViewModel.Status) && vm.Status == "ResumedAfterSuspend")
                {
                    resumedReady.TrySetResult(vm.Status);
                }
            };
            vm.SetSuspended(false);
            Assert.Equal("ResumedAfterSuspend", await resumedReady.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            vm.Clear();
            Assert.Equal(0, singleDevice.LiveResourceCount);

            // 4) Device-lost discard + recreation & clean pool disposal
            using (var lease = pool.AcquireLease())
            {
                Assert.Equal(1L, lease.DeviceInstanceId);
                lease.MarkDeviceLost("DXGI_ERROR_DEVICE_REMOVED");
            }

            Assert.Equal(1, singleDevice.DisposeCount);
            Assert.Equal(1L, pool.DeviceDiscardCount);

            using (var freshLease = pool.AcquireLease())
            {
                Assert.Equal(2L, freshLease.DeviceInstanceId);
            }

            Assert.Equal(2L, pool.DeviceCreationCount);
            pool.Dispose();
            Assert.All(createdDevices, d => Assert.Equal(1, d.DisposeCount));
        }

        [Fact]
        public async Task PipelineRunner_DefaultAllowFallbackFalse_FailsExplicitlyWithoutSilentFallback()
        {
            var identity = CreateIdentity("asset#nofallback", ClassIDType.TextAsset, "StrictPrimary");
            var request = new PreviewResolutionRequest(identity);
            Assert.False(request.AllowFallback);

            bool backupInvoked = false;
            var primary = new StubPreviewProvider("provider.strict", priority: 200)
            {
                OnDecodeAsync = (_, _, _) => throw new InvalidOperationException("Strict codec error")
            };
            var backup = new StubPreviewProvider("provider.backup", priority: 100)
            {
                OnDecodeAsync = (_, _, _) =>
                {
                    backupInvoked = true;
                    return ValueTask.FromResult(new PreviewDecodedPayload("provider.backup", data: "backup"));
                }
            };

            var registry = new PreviewProviderRegistry();
            registry.Register(primary);
            registry.Register(backup);

            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new FakeSurfaceHost();
            var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.TextAsset };

            var result = await runner.ExecuteAsync(request, capCtx, host);

            Assert.Equal(PreviewExecutionStatus.Failed, result.Status);
            Assert.Equal(PreviewSessionState.Failed, lifecycle.ActiveSession!.State);
            Assert.False(backupInvoked);
            Assert.Contains(result.Diagnostics, d => d.Code == "PREVIEW_STAGE_FAILED" && d.ProviderId == "provider.strict");
            Assert.DoesNotContain(result.Diagnostics, d => d.Code == "PREVIEW_FALLBACK");
            Assert.False(host.IsLoading);

            // In-provider recovery is also suppressed unless AllowFallback is explicitly enabled.
            var recoverRegistry = new PreviewProviderRegistry();
            recoverRegistry.Register(new RecoveringPreviewProvider("provider.recover.strict", priority: 200));
            using var recoverLifecycle = new PreviewLifecycleCoordinator();
            var recoverRunner = new PreviewPipelineRunner(recoverRegistry, recoverLifecycle);
            var recoverResult = await recoverRunner.ExecuteAsync(request, capCtx, new FakeSurfaceHost());
            Assert.Equal(PreviewExecutionStatus.Failed, recoverResult.Status);
            Assert.Equal(PreviewSessionState.Failed, recoverLifecycle.ActiveSession!.State);

            // Capability mismatch still resolves normally to the next matching provider even when AllowFallback is false.
            var capRegistry = new PreviewProviderRegistry();
            capRegistry.Register(new StubPreviewProvider("provider.unmatched", priority: 200)
            {
                OnEvaluateCapability = _ => PreviewCapabilityVerdict.Unsupported("Not applicable")
            });
            capRegistry.Register(new StubPreviewProvider("provider.matched", priority: 100));
            using var capLifecycle = new PreviewLifecycleCoordinator();
            var capRunner = new PreviewPipelineRunner(capRegistry, capLifecycle);
            var capResult = await capRunner.ExecuteAsync(request, capCtx, new FakeSurfaceHost());
            Assert.Equal(PreviewExecutionStatus.Succeeded, capResult.Status);
            Assert.Equal("provider.matched", capResult.ProviderId);
        }

        [Fact]
        public async Task PipelineRunner_SynchronousProviderOffloadsStagesOffCallingUiThread()
        {
            int callerThreadId = Environment.CurrentManagedThreadId;
            int decodeThreadId = -1;
            int prepareThreadId = -1;
            SynchronizationContext? decodeSyncContext = null;

            var syncProvider = new StubPreviewProvider("provider.sync", priority: 100)
            {
                OnDecodeAsync = (_, _, _) =>
                {
                    decodeThreadId = Environment.CurrentManagedThreadId;
                    decodeSyncContext = SynchronizationContext.Current;
                    return ValueTask.FromResult(new PreviewDecodedPayload("provider.sync", data: "ok"));
                },
                OnPrepareDataAsync = (_, decoded, _) =>
                {
                    prepareThreadId = Environment.CurrentManagedThreadId;
                    return ValueTask.FromResult(new PreviewPreparedData("provider.sync", PreviewSurfaceKind.Texture, data: decoded.Data, ownsData: false));
                }
            };

            var registry = new PreviewProviderRegistry();
            registry.Register(syncProvider);
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new FakeSurfaceHost();
            var identity = CreateIdentity("asset#ui-offload", ClassIDType.Texture2D, "SyncTex");

            var previousContext = SynchronizationContext.Current;
            var uiContext = new BlockingTestSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(uiContext);
            Task<PreviewExecutionResult> execTask;
            try
            {
                execTask = runner.ExecuteAsync(
                    new PreviewResolutionRequest(identity),
                    new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Texture2D },
                    host);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }

            var result = await execTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
            Assert.NotEqual(callerThreadId, decodeThreadId);
            Assert.NotEqual(callerThreadId, prepareThreadId);
            Assert.Null(decodeSyncContext);
        }

        [Fact]
        public async Task PipelineRunner_DeferCompletionToHost_DoesNotClearLoadingPrematurely()
        {
            var identity = CreateIdentity("asset#async-handoff", ClassIDType.Texture2D, "AsyncTex");

            // Case 1: Host marks completion deferred on PreviewSession during PresentAsync.
            var registry1 = new PreviewProviderRegistry();
            registry1.Register(new StubPreviewProvider("provider.host-defer", priority: 100));
            using var lifecycle1 = new PreviewLifecycleCoordinator();
            var runner1 = new PreviewPipelineRunner(registry1, lifecycle1);
            var deferringHost = new FakeSurfaceHost(onPresentSession: s => s.SetCompletionDeferredToHost(true));

            var result1 = await runner1.ExecuteAsync(
                new PreviewResolutionRequest(identity),
                new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Texture2D },
                deferringHost);

            Assert.Equal(PreviewExecutionStatus.Succeeded, result1.Status);
            Assert.True(deferringHost.IsLoading);
            Assert.True(lifecycle1.ActiveSession!.IsCompletionDeferredToHost);

            // Case 2: Active handle sets DeferCompletionToHost = true.
            var registry2 = new PreviewProviderRegistry();
            registry2.Register(new DeferredHandlePreviewProvider("provider.handle-defer"));
            using var lifecycle2 = new PreviewLifecycleCoordinator();
            var runner2 = new PreviewPipelineRunner(registry2, lifecycle2);
            var normalHost = new FakeSurfaceHost();

            var result2 = await runner2.ExecuteAsync(
                new PreviewResolutionRequest(identity),
                new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Texture2D },
                normalHost);

            Assert.Equal(PreviewExecutionStatus.Succeeded, result2.Status);
            Assert.True(normalHost.IsLoading);
        }

        [Fact]
        public void PreviewSession_DisposeOnSynchronizationContext_DoesNotDeadlockAsyncCleanups()
        {
            var identity = CreateIdentity("asset#dispose-sync", ClassIDType.TextAsset, "DeadlockCheck");
            var session = new PreviewSession(identity, sessionGeneration: 1);
            int asyncCleanupCompleted = 0;

            session.TrackAsyncCleanup(async () =>
            {
                await Task.Yield();
                Interlocked.Increment(ref asyncCleanupCompleted);
            });

            var previousContext = SynchronizationContext.Current;
            var blockingContext = new BlockingTestSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(blockingContext);
            try
            {
                session.Dispose();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }

            Assert.True(session.IsDisposed);
            Assert.Equal(1, Volatile.Read(ref asyncCleanupCompleted));
            Assert.Equal(0, blockingContext.PostedCallbacks);
        }

        [Fact]
        public async Task PipelineRunner_InteractiveUpdateReusesOriginalPipelineContextAndClearsOnDispose()
        {
            var identity = CreateIdentity("asset#interactive-ctx", ClassIDType.Mesh, "CtxMesh");
            PreviewPipelineContext? capturedUpdateContext = null;
            var expectedService = new object();

            var provider = new ContextCapturingIncrementalProvider(
                "provider.ctx",
                ctx => capturedUpdateContext = ctx);
            var registry = new PreviewProviderRegistry();
            registry.Register(provider);
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new FakeSurfaceHost();

            var options = new Dictionary<string, object?>(StringComparer.Ordinal) { ["CustomOpt"] = 42 };
            var services = new Dictionary<string, object?>(StringComparer.Ordinal) { ["TestService"] = expectedService };
            var request = new PreviewResolutionRequest(identity, Options: options);
            var capCtx = new PreviewCapabilityContext { Identity = identity, ClassId = ClassIDType.Mesh, ScriptClassName = "CustomScript" };

            var result = await runner.ExecuteAsync(request, capCtx, host, services);
            Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);

            var activeSession = lifecycle.ActiveSession!;
            Assert.NotNull(activeSession.ActivePipelineContext);

            bool updated = await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(PreviewInteractiveUpdate.Camera));
            Assert.True(updated);
            Assert.NotNull(capturedUpdateContext);
            Assert.Same(request, capturedUpdateContext!.Request);
            Assert.Same(capCtx, capturedUpdateContext.CapabilityContext);
            Assert.True(capturedUpdateContext.TryGetService<object>("TestService", out var resolvedService));
            Assert.Same(expectedService, resolvedService);

            lifecycle.ReleaseActiveSession();
            Assert.Null(activeSession.ActivePipelineContext);
        }

        [Fact]
        public void SharedPreviewDevicePool_ReclaimsAppendBuffersAndComputePipelinesAndRespectsExplicitBackendOnSpirV()
        {
            var fakeDevice = new FakePooledGpuDevice();
            using var pool = new SharedPreviewDevicePool(() => fakeDevice);

            using (var lease = pool.AcquireLease())
            {
                var appendHandle = lease.Device.CreateAppendBuffer(64, 16);
                Assert.True(appendHandle.IsValid);

                var stage = new ShaderPreviewStage(new byte[] { 1, 2, 3, 4 }, [], []);
                var kernel = new ShaderPreviewComputeKernel("TestCompute", "CSMain", stage, 8, 8, 1, []);
                var computePipeline = lease.Device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel));
                Assert.True(computePipeline.IsValid);

                Assert.Equal(2, fakeDevice.LiveResourceCount);
            }

            Assert.Equal(0, fakeDevice.LiveResourceCount);

            var spirvBytes = new byte[] { 0x03, 0x02, (byte)'#', 0x07, 0, 0, 0, 0 };
            var spirvStage = new ShaderPreviewStage(spirvBytes, [], []);
            var spirvPass = new LegacyShaderPreviewPass(
                "SpirVShader",
                "MainPass",
                "Always",
                [],
                new ShaderPreviewState(),
                spirvStage,
                spirvStage);
            var spirvLight = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);
            var spirvScene = new ShaderPreviewScene(
                ShaderName: "SpirVShader",
                Geometry: ShaderPreviewGeometry.Sphere,
                IsAnimated: false,
                Operations: new ShaderPreviewOperation[] { new ShaderPreviewDraw(spirvPass, spirvLight) },
                AmbientLinear: NumericsVector3.Zero,
                Lights: new[] { spirvLight },
                Values: new Dictionary<string, NumericsVector4>(),
                Textures: new Dictionary<string, ShaderPreviewTexture>(),
                UnusedMaterialKeywords: Array.Empty<string>(),
                LightingPass: BuiltInLightingPass.None,
                ImageEffect: null,
                CameraTextures: new HashSet<string>());

            var d3dFactory = pool.CreateRendererFactory(new SharedPreviewDeviceKey(PreferredBackend: ShaderPreviewBackendKind.Direct3D11));
            Assert.Throws<NotSupportedException>(() => d3dFactory.Create(spirvScene));
        }

        private static PreviewAssetIdentity CreateIdentity(string uniqueId, ClassIDType classId, string name) =>
            new(
                ProjectSessionId: "proj-test",
                TabId: "tab-test",
                AssetUniqueId: uniqueId,
                PathId: 1001,
                SerializedFileName: "sharedassets0.assets",
                ClassId: classId,
                DisplayName: name);

        private static ShaderPreviewScene CreateMinimalShaderScene(string shaderName) =>
            new(
                ShaderName: shaderName,
                Geometry: ShaderPreviewGeometry.Sphere,
                IsAnimated: false,
                Operations: Array.Empty<ShaderPreviewOperation>(),
                AmbientLinear: NumericsVector3.Zero,
                Lights: new[] { new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One) },
                Values: new Dictionary<string, NumericsVector4>(),
                Textures: new Dictionary<string, ShaderPreviewTexture>(),
                UnusedMaterialKeywords: Array.Empty<string>(),
                LightingPass: BuiltInLightingPass.None,
                ImageEffect: null,
                CameraTextures: new HashSet<string>())
            {
                OutputSizeOverride = 64
            };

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

        private sealed class FakeSurfaceHost : IPreviewSurfaceHost
        {
            private readonly Action? _onPresent;
            private readonly Action<PreviewPresentationModel>? _onPresentModel;
            private readonly Action<PreviewSession>? _onPresentSession;

            public FakeSurfaceHost(
                Action? onPresent = null,
                Action<PreviewPresentationModel>? onPresentModel = null,
                Action<PreviewSession>? onPresentSession = null)
            {
                _onPresent = onPresent;
                _onPresentModel = onPresentModel;
                _onPresentSession = onPresentSession;
            }

            public bool IsClosingOrClosed { get; set; }
            public PreviewSurfaceKind ActiveSurfaceKind { get; private set; }
            public bool IsLoading { get; private set; }
            public int SuspendCount { get; private set; }
            public int ResumeCount { get; private set; }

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
                return ValueTask.FromResult(PostIfCurrent(session, action));
            }

            public ValueTask<bool> PresentAsync(PreviewSession session, PreviewPresentationModel presentation, CancellationToken cancellationToken = default)
            {
                if (IsClosingOrClosed || !session.IsCurrentAndUsable)
                {
                    return ValueTask.FromResult(false);
                }

                ActiveSurfaceKind = presentation.SurfaceKind;
                _onPresentSession?.Invoke(session);
                _onPresent?.Invoke();
                _onPresentModel?.Invoke(presentation);
                return ValueTask.FromResult(true);
            }

            public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null)
            {
                ActiveSurfaceKind = PreviewSurfaceKind.None;
                IsLoading = false;
            }

            public void SuspendActiveSurface() => SuspendCount++;
            public void ResumeActiveSurface() => ResumeCount++;

            public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null)
            {
                if (!IsClosingOrClosed && session.IsCurrentAndUsable)
                {
                    IsLoading = isLoading;
                }
            }
        }

        private sealed class StubPreviewProvider : IPreviewProvider
        {
            private readonly int _specificity;

            public StubPreviewProvider(
                string providerId,
                int priority = 100,
                int specificity = 0,
                PreviewSurfaceKind primarySurface = PreviewSurfaceKind.Texture,
                IReadOnlySet<ClassIDType>? supportedClassIds = null,
                bool fallbackAllowed = true)
            {
                _specificity = specificity;
                Descriptor = new PreviewProviderDescriptor(
                    ProviderId: providerId,
                    DisplayName: providerId,
                    Priority: priority,
                    SupportedClassIds: supportedClassIds ?? new HashSet<ClassIDType>(),
                    PrimarySurface: primarySurface,
                    FallbackAllowed: fallbackAllowed);
            }

            public PreviewProviderDescriptor Descriptor { get; }
            public Func<PreviewCapabilityContext, PreviewCapabilityVerdict>? OnEvaluateCapability { get; init; }
            public Func<PreviewPipelineContext, CancellationToken, ValueTask<PreviewDependencyBundle>>? OnLoadDependenciesAsync { get; init; }
            public Func<PreviewPipelineContext, PreviewDependencyBundle, CancellationToken, ValueTask<PreviewDecodedPayload>>? OnDecodeAsync { get; init; }
            public Func<PreviewPipelineContext, PreviewDecodedPayload, CancellationToken, ValueTask<PreviewPreparedData>>? OnPrepareDataAsync { get; init; }

            public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context) =>
                OnEvaluateCapability != null
                    ? OnEvaluateCapability(context)
                    : PreviewCapabilityVerdict.Supported(_specificity);

            public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) =>
                OnLoadDependenciesAsync != null
                    ? OnLoadDependenciesAsync(context, cancellationToken)
                    : ValueTask.FromResult(PreviewDependencyBundle.Empty);

            public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) =>
                OnDecodeAsync != null
                    ? OnDecodeAsync(context, dependencies, cancellationToken)
                    : ValueTask.FromResult(new PreviewDecodedPayload(Descriptor.ProviderId, data: context.Request.Identity.DisplayName));

            public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
                OnPrepareDataAsync != null
                    ? OnPrepareDataAsync(context, decoded, cancellationToken)
                    : ValueTask.FromResult(new PreviewPreparedData(Descriptor.ProviderId, Descriptor.PrimarySurface, data: decoded.Data, ownsData: false));

            public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) =>
                new()
                {
                    SurfaceKind = prepared.SurfaceKind,
                    ProviderId = Descriptor.ProviderId,
                    Title = context.Request.Identity.DisplayName,
                    Payload = prepared.Data
                };

            public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
                PreviewPipelineContext context,
                PreviewPresentationModel presentation,
                IPreviewSurfaceHost surfaceHost,
                CancellationToken cancellationToken)
            {
                await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
                return new DelegatePreviewActiveHandle(Descriptor.ProviderId, presentation.SurfaceKind);
            }
        }

        private sealed class RecoveringPreviewProvider : IPreviewProvider
        {
            public RecoveringPreviewProvider(string providerId, int priority)
            {
                Descriptor = new PreviewProviderDescriptor(
                    ProviderId: providerId,
                    DisplayName: providerId,
                    Priority: priority,
                    SupportedClassIds: new HashSet<ClassIDType>(),
                    PrimarySurface: PreviewSurfaceKind.Text);
            }

            public PreviewProviderDescriptor Descriptor { get; }

            public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context) =>
                PreviewCapabilityVerdict.Supported();

            public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) =>
                ValueTask.FromResult(PreviewDependencyBundle.Empty);

            public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("Simulated decode failure requiring in-provider recovery");

            public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
                ValueTask.FromResult(new PreviewPreparedData(Descriptor.ProviderId, PreviewSurfaceKind.Text));

            public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) =>
                new()
                {
                    SurfaceKind = PreviewSurfaceKind.Text,
                    ProviderId = Descriptor.ProviderId,
                    Title = context.Request.Identity.DisplayName
                };

            public ValueTask<PreviewPresentationModel?> TryRecoverAsync(
                PreviewPipelineContext context,
                string failedStage,
                Exception exception,
                CancellationToken cancellationToken) =>
                ValueTask.FromResult<PreviewPresentationModel?>(new PreviewPresentationModel
                {
                    SurfaceKind = PreviewSurfaceKind.Text,
                    ProviderId = Descriptor.ProviderId,
                    Title = context.Request.Identity.DisplayName,
                    TextContent = $"Recovered after {failedStage}: {exception.Message}"
                });

            public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
                PreviewPipelineContext context,
                PreviewPresentationModel presentation,
                IPreviewSurfaceHost surfaceHost,
                CancellationToken cancellationToken)
            {
                await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
                return new DelegatePreviewActiveHandle(Descriptor.ProviderId, presentation.SurfaceKind);
            }
        }

        private sealed class RecordingIncrementalProvider : IIncrementalPreviewProvider
        {
            private readonly List<string> _stages;

            public RecordingIncrementalProvider(string providerId, List<string> stages)
            {
                _stages = stages;
                Descriptor = new PreviewProviderDescriptor(
                    ProviderId: providerId,
                    DisplayName: providerId,
                    Priority: 100,
                    SupportedClassIds: new HashSet<ClassIDType> { ClassIDType.Mesh },
                    PrimarySurface: PreviewSurfaceKind.Mesh3D,
                    SupportsIncrementalUpdates: true,
                    SupportsSuspension: true);
            }

            public PreviewProviderDescriptor Descriptor { get; }

            public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
            {
                _stages.Add("EvaluateCapability");
                return PreviewCapabilityVerdict.Supported(specificity: 10);
            }

            public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken)
            {
                _stages.Add("LoadDependencies");
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken)
            {
                _stages.Add("Decode");
                return ValueTask.FromResult(new PreviewDecodedPayload(Descriptor.ProviderId, data: "mesh-raw"));
            }

            public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken)
            {
                _stages.Add("PrepareData");
                return ValueTask.FromResult(new PreviewPreparedData(Descriptor.ProviderId, PreviewSurfaceKind.Mesh3D, data: "mesh-gpu"));
            }

            public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared)
            {
                _stages.Add("BuildPresentationModel");
                return new PreviewPresentationModel
                {
                    SurfaceKind = PreviewSurfaceKind.Mesh3D,
                    ProviderId = Descriptor.ProviderId,
                    Title = context.Request.Identity.DisplayName,
                    EstimatedMemory = new PreviewMemorySnapshot(512, 0, 1024, 2048, 0, 0)
                };
            }

            public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
                PreviewPipelineContext context,
                PreviewPresentationModel presentation,
                IPreviewSurfaceHost surfaceHost,
                CancellationToken cancellationToken)
            {
                _stages.Add("InitResources");
                await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
                return new DelegatePreviewActiveHandle(
                    Descriptor.ProviderId,
                    PreviewSurfaceKind.Mesh3D,
                    onSuspend: () => _stages.Add("Suspend"),
                    onResume: () => _stages.Add("Resume"),
                    onDispose: () => _stages.Add("Dispose"));
            }

            public Task RunIncrementalUpdatesAsync(PreviewPipelineContext context, IPreviewActiveHandle activeHandle, CancellationToken cancellationToken)
            {
                _stages.Add("IncrementalUpdates");
                return Task.CompletedTask;
            }

            public ValueTask<bool> TryApplyInteractiveUpdateAsync(PreviewPipelineContext context, IPreviewActiveHandle activeHandle, PreviewInteractiveUpdate update, CancellationToken cancellationToken)
            {
                _stages.Add("InteractiveUpdate");
                return ValueTask.FromResult(true);
            }
        }

        private sealed class BlockingTestSynchronizationContext : SynchronizationContext
        {
            private int _postedCallbacks;
            public int PostedCallbacks => Volatile.Read(ref _postedCallbacks);

            public override void Post(SendOrPostCallback d, object? state)
            {
                Interlocked.Increment(ref _postedCallbacks);
                // Intentionally never pumps Posted callbacks to detect any UI-thread sync-over-async deadlock.
            }

            public override void Send(SendOrPostCallback d, object? state)
            {
                throw new InvalidOperationException("Unexpected synchronous Send on blocked test SynchronizationContext.");
            }
        }

        private sealed class DeferredHandlePreviewProvider : IPreviewProvider
        {
            public DeferredHandlePreviewProvider(string providerId)
            {
                Descriptor = new PreviewProviderDescriptor(
                    ProviderId: providerId,
                    DisplayName: providerId,
                    Priority: 100,
                    SupportedClassIds: new HashSet<ClassIDType>(),
                    PrimarySurface: PreviewSurfaceKind.Texture);
            }

            public PreviewProviderDescriptor Descriptor { get; }
            public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context) => PreviewCapabilityVerdict.Supported();
            public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) =>
                ValueTask.FromResult(PreviewDependencyBundle.Empty);
            public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) =>
                ValueTask.FromResult(new PreviewDecodedPayload(Descriptor.ProviderId));
            public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
                ValueTask.FromResult(new PreviewPreparedData(Descriptor.ProviderId, PreviewSurfaceKind.Texture));
            public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) =>
                new() { SurfaceKind = PreviewSurfaceKind.Texture, ProviderId = Descriptor.ProviderId, Title = context.Request.Identity.DisplayName };

            public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
                PreviewPipelineContext context,
                PreviewPresentationModel presentation,
                IPreviewSurfaceHost surfaceHost,
                CancellationToken cancellationToken)
            {
                await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
                return new DelegatePreviewActiveHandle(Descriptor.ProviderId, PreviewSurfaceKind.Texture)
                {
                    DeferCompletionToHost = true
                };
            }
        }

        private sealed class ContextCapturingIncrementalProvider : IIncrementalPreviewProvider
        {
            private readonly Action<PreviewPipelineContext> _onInteractiveUpdate;

            public ContextCapturingIncrementalProvider(string providerId, Action<PreviewPipelineContext> onInteractiveUpdate)
            {
                _onInteractiveUpdate = onInteractiveUpdate;
                Descriptor = new PreviewProviderDescriptor(
                    ProviderId: providerId,
                    DisplayName: providerId,
                    Priority: 100,
                    SupportedClassIds: new HashSet<ClassIDType> { ClassIDType.Mesh },
                    PrimarySurface: PreviewSurfaceKind.Mesh3D,
                    SupportsIncrementalUpdates: true);
            }

            public PreviewProviderDescriptor Descriptor { get; }
            public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context) => PreviewCapabilityVerdict.Supported();
            public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) =>
                ValueTask.FromResult(PreviewDependencyBundle.Empty);
            public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) =>
                ValueTask.FromResult(new PreviewDecodedPayload(Descriptor.ProviderId));
            public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
                ValueTask.FromResult(new PreviewPreparedData(Descriptor.ProviderId, PreviewSurfaceKind.Mesh3D));
            public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) =>
                new() { SurfaceKind = PreviewSurfaceKind.Mesh3D, ProviderId = Descriptor.ProviderId, Title = context.Request.Identity.DisplayName };
            public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(PreviewPipelineContext context, PreviewPresentationModel presentation, IPreviewSurfaceHost surfaceHost, CancellationToken cancellationToken)
            {
                await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
                return new DelegatePreviewActiveHandle(Descriptor.ProviderId, PreviewSurfaceKind.Mesh3D);
            }
            public Task RunIncrementalUpdatesAsync(PreviewPipelineContext context, IPreviewActiveHandle activeHandle, CancellationToken cancellationToken) =>
                Task.CompletedTask;
            public ValueTask<bool> TryApplyInteractiveUpdateAsync(PreviewPipelineContext context, IPreviewActiveHandle activeHandle, PreviewInteractiveUpdate update, CancellationToken cancellationToken)
            {
                _onInteractiveUpdate(context);
                return ValueTask.FromResult(true);
            }
        }

        private sealed class FakePooledGpuDevice : IShaderPreviewDevice
        {
            private int _nextId;
            private int _liveBuffers;
            private int _liveAppendBuffers;
            private int _liveTextures;
            private int _liveSamplers;
            private int _livePipelines;
            private int _liveComputePipelines;
            private int _disposeCount;

            public string BackendName => "FakePooledD3D11";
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

            public int DisposeCount => Volatile.Read(ref _disposeCount);
            public int LiveResourceCount =>
                Volatile.Read(ref _liveBuffers)
                + Volatile.Read(ref _liveAppendBuffers)
                + Volatile.Read(ref _liveTextures)
                + Volatile.Read(ref _liveSamplers)
                + Volatile.Read(ref _livePipelines)
                + Volatile.Read(ref _liveComputePipelines);

            public IDisposable EnterContextScope() => NoOpScope.Instance;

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
            public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
            {
                Interlocked.Increment(ref _liveAppendBuffers);
                return new GpuAppendBufferHandle(Interlocked.Increment(ref _nextId));
            }

            public void DestroyAppendBuffer(GpuAppendBufferHandle buffer)
            {
                if (buffer.IsValid) Interlocked.Decrement(ref _liveAppendBuffers);
            }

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

            public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
            {
                Interlocked.Increment(ref _liveComputePipelines);
                return new GpuComputePipelineHandle(Interlocked.Increment(ref _nextId));
            }

            public void DestroyComputePipeline(GpuComputePipelineHandle pipeline)
            {
                if (pipeline.IsValid) Interlocked.Decrement(ref _liveComputePipelines);
            }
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

            public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
            {
                return new byte[width * height * 4];
            }

            public void Dispose()
            {
                Interlocked.Increment(ref _disposeCount);
            }

            private sealed class NoOpScope : IDisposable
            {
                public static readonly NoOpScope Instance = new();
                public void Dispose() { }
            }
        }
    }
}
