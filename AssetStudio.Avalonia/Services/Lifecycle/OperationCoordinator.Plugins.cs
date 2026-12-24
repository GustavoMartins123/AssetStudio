#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed record PluginManagerSession(
    PluginRuntimeManager Manager,
    PluginManagerViewModel ViewModel,
    HashSet<string> DecryptionSnapshotBefore) : IDisposable
{
    public void Dispose() => ViewModel.Dispose();
}

public sealed record PluginAnalyzerWorkflowResult(
    bool HasDialog,
    string DialogTitle,
    string DialogMessage,
    bool UseMonospaceCopyDialog,
    string? StatusSummary,
    int TotalFindings,
    int MatchedAnalyzerCount,
    int FaultCount)
{
    public static PluginAnalyzerWorkflowResult None { get; } = new(
        HasDialog: false,
        DialogTitle: string.Empty,
        DialogMessage: string.Empty,
        UseMonospaceCopyDialog: false,
        StatusSummary: null,
        TotalFindings: 0,
        MatchedAnalyzerCount: 0,
        FaultCount: 0);
}

public sealed partial class OperationCoordinator
{
    private readonly object _pluginRuntimeLock = new();
    private PluginRuntimeManager? _pluginRuntimeManager;
    private ExternalMiddlewareRegistry? _pluginMiddlewareRegistry;
    private IPreviewProviderRegistry? _previewProviderRegistry;
    private ExtensionResourceBudget? _previewerResourceBudget;
    private SdkExtensionPreviewRegistrySynchronizer? _previewRegistrySynchronizer;
    private PluginRuntimeManager? _previewRegistrySynchronizerManager;
    private IPreviewProviderRegistry? _previewRegistrySynchronizerRegistry;
    private ExtensionResourceBudget? _previewRegistrySynchronizerBudget;
    private Task<PluginRuntimeManager>? _pluginInitTask;
    private int _pluginRuntimeGeneration;
    private bool _pluginRuntimeDisposed;

    public ProjectSessionScope? ProjectSessionScope { get; set; }

    public ExternalMiddlewareRegistry PluginMiddlewareRegistry
        => EnsurePluginRuntimeInitialized().MiddlewareRegistry;

    public void SchedulePluginRuntimeInitialization(
        ExternalMiddlewareRegistry? sharedMiddlewareRegistry = null,
        IPreviewProviderRegistry? previewRegistry = null,
        ExtensionResourceBudget? resourceBudget = null)
    {
        Task<PluginRuntimeManager>? taskToObserve;
        lock (_pluginRuntimeLock)
        {
            if (IsDisposed || _pluginRuntimeDisposed)
            {
                return;
            }

            if (sharedMiddlewareRegistry != null)
            {
                _pluginMiddlewareRegistry = sharedMiddlewareRegistry;
            }

            if (previewRegistry != null)
            {
                _previewProviderRegistry = previewRegistry;
            }

            if (resourceBudget != null)
            {
                _previewerResourceBudget = resourceBudget;
            }

            if (_pluginRuntimeManager is not null || _pluginInitTask is { IsCompleted: false })
            {
                return;
            }

            var capturedRegistry = _pluginMiddlewareRegistry;
            var expectedGeneration = _pluginRuntimeGeneration;
            taskToObserve = Task.Run(
                () => InitializePluginRuntimeCore(capturedRegistry, expectedGeneration),
                CancellationToken.None);
            _pluginInitTask = taskToObserve;
        }

        AsyncTaskObserver.Observe(taskToObserve, "OperationCoordinator.InitializePluginRuntime");
    }

    public Task<PluginRuntimeManager> EnsurePluginRuntimeInitializedAsync(
        ExternalMiddlewareRegistry? sharedMiddlewareRegistry = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<PluginRuntimeManager>(cancellationToken);
        }

