#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly object _pluginRuntimeLock = new();
    private PluginRuntimeManager? _pluginRuntimeManager;
    private ExternalMiddlewareRegistry? _pluginMiddlewareRegistry;
    private bool _pluginRuntimeDisposed;

    internal ExternalMiddlewareRegistry PluginMiddlewareRegistry
        => EnsurePluginRuntimeInitialized().MiddlewareRegistry;

    internal PluginRuntimeManager EnsurePluginRuntimeInitialized(ExternalMiddlewareRegistry? sharedMiddlewareRegistry = null)
    {
        lock (_pluginRuntimeLock)
        {
            if (_pluginRuntimeManager is not null && !_pluginRuntimeDisposed)
            {
                return _pluginRuntimeManager;
            }

            if (_pluginRuntimeDisposed)
            {
                _pluginRuntimeDisposed = false;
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
                Logger.Warning($"Plugin discovery encountered an isolated error during startup: {ex.Message}");
            }

            _pluginRuntimeManager = manager;
            return manager;
        }
    }

    internal void DisposePluginRuntime()
    {
        PluginRuntimeManager? managerToDispose;
        lock (_pluginRuntimeLock)
        {
            if (_pluginRuntimeDisposed)
            {
                return;
            }

            _pluginRuntimeDisposed = true;
            managerToDispose = _pluginRuntimeManager;
            _pluginRuntimeManager = null;
        }

        if (managerToDispose is not null)
        {
            try
            {
                managerToDispose.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Plugin runtime shutdown encountered an isolated error: {ex.Message}");
            }
        }
    }

    internal async Task OpenPluginManagerCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        PluginRuntimeManager manager = EnsurePluginRuntimeInitialized();
        HashSet<string> decryptionSnapshotBefore = CaptureDecryptionPipelineSignature();

        var vm = new PluginManagerViewModel(
            manager,
            initializeOnConstruct: false,
            requireIntegrityCheck: true,
            ownsRuntimeManager: false);

        var window = new PluginManagerWindow(vm);

        if (IsVisible)
        {
            await window.ShowDialog(this);
        }
        else
        {
            window.Show();
        }

        if (IsWindowClosingOrClosed)
        {
            return;
        }

        bool decryptionChanged = vm.HasDecryptionPluginsChanged
            || !decryptionSnapshotBefore.SetEquals(CaptureDecryptionPipelineSignature());

        if (decryptionChanged)
        {
            RefreshDecryptionProvidersAfterPluginChanges(manager);
        }
    }

    internal async Task RunPluginAnalyzerOnSelectedAssetCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        AssetItem? selectedItem = AssetListDataGrid.SelectedItem as AssetItem ?? assetContextItem;
        if (selectedItem is null)
        {
            const string noSelectionMsg = "Select an asset in the Asset List first to run enabled plugin analyzers.";
            StatusStripUpdate(noSelectionMsg);
            await ViewModel.DialogService.ShowMessageAsync("Run Plugin Analyzer", noSelectionMsg);
            return;
        }

        PluginRuntimeManager manager = EnsurePluginRuntimeInitialized();
        IReadOnlyList<PluginRuntimeEntry> activeAnalyzers = manager.GetEntries()
            .Where(static e => e.IsEnabled
                && e.Status == PluginRuntimeStatus.Loaded
                && e.Origin == PluginOrigin.ExtensionPackage
                && e.Capabilities.Any(static c => c.CapabilityKind == ExtensionCapabilityKind.Analyzer))
            .ToArray();

        if (activeAnalyzers.Count == 0)
        {
            const string noAnalyzerMsg = "No enabled analyzer plugins are currently loaded. Open the Plugin Manager to enable an analyzer plugin.";
            StatusStripUpdate(noAnalyzerMsg);
            await ViewModel.DialogService.ShowMessageAsync("Run Plugin Analyzer", noAnalyzerMsg);
            return;
        }

        string assetDisplayName = !string.IsNullOrWhiteSpace(selectedItem.Name)
            ? selectedItem.Name
            : string.Create(CultureInfo.InvariantCulture, $"{selectedItem.TypeString} #{selectedItem.PathID}");

        StatusStripUpdate($"Running plugin analyzer(s) on '{assetDisplayName}'...");

        byte[] payloadBytes = await Task.Run(() => ExtractSelectedAssetPayloadSafe(selectedItem));
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        List<ExtensionAssetDescriptor> candidateDescriptors = BuildCandidateAssetDescriptors(selectedItem, assetDisplayName, payloadBytes.Length);
        var executionSummaries = new List<PluginAnalyzerExecutionRecord>();
        int totalFindings = 0;
        int matchedCount = 0;
        int faultCount = 0;

        using OwnedBufferLease payloadLease = OwnedBufferLease.CopyFrom(payloadBytes);
        ExtensionRegistry registry = manager.Registry;

        for (int i = 0; i < activeAnalyzers.Count; i++)
        {
            PluginRuntimeEntry entry = activeAnalyzers[i];
            if (!registry.TryGetEntry(entry.PluginId, out RegisteredExtensionEntry? regEntry)
                || regEntry?.Instance is not IExtensionAnalyzer analyzer)
            {
                continue;
            }

            ExtensionAssetDescriptor? matchedDescriptor = null;
            string? matchFaultMessage = null;

            for (int c = 0; c < candidateDescriptors.Count; c++)
            {
                ExtensionAssetDescriptor candidate = candidateDescriptors[c];
                try
                {
                    if (analyzer.CanAnalyze(candidate))
                    {
                        matchedDescriptor = candidate;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    matchFaultMessage = $"CanAnalyze threw {ex.GetType().Name}: {ex.Message}";
                    break;
                }
            }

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

            try
            {
                var context = new ExtensionOperationContext(CancellationToken.None);
                ExtensionResult<ExtensionAnalysisReport> result = await Task.Run(
                    () => manager.InvokeAnalyzerAsync(entry.PluginId, matchedDescriptor, payloadLease, context).AsTask());

                if (result.IsSuccess && result.Value is not null)
                {
                    totalFindings += result.Value.Findings.Count;
                    executionSummaries.Add(new PluginAnalyzerExecutionRecord(
                        entry.PluginId,
                        entry.Name,
                        result.Status,
                        result.Value,
                        ErrorMessage: null));
                }
                else
                {
                    if (result.Status is ExtensionOperationStatus.Faulted or ExtensionOperationStatus.TimedOut)
                    {
                        faultCount++;
                    }

                    executionSummaries.Add(new PluginAnalyzerExecutionRecord(
                        entry.PluginId,
                        entry.Name,
                        result.Status,
                        Report: null,
                        ErrorMessage: result.ErrorMessage ?? $"Analyzer returned status {result.Status}."));
                }
            }
            catch (Exception ex)
            {
                faultCount++;
                executionSummaries.Add(new PluginAnalyzerExecutionRecord(
                    entry.PluginId,
                    entry.Name,
                    ExtensionOperationStatus.Faulted,
                    Report: null,
                    ErrorMessage: $"Isolated invocation fault: {ex.GetType().Name}: {ex.Message}"));
            }
        }

        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (executionSummaries.Count == 0)
        {
            string noMatchMsg = string.Create(
                CultureInfo.InvariantCulture,
                $"None of the {activeAnalyzers.Count} enabled analyzer plugin(s) matched '{assetDisplayName}' ({selectedItem.TypeString}).");
            StatusStripUpdate(noMatchMsg);
            await ViewModel.DialogService.ShowMessageAsync("Run Plugin Analyzer", noMatchMsg);
            return;
        }

        string statusSummary = faultCount > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Plugin analysis for '{assetDisplayName}': {totalFindings} finding(s) from {matchedCount} analyzer(s), {faultCount} fault(s).")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Plugin analysis for '{assetDisplayName}': {totalFindings} finding(s) from {matchedCount} analyzer(s).");
        StatusStripUpdate(statusSummary);

        string reportText = FormatPluginAnalysisReport(selectedItem, assetDisplayName, payloadBytes.Length, executionSummaries);
        string dialogTitle = $"Plugin Analyzer Findings — {assetDisplayName}";

        if (IsVisible)
        {
            var msgVm = MessageBoxViewModel.CreateOk(
                message: reportText,
                title: dialogTitle,
                showCopyButton: true,
                useMonospaceLines: true);
            await MessageBox.ShowDialogAsync(this, msgVm);
        }
        else
        {
            await ViewModel.DialogService.ShowMessageAsync(dialogTitle, reportText);
        }
    }

    private void RefreshDecryptionProvidersAfterPluginChanges(PluginRuntimeManager manager)
    {
        try
        {
            string? currentRoot = ResolveCurrentDecryptionTargetRoot();
            DecryptionHelper.ReloadLocalProfilesAndPlugins(currentRoot);
            manager.ReloadAll(requireIntegrityCheck: true);
            int providerCount = DecryptionHelper.GetRegisteredProviders().Count;
            StatusStripUpdate(string.Create(
                CultureInfo.InvariantCulture,
                $"Plugin changes applied. Active decryption pipeline provider(s): {providerCount}."));
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to refresh decryption providers after plugin changes: {ex.Message}");
        }
    }

    private byte[] ExtractSelectedAssetPayloadSafe(AssetItem item)
    {
        try
        {
            AssetStudio.Object? resolved = item.Asset ?? ResolveAssetForPreview(item);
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
            Logger.Warning($"Could not read raw payload bytes for '{item.Name}': {ex.Message}");
        }

        return Array.Empty<byte>();
    }

    private static List<ExtensionAssetDescriptor> BuildCandidateAssetDescriptors(
        AssetItem item,
        string displayName,
        long payloadLength)
    {
        string assetId = !string.IsNullOrWhiteSpace(item.UniqueID)
            ? item.UniqueID
            : string.Create(CultureInfo.InvariantCulture, $"{item.TypeString}#{item.PathID}");
        string assetKind = string.IsNullOrWhiteSpace(item.TypeString) ? "Asset" : item.TypeString;

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["assetType"] = assetKind,
            ["pathId"] = item.PathID.ToString(CultureInfo.InvariantCulture),
            ["container"] = item.Container ?? string.Empty,
            ["sourceFile"] = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName ?? string.Empty
        };

        var formatIds = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFormat(string? fmt)
        {
            if (!string.IsNullOrWhiteSpace(fmt))
            {
                string trimmed = fmt.Trim().ToLowerInvariant();
                if (seen.Add(trimmed))
                {
                    formatIds.Add(trimmed);
                }
            }
        }

        AddFormat(assetKind);

        string? containerExt = TryExtractExtensionToken(item.Container);
        AddFormat(containerExt);

        string? nameExt = TryExtractExtensionToken(displayName);
        AddFormat(nameExt);

        if (item.Type is ClassIDType.TextAsset or ClassIDType.Shader)
        {
            AddFormat("text");
        }

        AddFormat("binary");
        AddFormat(MetadataSummaryAnalyzerExtension.FormatIdGeneric);

        var descriptors = new List<ExtensionAssetDescriptor>(formatIds.Count);
        for (int i = 0; i < formatIds.Count; i++)
        {
            descriptors.Add(new ExtensionAssetDescriptor(
                assetId,
                displayName,
                assetKind,
                formatIds[i],
                payloadLength,
                metadata));
        }

        return descriptors;
    }

    private static string? TryExtractExtensionToken(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName))
        {
            return null;
        }

        try
        {
            string ext = Path.GetExtension(pathOrName.Trim());
            if (!string.IsNullOrWhiteSpace(ext))
            {
                return ext.TrimStart('.');
            }
        }
        catch
        {
        }

        return null;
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

        IReadOnlyList<Adapters.IGameVariantAdapter> adapters = DecryptionHelper.GetRegisteredVariantAdapters();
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
