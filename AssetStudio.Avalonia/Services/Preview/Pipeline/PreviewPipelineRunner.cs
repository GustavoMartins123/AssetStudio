#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Preview.Pipeline
{
    public sealed class PreviewPipelineRunner
    {
        private const int TotalPipelineSteps = 9;

        private readonly IPreviewProviderRegistry _registry;
        private readonly PreviewLifecycleCoordinator _lifecycle;
        private readonly IPreviewScopeContextProvider? _scopeContextProvider;
        private readonly SharedPreviewDevicePool? _sharedDevicePool;

        public PreviewPipelineRunner(
            IPreviewProviderRegistry registry,
            PreviewLifecycleCoordinator lifecycle,
            IPreviewScopeContextProvider? scopeContextProvider = null,
            SharedPreviewDevicePool? sharedDevicePool = null)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
            _scopeContextProvider = scopeContextProvider;
            _sharedDevicePool = sharedDevicePool;
        }

        public IPreviewProviderRegistry Registry => _registry;
        public PreviewLifecycleCoordinator Lifecycle => _lifecycle;
        public SharedPreviewDevicePool? SharedDevicePool => _sharedDevicePool;

        public async Task<PreviewExecutionResult> ExecuteAsync(
            PreviewResolutionRequest request,
            PreviewCapabilityContext capabilityContext,
            IPreviewSurfaceHost surfaceHost,
            IReadOnlyDictionary<string, object?>? services = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(capabilityContext);
            ArgumentNullException.ThrowIfNull(surfaceHost);

            var sw = Stopwatch.StartNew();

            if (surfaceHost.IsClosingOrClosed || _lifecycle.IsDisposed || cancellationToken.IsCancellationRequested)
            {
                return new PreviewExecutionResult(
                    PreviewExecutionStatus.Cancelled,
                    string.Empty,
                    PreviewSurfaceKind.None,
                    sw.Elapsed,
                    FromCache: false,
                    SourceKind: null,
                    Diagnostics: Array.Empty<PreviewDiagnostic>());
            }

            CancellationTokenSource? combinedExternalCts = null;
            CancellationToken effectiveExternalToken;
            if (request.ExternalCancellationToken.CanBeCanceled && cancellationToken.CanBeCanceled)
            {
                combinedExternalCts = CancellationTokenSource.CreateLinkedTokenSource(
                    request.ExternalCancellationToken,
                    cancellationToken);
                effectiveExternalToken = combinedExternalCts.Token;
            }
            else if (request.ExternalCancellationToken.CanBeCanceled)
            {
                effectiveExternalToken = request.ExternalCancellationToken;
            }
            else
            {
                effectiveExternalToken = cancellationToken;
            }

            PreviewSession? session = null;
            bool ownsExecution = false;
            try
            {
                var parentToken = _scopeContextProvider?.ParentCancellationToken ?? CancellationToken.None;
                var coalesce = _lifecycle.TryCoalesceOrBeginSession(
                    request.Identity,
                    forceReload: request.ForceReload,
                    parentCancellationToken: parentToken,
                    externalCancellationToken: effectiveExternalToken,
                    scopeContextProvider: _scopeContextProvider);

                session = coalesce.Session;
                if (coalesce.WasCoalesced)
                {
                    if (coalesce.WasResumedFromSuspension)
                    {
                        surfaceHost.ResumeActiveSurface();
                    }

                    var existingResult = session.Result;
                    if (existingResult != null)
                    {
                        return existingResult with { FromCache = true };
                    }

                    if (effectiveExternalToken.CanBeCanceled)
                    {
                        return await session.CompletionTask.WaitAsync(effectiveExternalToken).ConfigureAwait(false);
                    }

                    return await session.CompletionTask.ConfigureAwait(false);
                }

                ownsExecution = true;
                var result = await RunSessionPipelineAsync(
                    session,
                    request,
                    capabilityContext,
                    surfaceHost,
                    services,
                    sw).ConfigureAwait(false);

                session.SetResult(result);
                return result;
            }
            catch (OperationCanceledException)
            {
                var cancelledResult = new PreviewExecutionResult(
                    PreviewExecutionStatus.Cancelled,
                    session?.ActiveProviderId ?? string.Empty,
                    PreviewSurfaceKind.None,
                    sw.Elapsed,
                    FromCache: false,
                    SourceKind: null,
                    Diagnostics: session?.Diagnostics ?? Array.Empty<PreviewDiagnostic>());

                if (ownsExecution && session != null)
                {
                    ClearLoadingIfUsable(surfaceHost, session);
                    session.TryCompleteExecution(cancelledResult);
                }

                return cancelledResult;
            }
            catch (Exception ex)
            {
                var failedResult = new PreviewExecutionResult(
                    PreviewExecutionStatus.Failed,
                    session?.ActiveProviderId ?? string.Empty,
                    PreviewSurfaceKind.None,
                    sw.Elapsed,
                    FromCache: false,
                    SourceKind: null,
                    Diagnostics: session?.Diagnostics ?? Array.Empty<PreviewDiagnostic>(),
                    FailureMessage: ex.Message);

                if (ownsExecution && session != null)
                {
                    session.RecordClassifiedFailureDiagnostics(
                        ex,
                        fallbackCode: "PREVIEW_PIPELINE_UNHANDLED",
                        stage: "Pipeline",
                        providerId: session.ActiveProviderId ?? string.Empty);
                    session.TransitionStateSafe(PreviewSessionState.Failed);
                    ClearLoadingIfUsable(surfaceHost, session);
                    failedResult = failedResult with { Diagnostics = session.Diagnostics };
                    session.TryCompleteExecution(failedResult);
                }

                return failedResult;
            }
            finally
            {
                if (ownsExecution && session != null)
                {
                    var fallback = new PreviewExecutionResult(
                        PreviewExecutionStatus.Cancelled,
                        session.ActiveProviderId ?? string.Empty,
                        PreviewSurfaceKind.None,
                        sw.Elapsed,
                        FromCache: false,
                        SourceKind: null,
                        Diagnostics: session.Diagnostics);
                    session.TryCompleteExecution(fallback);
                }

                combinedExternalCts?.Dispose();
            }
        }

        public async ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(update);

            var session = _lifecycle.ActiveSession;
            if (session == null || !session.IsCurrentAndUsable)
            {
                return false;
            }

            var provider = session.ActiveProvider as IIncrementalPreviewProvider;
            var handle = session.ActiveHandle;
            if (provider == null || handle == null)
            {
                return false;
            }

            using var linkedCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(session.CancellationToken, cancellationToken)
                : null;
            var token = linkedCts?.Token ?? session.CancellationToken;

            var context = session.ActivePipelineContext ?? new PreviewPipelineContext(
                session,
                new PreviewResolutionRequest(session.Identity),
                new PreviewCapabilityContext { Identity = session.Identity, ClassId = session.Identity.ClassId },
                _scopeContextProvider,
                _sharedDevicePool);

            try
            {
                return await provider.TryApplyInteractiveUpdateAsync(context, handle, update, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                session.AddDiagnostic(new PreviewDiagnostic(
                    Code: "PREVIEW_INTERACTIVE_UPDATE_FAILED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "InteractiveUpdate",
                    ProviderId: provider.Descriptor.ProviderId,
                    Message: ex.Message,
                    Detail: update.Kind));
                return false;
            }
        }

        private async Task<PreviewExecutionResult> RunSessionPipelineAsync(
            PreviewSession session,
            PreviewResolutionRequest request,
            PreviewCapabilityContext capabilityContext,
            IPreviewSurfaceHost surfaceHost,
            IReadOnlyDictionary<string, object?>? services,
            Stopwatch sw)
        {
            if (!IsUsable(session, surfaceHost))
            {
                return BuildCancelledResult(session, sw.Elapsed);
            }

            session.TryTransitionState(PreviewSessionState.Resolving);
            session.ReportProgress(1, TotalPipelineSteps, "Resolving", request.Identity.DisplayName);
            surfaceHost.UpdateLoadingState(session, isLoading: true, $"Loading {request.Identity.DisplayName}...");

            if (!IsUsable(session, surfaceHost))
            {
                return BuildCancelledResult(session, sw.Elapsed);
            }

            return await Task.Run(
                () => RunSessionPipelineCoreAsync(
                    session,
                    request,
                    capabilityContext,
                    surfaceHost,
                    services,
                    sw),
                session.CancellationToken).ConfigureAwait(false);
        }

        private async Task<PreviewExecutionResult> RunSessionPipelineCoreAsync(
            PreviewSession session,
            PreviewResolutionRequest request,
            PreviewCapabilityContext capabilityContext,
            IPreviewSurfaceHost surfaceHost,
            IReadOnlyDictionary<string, object?>? services,
            Stopwatch sw)
        {
            if (!IsUsable(session, surfaceHost))
            {
                return BuildCancelledResult(session, sw.Elapsed);
            }

            // Normal capability resolution (providers returning CanHandle == false are skipped naturally; this is not failure fallback).
            session.TryTransitionState(PreviewSessionState.VerifyingCapabilities);
            session.ReportProgress(2, TotalPipelineSteps, "VerifyingCapabilities", request.Identity.DisplayName);

            var candidates = _registry.ResolveCandidates(request, capabilityContext);

            if (!IsUsable(session, surfaceHost))
            {
                return BuildCancelledResult(session, sw.Elapsed);
            }

            if (candidates.Count == 0)
            {
                const string reason = "No preview provider matched this asset.";
                session.AddDiagnostic(new PreviewDiagnostic(
                    Code: "PREVIEW_NO_PROVIDER",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "Resolving",
                    ProviderId: string.Empty,
                    Message: reason,
                    Detail: request.Identity.ClassId.ToString()));
                session.TryTransitionState(PreviewSessionState.Failed);
                ClearLoadingIfUsable(surfaceHost, session);
                return new PreviewExecutionResult(
                    PreviewExecutionStatus.Unsupported,
                    string.Empty,
                    PreviewSurfaceKind.None,
                    sw.Elapsed,
                    FromCache: false,
                    SourceKind: null,
                    Diagnostics: session.Diagnostics,
                    FailureMessage: reason);
            }

            var pipelineContext = new PreviewPipelineContext(
                session,
                request,
                capabilityContext,
                _scopeContextProvider,
                _sharedDevicePool,
                services);
            session.SetActivePipelineContext(pipelineContext);

            bool usedFallback = false;
            string lastProviderId = string.Empty;
            string? lastFailureMessage = null;

            for (int i = 0; i < candidates.Count; i++)
            {
                if (!IsUsable(session, surfaceHost))
                {
                    return BuildCancelledResult(session, sw.Elapsed);
                }

                var candidate = candidates[i];
                var provider = candidate.Provider;
                var providerId = provider.Descriptor.ProviderId;
                lastProviderId = providerId;
                session.SetActiveProvider(provider);
                session.SetCompletionDeferredToHost(false);

                if (candidate.Verdict.Diagnostics != null)
                {
                    session.AddDiagnostics(candidate.Verdict.Diagnostics);
                }

                PreviewDependencyBundle? dependencies = null;
                PreviewDecodedPayload? decoded = null;
                PreviewPreparedData? prepared = null;
                PreviewPresentationModel? presentation = null;
                IPreviewActiveHandle? activeHandle = null;

                bool dependenciesOwnedBySession = false;
                bool decodedOwnedBySession = false;
                bool preparedOwnedBySession = false;
                bool presentationOwnedBySession = false;
                string currentStage = "LoadingDependencies";

                try
                {
                    // Dependency Loading (shared read leases keep concurrent tabs/projects parallel while blocking writers).
                    using var dependencyReadLease = await AcquireDependencyReadLeaseAsync(
                        request,
                        capabilityContext,
                        session.CancellationToken).ConfigureAwait(false);

                    session.TryTransitionState(PreviewSessionState.LoadingDependencies);
                    session.ReportProgress(3, TotalPipelineSteps, "LoadingDependencies", provider.Descriptor.DisplayName);
                    dependencies = await provider.LoadDependenciesAsync(pipelineContext, session.CancellationToken).ConfigureAwait(false)
                        ?? PreviewDependencyBundle.Empty;

                    if (!IsUsable(session, surfaceHost))
                    {
                        DisposeUnowned(activeHandle, presentation, prepared, decoded, dependencies,
                            presentationOwnedBySession, preparedOwnedBySession, decodedOwnedBySession, dependenciesOwnedBySession);
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    // Decoding
                    currentStage = "Decoding";
                    session.TryTransitionState(PreviewSessionState.Decoding);
                    session.ReportProgress(4, TotalPipelineSteps, "Decoding", provider.Descriptor.DisplayName);
                    decoded = await provider.DecodeAsync(pipelineContext, dependencies, session.CancellationToken).ConfigureAwait(false);
                    if (decoded == null)
                    {
                        throw new InvalidOperationException($"Provider '{providerId}' returned a null decoded payload.");
                    }

                    if (!IsUsable(session, surfaceHost))
                    {
                        DisposeUnowned(activeHandle, presentation, prepared, decoded, dependencies,
                            presentationOwnedBySession, preparedOwnedBySession, decodedOwnedBySession, dependenciesOwnedBySession);
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    if (decoded.EstimatedMemory.TotalEstimatedBytes > 0)
                    {
                        session.RecordMemoryMetrics(decoded.EstimatedMemory);
                    }

                    // Data Preparation
                    currentStage = "PreparingData";
                    session.TryTransitionState(PreviewSessionState.PreparingData);
                    session.ReportProgress(5, TotalPipelineSteps, "PreparingData", provider.Descriptor.DisplayName);
                    prepared = await provider.PrepareDataAsync(pipelineContext, decoded, session.CancellationToken).ConfigureAwait(false);
                    if (prepared == null)
                    {
                        throw new InvalidOperationException($"Provider '{providerId}' returned null prepared data.");
                    }

                    if (!IsUsable(session, surfaceHost))
                    {
                        DisposeUnowned(activeHandle, presentation, prepared, decoded, dependencies,
                            presentationOwnedBySession, preparedOwnedBySession, decodedOwnedBySession, dependenciesOwnedBySession);
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    if (prepared.Diagnostics.Count > 0)
                    {
                        session.AddDiagnostics(prepared.Diagnostics);
                    }

                    if (prepared.EstimatedMemory.TotalEstimatedBytes > 0)
                    {
                        session.RecordMemoryMetrics(prepared.EstimatedMemory);
                    }

                    // Presentation Model Construction
                    currentStage = "BuildingPresentation";
                    session.TryTransitionState(PreviewSessionState.BuildingPresentation);
                    session.ReportProgress(6, TotalPipelineSteps, "BuildingPresentation", provider.Descriptor.DisplayName);
                    presentation = provider.BuildPresentationModel(pipelineContext, prepared);
                    if (presentation == null)
                    {
                        throw new InvalidOperationException($"Provider '{providerId}' returned a null presentation model.");
                    }

                    if (!IsUsable(session, surfaceHost))
                    {
                        DisposeUnowned(activeHandle, presentation, prepared, decoded, dependencies,
                            presentationOwnedBySession, preparedOwnedBySession, decodedOwnedBySession, dependenciesOwnedBySession);
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    if (presentation.Diagnostics.Count > 0)
                    {
                        session.AddDiagnostics(presentation.Diagnostics);
                    }

                    // Resource Initialization & Rendering
                    currentStage = "InitializingResources";
                    session.TryTransitionState(PreviewSessionState.InitializingResources);
                    session.ReportProgress(7, TotalPipelineSteps, "InitializingResources", provider.Descriptor.DisplayName);

                    if (!session.TryAcquireResource(decoded))
                    {
                        DisposeUnowned(activeHandle, presentation, prepared, null, dependencies,
                            presentationOwnedBySession, preparedOwnedBySession, true, dependenciesOwnedBySession);
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    decodedOwnedBySession = true;

                    if (!session.TryAcquireResource(prepared))
                    {
                        DisposeUnowned(activeHandle, presentation, null, null, dependencies,
                            presentationOwnedBySession, true, true, dependenciesOwnedBySession);
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    preparedOwnedBySession = true;

                    if (!session.TryAcquireResource(presentation))
                    {
                        DisposeUnowned(activeHandle, null, null, null, dependencies,
                            true, true, true, dependenciesOwnedBySession);
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    presentationOwnedBySession = true;

                    activeHandle = await provider.InitializeAndRenderAsync(
                        pipelineContext,
                        presentation,
                        surfaceHost,
                        session.CancellationToken).ConfigureAwait(false);

                    if (activeHandle == null)
                    {
                        throw new InvalidOperationException($"Provider '{providerId}' returned a null active handle.");
                    }

                    if (!IsUsable(session, surfaceHost) || !session.AttachActiveHandle(activeHandle))
                    {
                        DisposeSafely(activeHandle);
                        DisposeUnowned(null, null, null, null, dependencies,
                            true, true, true, dependenciesOwnedBySession);
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    // Release the transient dependency bundle once the active preview handle is committed so
                    // evicted Unity Objects and discovery metadata are not strong-rooted for the session lifetime.
                    if (!ReferenceEquals(dependencies, PreviewDependencyBundle.Empty))
                    {
                        DisposeSafely(dependencies);
                        dependencies = null;
                    }

                    activeHandle = null;
                    var committedHandle = session.ActiveHandle;
                    UpdateSessionMemoryMetrics(session, presentation, committedHandle);

                    var settledState = usedFallback ? PreviewSessionState.DegradedFallback : PreviewSessionState.Active;
                    session.TryTransitionState(settledState);
                    session.ReportProgress(8, TotalPipelineSteps, "Active", provider.Descriptor.DisplayName);
                    AvaloniaAdaptiveMemoryBridge.TryEvaluateActivePressure(session.CancellationToken);
                    bool deferCompletionToHost = (committedHandle?.DeferCompletionToHost ?? false)
                        || session.IsCompletionDeferredToHost;
                    if (!deferCompletionToHost)
                    {
                        ClearLoadingIfUsable(surfaceHost, session);
                    }

                    // Optional Incremental Updates
                    if (provider is IIncrementalPreviewProvider incremental
                        && provider.Descriptor.SupportsIncrementalUpdates
                        && committedHandle != null
                        && IsUsable(session, surfaceHost))
                    {
                        await RunIncrementalUpdatesStageAsync(
                            session,
                            pipelineContext,
                            incremental,
                            committedHandle,
                            settledState,
                            surfaceHost).ConfigureAwait(false);

                        if (!IsUsable(session, surfaceHost))
                        {
                            return BuildCancelledResult(session, sw.Elapsed);
                        }
                    }

                    session.ReportProgress(TotalPipelineSteps, TotalPipelineSteps, "Completed", provider.Descriptor.DisplayName);
                    var status = usedFallback
                        ? PreviewExecutionStatus.SucceededWithFallback
                        : PreviewExecutionStatus.Succeeded;

                    return new PreviewExecutionResult(
                        status,
                        providerId,
                        presentation.SurfaceKind,
                        sw.Elapsed,
                        presentation.FromCache || prepared.FromCache || decoded.FromCache,
                        presentation.SourceKind ?? prepared.SourceKind ?? decoded.SourceKind,
                        session.Diagnostics);
                }
                catch (OperationCanceledException) when (!IsUsable(session, surfaceHost))
                {
                    DisposeUnowned(activeHandle, presentation, prepared, decoded, dependencies,
                        presentationOwnedBySession, preparedOwnedBySession, decodedOwnedBySession, dependenciesOwnedBySession);
                    return BuildCancelledResult(session, sw.Elapsed);
                }
                catch (Exception ex)
                {
                    DisposeUnowned(activeHandle, presentation, prepared, decoded, dependencies,
                        presentationOwnedBySession, preparedOwnedBySession, decodedOwnedBySession, dependenciesOwnedBySession);

                    lastFailureMessage = ex.Message;
                    session.RecordClassifiedFailureDiagnostics(
                        ex,
                        fallbackCode: "PREVIEW_STAGE_FAILED",
                        stage: currentStage,
                        providerId: providerId);

                    if (!IsUsable(session, surfaceHost))
                    {
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    // Failure fallback policy: fail explicitly unless the caller authorized AllowFallback == true.
                    if (!request.AllowFallback)
                    {
                        break;
                    }

                    // Try in-provider recovery before falling back to next provider
                    var recovered = await TryInProviderRecoveryAsync(
                        session,
                        pipelineContext,
                        provider,
                        currentStage,
                        ex,
                        surfaceHost,
                        sw).ConfigureAwait(false);
                    if (recovered != null)
                    {
                        return recovered;
                    }

                    if (!IsUsable(session, surfaceHost))
                    {
                        return BuildCancelledResult(session, sw.Elapsed);
                    }

                    // Explicit fallback chain to next eligible provider
                    bool canFallback = provider.Descriptor.FallbackAllowed
                        && candidate.Verdict.FallbackAllowed
                        && (i + 1 < candidates.Count);

                    if (canFallback)
                    {
                        usedFallback = true;
                        var nextProviderId = candidates[i + 1].Provider.Descriptor.ProviderId;
                        session.AddDiagnostic(new PreviewDiagnostic(
                            Code: "PREVIEW_FALLBACK",
                            Severity: PreviewDiagnosticSeverity.Warning,
                            Stage: currentStage,
                            ProviderId: providerId,
                            Message: $"Falling back from '{providerId}' to '{nextProviderId}' after failure in {currentStage}: {ex.Message}",
                            Detail: nextProviderId));
                        continue;
                    }

                    break;
                }
            }

            session.TryTransitionState(PreviewSessionState.Failed);
            ClearLoadingIfUsable(surfaceHost, session);
            return new PreviewExecutionResult(
                PreviewExecutionStatus.Failed,
                lastProviderId,
                PreviewSurfaceKind.None,
                sw.Elapsed,
                FromCache: false,
                SourceKind: null,
                Diagnostics: session.Diagnostics,
                FailureMessage: lastFailureMessage ?? "Preview execution failed.");
        }

        private async Task<PreviewExecutionResult?> TryInProviderRecoveryAsync(
            PreviewSession session,
            PreviewPipelineContext pipelineContext,
            IPreviewProvider provider,
            string failedStage,
            Exception exception,
            IPreviewSurfaceHost surfaceHost,
            Stopwatch sw)
        {
            PreviewPresentationModel? recoveryPresentation = null;
            IPreviewActiveHandle? recoveryHandle = null;
            bool presentationOwned = false;
            try
            {
                recoveryPresentation = await provider.TryRecoverAsync(
                    pipelineContext,
                    failedStage,
                    exception,
                    session.CancellationToken).ConfigureAwait(false);

                if (recoveryPresentation == null)
                {
                    return null;
                }

                if (!IsUsable(session, surfaceHost))
                {
                    DisposeSafely(recoveryPresentation);
                    return BuildCancelledResult(session, sw.Elapsed);
                }

                if (recoveryPresentation.Diagnostics.Count > 0)
                {
                    session.AddDiagnostics(recoveryPresentation.Diagnostics);
                }

                if (!session.TryAcquireResource(recoveryPresentation))
                {
                    return BuildCancelledResult(session, sw.Elapsed);
                }

                presentationOwned = true;
                session.SetCompletionDeferredToHost(false);
                session.TryTransitionState(PreviewSessionState.InitializingResources);

                recoveryHandle = await provider.InitializeAndRenderAsync(
                    pipelineContext,
                    recoveryPresentation,
                    surfaceHost,
                    session.CancellationToken).ConfigureAwait(false);

                if (recoveryHandle == null)
                {
                    return null;
                }

                if (!IsUsable(session, surfaceHost) || !session.AttachActiveHandle(recoveryHandle))
                {
                    DisposeSafely(recoveryHandle);
                    return BuildCancelledResult(session, sw.Elapsed);
                }

                recoveryHandle = null;
                var committedRecoveryHandle = session.ActiveHandle;
                UpdateSessionMemoryMetrics(session, recoveryPresentation, committedRecoveryHandle);
                session.TryTransitionState(PreviewSessionState.DegradedFallback);
                session.ReportProgress(TotalPipelineSteps, TotalPipelineSteps, "DegradedFallback", provider.Descriptor.DisplayName);
                bool deferCompletionToHost = (committedRecoveryHandle?.DeferCompletionToHost ?? false)
                    || session.IsCompletionDeferredToHost;
                if (!deferCompletionToHost)
                {
                    ClearLoadingIfUsable(surfaceHost, session);
                }

                return new PreviewExecutionResult(
                    PreviewExecutionStatus.SucceededWithFallback,
                    provider.Descriptor.ProviderId,
                    recoveryPresentation.SurfaceKind,
                    sw.Elapsed,
                    recoveryPresentation.FromCache,
                    recoveryPresentation.SourceKind,
                    session.Diagnostics);
            }
            catch (OperationCanceledException) when (!IsUsable(session, surfaceHost))
            {
                DisposeSafely(recoveryHandle);
                if (!presentationOwned)
                {
                    DisposeSafely(recoveryPresentation);
                }

                return BuildCancelledResult(session, sw.Elapsed);
            }
            catch (Exception recoveryEx)
            {
                DisposeSafely(recoveryHandle);
                if (!presentationOwned)
                {
                    DisposeSafely(recoveryPresentation);
                }

                session.AddDiagnostic(new PreviewDiagnostic(
                    Code: "PREVIEW_RECOVERY_FAILED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "FailureRecovery",
                    ProviderId: provider.Descriptor.ProviderId,
                    Message: recoveryEx.Message,
                    Detail: recoveryEx.GetType().Name));
                return null;
            }
        }

        private async Task RunIncrementalUpdatesStageAsync(
            PreviewSession session,
            PreviewPipelineContext pipelineContext,
            IIncrementalPreviewProvider provider,
            IPreviewActiveHandle activeHandle,
            PreviewSessionState settledState,
            IPreviewSurfaceHost surfaceHost)
        {
            if (session.State == PreviewSessionState.Suspended)
            {
                return;
            }

            session.TryTransitionState(PreviewSessionState.Updating);
            session.ReportProgress(8, TotalPipelineSteps, "Updating", provider.Descriptor.DisplayName);

            try
            {
                await provider.RunIncrementalUpdatesAsync(
                    pipelineContext,
                    activeHandle,
                    session.CancellationToken).ConfigureAwait(false);

                if (IsUsable(session, surfaceHost))
                {
                    var refreshedMemory = activeHandle.CaptureMemorySnapshot();
                    if (refreshedMemory.TotalEstimatedBytes > 0)
                    {
                        session.RecordMemoryMetrics(refreshedMemory);
                    }

                    if (session.State == PreviewSessionState.Updating)
                    {
                        session.TryTransitionState(settledState);
                    }
                }
            }
            catch (OperationCanceledException) when (!IsUsable(session, surfaceHost))
            {
            }
            catch (Exception ex)
            {
                session.AddDiagnostic(new PreviewDiagnostic(
                    Code: "PREVIEW_INCREMENTAL_UPDATE_FAILED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "IncrementalUpdates",
                    ProviderId: provider.Descriptor.ProviderId,
                    Message: ex.Message,
                    Detail: ex.GetType().Name));

                if (IsUsable(session, surfaceHost) && session.State == PreviewSessionState.Updating)
                {
                    session.TryTransitionState(settledState);
                }
            }
        }

        private static void UpdateSessionMemoryMetrics(
            PreviewSession session,
            PreviewPresentationModel presentation,
            IPreviewActiveHandle? activeHandle)
        {
            var handleMetrics = activeHandle?.CaptureMemorySnapshot() ?? PreviewMemorySnapshot.Zero;
            var presentationMetrics = presentation.EstimatedMemory;

            var merged = new PreviewMemorySnapshot(
                Math.Max(presentationMetrics.ManagedBytes, handleMetrics.ManagedBytes),
                Math.Max(presentationMetrics.UnmanagedBitmapBytes, handleMetrics.UnmanagedBitmapBytes),
                Math.Max(presentationMetrics.GpuBufferBytes, handleMetrics.GpuBufferBytes),
                Math.Max(presentationMetrics.GpuTextureBytes, handleMetrics.GpuTextureBytes),
                Math.Max(presentationMetrics.StagingBytes, handleMetrics.StagingBytes),
                Math.Max(presentationMetrics.TempFileBytes, handleMetrics.TempFileBytes));

            if (merged.TotalEstimatedBytes > 0)
            {
                session.RecordMemoryMetrics(merged);
            }
        }

        private bool IsUsable(PreviewSession session, IPreviewSurfaceHost surfaceHost)
        {
            if (surfaceHost.IsClosingOrClosed || !session.IsCurrentAndUsable)
            {
                return false;
            }

            var reader = _lifecycle.ExecutionContextReader;
            var scopeToken = session.AttachedPreviewScope?.ExecutionContext;
            if (reader != null && scopeToken is { IsEmpty: false } execToken)
            {
                return execToken.HasTab
                    ? ExecutionContextValidator.IsTabCurrent(execToken, reader, session.CancellationToken)
                    : ExecutionContextValidator.IsSessionCurrent(execToken, reader, session.CancellationToken);
            }

            return true;
        }

        private void ClearLoadingIfUsable(IPreviewSurfaceHost surfaceHost, PreviewSession session)
        {
            if (IsUsable(session, surfaceHost))
            {
                surfaceHost.UpdateLoadingState(session, isLoading: false);
            }
        }

        private static async ValueTask<IDisposable?> AcquireDependencyReadLeaseAsync(
            PreviewResolutionRequest request,
            PreviewCapabilityContext capabilityContext,
            CancellationToken cancellationToken)
        {
            List<(string Key, bool Exclusive)>? keys = null;

            void TryAddSourcePath(string? candidatePath)
            {
                if (string.IsNullOrWhiteSpace(candidatePath) || !File.Exists(candidatePath))
                {
                    return;
                }

                var fileKey = ResourceAccessCoordinator.FileKey(candidatePath);
                keys ??= new List<(string Key, bool Exclusive)>(2);
                for (var i = 0; i < keys.Count; i++)
                {
                    if (ResourceAccessCoordinator.KeyComparer.Equals(keys[i].Key, fileKey))
                    {
                        return;
                    }
                }

                keys.Add((fileKey, false));
            }

            TryAddSourcePath(capabilityContext.ExternalSourcePath);
            TryAddSourcePath(request.AssetItem?.SourceFile?.originalPath);
            TryAddSourcePath(request.AssetItem?.SourceFile?.fullName);

            if (keys == null || keys.Count == 0)
            {
                return null;
            }

            return await ResourceAccessCoordinator.Shared.AcquireManyAsync(keys, cancellationToken).ConfigureAwait(false);
        }

        private static PreviewExecutionResult BuildCancelledResult(PreviewSession session, TimeSpan elapsed) =>
            new(
                PreviewExecutionStatus.Cancelled,
                session.ActiveProviderId ?? string.Empty,
                PreviewSurfaceKind.None,
                elapsed,
                FromCache: false,
                SourceKind: null,
                Diagnostics: session.Diagnostics);

        private static void DisposeUnowned(
            IPreviewActiveHandle? handle,
            PreviewPresentationModel? presentation,
            PreviewPreparedData? prepared,
            PreviewDecodedPayload? decoded,
            PreviewDependencyBundle? dependencies,
            bool presentationOwned,
            bool preparedOwned,
            bool decodedOwned,
            bool dependenciesOwned)
        {
            DisposeSafely(handle);
            if (!presentationOwned)
            {
                DisposeSafely(presentation);
            }

            if (!preparedOwned)
            {
                DisposeSafely(prepared);
            }

            if (!decodedOwned)
            {
                DisposeSafely(decoded);
            }

            if (!dependenciesOwned && !ReferenceEquals(dependencies, PreviewDependencyBundle.Empty))
            {
                DisposeSafely(dependencies);
            }
        }

        private static void DisposeSafely(IDisposable? disposable)
        {
            if (disposable == null)
            {
                return;
            }

            try
            {
                disposable.Dispose();
            }
            catch (Exception ex) when (ex is not ObjectDisposedException and not OperationCanceledException)
            {
                Logger.Warning($"Failed to dispose preview pipeline resource '{disposable.GetType().Name}': {ex.Message}");
            }
        }
    }

    internal static class PreviewSessionPipelineExtensions
    {
        internal static void RecordClassifiedFailureDiagnostics(
            this PreviewSession session,
            Exception ex,
            string fallbackCode,
            string stage,
            string providerId)
        {
            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Rendering);
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var detail = DiagnosticExceptionClassifier.FormatExceptionDetails(ex);

            if (classified.OutcomeKind != AssetOutcomeKind.ProcessingFailed
                && !string.Equals(classified.Code, fallbackCode, StringComparison.OrdinalIgnoreCase)
                && !HasErrorDiagnostic(session.Diagnostics, classified.Code, stage, providerId))
            {
                session.AddDiagnostic(new PreviewDiagnostic(
                    Code: classified.Code,
                    Severity: PreviewDiagnosticSeverity.Error,
                    Stage: stage,
                    ProviderId: providerId,
                    Message: classified.Message,
                    Detail: detail));
            }

            session.AddDiagnostic(new PreviewDiagnostic(
                Code: fallbackCode,
                Severity: PreviewDiagnosticSeverity.Error,
                Stage: stage,
                ProviderId: providerId,
                Message: classified.Message,
                Detail: $"[{classified.Code}] {detail}"));
        }

        private static bool HasErrorDiagnostic(
            IReadOnlyList<PreviewDiagnostic> diagnostics,
            string code,
            string stage,
            string providerId)
        {
            for (int i = 0; i < diagnostics.Count; i++)
            {
                var diag = diagnostics[i];
                if (diag.Severity == PreviewDiagnosticSeverity.Error
                    && string.Equals(diag.Code, code, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(diag.Stage, stage, StringComparison.Ordinal)
                    && string.Equals(diag.ProviderId, providerId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        internal static void TransitionStateSafe(this PreviewSession session, PreviewSessionState state)
        {
            try
            {
                session.TryTransitionState(state);
            }
            catch (Exception ex)
            {
                Logger.Warning(
                    $"Invalid preview session state transition to '{state}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }
}