        Task<PluginRuntimeManager> task;
        lock (_pluginRuntimeLock)
        {
            if (IsDisposed || _pluginRuntimeDisposed)
            {
                return Task.FromException<PluginRuntimeManager>(new ObjectDisposedException(nameof(OperationCoordinator)));
            }

            if (_pluginRuntimeManager is not null)
            {
                return Task.FromResult(_pluginRuntimeManager);
            }

            if (sharedMiddlewareRegistry != null)
            {
                _pluginMiddlewareRegistry = sharedMiddlewareRegistry;
            }

            if (_pluginInitTask is { IsCompleted: false } existing)
            {
                task = existing;
            }
            else
            {
                var capturedRegistry = _pluginMiddlewareRegistry;
                var expectedGeneration = _pluginRuntimeGeneration;
                task = Task.Run(
                    () => InitializePluginRuntimeCore(capturedRegistry, expectedGeneration),
                    CancellationToken.None);
                _pluginInitTask = task;
            }
        }

        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    public PluginRuntimeManager EnsurePluginRuntimeInitialized(ExternalMiddlewareRegistry? sharedMiddlewareRegistry = null)
    {
        Task<PluginRuntimeManager>? pendingTask;
        lock (_pluginRuntimeLock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed || _pluginRuntimeDisposed, this);

            if (_pluginRuntimeManager is not null)
            {
                return _pluginRuntimeManager;
            }

            pendingTask = _pluginInitTask is { IsCompleted: false } inFlight ? inFlight : null;
        }

        if (pendingTask != null)
        {
            return pendingTask.GetAwaiter().GetResult();
        }

        return InitializePluginRuntimeCore(sharedMiddlewareRegistry, expectedGeneration: null);
    }

    private PluginRuntimeManager InitializePluginRuntimeCore(
        ExternalMiddlewareRegistry? sharedMiddlewareRegistry,
        int? expectedGeneration)
    {
        lock (_pluginRuntimeLock)
        {
            if (IsDisposed
                || _pluginRuntimeDisposed
                || (expectedGeneration.HasValue && expectedGeneration.Value != _pluginRuntimeGeneration))
            {
                throw new ObjectDisposedException(nameof(OperationCoordinator));
            }

            if (_pluginRuntimeManager is not null)
            {
                return _pluginRuntimeManager;
            }

            ExternalMiddlewareRegistry middlewareRegistry = sharedMiddlewareRegistry
                ?? _pluginMiddlewareRegistry
                ?? EnsureExternalMiddlewareRegistry();
            _pluginMiddlewareRegistry = middlewareRegistry;

            var manager = new PluginRuntimeManager(
                configurationPath: null,
                middlewareRegistry: middlewareRegistry,
                includeDefaultDirectories: true,
                includeLegacyDecryptionDirectories: true);

            try
            {
                IReadOnlyList<PluginRuntimeEntry> discovered = manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
                if (discovered.Count > 0)
                {
                    int loadedCount = discovered.Count(static e => e.IsEnabled);
                    int awaitingCount = discovered.Count(static e => e.Status == PluginRuntimeStatus.AwaitingConsent);
                    int faultedCount = discovered.Count(static e => e.Status is PluginRuntimeStatus.Faulted or PluginRuntimeStatus.VerificationFailed);
                    Logger.Info(string.Create(
                        CultureInfo.InvariantCulture,
                        $"Plugin runtime initialized: {discovered.Count} plugin(s) discovered ({loadedCount} active, {awaitingCount} awaiting consent, {faultedCount} with issues)."));
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Plugin discovery encountered an isolated error during startup: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            _pluginRuntimeManager = manager;
            _pluginInitTask = null;

            if (_previewProviderRegistry is { } boundRegistry)
            {
                TrySyncPreviewerPluginsSafe(manager, boundRegistry, _previewerResourceBudget);
            }

            return manager;
        }
    }

    public IReadOnlyList<PluginRuntimeEntry> GetActivePreviewerPlugins(PluginRuntimeManager? manager = null)
    {
        PluginRuntimeManager effectiveManager = manager ?? EnsurePluginRuntimeInitialized();
        return SdkExtensionPreviewRegistrySynchronizer.GetActivePreviewerEntries(effectiveManager);
    }

    public int SyncPreviewerPluginsWithRegistry(
        IPreviewProviderRegistry previewRegistry,
        PluginRuntimeManager? manager = null,
        ExtensionResourceBudget? resourceBudget = null)
    {
        ArgumentNullException.ThrowIfNull(previewRegistry);

        ExtensionResourceBudget? effectiveBudget;
        lock (_pluginRuntimeLock)
        {
            _previewProviderRegistry = previewRegistry;
            if (resourceBudget != null)
            {
                _previewerResourceBudget = resourceBudget;
            }

            effectiveBudget = resourceBudget ?? _previewerResourceBudget;
        }

        PluginRuntimeManager effectiveManager = manager ?? EnsurePluginRuntimeInitialized();
        var synchronizer = GetOrCreatePreviewRegistrySynchronizer(effectiveManager, previewRegistry, effectiveBudget);
        var synced = synchronizer.Sync();
        return synced.Count;
    }

    public PluginOperationResult EnablePluginAndSyncPreviewers(
        string pluginId,
        bool grantInProcessConsent = false,
        bool? requireIntegrityCheck = null,
        PluginRuntimeManager? manager = null)
    {
        PluginRuntimeManager effectiveManager = manager ?? EnsurePluginRuntimeInitialized();
        PluginOperationResult result = effectiveManager.EnablePlugin(
            pluginId,
            grantInProcessConsent: grantInProcessConsent,
            requireIntegrityCheck: requireIntegrityCheck);
        SyncBoundPreviewRegistryIfPresent(effectiveManager);
        return result;
    }

    public PluginOperationResult DisablePluginAndSyncPreviewers(
        string pluginId,
        PluginRuntimeManager? manager = null)
    {
        PluginRuntimeManager effectiveManager = manager ?? EnsurePluginRuntimeInitialized();
        PluginOperationResult result = effectiveManager.DisablePlugin(pluginId);
        SyncBoundPreviewRegistryIfPresent(effectiveManager);
        return result;
    }

    public IReadOnlyList<PluginRuntimeEntry> ReloadPluginsAndSyncPreviewers(
        bool requireIntegrityCheck = true,
        PluginRuntimeManager? manager = null)
    {
        PluginRuntimeManager effectiveManager = manager ?? EnsurePluginRuntimeInitialized();
        IReadOnlyList<PluginRuntimeEntry> entries = effectiveManager.ReloadAll(requireIntegrityCheck);
        SyncBoundPreviewRegistryIfPresent(effectiveManager);
        return entries;
    }

    public PluginRuntimeManager? TryGetInitializedPluginRuntimeManager()
    {
        lock (_pluginRuntimeLock)
        {
            return !_pluginRuntimeDisposed ? _pluginRuntimeManager : null;
        }
    }

    public void DisposePluginRuntime()
    {
        PluginRuntimeManager? managerToDispose;
        IPreviewProviderRegistry? registryToClear;
        bool hasOtherActiveSessions = HasOtherActiveSessionsForPluginTeardown();
        lock (_pluginRuntimeLock)
        {
            if (_pluginRuntimeDisposed)
            {
                return;
            }

            _pluginRuntimeDisposed = true;
            _pluginRuntimeGeneration++;
            managerToDispose = _pluginRuntimeManager;
            _pluginRuntimeManager = null;
            registryToClear = _previewProviderRegistry;
            _previewProviderRegistry = null;
            _previewerResourceBudget = null;
            _pluginMiddlewareRegistry = null;
            _previewRegistrySynchronizer = null;
            _previewRegistrySynchronizerManager = null;
            _previewRegistrySynchronizerRegistry = null;
            _previewRegistrySynchronizerBudget = null;
            _pluginInitTask = null;
        }

        if (hasOtherActiveSessions)
        {
            if (managerToDispose is not null)
            {
                lock (s_deferredManagersLock)
                {
                    s_deferredPluginManagers.Add(managerToDispose);
                }

                DrainDeferredPluginManagersIfNoActiveSessions();
            }

            return;
        }

        if (registryToClear != null)
        {
            try
            {
                registryToClear.ReplaceByPrefix(
                    SdkExtensionPreviewProviderAdapter.ProviderIdPrefix,
                    Array.Empty<IPreviewProvider>());
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to clear SDK previewer providers during plugin runtime shutdown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        if (managerToDispose is not null)
        {
            try
            {
                managerToDispose.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Plugin runtime shutdown encountered an isolated error: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        DrainDeferredPluginManagersIfNoActiveSessions();
    }

    internal static void DrainDeferredPluginManagersIfNoActiveSessions()
    {
        if (ActiveSessionRegistry.HasActiveSessions)
        {
            return;
        }

        List<PluginRuntimeManager>? managersToDispose = null;
        lock (s_deferredManagersLock)
        {
            if (s_deferredPluginManagers.Count == 0 || ActiveSessionRegistry.HasActiveSessions)
            {
                return;
            }

            managersToDispose = new List<PluginRuntimeManager>(s_deferredPluginManagers);
            s_deferredPluginManagers.Clear();
        }

        for (int i = 0; i < managersToDispose.Count; i++)
        {
            try
            {
                managersToDispose[i].Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Plugin runtime shutdown encountered an isolated error: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

    private static readonly object s_deferredManagersLock = new();
    private static readonly List<PluginRuntimeManager> s_deferredPluginManagers = new();

    private bool HasOtherActiveSessionsForPluginTeardown()
    {
        var sessionScope = ProjectSessionScope;
        if (sessionScope != null)
        {
            return ActiveSessionRegistry.HasOtherActiveSessions(sessionScope);
        }

        string? sessionId = null;
        try
        {
            sessionId = ExecutionContextProvider?.Invoke().SessionId;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to read execution context during plugin teardown: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            return ActiveSessionRegistry.HasOtherActiveSessions(sessionId);
        }

        return ActiveSessionRegistry.HasActiveSessions;
    }

    private SdkExtensionPreviewRegistrySynchronizer GetOrCreatePreviewRegistrySynchronizer(
        PluginRuntimeManager manager,
        IPreviewProviderRegistry previewRegistry,
        ExtensionResourceBudget? budget)
    {
        lock (_pluginRuntimeLock)
        {
            if (_previewRegistrySynchronizer != null
                && ReferenceEquals(_previewRegistrySynchronizerManager, manager)
                && ReferenceEquals(_previewRegistrySynchronizerRegistry, previewRegistry)
                && ReferenceEquals(_previewRegistrySynchronizerBudget, budget))
            {
                return _previewRegistrySynchronizer;
            }

            _previewRegistrySynchronizer = new SdkExtensionPreviewRegistrySynchronizer(manager, previewRegistry, budget);
            _previewRegistrySynchronizerManager = manager;
            _previewRegistrySynchronizerRegistry = previewRegistry;
            _previewRegistrySynchronizerBudget = budget;
            return _previewRegistrySynchronizer;
        }
    }

    public PluginManagerSession PreparePluginManagerSession()
    {
        PluginRuntimeManager manager = EnsurePluginRuntimeInitialized();
        HashSet<string> decryptionSnapshotBefore = CaptureDecryptionPipelineSignature();
        var vm = new PluginManagerViewModel(
            manager,
            initializeOnConstruct: false,
            requireIntegrityCheck: true,
            ownsRuntimeManager: false);

        return new PluginManagerSession(manager, vm, decryptionSnapshotBefore);
    }

    public bool FinalizePluginManagerSession(
        PluginManagerSession session,
        string? currentDecryptionRoot,
        Action<string>? reportStatus = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        bool decryptionChanged = session.ViewModel.HasDecryptionPluginsChanged
            || !session.DecryptionSnapshotBefore.SetEquals(CaptureDecryptionPipelineSignature());

        if (decryptionChanged)
        {
            RefreshDecryptionProvidersAfterPluginChanges(session.Manager, currentDecryptionRoot, reportStatus);
        }

        SyncBoundPreviewRegistryIfPresent(session.Manager);
        return decryptionChanged;
    }

    private void SyncBoundPreviewRegistryIfPresent(PluginRuntimeManager manager)
    {
        IPreviewProviderRegistry? boundRegistry;
        ExtensionResourceBudget? budget;
        lock (_pluginRuntimeLock)
        {
            boundRegistry = _previewProviderRegistry;
            budget = _previewerResourceBudget;
        }

        if (boundRegistry != null)
        {
            TrySyncPreviewerPluginsSafe(manager, boundRegistry, budget);
        }
    }

    private void TrySyncPreviewerPluginsSafe(
        PluginRuntimeManager manager,
        IPreviewProviderRegistry previewRegistry,
        ExtensionResourceBudget? budget)
    {
        try
        {
            GetOrCreatePreviewRegistrySynchronizer(manager, previewRegistry, budget).Sync();
        }
        catch (Exception ex)
        {
            Logger.Warning($"SDK previewer plugin synchronization encountered an isolated error: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public async Task<PluginAnalyzerWorkflowResult> RunPluginAnalyzersOnAssetAsync(
        AssetItem? selectedItem,
        Func<AssetItem, AssetStudio.Object?> resolveAssetForPreview,
        Action<string>? reportStatus = null,
        Func<bool>? isCancelledOrClosing = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolveAssetForPreview);

        if (isCancelledOrClosing?.Invoke() == true)
        {
            return PluginAnalyzerWorkflowResult.None;
        }

        if (selectedItem is null)
        {
            const string noSelectionMsg = "Select an asset in the Asset List first to run enabled plugin analyzers.";
            reportStatus?.Invoke(noSelectionMsg);
            return new PluginAnalyzerWorkflowResult(
                HasDialog: true,
                DialogTitle: "Run Plugin Analyzer",
                DialogMessage: noSelectionMsg,
                UseMonospaceCopyDialog: false,
                StatusSummary: noSelectionMsg,
                TotalFindings: 0,
                MatchedAnalyzerCount: 0,
                FaultCount: 0);
        }

        PluginRuntimeManager manager = EnsurePluginRuntimeInitialized();
        IReadOnlyList<PluginRuntimeEntry> activeAnalyzers = GetActiveExtensionAnalyzers(manager);
        if (activeAnalyzers.Count == 0)
        {
            const string noAnalyzerMsg = "No enabled analyzer plugins are currently loaded. Open the Plugin Manager to enable an analyzer plugin.";
            reportStatus?.Invoke(noAnalyzerMsg);
            return new PluginAnalyzerWorkflowResult(
                HasDialog: true,
                DialogTitle: "Run Plugin Analyzer",
                DialogMessage: noAnalyzerMsg,
                UseMonospaceCopyDialog: false,
                StatusSummary: noAnalyzerMsg,
                TotalFindings: 0,
                MatchedAnalyzerCount: 0,
                FaultCount: 0);
        }

        string assetDisplayName = !string.IsNullOrWhiteSpace(selectedItem.Name)
            ? selectedItem.Name
            : string.Create(CultureInfo.InvariantCulture, $"{selectedItem.TypeString} #{selectedItem.PathID}");

        reportStatus?.Invoke($"Running plugin analyzer(s) on '{assetDisplayName}'...");

        var readCurrentToken = ExecutionContextProvider;
        var capturedToken = readCurrentToken?.Invoke() ?? ExecutionContextToken.Empty;
        using OperationScope? scope = BeginOperationScope(
            new OperationDescriptor
            {
                Category = TaskCenterCategory.Analysis,
                Title = $"Plugin Analyzer: {assetDisplayName}",
                Detail = selectedItem.TypeString,
                OperationKind = "analysis.plugin",
                SessionId = capturedToken.SessionId,
                SessionGeneration = capturedToken.SessionGeneration,
                TabId = capturedToken.TabId,
                TabGeneration = capturedToken.TabGeneration,
                RequestGeneration = capturedToken.RequestGeneration,
                CompletionStrategy = OperationCompletionStrategy.DiscardIfStale,
                CanCancel = true,
                Lane = ConcurrencyLane.Cpu,
                Priority = WorkPriority.Interactive,
                ExternalCancellationToken = cancellationToken
            },
            cancellationToken);
        CancellationToken effectiveToken = scope?.CancellationToken ?? cancellationToken;

        try
        {
            byte[] payloadBytes = await Task.Run(
                () => ExtractSelectedAssetPayloadSafe(selectedItem, resolveAssetForPreview),
                effectiveToken);

            if (isCancelledOrClosing?.Invoke() == true || effectiveToken.IsCancellationRequested)
            {
                scope?.MarkCancelled("Plugin analyzer run cancelled.");
                return PluginAnalyzerWorkflowResult.None;
            }

            List<ExtensionAssetDescriptor> candidateDescriptors = SdkExtensionAssetDescriptorBuilder.BuildCandidateDescriptors(
                assetUniqueId: selectedItem.UniqueID,
                displayName: assetDisplayName,
                assetKind: selectedItem.TypeString,
                classId: selectedItem.Type,
                pathId: selectedItem.PathID,
                containerPath: selectedItem.Container,
                sourceFileName: selectedItem.SourceFile?.fileName ?? selectedItem.Handle?.SerializedFileName,
                serializedFile: selectedItem.SourceFile,
                payloadLength: payloadBytes.Length);

            var executionSummaries = new List<PluginAnalyzerExecutionRecord>();
            int totalFindings = 0;
            int matchedCount = 0;
            int faultCount = 0;

            using OwnedBufferLease payloadLease = OwnedBufferLease.CopyFrom(payloadBytes);
            ExtensionRegistry registry = manager.Registry;

            for (int i = 0; i < activeAnalyzers.Count; i++)
            {
                effectiveToken.ThrowIfCancellationRequested();
                PluginRuntimeEntry entry = activeAnalyzers[i];
                if (!registry.TryGetEntry(entry.PluginId, out RegisteredExtensionEntry? regEntry)
                    || regEntry?.Instance is not IExtensionAnalyzer analyzer)
                {
                    continue;
                }

                (ExtensionAssetDescriptor? matchedDescriptor, string? matchFaultMessage) = MatchAnalyzerDescriptor(analyzer, candidateDescriptors);
                if (matchFaultMessage is not null)
                {
                    faultCount++;
                    executionSummaries.Add(new PluginAnalyzerExecutionRecord(
                        entry.PluginId,
                        entry.Name,
                        ExtensionOperationStatus.Faulted,
                        Report: null,
                        ErrorMessage: matchFaultMessage));
                    continue;
                }

                if (matchedDescriptor is null)
                {
                    continue;
                }

                matchedCount++;
                scope?.ReportProgress(
                    activeAnalyzers.Count > 0 ? (i * 100.0) / activeAnalyzers.Count : null,
                    entry.Name);

                PluginAnalyzerExecutionRecord record = await InvokeSingleAnalyzerAsync(
                    manager,
                    entry,
                    matchedDescriptor,
                    payloadLease,
                    effectiveToken);
                executionSummaries.Add(record);

                if (record.Report is not null)
                {
                    totalFindings += record.Report.Findings.Count;
                }
                else if (record.Status is ExtensionOperationStatus.Faulted or ExtensionOperationStatus.TimedOut)
                {
                    faultCount++;
                }
            }

            if (isCancelledOrClosing?.Invoke() == true)
            {
                scope?.MarkCancelled("Session closing before plugin analyzer results were displayed.");
                return PluginAnalyzerWorkflowResult.None;
            }

            if (capturedToken.HasSession
                && readCurrentToken != null
                && !ExecutionContextValidator.IsSessionCurrent(capturedToken, readCurrentToken, effectiveToken))
            {
                scope?.MarkSuperseded("Plugin analyzer results superseded by session change.");
                return PluginAnalyzerWorkflowResult.None;
            }

            if (executionSummaries.Count == 0)
            {
                string noMatchMsg = string.Create(
                    CultureInfo.InvariantCulture,
                    $"None of the {activeAnalyzers.Count} enabled analyzer plugin(s) matched '{assetDisplayName}' ({selectedItem.TypeString}).");
                reportStatus?.Invoke(noMatchMsg);
                scope?.Complete(noMatchMsg);
                return new PluginAnalyzerWorkflowResult(
                    HasDialog: true,
                    DialogTitle: "Run Plugin Analyzer",
                    DialogMessage: noMatchMsg,
                    UseMonospaceCopyDialog: false,
                    StatusSummary: noMatchMsg,
                    TotalFindings: 0,
                    MatchedAnalyzerCount: 0,
                    FaultCount: 0);
            }

            string statusSummary = faultCount > 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"Plugin analysis for '{assetDisplayName}': {totalFindings} finding(s) from {matchedCount} analyzer(s), {faultCount} fault(s).")
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Plugin analysis for '{assetDisplayName}': {totalFindings} finding(s) from {matchedCount} analyzer(s).");
            reportStatus?.Invoke(statusSummary);
            scope?.Complete(statusSummary);

            string reportText = FormatPluginAnalysisReport(selectedItem, assetDisplayName, payloadBytes.Length, executionSummaries);
            string dialogTitle = $"Plugin Analyzer Findings — {assetDisplayName}";
            return new PluginAnalyzerWorkflowResult(
                HasDialog: true,
                DialogTitle: dialogTitle,
                DialogMessage: reportText,
                UseMonospaceCopyDialog: true,
                StatusSummary: statusSummary,
                TotalFindings: totalFindings,
                MatchedAnalyzerCount: matchedCount,
                FaultCount: faultCount);
        }
        catch (OperationCanceledException)
        {
            scope?.MarkCancelled("Plugin analyzer run cancelled.");
            if (isCancelledOrClosing?.Invoke() != true)
            {
                reportStatus?.Invoke($"Plugin analysis cancelled for '{assetDisplayName}'.");
            }

            return PluginAnalyzerWorkflowResult.None;
        }
        catch (Exception ex)
        {
            scope?.Fail(ex);
            throw;
        }
    }

    private static IReadOnlyList<PluginRuntimeEntry> GetActiveExtensionAnalyzers(PluginRuntimeManager manager)
    {
        return manager.GetEntries()
            .Where(static e => e.IsEnabled
                && e.Status == PluginRuntimeStatus.Loaded
                && e.Origin == PluginOrigin.ExtensionPackage
                && e.Capabilities.Any(static c => c.CapabilityKind == ExtensionCapabilityKind.Analyzer))
            .ToArray();
    }

    private static (ExtensionAssetDescriptor? MatchedDescriptor, string? MatchFaultMessage) MatchAnalyzerDescriptor(
        IExtensionAnalyzer analyzer,
        List<ExtensionAssetDescriptor> candidateDescriptors)
    {
        for (int c = 0; c < candidateDescriptors.Count; c++)
        {
            ExtensionAssetDescriptor candidate = candidateDescriptors[c];
            try
            {
                if (analyzer.CanAnalyze(candidate))
                {
                    return (candidate, null);
                }
            }
            catch (Exception ex)
            {
                return (null, $"CanAnalyze threw {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        return (null, null);
    }

    private static async Task<PluginAnalyzerExecutionRecord> InvokeSingleAnalyzerAsync(
        PluginRuntimeManager manager,
        PluginRuntimeEntry entry,
        ExtensionAssetDescriptor matchedDescriptor,
        OwnedBufferLease payloadLease,
        CancellationToken cancellationToken)
    {
        try
        {
            var context = new ExtensionOperationContext(cancellationToken);
            ExtensionResult<ExtensionAnalysisReport> result = await Task.Run(
                () => manager.InvokeAnalyzerAsync(entry.PluginId, matchedDescriptor, payloadLease, context).AsTask(),
                cancellationToken);

            if (result.IsSuccess && result.Value is not null)
            {
                return new PluginAnalyzerExecutionRecord(
                    entry.PluginId,
                    entry.Name,
                    result.Status,
                    result.Value,
                    ErrorMessage: null);
            }

            return new PluginAnalyzerExecutionRecord(
                entry.PluginId,
                entry.Name,
                result.Status,
                Report: null,
                ErrorMessage: result.ErrorMessage ?? $"Analyzer returned status {result.Status}.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PluginAnalyzerExecutionRecord(
                entry.PluginId,
                entry.Name,
                ExtensionOperationStatus.Faulted,
                Report: null,
                ErrorMessage: $"Isolated invocation fault: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private static void RefreshDecryptionProvidersAfterPluginChanges(
        PluginRuntimeManager manager,
        string? currentRoot,
        Action<string>? reportStatus)
    {
        try
        {
            DecryptionHelper.ReloadLocalProfilesAndPlugins(currentRoot);
            manager.ReloadAll(requireIntegrityCheck: true);
            int providerCount = DecryptionHelper.GetRegisteredProviders().Count;
            reportStatus?.Invoke(string.Create(
                CultureInfo.InvariantCulture,
                $"Plugin changes applied. Active decryption pipeline provider(s): {providerCount}."));
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to refresh decryption providers after plugin changes: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private static byte[] ExtractSelectedAssetPayloadSafe(
        AssetItem item,
        Func<AssetItem, AssetStudio.Object?> resolveAssetForPreview)
    {
        try
        {
            AssetStudio.Object? resolved = item.Asset ?? resolveAssetForPreview(item);
            if (resolved is TextAsset textAsset && textAsset.m_Script is not null)
            {
                return textAsset.m_Script;
            }

            if (resolved is not null)
            {
                byte[]? raw = resolved.GetRawData();
                if (raw is not null)
                {
                    return raw;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Could not read raw payload bytes for '{item.Name}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        return Array.Empty<byte>();
    }

    private static string FormatPluginAnalysisReport(
        AssetItem item,
        string displayName,
        long payloadBytes,
        IReadOnlyList<PluginAnalyzerExecutionRecord> records)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Asset: {displayName} ({item.TypeString}, PathID {item.PathID})"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Payload Size: {payloadBytes:N0} byte(s)"));
        if (!string.IsNullOrWhiteSpace(item.Container))
        {
            sb.AppendLine($"Container: {item.Container}");
        }

        sb.AppendLine();

        for (int i = 0; i < records.Count; i++)
        {
            PluginAnalyzerExecutionRecord rec = records[i];
            sb.AppendLine($"=== {rec.PluginName} ({rec.PluginId}) — {rec.Status} ===");

            if (rec.Report is not null)
            {
                if (!string.IsNullOrWhiteSpace(rec.Report.Summary))
                {
                    sb.AppendLine(rec.Report.Summary);
                }

                if (rec.Report.Findings.Count == 0)
                {
                    sb.AppendLine("  (No findings reported)");
                }
                else
                {
                    for (int f = 0; f < rec.Report.Findings.Count; f++)
                    {
                        ExtensionAnalysisFinding finding = rec.Report.Findings[f];
                        string sev = finding.Severity switch
                        {
                            ExtensionDiagnosticSeverity.Error => "ERROR",
                            ExtensionDiagnosticSeverity.Warning => "WARN",
                            _ => "INFO"
                        };
                        sb.AppendLine($"  [{sev}] {finding.RuleId}: {finding.Message}");
                        if (finding.Properties is { Count: > 0 })
                        {
                            foreach (KeyValuePair<string, string> prop in finding.Properties)
                            {
                                sb.AppendLine($"      {prop.Key} = {prop.Value}");
                            }
                        }
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(rec.ErrorMessage))
            {
                sb.AppendLine($"  Error: {rec.ErrorMessage}");
            }

            if (i < records.Count - 1)
            {
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static HashSet<string> CaptureDecryptionPipelineSignature()
    {
        var sig = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<IStreamTransformProvider> providers = DecryptionHelper.GetRegisteredProviders();
        for (int i = 0; i < providers.Count; i++)
        {
            sig.Add("P:" + providers[i].Id);
        }

        IReadOnlyList<AssetStudio.Adapters.IGameVariantAdapter> adapters = DecryptionHelper.GetRegisteredVariantAdapters();
        for (int i = 0; i < adapters.Count; i++)
        {
            sig.Add("A:" + adapters[i].Id);
        }

        return sig;
    }

    private sealed record PluginAnalyzerExecutionRecord(
        string PluginId,
        string PluginName,
        ExtensionOperationStatus Status,
        ExtensionAnalysisReport? Report,
        string? ErrorMessage);
}
