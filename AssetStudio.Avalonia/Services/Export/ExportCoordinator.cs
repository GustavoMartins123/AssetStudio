using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services.Export;

public class ExportProgressTracker : AssetStudio.Modding.ExportProgressTracker
{
    public ExportProgressTracker(
        string currentExportPath,
        int totalCount,
        Action<int>? uiProgressCallback = null,
        int fileWriteIntervalMs = AssetExportService.DefaultCurrentExportWriteIntervalMs,
        int uiProgressIntervalMs = AssetExportService.DefaultExportUiProgressIntervalMs)
        : base(currentExportPath, totalCount, uiProgressCallback, fileWriteIntervalMs, uiProgressIntervalMs)
    {
    }
}

public sealed class ExportCoordinator
{
    private static readonly WorkloadDescriptor BackgroundExportWorkload = new(
        WorkloadKind.Background,
        WorkloadPriority.Background,
        Source: "ExportCoordinator");

    private readonly AssetExportService _exportService = new();
    private readonly ExportHostContext _host;
    private readonly ExportPreparationService _preparation;
    private readonly ExportPresetCoordinator _presets;
    private readonly ExportValidationCoordinator _validation;
    private readonly AsyncLocal<ExecutionContextToken> _activeExportToken = new();
    private readonly AsyncLocal<CancellationToken> _activeExportCancellationToken = new();

    private CancellationToken CurrentExportCancellationToken =>
        _activeExportCancellationToken.Value.CanBeCanceled
            ? _activeExportCancellationToken.Value
            : (SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None);

    private IDisposable PushActiveExportCancellationToken(CancellationToken token)
    {
        var previous = _activeExportCancellationToken.Value;
        _activeExportCancellationToken.Value = token;
        return new ExportCancellationTokenScope(_activeExportCancellationToken, previous);
    }

    private sealed class ExportCancellationTokenScope(AsyncLocal<CancellationToken> slot, CancellationToken previous) : IDisposable
    {
        public void Dispose() => slot.Value = previous;
    }

    internal ExportCoordinator(
        ExportHostContext host,
        ExportPreparationService preparation,
        ExportPresetCoordinator presets,
        ExportValidationCoordinator validation)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _preparation = preparation ?? throw new ArgumentNullException(nameof(preparation));
        _presets = presets ?? throw new ArgumentNullException(nameof(presets));
        _validation = validation ?? throw new ArgumentNullException(nameof(validation));
    }

    internal Func<ExecutionContextToken>? CaptureExportExecutionToken { get; set; }
    internal Func<OperationDescriptor, OperationScope?>? BeginOperationScope { get; set; }
    internal Func<CancellationToken>? SessionCancellationTokenProvider { get; set; }
    internal Func<int>? GetLoggedErrorCount { get; set; }
    internal ExecutionContextToken CurrentExportExecutionToken => _activeExportToken.Value;

    public ExportPreparationService Preparation => _preparation;
    public ExportPresetCoordinator Presets => _presets;
    public ExportValidationCoordinator Validation => _validation;

    private int GetHostLoggedErrorCount()
    {
        return GetLoggedErrorCount?.Invoke() ?? _host.GetLoggedErrors()?.Length ?? 0;
    }

    private ExecutionContextToken EnterExportInvocationToken(out ExecutionContextToken previousToken)
    {
        previousToken = _activeExportToken.Value;
        var captured = CaptureExportExecutionToken?.Invoke() ?? ExecutionContextToken.Empty;
        _activeExportToken.Value = captured;
        return captured;
    }

    private OperationScope? TryBeginExportScope(
        string operationKind,
        string title,
        string? detail,
        ExecutionContextToken capturedToken,
        string[]? resourceKeys = null,
        CancellationToken externalCancellationToken = default)
    {
        var factory = BeginOperationScope;
        if (factory == null)
        {
            return null;
        }

        return factory(new OperationDescriptor
        {
            Category = TaskCenterCategory.Export,
            OperationKind = operationKind,
            Title = title,
            Detail = detail,
            SessionId = capturedToken.SessionId,
            SessionGeneration = capturedToken.SessionGeneration,
            TabId = capturedToken.TabId,
            TabGeneration = capturedToken.TabGeneration,
            RequestGeneration = capturedToken.RequestGeneration,
            ResourceKeys = resourceKeys,
            CompletionStrategy = OperationCompletionStrategy.PreservePartialOnCancel,
            CanCancel = true,
            StartImmediately = true,
            Lane = ConcurrencyLane.Io,
            Priority = WorkPriority.Batch,
            ExternalCancellationToken = externalCancellationToken
        });
    }

    private static List<(string Key, bool Exclusive)> BuildExportResourceLocks(
        string? outputFilePath,
        string? outputDirectoryPath,
        IEnumerable<AssetItem>? sourceAssets,
        out bool allSourceFilesLocked,
        IEnumerable<SerializedFile?>? sourceFiles = null)
    {
        var locks = new List<(string Key, bool Exclusive)>();
        if (!string.IsNullOrWhiteSpace(outputFilePath))
        {
            locks.Add((ResourceAccessCoordinator.ExportFileKey(outputFilePath), true));
        }

        if (!string.IsNullOrWhiteSpace(outputDirectoryPath))
        {
            locks.Add((ResourceAccessCoordinator.ExportDirectoryKey(outputDirectoryPath), true));
        }

        allSourceFilesLocked = true;
        var seen = new HashSet<string>(ResourceAccessCoordinator.KeyComparer);
        if (sourceAssets != null)
        {
            foreach (var item in sourceAssets)
            {
                if (item == null)
                {
                    continue;
                }

                var sourcePath = AssetExportService.GetAssetSourcePath(item);
                if (string.IsNullOrWhiteSpace(sourcePath) || ArchiveContainerReader.TrySplitVirtualPath(sourcePath, out _, out _))
                {
                    allSourceFilesLocked = false;
                    continue;
                }

                if (seen.Add(sourcePath))
                {
                    locks.Add((ResourceAccessCoordinator.FileKey(sourcePath), false));
                }
            }
        }

        if (sourceFiles != null)
        {
            foreach (var sf in sourceFiles)
            {
                var sourcePath = sf?.originalPath;
                if (string.IsNullOrWhiteSpace(sourcePath) || ArchiveContainerReader.TrySplitVirtualPath(sourcePath, out _, out _))
                {
                    allSourceFilesLocked = false;
                    continue;
                }

                if (seen.Add(sourcePath))
                {
                    locks.Add((ResourceAccessCoordinator.FileKey(sourcePath), false));
                }
            }
        }

        return locks;
    }

    private static List<SerializedFile?> CollectPreviewTargetSourceFiles(
        PreviewModelExportTarget target,
        IEnumerable<BatchAnimationClipItemViewModel>? selectedClips = null)
    {
        var files = new List<SerializedFile?>();
        if (target.PrimaryMesh?.assetsFile != null)
        {
            files.Add(target.PrimaryMesh.assetsFile);
        }
        if (target.Avatar?.assetsFile != null)
        {
            files.Add(target.Avatar.assetsFile);
        }
        if (target.AnimationClip?.assetsFile != null)
        {
            files.Add(target.AnimationClip.assetsFile);
        }
        if (target.CandidateMeshes != null)
        {
            for (var i = 0; i < target.CandidateMeshes.Count; i++)
            {
                var mesh = target.CandidateMeshes[i];
                if (mesh?.assetsFile != null)
                {
                    files.Add(mesh.assetsFile);
                }
            }
        }
        if (selectedClips != null)
        {
            foreach (var clipItem in selectedClips)
            {
                if (clipItem?.Clip?.assetsFile != null)
                {
                    files.Add(clipItem.Clip.assetsFile);
                }
            }
        }

        return files;
    }

    public Task ExportAllAssetsAsync(ExportMode mode)
    {
        return _host.GetIsArenaAssetListMode()
            ? ExportArenaAssetsAsync(_host.SnapshotExportableArenaIndices(), mode)
            : ExportAssetsCoreAsync(_host.GetEagerExportableAssets(), mode);
    }

    public Task ExportFilteredAssetsAsync(ExportMode mode)
    {
        return _host.GetIsArenaAssetListMode()
            ? ExportArenaAssetsAsync(_host.SnapshotVisibleArenaIndices(), mode)
            : ExportAssetsCoreAsync(_host.GetEagerVisibleAssets(), mode);
    }

    public Task ExportAllAssetsListAsync()
    {
        return _host.GetIsArenaAssetListMode()
            ? ExportArenaAssetsListAsync(_host.SnapshotExportableArenaIndices())
            : ExportAssetsListCoreAsync(_host.GetEagerExportableAssets());
    }

    public Task ExportFilteredAssetsListAsync()
    {
        return _host.GetIsArenaAssetListMode()
            ? ExportArenaAssetsListAsync(_host.SnapshotVisibleArenaIndices())
            : ExportAssetsListCoreAsync(_host.GetEagerVisibleAssets());
    }

    public async Task ExportArenaAssetsListAsync(int[] arenaIndices)
    {
        var validation = _validation.ValidateArenaIndices(arenaIndices, "No assets to export.");
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        var savePath = await _host.PickExportFolderAsync("Select the save folder");
        if (!_validation.ValidateOutputFolder(savePath).IsValid)
        {
            return;
        }

        _host.SaveExportFolder(savePath!);
        var arena = _host.GetAssetsManager().ProjectIndex.Arena;
        var exportState = _host.GetExportState();
        var exportOptions = _host.GetExportOptions();
        var filename = Path.Combine(savePath!, "assets.xml");
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        using var opScope = TryBeginExportScope(
            "export.xml-list",
            "Export XML Asset List",
            filename,
            capturedToken,
            new[] { ResourceAccessCoordinator.ExportFileKey(filename) },
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            ExportOperationMode.XmlList,
            arenaIndices.Length,
            savePath,
            "Exporting asset list to XML...",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        if (!manageVmState && opScope == null)
        {
            _activeExportToken.Value = previousToken;
            _host.StatusUpdate("Another export operation is already in progress.");
            return;
        }
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var cancellationToken = linkedCts.Token;
        _host.StatusUpdate("Exporting asset list to XML...");

        try
        {
            await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                try
                {
                    await GlobalWorkloadCoordinator.Default.RunAsync(BackgroundExportWorkload, async ct =>
                    {
                        using var fileLock = await ResourceAccessCoordinator.Shared.AcquireWriteAsync(
                            ResourceAccessCoordinator.ExportFileKey(filename),
                            ct).ConfigureAwait(false);
                        var exportedCount = ExportPreparationService.WriteArenaAssetsXml(arena, arenaIndices, filename, ct);
                        var status = _validation.FormatXmlExportSummary(exportedCount);
                        if (manageVmState) exportState.CompleteForGeneration(vmGeneration, exportedCount, statusText: status);
                        opScope?.Complete(status);
                        _host.StatusUpdate(status);
                        if (exportOptions.OpenAfterExport)
                        {
                            OpenFolder(savePath!);
                        }
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: "XML asset list export cancelled.", wasCancelled: true);
                    opScope?.MarkCancelled("XML asset list export cancelled.");
                    _host.StatusUpdate("XML asset list export cancelled.");
                }
                catch (Exception ex)
                {
                    var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                    var errorStatus = $"Error exporting asset list to XML: {compact}";
                    if (!DiagnosticExceptionClassifier.IsRecorded(ex))
                    {
                        Logger.Error("Error exporting asset list to XML", ex);
                    }
                    if (manageVmState) exportState.FailForGeneration(vmGeneration, errorStatus);
                    opScope?.Fail(ex, errorStatus);
                    _host.StatusUpdate(errorStatus);
                }
            });
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }
    }

    public async Task ExportArenaAssetsAsync(int[] arenaIndices, ExportMode mode)
    {
        var validation = _validation.ValidateArenaIndices(arenaIndices);
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        var arena = _host.GetAssetsManager().ProjectIndex.Arena;
        var assemblyLoader = _host.GetAssemblyLoader();
        if (assemblyLoader is { Loaded: false } && (mode == ExportMode.Convert || mode == ExportMode.Dump))
        {
            var hasMonoBehaviour = await Task.Run(() =>
                ExportPreparationService.ArenaIndicesContainType(arena, arenaIndices, ClassIDType.MonoBehaviour));
            if (hasMonoBehaviour)
            {
                await _host.EnsureAssemblyLoaderReadyAsync();
            }
        }

        var savePath = await _host.PickExportFolderAsync("Select the save folder");
        if (!_validation.ValidateOutputFolder(savePath).IsValid)
        {
            return;
        }

        _host.SaveExportFolder(savePath!);

        BulkExportSummary summary = default;
        bool hadAnyItems = false;
        var exportState = _host.GetExportState();
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        var assetsManager = _host.GetAssetsManager();
        using var opScope = TryBeginExportScope(
            $"export.arena.{mode}",
            $"Export Assets ({mode})",
            savePath,
            capturedToken,
            new[] { ResourceAccessCoordinator.ExportDirectoryKey(savePath!) },
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            mode,
            arenaIndices.Length,
            savePath,
            $"Preparing {arenaIndices.Length:N0} assets for export...",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        if (!manageVmState && opScope == null)
        {
            _activeExportToken.Value = previousToken;
            _host.StatusUpdate("Another export operation is already in progress.");
            return;
        }
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var cancellationToken = linkedCts.Token;
        _host.StatusUpdate($"Preparing {arenaIndices.Length:N0} assets for export...");

        try
        {
            await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                var toExport = ExportPreparationService.MaterializeArenaItemsForExport(arena, arenaIndices, mode);
                if (toExport.Count == 0)
                {
                    return;
                }

                hadAnyItems = true;
                var startStatus = $"Exporting {toExport.Count:N0} assets...";
                if (manageVmState) exportState.UpdateStatusTextForGeneration(vmGeneration, startStatus);
                opScope?.ReportProgress(null, startStatus);
                _host.StatusUpdate(startStatus);

                var lockKeys = BuildExportResourceLocks(outputFilePath: null, outputDirectoryPath: savePath, toExport, out var allSourceFilesLocked);
                using var resourceLocks = await ResourceAccessCoordinator.Shared.AcquireManyAsync(lockKeys, cancellationToken)
                    .ConfigureAwait(false);
                using var ownedKeys = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(lockKeys.Select(static k => k.Key));

                summary = ExportAssetsBatchCoreInternal(
                    toExport,
                    mode,
                    savePath!,
                    _host.PostLoadingProgress,
                    sourceFilesLocked: allSourceFilesLocked && !assetsManager.LazyLoading && mode != ExportMode.Convert,
                    cancellationToken: cancellationToken);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: "Export cancelled.", wasCancelled: true);
            opScope?.MarkCancelled("Export cancelled.");
            _host.StatusUpdate("Export cancelled.");
            return;
        }
        catch (Exception ex)
        {
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            var errorStatus = $"Error exporting assets: {compact}";
            if (!DiagnosticExceptionClassifier.IsRecorded(ex))
            {
                Logger.Error("Error exporting arena assets", ex);
            }
            if (manageVmState) exportState.FailForGeneration(vmGeneration, errorStatus);
            opScope?.Fail(ex, errorStatus);
            _host.StatusUpdate(errorStatus);
            return;
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }

        if (!hadAnyItems)
        {
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: "No exportable assets loaded");
            opScope?.Complete("No exportable assets loaded");
            _host.StatusUpdate("No exportable assets loaded");
            return;
        }

        if (manageVmState && exportState.ActiveOperationGeneration == vmGeneration)
        {
            _validation.ApplyBulkExportOutcome(
                exportState,
                summary,
                savePath!,
                _host.GetLoggedErrors(),
                _host.StatusUpdate,
                out _);
        }

        if (summary.WasCancelled)
        {
            opScope?.MarkCancelled($"Export cancelled ({summary.Exported} exported).");
        }
        else
        {
            opScope?.Complete($"Exported {summary.Exported} asset(s) ({summary.Skipped} skipped, {summary.Failed} failed).");
        }

        if (_validation.ShouldOpenFolderAfterExport(_host.GetExportOptions(), summary.WasCancelled, summary.Exported, savePath))
        {
            OpenFolder(savePath!);
        }
    }

    public async Task ExportErrorLogAsync()
    {
        var loadErrors = _host.GetLoggedErrors();
        var validation = _validation.ValidateErrorLogMessages(loadErrors);
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        var errorReportPath = await _host.PickSaveFileAsync(new SaveFilePickerRequest(
            title: "Save error log",
            suggestedFileName: "errors.txt",
            defaultExtension: "txt",
            showOverwritePrompt: true));

        if (!_validation.ValidateOutputFilePath(errorReportPath).IsValid)
        {
            return;
        }

        _host.StatusUpdate("Exporting error log...");
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        using var opScope = TryBeginExportScope(
            "export.error-log",
            "Export Error Log",
            errorReportPath,
            capturedToken,
            new[] { ResourceAccessCoordinator.ExportFileKey(errorReportPath!) },
            sessionCt);
        var effectiveToken = opScope?.CancellationToken ?? sessionCt;

        try
        {
            await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(effectiveToken);
                try
                {
                    await GlobalWorkloadCoordinator.Default.RunAsync(BackgroundExportWorkload, async ct =>
                    {
                        using var fileLock = await ResourceAccessCoordinator.Shared.AcquireWriteAsync(
                            ResourceAccessCoordinator.ExportFileKey(errorReportPath!),
                            ct).ConfigureAwait(false);
                        using (var writer = new StreamWriter(errorReportPath!, false, Encoding.UTF8))
                        {
                            writer.WriteLine("AssetStudio error report");
                            writer.WriteLine($"Created at: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                            writer.WriteLine();

                            writer.WriteLine($"Logged errors ({loadErrors.Length})");
                            writer.WriteLine(new string('=', 80));
                            for (int i = 0; i < loadErrors.Length; i++)
                            {
                                ct.ThrowIfCancellationRequested();
                                writer.WriteLine($"[{i + 1}]");
                                writer.WriteLine(loadErrors[i]);
                                writer.WriteLine();
                            }
                        }

                        var status = _validation.FormatErrorLogSavedStatus(errorReportPath!);
                        opScope?.Complete(status);
                        _host.DispatchToUi(() => _host.StatusUpdate(status));
                    }, effectiveToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
                {
                    opScope?.MarkCancelled("Error log export cancelled.");
                    _host.DispatchToUi(() => _host.StatusUpdate("Error log export cancelled."));
                }
                catch (Exception ex)
                {
                    var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                    opScope?.Fail(ex, compact);
                    var status = $"Failed to save error log: {compact}";
                    _host.DispatchToUi(() => _host.StatusUpdate(status));
                }
            });
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }
    }

    public Task ExportAssetsListAsync(List<AssetItem> toExport)
        => ExportAssetsListCoreAsync(toExport);

    private async Task ExportAssetsListCoreAsync(IReadOnlyList<AssetItem> toExport)
    {
        var validation = _validation.ValidateAssetListForXml(toExport);
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        var savePath = await _host.PickExportFolderAsync("Select the save folder");
        if (!_validation.ValidateOutputFolder(savePath).IsValid)
        {
            return;
        }

        _host.SaveExportFolder(savePath!);
        var exportState = _host.GetExportState();
        var exportOptions = _host.GetExportOptions();
        var filename = Path.Combine(savePath!, "assets.xml");
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        using var opScope = TryBeginExportScope(
            "export.xml-list",
            "Export XML Asset List",
            filename,
            capturedToken,
            new[] { ResourceAccessCoordinator.ExportFileKey(filename) },
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            ExportOperationMode.XmlList,
            toExport.Count,
            savePath,
            "Exporting asset list to XML...",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        if (!manageVmState && opScope == null)
        {
            _activeExportToken.Value = previousToken;
            _host.StatusUpdate("Another export operation is already in progress.");
            return;
        }
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var cancellationToken = linkedCts.Token;
        _host.StatusUpdate("Exporting asset list to XML...");

        try
        {
            await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                try
                {
                    await GlobalWorkloadCoordinator.Default.RunAsync(BackgroundExportWorkload, async ct =>
                    {
                        using var fileLock = await ResourceAccessCoordinator.Shared.AcquireWriteAsync(
                            ResourceAccessCoordinator.ExportFileKey(filename),
                            ct).ConfigureAwait(false);
                        var exportedCount = AssetExportService.WriteAssetsXml(toExport, filename, ct);
                        var status = _validation.FormatXmlExportSummary(exportedCount);
                        if (manageVmState) exportState.CompleteForGeneration(vmGeneration, exportedCount, statusText: status);
                        opScope?.Complete(status);
                        _host.StatusUpdate(status);
                        if (exportOptions.OpenAfterExport)
                        {
                            OpenFolder(savePath!);
                        }
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: "XML asset list export cancelled.", wasCancelled: true);
                    opScope?.MarkCancelled("XML asset list export cancelled.");
                    _host.StatusUpdate("XML asset list export cancelled.");
                }
                catch (Exception ex)
                {
                    var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                    var errorStatus = $"Error exporting asset list to XML: {compact}";
                    if (!DiagnosticExceptionClassifier.IsRecorded(ex))
                    {
                        Logger.Error("Error exporting asset list to XML", ex);
                    }
                    if (manageVmState) exportState.FailForGeneration(vmGeneration, errorStatus);
                    opScope?.Fail(ex, errorStatus);
                    _host.StatusUpdate(errorStatus);
                }
            });
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }
    }

    public Task ExportSelectedAssetsAsync()
    {
        bool sceneHierarchyActive = _host.GetIsSceneHierarchyTabActive();
        if (sceneHierarchyActive && _preparation.ResolveSelectedSceneHierarchyNodes().Count > 0)
        {
            return ExportSelectedObjectsSplitAsync(includeAnimations: false);
        }

        var selectedAssets = _host.GetSelectedAssets();
        if (selectedAssets.Count == 0)
        {
            if (_preparation.ResolveSelectedSceneHierarchyNodes().Count > 0)
            {
                return ExportSelectedObjectsSplitAsync(includeAnimations: false);
            }

            if (_host.HasActiveScene3DSelection())
            {
                return _host.ExportActiveScene3DSelectionAsync();
            }
        }

        return ExportAssetsAsync(selectedAssets, ExportMode.Convert);
    }

    public async Task ExportSelectedAssetsRawAsync()
    {
        var items = await _preparation.ResolveSelectedAssetsForBulkExportAsync();
        await ExportAssetsAsync(items, ExportMode.Raw);
    }

    public async Task ExportSelectedAssetsDumpAsync()
    {
        var items = await _preparation.ResolveSelectedAssetsForBulkExportAsync();
        await ExportAssetsAsync(items, ExportMode.Dump);
    }

    public async Task ExportSelectedAssetsXmlAsync()
    {
        var items = await _preparation.ResolveSelectedAssetsForBulkExportAsync();
        await ExportAssetsListAsync(items);
    }

    public Task ExportAssetsAsync(List<AssetItem> toExport, ExportMode mode)
        => ExportAssetsCoreAsync(toExport, mode);

    private async Task ExportAssetsCoreAsync(IReadOnlyList<AssetItem> toExport, ExportMode mode)
    {
        IReadOnlyList<AssetItem> orderedToExport = ExportPreparationService.FilterAndOrderAssetsForExport(toExport, mode);

        var validation = _validation.ValidateExportableAssets(orderedToExport);
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        var assemblyLoader = _host.GetAssemblyLoader();
        if (ExportPreparationService.NeedsAssemblyLoader(mode, orderedToExport, assemblyLoader?.Loaded ?? true))
        {
            await _host.EnsureAssemblyLoaderReadyAsync();
        }

        var savePath = await _host.PickExportFolderAsync("Select the save folder");
        if (!_validation.ValidateOutputFolder(savePath).IsValid)
        {
            return;
        }

        _host.SaveExportFolder(savePath!);

        int total = orderedToExport.Count;
        BulkExportSummary summary = default;
        var exportState = _host.GetExportState();
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        var assetsManager = _host.GetAssetsManager();
        using var opScope = TryBeginExportScope(
            $"export.{mode}",
            $"Export Assets ({mode})",
            savePath,
            capturedToken,
            new[] { ResourceAccessCoordinator.ExportDirectoryKey(savePath!) },
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            mode,
            total,
            savePath,
            $"Exporting {total} assets...",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        if (!manageVmState && opScope == null)
        {
            _activeExportToken.Value = previousToken;
            _host.StatusUpdate("Another export operation is already in progress.");
            return;
        }
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var cancellationToken = linkedCts.Token;
        _host.StatusUpdate($"Exporting {total} assets...");

        try
        {
            await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                var lockKeys = BuildExportResourceLocks(outputFilePath: null, outputDirectoryPath: savePath, orderedToExport, out var allSourceFilesLocked);
                using var resourceLocks = await ResourceAccessCoordinator.Shared.AcquireManyAsync(lockKeys, cancellationToken)
                    .ConfigureAwait(false);
                using var ownedKeys = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(lockKeys.Select(static k => k.Key));

                summary = ExportAssetsBatchCoreInternal(
                    orderedToExport,
                    mode,
                    savePath!,
                    _host.PostLoadingProgress,
                    sourceFilesLocked: allSourceFilesLocked && !assetsManager.LazyLoading && mode != ExportMode.Convert,
                    cancellationToken: cancellationToken);
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: "Export cancelled.", wasCancelled: true);
            opScope?.MarkCancelled("Export cancelled.");
            _host.StatusUpdate("Export cancelled.");
            return;
        }
        catch (Exception ex)
        {
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            var errorStatus = $"Error exporting assets: {compact}";
            if (!DiagnosticExceptionClassifier.IsRecorded(ex))
            {
                Logger.Error("Error exporting assets", ex);
            }
            if (manageVmState) exportState.FailForGeneration(vmGeneration, errorStatus);
            opScope?.Fail(ex, errorStatus);
            _host.StatusUpdate(errorStatus);
            return;
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }

        if (manageVmState && exportState.ActiveOperationGeneration == vmGeneration)
        {
            _validation.ApplyBulkExportOutcome(
                exportState,
                summary,
                savePath!,
                _host.GetLoggedErrors(),
                _host.StatusUpdate,
                out _);
        }

        if (summary.WasCancelled)
        {
            opScope?.MarkCancelled($"Export cancelled ({summary.Exported} exported).");
        }
        else
        {
            opScope?.Complete($"Exported {summary.Exported} asset(s) ({summary.Skipped} skipped, {summary.Failed} failed).");
        }

        if (_validation.ShouldOpenFolderAfterExport(_host.GetExportOptions(), summary.WasCancelled, summary.Exported, savePath))
        {
            OpenFolder(savePath!);
        }
    }

    public BulkExportSummary ExportAssetsBatchCore(
        IReadOnlyList<AssetItem> toExport,
        ExportMode mode,
        string savePath,
        Action<int>? uiProgressCallback = null,
        int maxDegreeOfParallelism = 0,
        int maxSourceFilesPerBatch = LazyAssetResolutionService.DefaultLazyExportBatchSourceFileLimit,
        long maxAssetBytesPerBatch = LazyAssetResolutionService.DefaultLazyExportBatchByteLimit,
        Action<LazyExportSourceBatch, int>? onBatchLoaded = null,
        CancellationToken cancellationToken = default) =>
        ExportAssetsBatchCoreInternal(
            toExport,
            mode,
            savePath,
            uiProgressCallback,
            sourceFilesLocked: false,
            maxDegreeOfParallelism,
            maxSourceFilesPerBatch,
            maxAssetBytesPerBatch,
            onBatchLoaded,
            cancellationToken);

    private BulkExportSummary ExportAssetsBatchCoreInternal(
        IReadOnlyList<AssetItem> toExport,
        ExportMode mode,
        string savePath,
        Action<int>? uiProgressCallback = null,
        bool sourceFilesLocked = false,
        int maxDegreeOfParallelism = 0,
        int maxSourceFilesPerBatch = LazyAssetResolutionService.DefaultLazyExportBatchSourceFileLimit,
        long maxAssetBytesPerBatch = LazyAssetResolutionService.DefaultLazyExportBatchByteLimit,
        Action<LazyExportSourceBatch, int>? onBatchLoaded = null,
        CancellationToken cancellationToken = default)
    {
        var batchOptions = _preparation.CreateBatchExportOptions(
            uiProgressCallback,
            maxDegreeOfParallelism,
            maxSourceFilesPerBatch,
            maxAssetBytesPerBatch,
            onBatchLoaded,
            sourceFilesLocked);

        return _exportService.ExportAssetsBatch(toExport, mode, savePath, batchOptions, cancellationToken);
    }

    public async Task ExportAnimatorWithSelectedAnimationClipsAsync(List<AssetItem> selectedAssets)
    {
        var validation = _validation.ValidateAnimationClipSelection(selectedAssets);
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        var initialResolution = BatchAnimationExportHelper.ResolveAssetListSelection(selectedAssets);
        var selectedExportRoot = await _host.PickExportFolderAsync("Select the save folder");
        if (!_validation.ValidateOutputFolder(selectedExportRoot).IsValid)
        {
            return;
        }

        _host.SaveExportFolder(selectedExportRoot!);
        var subfolderName = _presets.ResolveAnimatorSubfolderName(initialResolution.Kind);
        var exportPath = Path.Combine(selectedExportRoot!, subfolderName);
        Directory.CreateDirectory(exportPath);

        var targetDisplayName = initialResolution.PrimaryModelAsset?.Name ?? initialResolution.SuggestedBaseName;
        var exportState = _host.GetExportState();
        var exportOptions = _host.GetExportOptions();
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        using var opScope = TryBeginExportScope(
            "export.animator-clips",
            $"Export {targetDisplayName}",
            exportPath,
            capturedToken,
            new[] { ResourceAccessCoordinator.ExportDirectoryKey(exportPath) },
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            ExportOperationMode.Animator,
            100,
            exportPath,
            $"Exporting {targetDisplayName} with {initialResolution.SelectedClipAssets.Count} AnimationClip(s)...",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        if (!manageVmState && opScope == null)
        {
            _activeExportToken.Value = previousToken;
            _host.StatusUpdate("Another export operation is already in progress.");
            return;
        }
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var cancellationToken = linkedCts.Token;

        void ReportStage(int percent, string stageText)
        {
            if (manageVmState) exportState.ReportStageProgressForGeneration(vmGeneration, percent, stageText);
            opScope?.ReportProgress(percent, stageText);
            _host.StatusUpdate(stageText);
        }

        ReportStage(5, $"Exporting {targetDisplayName} with {initialResolution.SelectedClipAssets.Count} AnimationClip(s)...");
        var exportErrors = new List<string>();
        Exception? failureException = null;
        var currentExportPath = Path.Combine(exportPath, "export-current.txt");
        bool success = false;
        string? exportedPrimaryFile = null;
        var exportedFiles = new List<string>();

        try
        {
            await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                try
                {
                    await GlobalWorkloadCoordinator.Default.RunAsync(BackgroundExportWorkload, async ct =>
                    {
                        var lockKeys = BuildExportResourceLocks(outputFilePath: null, outputDirectoryPath: exportPath, selectedAssets, out _);
                        using var resourceLocks = await ResourceAccessCoordinator.Shared.AcquireManyAsync(lockKeys, ct)
                            .ConfigureAwait(false);
                        using var ownedKeys = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(lockKeys.Select(static k => k.Key));
                        try
                        {
                            var trackItem = initialResolution.PrimaryModelAsset ?? initialResolution.SelectedClipAssets.FirstOrDefault();
                            if (trackItem != null)
                            {
                                _validation.WriteCurrentExportMarker(currentExportPath, trackItem, 1, 1);
                            }

                            success = ExportSelectionWithAnimationClipsCore(
                                selectedAssets,
                                exportPath,
                                exportOptions,
                                ReportStage,
                                out exportedPrimaryFile,
                                out var errorMsg,
                                exportedFiles);
                            if (!success && !string.IsNullOrWhiteSpace(errorMsg))
                            {
                                exportErrors.Add(errorMsg);
                            }
                        }
                        finally
                        {
                            _validation.ClearCurrentExport(exportPath);
                        }
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    exportErrors.Add("Export cancelled.");
                }
                catch (Exception ex)
                {
                    failureException = ex;
                    var error = $"Export Model+AnimationClips:{targetDisplayName} error";
                    var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                    var recordedInHostLog = false;
                    if (!DiagnosticExceptionClassifier.IsRecorded(ex))
                    {
                        var loggedCountBefore = GetHostLoggedErrorCount();
                        using (GUILogger.SuppressInteractivePresentation())
                        {
                            Logger.Error(error, ex);
                        }
                        DiagnosticExceptionClassifier.MarkRecorded(ex);
                        recordedInHostLog = GetHostLoggedErrorCount() > loggedCountBefore;
                    }
                    if (!recordedInHostLog)
                    {
                        exportErrors.Add($"{error}{Environment.NewLine}{DiagnosticExceptionClassifier.FormatExceptionDetails(ex)}");
                    }
                    _host.StatusUpdate($"Error exporting {targetDisplayName}: {compact}");
                }
            });
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }

        var errorReportPath = _validation.WriteErrorReport(exportPath, exportErrors, _host.GetLoggedErrors());

        if (success)
        {
            var status = _validation.FormatAnimatorClipsSuccessStatus(exportedPrimaryFile, targetDisplayName, exportedFiles.Count);
            if (manageVmState)
            {
                exportState.ReportStageProgressForGeneration(vmGeneration, 100, status);
                exportState.CompleteForGeneration(vmGeneration, Math.Max(1, exportedFiles.Count), statusText: status, errorLogPath: errorReportPath);
            }
            opScope?.Complete(status);
            _host.StatusUpdate(status);
            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(exportPath);
            }
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            var status = "Animator export cancelled.";
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: status, wasCancelled: true);
            opScope?.MarkCancelled(status);
            _host.StatusUpdate(status);
        }
        else
        {
            var status = _validation.FormatAnimatorClipsFailureStatus(errorReportPath);
            if (manageVmState) exportState.FailForGeneration(vmGeneration, status, errorReportPath);
            if (failureException != null)
            {
                opScope?.Fail(failureException, status);
            }
            else
            {
                opScope?.Fail(status, errorReportPath);
            }
            _host.StatusUpdate(status);
        }
    }

    public bool ExportSelectionWithAnimationClipsCore(
        IReadOnlyList<AssetItem> selectedAssets,
        string exportDirectoryOrFilePath,
        ExportOptionsState? optionsOverride,
        Action<int, string>? reportStage,
        out string? exportedPrimaryFilePath,
        out string? errorMessage,
        List<string>? exportedFilePaths = null)
    {
        exportedPrimaryFilePath = null;
        errorMessage = null;

        if (!BatchAnimationExportHelper.CanExportSelectionWithAnimationClips(selectedAssets))
        {
            errorMessage = "Selection does not contain any AnimationClips or valid model targets.";
            return false;
        }

        var assetsManager = _host.GetAssetsManager();
        using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
        using var textureResolverScope = ModelConverter.PushTextureResolver(_preparation.ResolveTextureForModelConverter);
        using var compositeBakerScope = _preparation.PushCompositeAlbedoBakerScope();

        reportStage?.Invoke(10, "Loading selected assets...");
        _host.EnsureLazyAssetsLoadedForExport(selectedAssets.Where(static x => x != null).ToList());

        var resolution = BatchAnimationExportHelper.ResolveAssetListSelection(selectedAssets);
        if (!resolution.IsValid || resolution.SelectedClips.Count == 0)
        {
            errorMessage = "Failed to materialize selected AnimationClips.";
            return false;
        }

        var clips = resolution.SelectedClips.ToArray();
        var effectiveOptions = _presets.PrepareAnimationExportOptions(_host.GetExportOptions(), optionsOverride);

        string ResolveExportFilePath(string? baseName)
            => _presets.ResolveExportFilePath(exportDirectoryOrFilePath, baseName, resolution.SuggestedBaseName, effectiveOptions);

        var selectedTopGameObjects = SceneGlbExporter.GetTopLevelGameObjects(resolution.SelectedGameObjects);

        switch (resolution.Kind)
        {
            case BatchAnimationSelectionKind.ExplicitAnimator when resolution.Animator != null:
            {
                var animator = resolution.Animator;
                var baseName = resolution.PrimaryModelAsset?.Name ?? resolution.SuggestedBaseName;
                if (_preparation.TryFindModelGroupForAnimator(animator, out var animGroup, out var animGroupParts)
                    && animGroup != null
                    && animGroupParts.Count > 0)
                {
                    var groupBaseName = !string.IsNullOrWhiteSpace(animGroup.GroupName) ? animGroup.GroupName : baseName;
                    var groupFile = ResolveExportFilePath(groupBaseName);
                    if (ExportResolvedPreviewModelGroup(animGroup, animGroupParts, fallbackAvatar: null, clips, groupFile, reportStage: reportStage, optionsOverride: effectiveOptions, exportedFilePaths: exportedFilePaths))
                    {
                        exportedPrimaryFilePath = groupFile;
                        return true;
                    }
                }

                Avatar? animAvatar = null;
                animator.m_Avatar?.TryGet(out animAvatar);
                if (animAvatar != null
                    && _preparation.TryBuildEagerModelGroupForAvatar(animAvatar, out var eagerAvName, out var eagerAvRoot, out var eagerAvMeshes, out var eagerAvRenderers)
                    && eagerAvMeshes.Count > 0)
                {
                    var eagerFile = ResolveExportFilePath(!string.IsNullOrWhiteSpace(eagerAvName) ? eagerAvName : baseName);
                    if (ExportEagerModelGroupWithMaterials(eagerAvName, eagerAvRoot, eagerAvMeshes, eagerAvRenderers, animAvatar, clips, eagerFile, effectiveOptions, reportStage, exportedFilePaths))
                    {
                        exportedPrimaryFilePath = eagerFile;
                        return true;
                    }
                }

                var exportFile = ResolveExportFilePath(baseName);
                _preparation.HydrateAnimatorHierarchyMaterialsForExport(animator, selectedTopGameObjects);
                reportStage?.Invoke(65, $"Converting {baseName} with {clips.Length} animation(s)...");
                using var convert = selectedTopGameObjects.Count > 0
                    ? new ModelConverter(baseName, selectedTopGameObjects, effectiveOptions.ConvertTextureFormat, clips)
                    : new ModelConverter(animator, effectiveOptions.ConvertTextureFormat, clips);

                if (convert.MeshList.Count == 0 && animAvatar != null)
                {
                    var avatarMeshes = _host.FindMeshesForAvatar(animAvatar);
                    if (avatarMeshes.Count > 0)
                    {
                        var renderers = avatarMeshes
                            .Select(m => (Renderer?)(_host.FindSkinnedRendererForAvatarMesh(animAvatar, m) ?? _preparation.FindSingleRendererForMeshForExport(m)))
                            .ToList();
                        if (ExportEagerModelGroupWithMaterials(baseName, eagerRoot: null, avatarMeshes, renderers, animAvatar, clips, exportFile, effectiveOptions, reportStage, exportedFilePaths))
                        {
                            exportedPrimaryFilePath = exportFile;
                            return true;
                        }
                    }
                }

                reportStage?.Invoke(85, $"Writing {Path.GetFileName(exportFile)}...");
                AssetExportService.ExportModel(convert, exportFile, effectiveOptions, exportedFilePaths: exportedFilePaths);
                exportedPrimaryFilePath = exportFile;
                return true;
            }

            case BatchAnimationSelectionKind.ExplicitAvatar when resolution.Avatar != null:
            {
                var avatar = resolution.Avatar;
                var exportFile = ResolveExportFilePath(avatar.m_Name ?? resolution.SuggestedBaseName);
                if (ExportPreviewAvatarRigCore(avatar, clips, exportFile, reportStage, effectiveOptions, exportedFilePaths))
                {
                    exportedPrimaryFilePath = exportFile;
                    return true;
                }
                errorMessage = $"Could not resolve rigged meshes or skeleton for Avatar '{avatar.m_Name}'.";
                return false;
            }

            case BatchAnimationSelectionKind.ExplicitSkinnedMeshRenderer when resolution.SkinnedMeshRenderer != null:
            case BatchAnimationSelectionKind.ExplicitMesh when resolution.PrimaryMesh != null:
            {
                var primaryMesh = resolution.PrimaryMesh;
                var smr = resolution.SkinnedMeshRenderer;
                if (primaryMesh == null && smr?.m_Mesh != null)
                {
                    smr.m_Mesh.TryGet(out primaryMesh);
                }

                if (primaryMesh == null)
                {
                    errorMessage = "Could not resolve Mesh for export.";
                    return false;
                }

                var avatar = resolution.Avatar ?? _host.FindBestAvatarForMesh(primaryMesh);
                if (avatar == null)
                {
                    avatar = _preparation.TryResolveAvatarFromClipsOrHierarchy(clips, resolution.PrimaryModelAsset, resolution.RootGameObject);
                }

                if (_preparation.TryFindModelGroupForMesh(primaryMesh, out var meshGroup, out var meshGroupParts)
                    && meshGroup != null
                    && meshGroupParts.Count > 0)
                {
                    var groupFile = ResolveExportFilePath(!string.IsNullOrWhiteSpace(meshGroup.GroupName) ? meshGroup.GroupName : resolution.SuggestedBaseName);
                    if (ExportResolvedPreviewModelGroup(meshGroup, meshGroupParts, avatar, clips, groupFile, reportStage: reportStage, optionsOverride: effectiveOptions, exportedFilePaths: exportedFilePaths))
                    {
                        exportedPrimaryFilePath = groupFile;
                        return true;
                    }
                }

                if (_preparation.TryBuildEagerModelGroupForMesh(primaryMesh, out var eagerName, out var eagerRoot, out var eagerMeshes, out var eagerRenderers, out var eagerAvatar)
                    && eagerMeshes.Count > 0)
                {
                    var eagerFile = ResolveExportFilePath(!string.IsNullOrWhiteSpace(eagerName) ? eagerName : resolution.SuggestedBaseName);
                    if (ExportEagerModelGroupWithMaterials(eagerName, eagerRoot, eagerMeshes, eagerRenderers, eagerAvatar ?? avatar, clips, eagerFile, effectiveOptions, reportStage, exportedFilePaths))
                    {
                        exportedPrimaryFilePath = eagerFile;
                        return true;
                    }
                }

                if (resolution.SelectedMeshes.Count > 1)
                {
                    var multiMeshes = resolution.SelectedMeshes.ToList();
                    var multiRenderers = multiMeshes
                        .Select(m => (Renderer?)(_host.FindSkinnedRendererForAvatarMesh(avatar, m) ?? _preparation.FindSingleRendererForMeshForExport(m)))
                        .ToList();
                    var multiFile = ResolveExportFilePath(resolution.SuggestedBaseName);
                    if (ExportEagerModelGroupWithMaterials(resolution.SuggestedBaseName, resolution.RootGameObject, multiMeshes, multiRenderers, avatar, clips, multiFile, effectiveOptions, reportStage, exportedFilePaths))
                    {
                        exportedPrimaryFilePath = multiFile;
                        return true;
                    }
                }

                var singleFile = ResolveExportFilePath(primaryMesh.m_Name ?? resolution.SuggestedBaseName);
                if (ExportPreviewSingleMeshCore(primaryMesh, avatar, clips, singleFile, out var actualSingleFile, reportStage, effectiveOptions, exportedFilePaths, explicitRenderer: smr))
                {
                    exportedPrimaryFilePath = actualSingleFile;
                    return true;
                }

                errorMessage = $"Failed to export mesh '{primaryMesh.m_Name}' with selected AnimationClips.";
                return false;
            }

            case BatchAnimationSelectionKind.ExplicitGameObject when resolution.RootGameObject != null || selectedTopGameObjects.Count > 0:
            {
                var rootGo = resolution.RootGameObject ?? selectedTopGameObjects[0];
                var baseName = !string.IsNullOrWhiteSpace(rootGo.m_Name) ? rootGo.m_Name : resolution.SuggestedBaseName;
                var animator = resolution.PrimaryModelAsset != null
                    ? ExportPreparationService.FindAnimatorForModelExport(resolution.PrimaryModelAsset)
                    : rootGo.m_Animator;

                if (animator != null
                    && _preparation.TryFindModelGroupForAnimator(animator, out var goAnimGroup, out var goAnimGroupParts)
                    && goAnimGroup != null
                    && goAnimGroupParts.Count > 0)
                {
                    var groupFile = ResolveExportFilePath(!string.IsNullOrWhiteSpace(goAnimGroup.GroupName) ? goAnimGroup.GroupName : baseName);
                    if (ExportResolvedPreviewModelGroup(goAnimGroup, goAnimGroupParts, resolution.Avatar, clips, groupFile, reportStage: reportStage, optionsOverride: effectiveOptions, exportedFilePaths: exportedFilePaths))
                    {
                        exportedPrimaryFilePath = groupFile;
                        return true;
                    }
                }

                var subMeshes = new List<Mesh>();
                var subRenderers = new List<Renderer>();
                foreach (var go in selectedTopGameObjects.Count > 0 ? selectedTopGameObjects : new List<GameObject> { rootGo })
                {
                    AssetExportService.CollectSubtreeMeshesAndRenderers(go, subMeshes, subRenderers);
                }

                if (subMeshes.Count > 0)
                {
                    if (_preparation.TryFindModelGroupForMesh(subMeshes[0], out var goMeshGroup, out var goMeshParts)
                        && goMeshGroup != null
                        && goMeshParts.Count > 0)
                    {
                        var groupFile = ResolveExportFilePath(!string.IsNullOrWhiteSpace(goMeshGroup.GroupName) ? goMeshGroup.GroupName : baseName);
                        if (ExportResolvedPreviewModelGroup(goMeshGroup, goMeshParts, resolution.Avatar, clips, groupFile, reportStage: reportStage, optionsOverride: effectiveOptions, exportedFilePaths: exportedFilePaths))
                        {
                            exportedPrimaryFilePath = groupFile;
                            return true;
                        }
                    }

                    var avatar = resolution.Avatar ?? _preparation.TryResolveAvatarFromClipsOrHierarchy(clips, resolution.PrimaryModelAsset, rootGo);
                    var goFile = ResolveExportFilePath(baseName);
                    if (ExportEagerModelGroupWithMaterials(baseName, rootGo, subMeshes, subRenderers, avatar, clips, goFile, effectiveOptions, reportStage, exportedFilePaths))
                    {
                        exportedPrimaryFilePath = goFile;
                        return true;
                    }
                }

                var fallbackGoFile = ResolveExportFilePath(baseName);
                using var goConvert = selectedTopGameObjects.Count > 1
                    ? new ModelConverter(baseName, selectedTopGameObjects, effectiveOptions.ConvertTextureFormat, clips)
                    : new ModelConverter(rootGo, effectiveOptions.ConvertTextureFormat, clips);
                if (goConvert.MeshList.Count > 0)
                {
                    AssetExportService.ExportModel(goConvert, fallbackGoFile, effectiveOptions, exportedFilePaths: exportedFilePaths);
                    exportedPrimaryFilePath = fallbackGoFile;
                    return true;
                }

                errorMessage = $"GameObject '{baseName}' contains no exportable meshes.";
                return false;
            }

            case BatchAnimationSelectionKind.ClipsOnly:
            {
                reportStage?.Invoke(15, $"Resolving character model for {clips.Length} AnimationClip(s)...");
                var sharedCandidate = BatchAnimationExportHelper.SelectSharedPreviewCandidateForClips(
                    clips,
                    clip => _host.BuildAnimationClipPreviewCandidates(clip, _host.GetCurrentPreviewAvatar(), _host.GetCurrentPreviewMesh()),
                    _host.IsAnimationClipCompatibleWithAvatar,
                    _host.IsAnimationClipCompatibleWithMesh);

                var resolvedCandidate = _host.ResolveAnimationClipPreviewCandidate(sharedCandidate, true);
                if (resolvedCandidate != null)
                {
                    var groupMeshes = resolvedCandidate.IsModelGroup
                        ? _host.ResolveModelGroupMeshesForPreview(resolvedCandidate, CurrentExportCancellationToken)
                        : resolvedCandidate.ModelGroupMeshes;
                    var groupTransforms = resolvedCandidate.IsModelGroup
                        ? _host.ResolveModelGroupTransformsForPreview(resolvedCandidate, groupMeshes.Count)
                        : resolvedCandidate.ModelGroupTransforms;
                    var primaryMesh = resolvedCandidate.Mesh ?? groupMeshes.FirstOrDefault();
                    var avatar = resolvedCandidate.Avatar ?? (primaryMesh != null ? _host.FindBestAvatarForMesh(primaryMesh) : null);

                    var hasMultiGroup = resolvedCandidate.IsModelGroup
                        || groupMeshes.Count > 1
                        || resolvedCandidate.ModelGroupMeshInfos.Count > 1
                        || resolvedCandidate.ModelGroupMeshIds.Count > 1;

                    var candidateBaseName = !string.IsNullOrWhiteSpace(resolvedCandidate.ModelGroupName)
                        ? resolvedCandidate.ModelGroupName
                        : !string.IsNullOrWhiteSpace(primaryMesh?.m_Name)
                            ? primaryMesh!.m_Name
                            : !string.IsNullOrWhiteSpace(avatar?.m_Name)
                                ? avatar!.m_Name
                                : resolution.SuggestedBaseName;

                    var target = new PreviewModelExportTarget
                    {
                        Kind = hasMultiGroup ? PreviewModelExportKind.AnimatedModelGroup : PreviewModelExportKind.AnimatedSingleMesh,
                        SuggestedBaseName = candidateBaseName,
                        ExportFullModelGroup = true,
                        ModelGroupId = resolvedCandidate.ModelGroupId,
                        ModelGroupName = resolvedCandidate.ModelGroupName,
                        PrimaryMesh = primaryMesh,
                        Avatar = avatar,
                        AnimationClip = clips[0],
                        CandidateMeshes = groupMeshes,
                        CandidateMeshInfos = resolvedCandidate.ModelGroupMeshInfos,
                        CandidateTransforms = groupTransforms
                    };

                    var exportFile = ResolveExportFilePath(candidateBaseName);
                    if (ExportPreviewModelTargetCore(target, clips, preferFullModelGroup: true, exportFile, out var actualFile, reportStage, effectiveOptions, exportedFilePaths))
                    {
                        exportedPrimaryFilePath = actualFile;
                        return true;
                    }
                }

                var fallbackAvatar = _preparation.TryResolveAvatarFromClipsOrHierarchy(clips, null, null);
                if (fallbackAvatar != null)
                {
                    var exportFile = ResolveExportFilePath(fallbackAvatar.m_Name ?? resolution.SuggestedBaseName);
                    if (ExportPreviewAvatarRigCore(fallbackAvatar, clips, exportFile, reportStage, effectiveOptions, exportedFilePaths))
                    {
                        exportedPrimaryFilePath = exportFile;
                        return true;
                    }
                }

                var fallbackMesh = _preparation.TryFindCompatibleMeshForClipsInLoadedFiles(clips);
                if (fallbackMesh != null)
                {
                    var exportFile = ResolveExportFilePath(fallbackMesh.m_Name ?? resolution.SuggestedBaseName);
                    if (ExportPreviewSingleMeshCore(fallbackMesh, fallbackAvatar, clips, exportFile, out var actualFile, reportStage, effectiveOptions, exportedFilePaths))
                    {
                        exportedPrimaryFilePath = actualFile;
                        return true;
                    }
                }

                errorMessage = "Could not resolve a compatible character ModelGroup, Avatar, or Mesh for the selected AnimationClips.";
                return false;
            }
        }

        errorMessage = "No valid model target resolved for export.";
        return false;
    }

    public bool ExportEagerModelGroupWithMaterials(
        string groupName,
        GameObject? eagerRoot,
        IReadOnlyList<Mesh> meshes,
        IReadOnlyList<Renderer?>? renderers,
        Avatar? avatar,
        AnimationClip[]? clips,
        string exportFile,
        ExportOptionsState effectiveOptions,
        Action<int, string>? reportStage = null,
        List<string>? exportedFilePaths = null)
    {
        if (meshes.Count == 0 && eagerRoot == null)
        {
            return false;
        }

        var visitedMaterials = new HashSet<Material>();
        var visitedTextures = new HashSet<string>(StringComparer.Ordinal);
        var partMaterials = new List<IReadOnlyList<Material>>(meshes.Count);
        var partNames = new List<string>(meshes.Count);
        var resolvedRenderers = new List<Renderer>(meshes.Count);

        for (var i = 0; i < meshes.Count; i++)
        {
            var pct = 20 + (int)((i + 1) * 35.0 / Math.Max(1, meshes.Count));
            reportStage?.Invoke(pct, $"Preparing part {i + 1}/{meshes.Count}...");

            var mesh = meshes[i];
            var renderer = (renderers != null && i < renderers.Count ? renderers[i] : null)
                ?? _host.FindSkinnedRendererForAvatarMesh(avatar, mesh)
                ?? _preparation.FindSingleRendererForMeshForExport(mesh);

            var mats = _preparation.ResolveExportMaterialsForPart(mesh, renderer, visitedMaterials, visitedTextures);
            resolvedRenderers.Add(renderer!);
            partMaterials.Add(mats.Where(static m => m != null).Cast<Material>().ToList());

            string? goName = null;
            if (renderer?.m_GameObject != null && renderer.m_GameObject.TryGet(out var rGo))
            {
                goName = rGo?.m_Name;
            }
            partNames.Add(!string.IsNullOrWhiteSpace(goName) ? goName! : (mesh.m_Name ?? $"Part_{i}"));
        }

        reportStage?.Invoke(65, $"Converting {meshes.Count} part(s) & {clips?.Length ?? 0} animation(s)...");
        using var convert = ModelConverter.CreateFromModelGroup(
            groupName,
            eagerRoot,
            meshes,
            resolvedRenderers,
            avatar,
            clips,
            effectiveOptions.ConvertTextureFormat,
            combineMeshes: false,
            partTransforms: null,
            partMaterials: partMaterials,
            partNames: partNames,
            textureResolver: _preparation.ResolveTextureForModelConverter);

        if (convert.MeshList.Count == 0)
        {
            return false;
        }

        reportStage?.Invoke(85, $"Writing {Path.GetFileName(exportFile)}...");
        AssetExportService.ExportModel(convert, exportFile, effectiveOptions, exportedFilePaths: exportedFilePaths);
        return true;
    }

    public async Task ExportAllObjectsSplitAsync()
    {
        var sceneTreeNodes = _host.GetSceneTreeNodes();
        var validation = _validation.ValidateSceneNodesForSplitExport(sceneTreeNodes);
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        var candidateNodes = sceneTreeNodes
            .SelectMany(static x => x.Children.Count > 0 ? (IEnumerable<GameObjectNode>)x.Children : [x])
            .Where(static n => n != null && !n.IsPlaceholder)
            .ToList();

        if (candidateNodes.Any(n => n.GameObject == null || _host.NodeSubtreeHasUnhydratedCachedNodes(n)))
        {
            _host.StatusUpdate("Loading scene objects for export...");
            candidateNodes = await Task.Run(() => _preparation.HydrateSelectedNodesForSplitExport(candidateNodes));
            if (_host.GetIsSessionClosingOrClosed())
            {
                return;
            }
        }

        if (candidateNodes.Count == 0)
        {
            _host.StatusUpdate("No Objects available for export");
            return;
        }

        var savePath = await _host.PickExportFolderAsync("Select the save folder");
        if (!_validation.ValidateOutputFolder(savePath).IsValid)
        {
            return;
        }

        _host.SaveExportFolder(savePath!);
        await ExportSplitObjectsAsync(savePath!, candidateNodes, null, createObjectFolders: true);
    }

    public async Task ExportSelectedObjectsSplitAsync(bool includeAnimations)
    {
        var selectedNodes = _preparation.ResolveSelectedSceneHierarchyNodes();
        if (selectedNodes.Count == 0)
        {
            if (_host.HasActiveScene3DSelection())
            {
                await _host.ExportActiveScene3DSelectionAsync();
                return;
            }

            _host.StatusUpdate("No Object selected for export.");
            return;
        }

        if (selectedNodes.Any(n => n.GameObject == null || _host.NodeSubtreeHasUnhydratedCachedNodes(n)))
        {
            _host.StatusUpdate("Loading selected objects for export...");
            selectedNodes = await Task.Run(() => _preparation.HydrateSelectedNodesForSplitExport(selectedNodes));
            if (_host.GetIsSessionClosingOrClosed())
            {
                return;
            }
        }

        if (selectedNodes.Count == 0)
        {
            _host.StatusUpdate("No Object selected for export.");
            return;
        }

        var savePath = await _host.PickExportFolderAsync("Select the save folder");
        if (!_validation.ValidateOutputFolder(savePath).IsValid)
        {
            return;
        }

        _host.SaveExportFolder(savePath!);
        var exportPath = Path.Combine(savePath!, "GameObject");
        Directory.CreateDirectory(exportPath);
        await ExportSplitObjectsAsync(
            exportPath,
            selectedNodes,
            includeAnimations ? _preparation.GetSelectedAnimationClips() : null,
            createObjectFolders: false);
    }

    public async Task ExportSelectedObjectsMergeAsync(bool includeAnimations)
    {
        var selectedNodes = _preparation.ResolveSelectedSceneHierarchyNodes();
        if (selectedNodes.Count == 0)
        {
            if (_host.HasActiveScene3DSelection())
            {
                await _host.ExportActiveScene3DSelectionAsync();
                return;
            }

            _host.StatusUpdate("No Object selected for export.");
            return;
        }

        if (selectedNodes.Any(n => n.GameObject == null || _host.NodeSubtreeHasUnhydratedCachedNodes(n)))
        {
            _host.StatusUpdate("Loading selected objects for export...");
        }

        var gameObjects = await Task.Run(() => _preparation.HydrateSelectedGameObjectNodesForExport(selectedNodes));
        if (_host.GetIsSessionClosingOrClosed())
        {
            return;
        }

        var validation = _validation.ValidateGameObjectsForMergeExport(gameObjects);
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        var exportOptions = _host.GetExportOptions();
        var modelExt = AssetExportService.GetModelFileExtension(exportOptions);
        var suggestedName = ExportPreparationService.FixFileName(gameObjects[0].m_Name) + " (merge)" + modelExt;
        var exportFile = await _host.PickSaveModelAsync("Save merged model", suggestedName);
        if (!_validation.ValidateOutputFilePath(exportFile).IsValid)
        {
            return;
        }

        var exportFolder = Path.GetDirectoryName(exportFile);
        if (!string.IsNullOrEmpty(exportFolder))
        {
            _host.SaveExportFolder(exportFolder);
        }

        var clips = includeAnimations ? _preparation.GetSelectedAnimationClips() : null;
        var exportState = _host.GetExportState();
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        var capturedToken = CaptureExportExecutionToken?.Invoke() ?? ExecutionContextToken.Empty;
        var sourceFiles = new List<SerializedFile?>();
        foreach (var go in gameObjects)
        {
            if (go?.assetsFile != null)
            {
                sourceFiles.Add(go.assetsFile);
            }
        }
        if (clips != null)
        {
            foreach (var clip in clips)
            {
                if (clip?.assetsFile != null)
                {
                    sourceFiles.Add(clip.assetsFile);
                }
            }
        }

        var resourceLocks = BuildExportResourceLocks(
            outputFilePath: exportFile,
            outputDirectoryPath: exportFolder,
            sourceAssets: null,
            allSourceFilesLocked: out _,
            sourceFiles: sourceFiles);
        using var opScope = TryBeginExportScope(
            "export.merged-model",
            $"Export {Path.GetFileName(exportFile)}",
            exportFile,
            capturedToken,
            resourceLocks.Select(static l => l.Key).ToArray(),
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            ExportOperationMode.SplitObjects,
            1,
            exportFolder,
            $"Exporting {Path.GetFileName(exportFile)}",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var ctsToken = linkedCts.Token;
        _host.StatusUpdate($"Exporting {Path.GetFileName(exportFile)}");

        var exportErrors = new List<string>();
        Exception? failureException = null;
        bool success = false;
        bool wasCancelled = false;
        var assetsManager = _host.GetAssetsManager();

        await Task.Run(async () =>
        {
            using var ctScope = PushActiveExportCancellationToken(ctsToken);
            var markerWritten = false;
            try
            {
                await GlobalWorkloadCoordinator.Default.RunAsync(BackgroundExportWorkload, async ct =>
                {
                    using var resourceLease = await ResourceAccessCoordinator.Shared.AcquireManyAsync(
                        resourceLocks,
                        ct).ConfigureAwait(false);
                    using var ownedKeys = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(
                        resourceLocks.Select(static l => l.Key));
                    ct.ThrowIfCancellationRequested();

                    using var exportMemoryScope = _host.BeginSceneExportMemoryScope();
                    using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                    using var textureResolverScope = ModelConverter.PushTextureResolver(_preparation.ResolveTextureForModelConverter);
                    using var compositeBakerScope = _preparation.PushCompositeAlbedoBakerScope(ct);

                    _validation.WriteMergedModelCurrentExportMarker(exportFolder, exportFile!, gameObjects.Count);
                    markerWritten = true;

                    var seedFiles = _preparation.CollectSeedFilesAndLinkComponents(gameObjects);
                    var resolverHandle = _host.CreateSceneExportResolverHandle();
                    try
                    {
                        using var convert = clips != null
                            ? (gameObjects.Count == 1
                                ? _preparation.CreateModelConverter(
                                    gameObjects[0],
                                    clips,
                                    meshResolver: resolverHandle.ResolveMesh,
                                    materialResolver: resolverHandle.ResolveMaterial)
                                : _preparation.CreateModelConverter(
                                    Path.GetFileNameWithoutExtension(exportFile!),
                                    gameObjects,
                                    clips,
                                    meshResolver: resolverHandle.ResolveMesh,
                                    materialResolver: resolverHandle.ResolveMaterial))
                            : _preparation.BuildMergedObjectsSceneModelConverter(
                                Path.GetFileNameWithoutExtension(exportFile!),
                                gameObjects,
                                resolverHandle.ResolveMesh,
                                resolverHandle.ResolveMaterial,
                                ct);
                        ct.ThrowIfCancellationRequested();
                        SceneGlbExporter.ReleaseProcessedSceneMeshes(gameObjects, seedFiles);
                        resolverHandle.Clear();
                        SkiaSharp.SKGraphics.PurgeAllCaches();
                        ExportFbx(convert, exportFile!);
                        success = true;
                    }
                    finally
                    {
                        resolverHandle.Clear();
                        exportMemoryScope.ReleaseExportOnlyDependencyFiles(seedFiles);
                        SkiaSharp.SKGraphics.PurgeAllCaches();
                    }
                }, ctsToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ctsToken.IsCancellationRequested)
            {
                wasCancelled = true;
            }
            catch (Exception ex)
            {
                failureException = ex;
                var error = $"Export Model:{Path.GetFileName(exportFile)} error";
                var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                var recordedInHostLog = false;
                if (!DiagnosticExceptionClassifier.IsRecorded(ex))
                {
                    var loggedCountBefore = GetHostLoggedErrorCount();
                    using (GUILogger.SuppressInteractivePresentation())
                    {
                        Logger.Error(error, ex);
                    }
                    DiagnosticExceptionClassifier.MarkRecorded(ex);
                    recordedInHostLog = GetHostLoggedErrorCount() > loggedCountBefore;
                }
                if (!recordedInHostLog)
                {
                    exportErrors.Add($"{error}{Environment.NewLine}{DiagnosticExceptionClassifier.FormatExceptionDetails(ex)}");
                }
                _host.StatusUpdate($"Error exporting merged model: {compact}");
            }
            finally
            {
                if (markerWritten)
                {
                    _validation.ClearCurrentExport(exportFolder);
                }
            }
        });

        var reportPath = exportFolder ?? "";
        var errorReportPath = _validation.WriteErrorReport(reportPath, exportErrors, _host.GetLoggedErrors());

        _host.SetProgressBarValue(100);
        if (wasCancelled)
        {
            const string cancelStatus = "Merged model export cancelled.";
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: cancelStatus, wasCancelled: true, errorLogPath: errorReportPath);
            opScope?.MarkCancelled(cancelStatus);
            _host.StatusUpdate(cancelStatus);
        }
        else if (success)
        {
            var status = _validation.FormatMergedModelSuccessStatus(exportFile!);
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 1, statusText: status, errorLogPath: errorReportPath);
            opScope?.Complete(status);
            _host.StatusUpdate(status);
            if (exportOptions.OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                OpenFolder(exportFolder);
            }
        }
        else
        {
            var status = _validation.FormatMergedModelFailureStatus(errorReportPath);
            if (manageVmState) exportState.FailForGeneration(vmGeneration, status, errorReportPath);
            if (failureException != null)
            {
                opScope?.Fail(failureException, status);
            }
            else
            {
                opScope?.Fail(status, errorReportPath);
            }
            _host.StatusUpdate(status);
        }
    }

    public async Task ExportSplitObjectsAsync(
        string exportRoot,
        List<GameObjectNode> nodes,
        AnimationClip[]? clips,
        bool createObjectFolders)
    {
        var exportNodes = nodes
            .Where(static node => node.GameObject != null)
            .Where(ExportPreparationService.HasModelContent)
            .ToList();
        if (exportNodes.Count == 0)
        {
            _host.StatusUpdate("No Objects available for export");
            return;
        }

        Directory.CreateDirectory(exportRoot);
        var exportState = _host.GetExportState();
        var exportOptions = _host.GetExportOptions();
        var assetsManager = _host.GetAssetsManager();
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        using var opScope = TryBeginExportScope(
            "export.split-objects",
            "Export Split Objects",
            exportRoot,
            capturedToken,
            new[] { ResourceAccessCoordinator.ExportDirectoryKey(exportRoot) },
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            ExportOperationMode.SplitObjects,
            exportNodes.Count,
            exportRoot,
            $"Exporting {exportNodes.Count} objects...",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        if (!manageVmState && opScope == null)
        {
            _activeExportToken.Value = previousToken;
            _host.StatusUpdate("Another export operation is already in progress.");
            return;
        }
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var cancellationToken = linkedCts.Token;
        _host.StatusUpdate($"Exporting {exportNodes.Count} objects...");

        SplitObjectsExportSummary summary = default;
        try
        {
            summary = await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                using var dirLock = await ResourceAccessCoordinator.Shared.AcquireWriteAsync(
                    ResourceAccessCoordinator.ExportDirectoryKey(exportRoot),
                    cancellationToken).ConfigureAwait(false);
                using var exportMemoryScope = _host.BeginSceneExportMemoryScope();
                using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                using var textureResolverScope = ModelConverter.PushTextureResolver(_preparation.ResolveTextureForModelConverter);
                using var compositeBakerScope = _preparation.PushCompositeAlbedoBakerScope(cancellationToken);

                var seedFiles = new List<SerializedFile>();
                var seenSeedFiles = new HashSet<SerializedFile>();
                for (int i = 0; i < exportNodes.Count; i++)
                {
                    var go = exportNodes[i].GameObject;
                    if (go?.assetsFile != null && seenSeedFiles.Add(go.assetsFile))
                    {
                        _host.EnsureLocalHierarchyObjectsLoadedForFile(go.assetsFile, cancellationToken);
                        seedFiles.Add(go.assetsFile);
                    }
                }

                var sharedResolver = _host.CreateSceneExportResolverHandle();
                var resolverLock = new object();
                try
                {
                    return _exportService.ExportSplitObjects(
                        exportRoot,
                        exportNodes,
                        clips,
                        createObjectFolders,
                        exportOptions,
                        viewModel: manageVmState ? exportState : null,
                        uiProgressCallback: _host.PostProgressBarValue,
                        statusUpdate: _host.StatusUpdate,
                        cancellationToken: cancellationToken,
                        modelConverterFactory: (go, animClips, _) =>
                            _preparation.BuildSplitObjectModelConverter(
                                go,
                                animClips,
                                sharedResolver.ResolveMesh,
                                sharedResolver.ResolveMaterial,
                                resolverLock));
                }
                finally
                {
                    sharedResolver.Clear();
                    exportMemoryScope.ReleaseExportOnlyDependencyFiles(seedFiles);
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: "Object export cancelled.", wasCancelled: true);
            opScope?.MarkCancelled("Object export cancelled.");
            _host.StatusUpdate("Object export cancelled.");
            return;
        }
        catch (Exception ex)
        {
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            var errorStatus = $"Error exporting objects: {compact}";
            if (!DiagnosticExceptionClassifier.IsRecorded(ex))
            {
                Logger.Error("Error exporting split objects", ex);
            }
            if (manageVmState) exportState.FailForGeneration(vmGeneration, errorStatus);
            opScope?.Fail(ex, errorStatus);
            _host.StatusUpdate(errorStatus);
            return;
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }

        if (manageVmState && exportState.ActiveOperationGeneration == vmGeneration)
        {
            _validation.ApplySplitObjectsOutcome(
                exportState,
                summary,
                exportRoot,
                _host.GetLoggedErrors(),
                _host.StatusUpdate,
                out _);
        }

        if (summary.WasCancelled)
        {
            opScope?.MarkCancelled("Object export cancelled.");
        }
        else
        {
            opScope?.Complete($"Exported {summary.Exported} object(s).");
        }

        if (exportOptions.OpenAfterExport && !summary.WasCancelled)
        {
            OpenFolder(exportRoot);
        }
    }

    public async Task ExportPreviewModelAsync()
    {
        var exportState = _host.GetExportState();
        if (exportState.IsExporting)
        {
            return;
        }

        var target = PreviewModelExportHelper.ResolveExportTarget(
            _host.GetActivePreviewSurfaceKind(),
            _host.GetSelectedAssetItem(),
            _host.GetSelectedPreviewCandidate(),
            _host.GetCurrentPreviewMesh(),
            _host.GetCurrentPreviewAvatar(),
            _host.GetCurrentPreviewAnimationClip(),
            _host.GetShowFullModelGroup());

        var validation = _validation.ValidatePreviewModelTarget(target);
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        var exportOptions = _host.GetExportOptions();
        var suggestedName = target.BuildSuggestedFileName(exportOptions);
        var exportFile = await _host.PickSaveModelAsync("Export Model", suggestedName);
        if (!_validation.ValidateOutputFilePath(exportFile).IsValid)
        {
            return;
        }

        var exportFolder = Path.GetDirectoryName(exportFile);
        if (!string.IsNullOrEmpty(exportFolder))
        {
            _host.SaveExportFolder(exportFolder);
        }

        var fileDisplayName = Path.GetFileName(exportFile);
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        using var opScope = TryBeginExportScope(
            "export.preview-model",
            $"Export Model: {fileDisplayName}",
            exportFile,
            capturedToken,
            new[] { ResourceAccessCoordinator.ExportFileKey(exportFile!) },
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            ExportOperationMode.Animator,
            100,
            exportFolder,
            $"Preparing export: {fileDisplayName}...",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        if (!manageVmState && opScope == null)
        {
            _activeExportToken.Value = previousToken;
            _host.StatusUpdate("Another export operation is already in progress.");
            return;
        }
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var cancellationToken = linkedCts.Token;
        void ReportStage(int percent, string stageText)
        {
            if (manageVmState) exportState.ReportStageProgressForGeneration(vmGeneration, percent, stageText);
            opScope?.ReportProgress(percent, stageText);
            _host.StatusUpdate(stageText);
        }

        ReportStage(5, $"Preparing export: {fileDisplayName}...");

        bool success = false;
        string actualExportFile = exportFile!;
        string? errorMessage = null;
        Exception? failureException = null;
        var preferFullModelGroup = target.ExportFullModelGroup || _host.GetShowFullModelGroup();
        var assetsManager = _host.GetAssetsManager();
        var previewSourceAssets = target.SelectedAsset != null ? new[] { target.SelectedAsset } : null;
        var previewSourceFiles = CollectPreviewTargetSourceFiles(target);

        try
        {
            await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                try
                {
                    await GlobalWorkloadCoordinator.Default.RunAsync(BackgroundExportWorkload, async ct =>
                    {
                        var lockKeys = BuildExportResourceLocks(exportFile!, outputDirectoryPath: null, previewSourceAssets, out _, previewSourceFiles);
                        using var resourceLocks = await ResourceAccessCoordinator.Shared.AcquireManyAsync(lockKeys, ct)
                            .ConfigureAwait(false);
                        using var ownedKeys = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(lockKeys.Select(static k => k.Key));
                        using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                        using var textureResolverScope = ModelConverter.PushTextureResolver(_preparation.ResolveTextureForModelConverter);
                        using var compositeBakerScope = _preparation.PushCompositeAlbedoBakerScope(ct);

                        if (target.SelectedAsset != null && target.SelectedAsset.Asset == null)
                        {
                            ReportStage(10, $"Loading asset data for {target.SuggestedBaseName}...");
                            _host.EnsureLazyAssetsLoadedForExport(new List<AssetItem> { target.SelectedAsset });
                        }

                        AnimationClip[]? clipArg = target.AnimationClip != null
                            ? new[] { target.AnimationClip }
                            : (!exportOptions.ExportAnimations ? Array.Empty<AnimationClip>() : null);

                        success = ExportPreviewModelTargetCore(
                            target,
                            clipArg,
                            preferFullModelGroup,
                            exportFile!,
                            out actualExportFile,
                            ReportStage,
                            exportOptions);
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    errorMessage = "cancelled";
                }
                catch (Exception ex)
                {
                    failureException = ex;
                    errorMessage = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                    if (!DiagnosticExceptionClassifier.IsRecorded(ex))
                    {
                        using (GUILogger.SuppressInteractivePresentation())
                        {
                            Logger.Error($"Export 3D preview model failed for {target.SuggestedBaseName}", ex);
                        }
                        DiagnosticExceptionClassifier.MarkRecorded(ex);
                    }
                }
            });
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }

        if (success)
        {
            var status = _validation.FormatPreviewModelSuccessStatus(actualExportFile);
            if (manageVmState)
            {
                exportState.ReportStageProgressForGeneration(vmGeneration, 100, status);
                exportState.CompleteForGeneration(vmGeneration, 1, statusText: status);
            }
            opScope?.Complete(status);
            _host.StatusUpdate(status);
            if (exportOptions.OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                OpenFolder(exportFolder);
            }
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: "Model export cancelled.", wasCancelled: true);
            opScope?.MarkCancelled("Model export cancelled.");
            _host.StatusUpdate("Model export cancelled.");
        }
        else
        {
            var status = _validation.FormatPreviewModelFailureStatus(target.SuggestedBaseName, errorMessage);
            if (errorMessage != null)
            {
                if (manageVmState) exportState.FailForGeneration(vmGeneration, status);
                if (failureException != null)
                {
                    opScope?.Fail(failureException, status);
                }
                else
                {
                    opScope?.Fail(status);
                }
            }
            else
            {
                if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: status);
                opScope?.Complete(status);
            }
            _host.StatusUpdate(status);
        }
    }

    public bool ExportPreviewModelTargetCore(
        PreviewModelExportTarget target,
        AnimationClip[]? clipArg,
        bool preferFullModelGroup,
        string exportFile,
        out string actualExportFile,
        Action<int, string>? reportStage = null,
        ExportOptionsState? optionsOverride = null,
        List<string>? exportedFilePaths = null)
    {
        using var textureResolverScope = ModelConverter.PushTextureResolver(_preparation.ResolveTextureForModelConverter);
        using var compositeBakerScope = _preparation.PushCompositeAlbedoBakerScope();
        actualExportFile = exportFile;
        bool success = false;

        if (!preferFullModelGroup
            && (target.ExportFullModelGroup
                || target.Kind is PreviewModelExportKind.ModelGroup or PreviewModelExportKind.AnimatedModelGroup
                || _host.GetSelectedPreviewCandidate()?.IsModelGroup == true))
        {
            preferFullModelGroup = true;
        }

        if (preferFullModelGroup)
        {
            success = ExportPreviewModelGroupCore(target, clipArg, exportFile, reportStage, optionsOverride, exportedFilePaths);
        }

        if (!success && target.PrimaryMesh != null && !preferFullModelGroup)
        {
            success = ExportPreviewSingleMeshCore(target.PrimaryMesh, target.Avatar, clipArg, exportFile, out actualExportFile, reportStage, optionsOverride, exportedFilePaths);
        }
        else if (!success && preferFullModelGroup && target.PrimaryMesh != null)
        {
            success = ExportPreviewSingleMeshCore(target.PrimaryMesh, target.Avatar, clipArg, exportFile, out actualExportFile, reportStage, optionsOverride, exportedFilePaths);
        }
        else if (!success && target.Avatar != null)
        {
            success = ExportPreviewAvatarRigCore(target.Avatar, clipArg, exportFile, reportStage, optionsOverride, exportedFilePaths);
        }

        return success;
    }

    public async Task BatchExportPreviewAnimationsAsync()
    {
        var exportState = _host.GetExportState();
        if (exportState.IsExporting)
        {
            return;
        }

        var target = PreviewModelExportHelper.ResolveExportTarget(
            _host.GetActivePreviewSurfaceKind(),
            _host.GetSelectedAssetItem(),
            _host.GetSelectedPreviewCandidate(),
            _host.GetCurrentPreviewMesh(),
            _host.GetCurrentPreviewAvatar(),
            _host.GetCurrentPreviewAnimationClip(),
            _host.GetShowFullModelGroup());

        var validation = _validation.ValidatePreviewModelTarget(
            target,
            "No 3D model is currently active in Preview to batch export animations.");
        if (!validation.IsValid)
        {
            _host.StatusUpdate(validation.Message!);
            return;
        }

        _host.StatusUpdate($"Discovering compatible AnimationClips for {target.SuggestedBaseName}...");
        var compatibleClips = await Task.Run(() => DiscoverCompatibleAnimationClipsForTarget(target));
        if (compatibleClips.Count == 0)
        {
            _host.StatusUpdate($"No compatible AnimationClips found for {target.SuggestedBaseName}.");
            return;
        }

        var exportOptions = _host.GetExportOptions();
        var targetDisplayName = BuildBatchExportTargetDisplayName(target);
        var result = await _host.ShowBatchAnimationExportDialogAsync(targetDisplayName, compatibleClips, exportOptions);
        if (result == null || result.SelectedClips.Count == 0)
        {
            return;
        }

        var effectiveOptions = _presets.PrepareBatchAnimationOptions(exportOptions, result.SplitAnimations, result.ModelFormat);

        string exportFile;
        string? exportFolder;
        var suggestedFileName = target.BuildCharacterBaseFileName(effectiveOptions);

        if (result.SplitAnimations)
        {
            var pickedFolder = await _host.PickExportFolderAsync("Select folder for split animation export");
            if (!_validation.ValidateOutputFolder(pickedFolder).IsValid)
            {
                return;
            }

            _host.SaveExportFolder(pickedFolder!);
            exportFolder = pickedFolder;
            Directory.CreateDirectory(exportFolder!);
            exportFile = ExportPreparationService.GetUniqueFilePath(Path.Combine(exportFolder!, suggestedFileName));
        }
        else
        {
            var pickedFile = await _host.PickSaveModelAsync("Batch Export Model with Animations", suggestedFileName);
            if (!_validation.ValidateOutputFilePath(pickedFile).IsValid)
            {
                return;
            }

            exportFile = pickedFile!;
            exportFolder = Path.GetDirectoryName(exportFile);
            if (!string.IsNullOrEmpty(exportFolder))
            {
                _host.SaveExportFolder(exportFolder);
            }
        }

        var fileDisplayName = Path.GetFileName(exportFile);
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        var outputKey = result.SplitAnimations && !string.IsNullOrEmpty(exportFolder)
            ? ResourceAccessCoordinator.ExportDirectoryKey(exportFolder)
            : ResourceAccessCoordinator.ExportFileKey(exportFile);
        using var opScope = TryBeginExportScope(
            "export.batch-animations",
            $"Batch Export Animations: {fileDisplayName}",
            exportFile,
            capturedToken,
            new[] { outputKey },
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            ExportOperationMode.Animator,
            100,
            exportFolder,
            $"Preparing batch animation export ({result.SelectedClips.Count} clips): {fileDisplayName}...",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        if (!manageVmState && opScope == null)
        {
            _activeExportToken.Value = previousToken;
            _host.StatusUpdate("Another export operation is already in progress.");
            return;
        }
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var cancellationToken = linkedCts.Token;

        void ReportStage(int percent, string stageText)
        {
            if (manageVmState) exportState.ReportStageProgressForGeneration(vmGeneration, percent, stageText);
            opScope?.ReportProgress(percent, stageText);
            _host.StatusUpdate(stageText);
        }

        ReportStage(5, $"Preparing batch animation export ({result.SelectedClips.Count} clips)...");

        bool success = false;
        string actualExportFile = exportFile;
        string? errorMessage = null;
        Exception? failureException = null;
        var exportedFiles = new List<string>();
        var preferFullModelGroup = target.ExportFullModelGroup || _host.GetShowFullModelGroup();
        var assetsManager = _host.GetAssetsManager();
        var batchSourceAssets = new List<AssetItem>();
        if (target.SelectedAsset != null)
        {
            batchSourceAssets.Add(target.SelectedAsset);
        }
        foreach (var clipItem in result.SelectedClips)
        {
            if (clipItem?.AssetItem != null)
            {
                batchSourceAssets.Add(clipItem.AssetItem);
            }
        }
        var batchSourceFiles = CollectPreviewTargetSourceFiles(target, result.SelectedClips);
        var outputFilePath = result.SplitAnimations && !string.IsNullOrEmpty(exportFolder) ? null : exportFile;
        var outputDirPath = result.SplitAnimations && !string.IsNullOrEmpty(exportFolder) ? exportFolder : null;

        try
        {
            await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                try
                {
                    await GlobalWorkloadCoordinator.Default.RunAsync(BackgroundExportWorkload, async ct =>
                    {
                        var lockKeys = BuildExportResourceLocks(outputFilePath, outputDirPath, batchSourceAssets, out _, batchSourceFiles);
                        using var resourceLocks = await ResourceAccessCoordinator.Shared.AcquireManyAsync(lockKeys, ct)
                            .ConfigureAwait(false);
                        using var ownedKeys = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(lockKeys.Select(static k => k.Key));
                        using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
                        using var textureResolverScope = ModelConverter.PushTextureResolver(_preparation.ResolveTextureForModelConverter);
                        using var compositeBakerScope = _preparation.PushCompositeAlbedoBakerScope(ct);

                        if (target.SelectedAsset != null && target.SelectedAsset.Asset == null)
                        {
                            ReportStage(8, $"Loading asset data for {target.SuggestedBaseName}...");
                            _host.EnsureLazyAssetsLoadedForExport(new List<AssetItem> { target.SelectedAsset });
                        }

                        var resolvedClips = MaterializeSelectedBatchAnimationClips(result.SelectedClips, ReportStage);
                        if (resolvedClips.Length == 0)
                        {
                            errorMessage = "None of the selected AnimationClips could be loaded.";
                            return;
                        }

                        success = ExportPreviewModelTargetCore(
                            target,
                            resolvedClips,
                            preferFullModelGroup,
                            exportFile,
                            out actualExportFile,
                            ReportStage,
                            effectiveOptions,
                            exportedFiles);
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    errorMessage = "cancelled";
                }
                catch (Exception ex)
                {
                    failureException = ex;
                    errorMessage = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                    if (!DiagnosticExceptionClassifier.IsRecorded(ex))
                    {
                        using (GUILogger.SuppressInteractivePresentation())
                        {
                            Logger.Error($"Batch animation export failed for {target.SuggestedBaseName}", ex);
                        }
                        DiagnosticExceptionClassifier.MarkRecorded(ex);
                    }
                }
            });
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }

        if (success)
        {
            var status = _validation.FormatBatchAnimationSuccessStatus(
                actualExportFile,
                result.SplitAnimations,
                exportedFiles.Count,
                result.SelectedClips.Count);
            if (manageVmState)
            {
                exportState.ReportStageProgressForGeneration(vmGeneration, 100, status);
                exportState.CompleteForGeneration(vmGeneration, Math.Max(1, exportedFiles.Count), statusText: status);
            }
            opScope?.Complete(status);
            _host.StatusUpdate(status);
            if (effectiveOptions.OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                OpenFolder(exportFolder);
            }
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: "Batch animation export cancelled.", wasCancelled: true);
            opScope?.MarkCancelled("Batch animation export cancelled.");
            _host.StatusUpdate("Batch animation export cancelled.");
        }
        else
        {
            var status = _validation.FormatBatchAnimationFailureStatus(target.SuggestedBaseName, errorMessage);
            if (errorMessage != null)
            {
                if (manageVmState) exportState.FailForGeneration(vmGeneration, status);
                if (failureException != null)
                {
                    opScope?.Fail(failureException, status);
                }
                else
                {
                    opScope?.Fail(status);
                }
            }
            else
            {
                if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: status);
                opScope?.Complete(status);
            }
            _host.StatusUpdate(status);
        }
    }

    public static string BuildBatchExportTargetDisplayName(PreviewModelExportTarget target)
    {
        var baseName = PreviewModelExportHelper.SelectSuggestedBaseName(
            target.ExportFullModelGroup,
            target.ModelGroupName,
            target.PrimaryMesh,
            target.Avatar,
            clip: null,
            target.SelectedAsset);
        var partCount = Math.Max(target.CandidateMeshes.Count, target.CandidateMeshInfos.Count);
        return partCount > 1
            ? $"{baseName} ({partCount} parts)"
            : baseName;
    }

    public AnimationClip[] MaterializeSelectedBatchAnimationClips(
        IReadOnlyList<BatchAnimationClipItemViewModel> selectedItems,
        Action<int, string>? reportStage = null)
    {
        var assetsManager = _host.GetAssetsManager();
        var resolved = new List<AnimationClip>(selectedItems.Count);
        var seen = new HashSet<AnimationClip>();

        var assetItemsToLoad = selectedItems
            .Where(static x => x.Clip == null && x.AssetItem != null && x.AssetItem.Asset == null)
            .Select(static x => x.AssetItem!)
            .ToList();
        if (assetItemsToLoad.Count > 0)
        {
            reportStage?.Invoke(10, $"Loading {assetItemsToLoad.Count} selected AnimationClip asset(s)...");
            _host.EnsureLazyAssetsLoadedForExport(assetItemsToLoad);
        }

        var handlesBySource = new List<(BatchAnimationClipItemViewModel Item, AssetHandle Handle, string SourceKey)>();
        foreach (var item in selectedItems)
        {
            if (item.Clip != null || item.AssetItem?.Asset is AnimationClip)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(item.ClipAssetId))
            {
                var handle = assetsManager.ProjectIndex.GetHandle(item.ClipAssetId);
                if (handle != null && handle.RealObject is not AnimationClip)
                {
                    var sourceKey = _host.ResolveLazyHandleSourcePath(handle) ?? handle.SerializedFileName ?? string.Empty;
                    handlesBySource.Add((item, handle, sourceKey));
                }
            }
        }

        if (handlesBySource.Count > 0)
        {
            var done = 0;
            foreach (var group in handlesBySource.GroupBy(static x => x.SourceKey, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var entry in group)
                {
                    done++;
                    reportStage?.Invoke(
                        10 + (int)(done * 10.0 / handlesBySource.Count),
                        $"Loading AnimationClip {done}/{handlesBySource.Count} ({entry.Item.Name})...");
                    _ = _host.ResolveSemanticRelationHandleForPreview(entry.Handle);
                }
            }
        }

        foreach (var item in selectedItems)
        {
            var clip = item.Clip
                ?? (item.AssetItem?.Asset as AnimationClip)
                ?? (!string.IsNullOrWhiteSpace(item.ClipAssetId)
                    ? (assetsManager.ProjectIndex.GetHandle(item.ClipAssetId)?.RealObject as AnimationClip
                        ?? _host.ResolvePreviewCandidateAsset(item.ClipAssetId) as AnimationClip)
                    : null);
            if (clip != null && seen.Add(clip))
            {
                resolved.Add(clip);
            }
        }

        return resolved.ToArray();
    }

    public List<BatchAnimationClipItemViewModel> DiscoverCompatibleAnimationClipsForTarget(PreviewModelExportTarget target)
    {
        var assetsManager = _host.GetAssetsManager();
        var itemsByKey = new Dictionary<string, BatchAnimationClipItemViewModel>(StringComparer.Ordinal);
        var orderedKeys = new List<string>();

        void AddOrUpgradeCandidate(
            string? clipId,
            string? name,
            long pathId,
            string relation,
            int score,
            AnimationClip? clipObj = null,
            AssetItem? assetItem = null,
            bool isSelected = true)
        {
            if (clipObj == null && !string.IsNullOrWhiteSpace(clipId))
            {
                clipObj = assetsManager.ProjectIndex.GetHandle(clipId!)?.RealObject as AnimationClip;
            }

            var effectiveId = !string.IsNullOrWhiteSpace(clipId)
                ? clipId!
                : clipObj != null
                    ? _host.GetPreviewObjectKey(clipObj)
                    : assetItem?.Handle?.UniqueID ?? assetItem?.UniqueID ?? string.Empty;
            var effectivePathId = pathId != 0
                ? pathId
                : clipObj?.m_PathID ?? assetItem?.PathID ?? 0;
            var key = !string.IsNullOrWhiteSpace(effectiveId)
                ? effectiveId
                : $"pathid:{effectivePathId}";
            if (string.IsNullOrWhiteSpace(key) || key == "pathid:0")
            {
                return;
            }

            var displayName = !string.IsNullOrWhiteSpace(name)
                ? name!
                : !string.IsNullOrWhiteSpace(clipObj?.m_Name)
                    ? clipObj!.m_Name
                    : !string.IsNullOrWhiteSpace(assetItem?.Name)
                        ? assetItem!.Name
                        : !string.IsNullOrWhiteSpace(effectiveId)
                            ? _host.GetPreviewHandleName(effectiveId, "AnimationClip")
                            : $"AnimationClip ({effectivePathId})";

            BatchAnimationExportHelper.ExtractClipTimingMetadata(clipObj, out var duration, out var sampleRate, out var frames);

            var vm = new BatchAnimationClipItemViewModel(
                displayName,
                effectiveId,
                effectivePathId,
                relation,
                score,
                duration,
                sampleRate,
                frames,
                clipObj,
                assetItem,
                isSelected);

            if (!itemsByKey.TryGetValue(key, out var existing))
            {
                itemsByKey[key] = vm;
                orderedKeys.Add(key);
            }
            else if (score > existing.MatchScore || (existing.Clip == null && clipObj != null))
            {
                itemsByKey[key] = new BatchAnimationClipItemViewModel(
                    displayName,
                    effectiveId,
                    effectivePathId,
                    score >= existing.MatchScore && !string.IsNullOrWhiteSpace(relation) ? relation : existing.Relation,
                    Math.Max(score, existing.MatchScore),
                    duration > 0f ? duration : existing.DurationSeconds,
                    sampleRate > 0f ? sampleRate : existing.SampleRate,
                    frames > 0 ? frames : existing.FrameCount,
                    clipObj ?? existing.Clip,
                    assetItem ?? existing.AssetItem,
                    existing.IsSelected || isSelected);
            }
        }

        if (target.AnimationClip != null)
        {
            AddOrUpgradeCandidate(
                _host.GetPreviewObjectKey(target.AnimationClip),
                target.AnimationClip.m_Name,
                target.AnimationClip.m_PathID,
                "Active preview",
                20000,
                target.AnimationClip);
        }

        foreach (var selected in _host.GetSelectedAssets())
        {
            if (selected.Type == ClassIDType.AnimationClip || selected.Asset is AnimationClip)
            {
                AddOrUpgradeCandidate(
                    selected.Handle?.UniqueID ?? selected.UniqueID,
                    selected.Name,
                    selected.PathID,
                    "Selected in Asset List",
                    19000,
                    selected.Asset as AnimationClip,
                    selected);
            }
        }

        var avatar = target.Avatar;
        var primaryMesh = target.PrimaryMesh;
        if (avatar == null && primaryMesh != null)
        {
            avatar = _host.FindBestAvatarForMesh(primaryMesh);
        }

        ModelGroupInfo? group = null;
        var groupParts = new List<ModelGroupMeshInfo>();
        if (!string.IsNullOrWhiteSpace(target.ModelGroupId))
        {
            group = _host.LoadModelGroupByIdForPreview(target.ModelGroupId);
            groupParts = target.CandidateMeshInfos.Count > 0
                ? target.CandidateMeshInfos.ToList()
                : _host.LoadModelGroupMeshesForPreview(target.ModelGroupId);
        }
        if ((group == null || groupParts.Count == 0) && avatar != null)
        {
            _preparation.TryFindModelGroupForAvatar(avatar, out group, out groupParts);
        }
        if ((group == null || groupParts.Count == 0) && primaryMesh != null)
        {
            _preparation.TryFindModelGroupForMesh(primaryMesh, out group, out groupParts);
        }

        var avatarId = !string.IsNullOrWhiteSpace(group?.AvatarAssetId)
            ? group!.AvatarAssetId
            : _host.GetPreviewObjectKey(avatar);
        if (avatar == null && !string.IsNullOrWhiteSpace(avatarId))
        {
            avatar = _host.ResolveAvatarPreviewCandidate(avatarId);
        }

        var groupId = !string.IsNullOrWhiteSpace(group?.GroupId) ? group!.GroupId : target.ModelGroupId;
        var animatorId = group?.AnimatorAssetId ?? string.Empty;
        var controllerId = group?.ControllerAssetId ?? string.Empty;

        var meshIds = new HashSet<string>(StringComparer.Ordinal);
        if (primaryMesh != null)
        {
            var pk = _host.GetPreviewObjectKey(primaryMesh);
            if (!string.IsNullOrWhiteSpace(pk))
            {
                meshIds.Add(pk);
            }
        }
        foreach (var cm in target.CandidateMeshes)
        {
            var ck = _host.GetPreviewObjectKey(cm);
            if (!string.IsNullOrWhiteSpace(ck))
            {
                meshIds.Add(ck);
            }
        }
        foreach (var info in target.CandidateMeshInfos)
        {
            if (!string.IsNullOrWhiteSpace(info.MeshAssetId))
            {
                meshIds.Add(info.MeshAssetId);
            }
        }
        foreach (var info in groupParts)
        {
            if (!string.IsNullOrWhiteSpace(info.MeshAssetId))
            {
                meshIds.Add(info.MeshAssetId);
            }
        }

        var currentScanResult = _host.GetCurrentScanResult();
        var sqliteCache = _host.GetSqliteCache();
        if (assetsManager.LazyLoading && currentScanResult != null && sqliteCache != null)
        {
            var folderPath = _host.GetCurrentCacheFolderPath();
            if (!string.IsNullOrWhiteSpace(folderPath))
            {
                var signature = sqliteCache.GetFolderSignature(currentScanResult);
                var dbClips = sqliteCache.LoadCompatibleAnimationClipsForTarget(
                    folderPath,
                    signature,
                    avatarId,
                    groupId,
                    animatorId,
                    controllerId,
                    meshIds.ToList());
                foreach (var dbClip in dbClips)
                {
                    var label = dbClip.RelationKind switch
                    {
                        "BoneHashMatch" => "Bone match",
                        "AnimatorController" => "AnimatorController",
                        "LegacyAnimation" => "Legacy animation",
                        "Container" => "Container",
                        _ => !string.IsNullOrWhiteSpace(dbClip.RelationKind) ? dbClip.RelationKind : "Compatible rig"
                    };
                    AddOrUpgradeCandidate(
                        dbClip.ClipAssetId,
                        dbClip.ClipName,
                        dbClip.PathId,
                        label,
                        dbClip.MatchScore);
                }
            }
        }

        var loadedFiles = _host.GetLoadedFilesSnapshot();
        if (loadedFiles.Count > 0)
        {
            if (assetsManager.LazyLoading && itemsByKey.Count <= 1)
            {
                var targetFiles = new HashSet<SerializedFile>();
                if (avatar?.assetsFile != null) targetFiles.Add(avatar.assetsFile);
                if (primaryMesh?.assetsFile != null) targetFiles.Add(primaryMesh.assetsFile);
                if (target.AnimationClip?.assetsFile != null) targetFiles.Add(target.AnimationClip.assetsFile);
                if (target.SelectedAsset?.SourceFile != null) targetFiles.Add(target.SelectedAsset.SourceFile);

                if (targetFiles.Count > 0)
                {
                    var localRefTypes = new HashSet<ClassIDType>
                    {
                        ClassIDType.AnimationClip,
                        ClassIDType.Animator,
                        ClassIDType.AnimatorController,
                        ClassIDType.AnimatorOverrideController,
                        ClassIDType.Animation
                    };
                    using (assetsManager.LruCache.SuspendEviction())
                    {
                        foreach (var tf in targetFiles)
                        {
                            _host.MaterializeReferenceObjects(tf, localRefTypes);
                        }
                    }
                }
            }

            var inMemoryMeshes = new List<Mesh>();
            if (primaryMesh != null) inMemoryMeshes.Add(primaryMesh);
            foreach (var cm in target.CandidateMeshes)
            {
                if (cm != null && !inMemoryMeshes.Contains(cm))
                {
                    inMemoryMeshes.Add(cm);
                }
            }

            for (var f = 0; f < loadedFiles.Count; f++)
            {
                var file = loadedFiles[f];
                if (file == null)
                {
                    continue;
                }

                var objs = _host.SnapshotFileObjects(file);
                foreach (var anim in objs.OfType<Animator>())
                {
                    var matchesAvatar = avatar != null
                        && anim.m_Avatar != null
                        && anim.m_Avatar.TryGet(out var animAv)
                        && _host.AreSamePreviewObject(animAv, avatar);
                    var matchesAnimatorId = !string.IsNullOrWhiteSpace(animatorId)
                        && string.Equals(_host.GetPreviewObjectKey(anim), animatorId, StringComparison.Ordinal);

                    if (!matchesAvatar && !matchesAnimatorId)
                    {
                        continue;
                    }

                    if (anim.m_Controller != null && anim.m_Controller.TryGet(out var ctrl))
                    {
                        ExportPreparationService.CollectClipsFromController(ctrl, (clip, rel) =>
                            AddOrUpgradeCandidate(_host.GetPreviewObjectKey(clip), clip.m_Name, clip.m_PathID, rel, 15000, clip));
                    }
                }

                foreach (var clip in objs.OfType<AnimationClip>())
                {
                    if (avatar != null && _host.IsAnimationClipCompatibleWithAvatar(clip, avatar))
                    {
                        AddOrUpgradeCandidate(_host.GetPreviewObjectKey(clip), clip.m_Name, clip.m_PathID, "Avatar bone match", 9000, clip);
                    }
                    else if (inMemoryMeshes.Count > 0 && inMemoryMeshes.Any(m => _host.IsAnimationClipCompatibleWithMesh(clip, m)))
                    {
                        AddOrUpgradeCandidate(_host.GetPreviewObjectKey(clip), clip.m_Name, clip.m_PathID, "Mesh bone match", 8500, clip);
                    }
                }
            }
        }

        return orderedKeys
            .Select(k => itemsByKey[k])
            .OrderByDescending(static x => x.MatchScore)
            .ThenBy(static x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool ExportPreviewModelGroupCore(
        PreviewModelExportTarget target,
        AnimationClip[]? clipArg,
        string exportFile,
        Action<int, string>? reportStage = null,
        ExportOptionsState? optionsOverride = null,
        List<string>? exportedFilePaths = null)
    {
        var effectiveOptions = optionsOverride ?? _host.GetExportOptions();
        var inMemoryMeshes = _preparation.BuildInMemoryPreviewMeshLookup(target);
        ModelGroupInfo? group = null;
        var groupParts = new List<ModelGroupMeshInfo>();

        reportStage?.Invoke(12, $"Resolving model group ({target.SuggestedBaseName})...");
        if (!string.IsNullOrWhiteSpace(target.ModelGroupId))
        {
            group = _host.LoadModelGroupByIdForPreview(target.ModelGroupId);
            groupParts = target.CandidateMeshInfos.Count > 0
                ? target.CandidateMeshInfos.ToList()
                : _host.LoadModelGroupMeshesForPreview(target.ModelGroupId);
        }

        if ((group == null || groupParts.Count == 0) && target.Avatar != null)
        {
            _preparation.TryFindModelGroupForAvatar(target.Avatar, out group, out groupParts);
        }

        if ((group == null || groupParts.Count == 0) && target.PrimaryMesh != null)
        {
            _preparation.TryFindModelGroupForMesh(target.PrimaryMesh, out group, out groupParts);
        }

        if (group != null && groupParts.Count > 0)
        {
            if (ExportResolvedPreviewModelGroup(group, groupParts, target.Avatar, clipArg, exportFile, inMemoryMeshes, reportStage, effectiveOptions, exportedFilePaths))
            {
                return true;
            }
        }

        if (target.Avatar != null
            && _preparation.TryBuildEagerModelGroupForAvatar(target.Avatar, out var eagerAvatarName, out var eagerAvatarRoot, out var eagerAvatarMeshes, out var eagerAvatarRenderers)
            && ExportEagerModelGroupWithMaterials(eagerAvatarName, eagerAvatarRoot, eagerAvatarMeshes, eagerAvatarRenderers, target.Avatar, clipArg, exportFile, effectiveOptions, reportStage, exportedFilePaths))
        {
            return true;
        }

        if (target.PrimaryMesh != null
            && _preparation.TryBuildEagerModelGroupForMesh(target.PrimaryMesh, out var eagerName, out var eagerRoot, out var eagerMeshes, out var eagerRenderers, out var eagerAvatar)
            && ExportEagerModelGroupWithMaterials(eagerName, eagerRoot, eagerMeshes, eagerRenderers, eagerAvatar ?? target.Avatar, clipArg, exportFile, effectiveOptions, reportStage, exportedFilePaths))
        {
            return true;
        }

        var candidateMeshes = target.CandidateMeshes.Count > 0
            ? target.CandidateMeshes.ToList()
            : target.CandidateMeshInfos
                .Select(info => !string.IsNullOrWhiteSpace(info.MeshAssetId)
                    ? (inMemoryMeshes.TryGetValue(info.MeshAssetId, out var memMesh) ? memMesh : _host.ResolveMeshPreviewCandidate(info.MeshAssetId))
                    : null)
                .Where(static m => m != null)
                .Cast<Mesh>()
                .ToList();

        if (candidateMeshes.Count > 0)
        {
            var resolvedRenderers = new List<Renderer>(candidateMeshes.Count);
            var partMaterials = new List<IReadOnlyList<Material>>(candidateMeshes.Count);
            var partNames = new List<string>(candidateMeshes.Count);
            var partTransforms = new List<float[]?>(candidateMeshes.Count);
            var visitedMaterials = new HashSet<Material>();
            var visitedTextures = new HashSet<string>(StringComparer.Ordinal);

            for (var i = 0; i < candidateMeshes.Count; i++)
            {
                var pct = 20 + (int)((i + 1) * 35.0 / candidateMeshes.Count);
                reportStage?.Invoke(pct, $"Preparing part {i + 1}/{candidateMeshes.Count}...");

                var mesh = candidateMeshes[i];
                var info = i < target.CandidateMeshInfos.Count ? target.CandidateMeshInfos[i] : null;
                var renderer = !string.IsNullOrWhiteSpace(info?.RendererAssetId)
                    ? _host.ResolvePreviewCandidateAsset(info!.RendererAssetId) as Renderer
                    : _preparation.FindSingleRendererForMeshForExport(mesh);

                var materials = _preparation.ResolveExportMaterialsForPart(mesh, renderer, visitedMaterials, visitedTextures, info?.RendererAssetId);
                resolvedRenderers.Add(renderer!);
                partMaterials.Add(materials.Where(static m => m != null).Cast<Material>().ToList());
                partNames.Add(!string.IsNullOrWhiteSpace(info?.GameObjectName) ? info!.GameObjectName : (mesh.m_Name ?? $"Part_{i}"));
                partTransforms.Add(i < target.CandidateTransforms.Count ? target.CandidateTransforms[i] : info?.TransformMatrix);
            }

            var groupName = !string.IsNullOrWhiteSpace(target.ModelGroupName)
                ? target.ModelGroupName
                : Path.GetFileNameWithoutExtension(exportFile);

            reportStage?.Invoke(65, $"Converting {candidateMeshes.Count} part(s) & textures...");
            using var convert = ModelConverter.CreateFromModelGroup(
                groupName,
                rootGameObject: null,
                candidateMeshes,
                resolvedRenderers,
                target.Avatar,
                clipArg,
                effectiveOptions.ConvertTextureFormat,
                combineMeshes: false,
                partTransforms: partTransforms,
                partMaterials: partMaterials,
                partNames: partNames,
                textureResolver: _preparation.ResolveTextureForModelConverter);
            if (convert.MeshList.Count > 0)
            {
                reportStage?.Invoke(85, $"Writing {Path.GetFileName(exportFile)}...");
                AssetExportService.ExportModel(convert, exportFile, effectiveOptions, exportedFilePaths: exportedFilePaths);
                return true;
            }
        }

        return false;
    }

    internal bool ExportResolvedPreviewModelGroup(
        ModelGroupInfo group,
        IReadOnlyList<ModelGroupMeshInfo> groupMeshes,
        Avatar? fallbackAvatar,
        AnimationClip[]? animationClips,
        string exportFile,
        Dictionary<string, Mesh>? inMemoryMeshes = null,
        Action<int, string>? reportStage = null,
        ExportOptionsState? optionsOverride = null,
        List<string>? exportedFilePaths = null)
    {
        var assetsManager = _host.GetAssetsManager();
        var effectiveOptions = optionsOverride ?? _host.GetExportOptions();
        reportStage?.Invoke(18, $"Resolving rig root for {group.GroupName}...");

        var rootGameObject = !string.IsNullOrWhiteSpace(group.RootGameObjectAssetId)
            ? _host.ResolvePreviewCandidateAsset(group.RootGameObjectAssetId) as GameObject
            : null;
        var animator = !string.IsNullOrWhiteSpace(group.AnimatorAssetId)
            ? _host.ResolvePreviewCandidateAsset(group.AnimatorAssetId) as Animator
            : rootGameObject?.m_Animator;
        if (rootGameObject == null && animator?.m_GameObject != null)
        {
            animator.m_GameObject.TryGet(out rootGameObject);
        }

        if (rootGameObject == null && groupMeshes.Count > 1)
        {
            var avatarForFilter = !string.IsNullOrWhiteSpace(group.AvatarAssetId)
                ? _host.ResolveAvatarPreviewCandidate(group.AvatarAssetId)
                : fallbackAvatar;
            if (_preparation.TryNarrowMultiRootModelGroupMeshes(groupMeshes, group.GroupName, avatarForFilter, out var narrowedParts, out var narrowedRootGo, out var narrowedAnimator))
            {
                groupMeshes = narrowedParts;
                if (narrowedRootGo != null)
                {
                    rootGameObject = narrowedRootGo;
                }
                if (animator == null && narrowedAnimator != null)
                {
                    animator = narrowedAnimator;
                }
            }
        }

        var visitedMaterials = new HashSet<Material>();
        var visitedTextures = new HashSet<string>(StringComparer.Ordinal);

        if (animator != null && rootGameObject != null)
        {
            var subMeshes = new List<Mesh>();
            var subRenderers = new List<Renderer>();
            AssetExportService.CollectSubtreeMeshesAndRenderers(rootGameObject, subMeshes, subRenderers);

            if (subMeshes.Count >= Math.Max(1, groupMeshes.Count))
            {
                if (assetsManager.LazyLoading && subRenderers.Count > 0)
                {
                    for (var i = 0; i < subRenderers.Count; i++)
                    {
                        var pct = 25 + (int)((i + 1) * 30.0 / subRenderers.Count);
                        reportStage?.Invoke(pct, $"Preparing textures for part {i + 1}/{subRenderers.Count}...");
                        _preparation.EnsureRendererMaterialsLoadedForExport(subRenderers[i], visitedMaterials, visitedTextures);
                    }
                }

                reportStage?.Invoke(65, $"Converting rig & textures ({subMeshes.Count} parts)...");
                using var directConvert = new ModelConverter(animator, effectiveOptions.ConvertTextureFormat, animationClips, _preparation.ResolveTextureForModelConverter);
                if (directConvert.MeshList.Count >= Math.Max(1, groupMeshes.Count))
                {
                    reportStage?.Invoke(85, $"Writing {Path.GetFileName(exportFile)}...");
                    AssetExportService.ExportModel(directConvert, exportFile, effectiveOptions, exportedFilePaths: exportedFilePaths);
                    return true;
                }
            }
        }

        var avatar = !string.IsNullOrWhiteSpace(group.AvatarAssetId)
            ? _host.ResolveAvatarPreviewCandidate(group.AvatarAssetId)
            : null;
        if (avatar == null && animator?.m_Avatar != null)
        {
            animator.m_Avatar.TryGet(out avatar);
        }
        avatar ??= fallbackAvatar;

        var resolvedMeshes = new List<Mesh>(groupMeshes.Count);
        var resolvedRenderers = new List<Renderer>(groupMeshes.Count);
        var partTransforms = new List<float[]?>(groupMeshes.Count);
        var partMaterials = new List<IReadOnlyList<Material>>(groupMeshes.Count);
        var partNames = new List<string>(groupMeshes.Count);

        for (var i = 0; i < groupMeshes.Count; i++)
        {
            var pct = 20 + (int)((i + 1) * 35.0 / groupMeshes.Count);
            reportStage?.Invoke(pct, $"Preparing part {i + 1}/{groupMeshes.Count}...");

            var part = groupMeshes[i];
            if (string.IsNullOrWhiteSpace(part.MeshAssetId))
            {
                continue;
            }

            Mesh? mesh = null;
            if (inMemoryMeshes != null)
            {
                inMemoryMeshes.TryGetValue(part.MeshAssetId, out mesh);
            }
            mesh ??= _host.ResolveMeshPreviewCandidate(part.MeshAssetId);
            if (mesh == null)
            {
                continue;
            }

            var renderer = !string.IsNullOrWhiteSpace(part.RendererAssetId)
                ? _host.ResolvePreviewCandidateAsset(part.RendererAssetId) as Renderer
                : null;
            if (renderer == null)
            {
                if (assetsManager.LazyLoading && mesh.assetsFile != null)
                {
                    _host.EnsureLocalHierarchyObjectsLoadedForFile(mesh.assetsFile, CurrentExportCancellationToken);
                }
                renderer = _host.FindSkinnedRendererForAvatarMesh(avatar, mesh)
                    ?? _preparation.TryFindRendererForMeshFromSemanticCache(mesh)
                    ?? _preparation.FindSingleRendererForMeshForExport(mesh);
            }
            if (assetsManager.LazyLoading)
            {
                _host.EnsureLocalHierarchyObjectsLoadedForFile(renderer?.assetsFile ?? mesh.assetsFile, CurrentExportCancellationToken);
            }

            var materials = _preparation.ResolveExportMaterialsForPart(mesh, renderer, visitedMaterials, visitedTextures, part.RendererAssetId);

            resolvedMeshes.Add(mesh);
            resolvedRenderers.Add(renderer!);
            partTransforms.Add(part.TransformMatrix);
            partMaterials.Add(materials.Where(static m => m != null).Cast<Material>().ToList());
            partNames.Add(!string.IsNullOrWhiteSpace(part.GameObjectName) ? part.GameObjectName : mesh.m_Name ?? $"Part_{i}");
        }

        if (resolvedMeshes.Count == 0 && rootGameObject == null)
        {
            return false;
        }

        var groupName = !string.IsNullOrWhiteSpace(group.GroupName)
            ? group.GroupName
            : !string.IsNullOrWhiteSpace(group.RootGameObjectName)
                ? group.RootGameObjectName
                : Path.GetFileNameWithoutExtension(exportFile);

        reportStage?.Invoke(65, $"Converting {resolvedMeshes.Count} part(s) & textures...");
        using var convert = ModelConverter.CreateFromModelGroup(
            groupName,
            rootGameObject,
            resolvedMeshes,
            resolvedRenderers,
            avatar,
            animationClips,
            effectiveOptions.ConvertTextureFormat,
            combineMeshes: false,
            partTransforms: partTransforms!,
            partMaterials: partMaterials,
            partNames: partNames,
            textureResolver: _preparation.ResolveTextureForModelConverter);
        if (convert.MeshList.Count == 0)
        {
            return false;
        }

        reportStage?.Invoke(85, $"Writing {Path.GetFileName(exportFile)}...");
        AssetExportService.ExportModel(convert, exportFile, effectiveOptions, exportedFilePaths: exportedFilePaths);
        return true;
    }

    public bool ExportPreviewSingleMeshCore(
        Mesh mesh,
        Avatar? avatar,
        AnimationClip[]? clipArg,
        string exportFile,
        out string actualExportFile,
        Action<int, string>? reportStage = null,
        ExportOptionsState? optionsOverride = null,
        List<string>? exportedFilePaths = null,
        Renderer? explicitRenderer = null)
    {
        using var textureResolverScope = ModelConverter.PushTextureResolver(_preparation.ResolveTextureForModelConverter);
        using var compositeBakerScope = _preparation.PushCompositeAlbedoBakerScope();
        var effectiveOptions = optionsOverride ?? _host.GetExportOptions();
        var assetsManager = _host.GetAssetsManager();
        actualExportFile = exportFile;
        reportStage?.Invoke(20, $"Preparing mesh {mesh.m_Name}...");
        if (!_validation.IsValidMeshForExport(mesh))
        {
            return false;
        }

        var visitedMaterials = new HashSet<Material>();
        var visitedTextures = new HashSet<string>(StringComparer.Ordinal);

        Renderer? renderer = explicitRenderer
            ?? _host.FindSkinnedRendererForAvatarMesh(avatar, mesh)
            ?? _preparation.TryFindRendererForMeshFromSemanticCache(mesh);

        string? rendererAssetId = null;
        if ((renderer == null || avatar == null)
            && _preparation.TryFindModelGroupForMesh(mesh, out var meshGroup, out var meshGroupParts)
            && meshGroup != null)
        {
            if (avatar == null && !string.IsNullOrWhiteSpace(meshGroup.AvatarAssetId))
            {
                avatar = _host.ResolveAvatarPreviewCandidate(meshGroup.AvatarAssetId);
            }

            if (renderer == null && meshGroupParts.Count > 0)
            {
                var meshKey = _host.GetPreviewObjectKey(mesh);
                var matchingPart = meshGroupParts.FirstOrDefault(p =>
                    !string.IsNullOrWhiteSpace(p.RendererAssetId)
                    && (!string.IsNullOrWhiteSpace(meshKey) && string.Equals(p.MeshAssetId, meshKey, StringComparison.Ordinal)))
                    ?? meshGroupParts.FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p.RendererAssetId));
                if (matchingPart != null && !string.IsNullOrWhiteSpace(matchingPart.RendererAssetId))
                {
                    rendererAssetId = matchingPart.RendererAssetId;
                    renderer = _host.ResolvePreviewCandidateAsset(matchingPart.RendererAssetId) as Renderer;
                }
            }
        }

        if (renderer == null)
        {
            if (assetsManager.LazyLoading && mesh.assetsFile != null)
            {
                _host.EnsureLocalHierarchyObjectsLoadedForFile(mesh.assetsFile, CurrentExportCancellationToken);
            }
            renderer = _preparation.FindSingleRendererForMeshForExport(mesh);
        }

        if (assetsManager.LazyLoading)
        {
            _host.EnsureLocalHierarchyObjectsLoadedForFile(renderer?.assetsFile ?? mesh.assetsFile, CurrentExportCancellationToken);
        }

        if (avatar == null)
        {
            avatar = ExportPreparationService.TryResolveAvatarFromRendererHierarchy(renderer) ?? _host.FindBestAvatarForMesh(mesh);
        }

        reportStage?.Invoke(40, $"Loading materials & textures for {mesh.m_Name}...");
        var materials = _preparation.ResolveExportMaterialsForPart(mesh, renderer, visitedMaterials, visitedTextures, rendererAssetId);
        var nonNullMaterials = materials.Where(static m => m != null).Cast<Material>().ToList();
        var meshName = !string.IsNullOrWhiteSpace(mesh.m_Name)
            ? mesh.m_Name
            : Path.GetFileNameWithoutExtension(exportFile);

        if (!string.Equals(Path.GetExtension(exportFile), ".obj", StringComparison.OrdinalIgnoreCase))
        {
            reportStage?.Invoke(65, $"Converting {meshName} & textures...");
            using var convert = ModelConverter.CreateFromModelGroup(
                meshName,
                rootGameObject: null,
                new[] { mesh },
                renderer != null ? new[] { renderer } : null,
                avatar,
                clipArg,
                effectiveOptions.ConvertTextureFormat,
                combineMeshes: false,
                partTransforms: new float[]?[] { null }!,
                partMaterials: new IReadOnlyList<Material>[] { nonNullMaterials },
                partNames: new[] { meshName },
                textureResolver: _preparation.ResolveTextureForModelConverter);
            if (convert.MeshList.Count > 0)
            {
                reportStage?.Invoke(85, $"Writing {Path.GetFileName(exportFile)}...");
                AssetExportService.ExportModel(convert, exportFile, effectiveOptions, exportedFilePaths: exportedFilePaths);
                return true;
            }
        }

        var objPath = string.Equals(Path.GetExtension(exportFile), ".obj", StringComparison.OrdinalIgnoreCase)
            ? exportFile
            : Path.ChangeExtension(exportFile, ".obj");
        reportStage?.Invoke(85, $"Writing {Path.GetFileName(objPath)}...");
        if (AssetExportService.ExportMeshToObj(mesh, objPath))
        {
            actualExportFile = objPath;
            exportedFilePaths?.Add(objPath);
            return true;
        }

        return false;
    }

    public bool ExportPreviewAvatarRigCore(
        Avatar avatar,
        AnimationClip[]? clipArg,
        string exportFile,
        Action<int, string>? reportStage = null,
        ExportOptionsState? optionsOverride = null,
        List<string>? exportedFilePaths = null)
    {
        var effectiveOptions = optionsOverride ?? _host.GetExportOptions();
        reportStage?.Invoke(15, $"Resolving Avatar rig {avatar.m_Name}...");
        if (_preparation.TryFindModelGroupForAvatar(avatar, out var avatarGroup, out var avatarGroupParts)
            && avatarGroup != null
            && avatarGroupParts.Count > 0)
        {
            return ExportResolvedPreviewModelGroup(avatarGroup, avatarGroupParts, avatar, clipArg, exportFile, reportStage: reportStage, optionsOverride: effectiveOptions, exportedFilePaths: exportedFilePaths);
        }

        if (_preparation.TryBuildEagerModelGroupForAvatar(avatar, out var eagerName, out var eagerRoot, out var eagerMeshes, out var eagerRenderers))
        {
            reportStage?.Invoke(65, $"Converting {eagerMeshes.Count} part(s) for {avatar.m_Name}...");
            return ExportEagerModelGroupWithMaterials(eagerName, eagerRoot, eagerMeshes, eagerRenderers, avatar, clipArg, exportFile, effectiveOptions, reportStage, exportedFilePaths);
        }

        var loadedFiles = _host.GetLoadedFilesSnapshot();
        for (var f = 0; f < loadedFiles.Count; f++)
        {
            var file = loadedFiles[f];
            if (file == null)
            {
                continue;
            }

            var objs = _host.SnapshotFileObjects(file);
            for (var i = 0; i < objs.Length; i++)
            {
                if (objs[i] is Animator animator
                    && animator.m_Avatar != null
                    && animator.m_Avatar.TryGet(out var animAvatar)
                    && _host.AreSamePreviewObject(animAvatar, avatar))
                {
                    reportStage?.Invoke(65, $"Converting Animator for {avatar.m_Name}...");
                    using var convert = new ModelConverter(animator, effectiveOptions.ConvertTextureFormat, clipArg);
                    if (convert.MeshList.Count > 0)
                    {
                        reportStage?.Invoke(85, $"Writing {Path.GetFileName(exportFile)}...");
                        AssetExportService.ExportModel(convert, exportFile, effectiveOptions, exportedFilePaths: exportedFilePaths);
                        return true;
                    }
                }
            }
        }

        var avatarMeshes = _host.FindMeshesForAvatar(avatar);
        if (avatarMeshes.Count > 0)
        {
            var renderers = avatarMeshes
                .Select(m => (Renderer?)(_host.FindSkinnedRendererForAvatarMesh(avatar, m) ?? _preparation.FindSingleRendererForMeshForExport(m)))
                .ToList();
            return ExportEagerModelGroupWithMaterials(
                avatar.m_Name ?? Path.GetFileNameWithoutExtension(exportFile),
                eagerRoot: null,
                avatarMeshes,
                renderers,
                avatar,
                clipArg,
                exportFile,
                effectiveOptions,
                reportStage,
                exportedFilePaths);
        }

        return false;
    }

    public async Task ExportSelectedModelGroupFbxAsync()
    {
        bool sceneHierarchyActive = _host.GetIsSceneHierarchyTabActive();
        var selectedAssets = _host.GetSelectedAssets();
        var primaryAsset = selectedAssets.FirstOrDefault(static x => x.Type is ClassIDType.Mesh or ClassIDType.Animator or ClassIDType.Avatar);
        if ((sceneHierarchyActive || primaryAsset == null) && _preparation.ResolveSelectedSceneHierarchyNodes().Count > 0)
        {
            await ExportSelectedObjectsMergeAsync(includeAnimations: false);
            return;
        }

        if (primaryAsset == null)
        {
            if (_host.HasActiveScene3DSelection())
            {
                await _host.ExportActiveScene3DSelectionAsync();
                return;
            }
            _host.StatusUpdate("Select a Mesh, Animator, Avatar, or Scene Hierarchy object to export.");
            return;
        }

        var exportState = _host.GetExportState();
        if (exportState.IsExporting)
        {
            return;
        }

        var exportOptions = _host.GetExportOptions();
        var modelExt = AssetExportService.GetModelFileExtension(exportOptions);
        var suggestedName = ExportPreparationService.FixFileName(AssetExportService.GetExportFileName(primaryAsset)) + modelExt;
        var exportFile = await _host.PickSaveModelAsync("Export Model Group", suggestedName);
        if (!_validation.ValidateOutputFilePath(exportFile).IsValid)
        {
            return;
        }

        var exportFolder = Path.GetDirectoryName(exportFile);
        if (!string.IsNullOrEmpty(exportFolder))
        {
            _host.SaveExportFolder(exportFolder);
        }

        var clips = selectedAssets
            .Where(static x => x.Type == ClassIDType.AnimationClip)
            .ToList();
        var capturedToken = EnterExportInvocationToken(out var previousToken);
        var sessionCt = SessionCancellationTokenProvider?.Invoke() ?? CancellationToken.None;
        using var opScope = TryBeginExportScope(
            "export.model-group-fbx",
            $"Export Model Group: {Path.GetFileName(exportFile)}",
            exportFile,
            capturedToken,
            new[] { ResourceAccessCoordinator.ExportFileKey(exportFile!) },
            sessionCt);
        var manageVmState = exportState.TryBeginExport(
            ExportOperationMode.Animator,
            1,
            exportFolder,
            $"Exporting Model Group FBX: {Path.GetFileName(exportFile)}...",
            suppressTaskCenterMirror: opScope != null,
            out var vmToken,
            out var vmGeneration);
        if (!manageVmState && opScope == null)
        {
            _activeExportToken.Value = previousToken;
            _host.StatusUpdate("Another export operation is already in progress.");
            return;
        }
        using var linkedCts = opScope != null
            ? CancellationTokenSource.CreateLinkedTokenSource(opScope.CancellationToken, sessionCt, vmToken)
            : CancellationTokenSource.CreateLinkedTokenSource(sessionCt, vmToken);
        var cancellationToken = linkedCts.Token;
        _host.StatusUpdate($"Exporting Model Group FBX: {Path.GetFileName(exportFile)}...");

        bool success = false;
        string? errorMessage = null;
        Exception? failureException = null;
        try
        {
            await Task.Run(async () =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                try
                {
                    await GlobalWorkloadCoordinator.Default.RunAsync(BackgroundExportWorkload, async ct =>
                    {
                        var lockKeys = BuildExportResourceLocks(exportFile, outputDirectoryPath: null, selectedAssets, out _);
                        using var resourceLocks = await ResourceAccessCoordinator.Shared.AcquireManyAsync(lockKeys, ct)
                            .ConfigureAwait(false);
                        using var ownedKeys = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(lockKeys.Select(static k => k.Key));

                        _host.EnsureLazyAssetsLoadedForExport(selectedAssets);
                        var resolvedClips = clips
                            .Select(static x => x.Asset as AnimationClip)
                            .Where(static x => x != null)
                            .Cast<AnimationClip>()
                            .ToArray();
                        var clipArg = resolvedClips.Length > 0 ? resolvedClips : null;

                        switch (primaryAsset.Asset)
                        {
                            case Mesh mesh:
                                if (_preparation.TryFindModelGroupForMesh(mesh, out var meshGroup, out var meshGroupParts)
                                    && meshGroup != null
                                    && meshGroupParts.Count > 0)
                                {
                                    success = ExportModelGroupFbx(meshGroup, meshGroupParts, exportFile!, clipArg);
                                }
                                else if (_preparation.TryBuildEagerModelGroupForMesh(mesh, out var eagerName, out var eagerRoot, out var eagerMeshes, out var eagerRenderers, out var eagerAvatar))
                                {
                                    success = ExportModelGroupFbx(eagerName, eagerRoot, eagerMeshes, eagerRenderers, eagerAvatar, clipArg, exportFile!);
                                }
                                else if (primaryAsset.TreeNode?.GameObject != null)
                                {
                                    var animator = ExportPreparationService.FindAnimatorForModelExport(primaryAsset);
                                    using var convert = animator != null
                                        ? new ModelConverter(animator, exportOptions.ConvertTextureFormat, clipArg)
                                        : new ModelConverter(primaryAsset.TreeNode.GameObject, exportOptions.ConvertTextureFormat, clipArg);
                                    if (convert.MeshList.Count > 0)
                                    {
                                        ExportFbx(convert, exportFile!);
                                        success = true;
                                    }
                                }
                                else
                                {
                                    var fallbackAvatar = _host.FindBestAvatarForMesh(mesh);
                                    success = ExportPreviewSingleMeshCore(mesh, fallbackAvatar, clipArg, exportFile!, out _);
                                }
                                break;

                            case Avatar avatar:
                                if (_preparation.TryFindModelGroupForAvatar(avatar, out var avatarGroup, out var avatarGroupParts)
                                    && avatarGroup != null
                                    && avatarGroupParts.Count > 0)
                                {
                                    success = ExportModelGroupFbx(avatarGroup, avatarGroupParts, exportFile!, clipArg);
                                }
                                else if (_preparation.TryBuildEagerModelGroupForAvatar(avatar, out var eagerAvatarName, out var eagerAvatarRoot, out var eagerAvatarMeshes, out var eagerAvatarRenderers))
                                {
                                    success = ExportModelGroupFbx(eagerAvatarName, eagerAvatarRoot, eagerAvatarMeshes, eagerAvatarRenderers, avatar, clipArg, exportFile!);
                                }
                                break;

                            case Animator animator:
                                if (_preparation.TryFindModelGroupForAnimator(animator, out var animGroup, out var animGroupParts)
                                    && animGroup != null
                                    && animGroupParts.Count > 0)
                                {
                                    success = ExportModelGroupFbx(animGroup, animGroupParts, exportFile!, clipArg);
                                }
                                else
                                {
                                    using var convert = new ModelConverter(animator, exportOptions.ConvertTextureFormat, clipArg);
                                    if (convert.MeshList.Count > 0)
                                    {
                                        ExportFbx(convert, exportFile!);
                                        success = true;
                                    }
                                }
                                break;
                        }
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    errorMessage = "cancelled";
                }
                catch (Exception ex)
                {
                    failureException = ex;
                    errorMessage = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                    if (!DiagnosticExceptionClassifier.IsRecorded(ex))
                    {
                        using (GUILogger.SuppressInteractivePresentation())
                        {
                            Logger.Error($"Export Model Group FBX failed for {primaryAsset.Name}", ex);
                        }
                        DiagnosticExceptionClassifier.MarkRecorded(ex);
                    }
                }
            });
        }
        finally
        {
            _activeExportToken.Value = previousToken;
        }

        if (success)
        {
            var status = _validation.FormatModelGroupSuccessStatus(exportFile!);
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 1, statusText: status);
            opScope?.Complete(status);
            _host.StatusUpdate(status);
            if (exportOptions.OpenAfterExport && !string.IsNullOrEmpty(exportFolder))
            {
                OpenFolder(exportFolder);
            }
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: "Model group export cancelled.", wasCancelled: true);
            opScope?.MarkCancelled("Model group export cancelled.");
            _host.StatusUpdate("Model group export cancelled.");
        }
        else
        {
            var status = _validation.FormatModelGroupFailureStatus(primaryAsset.Name, errorMessage);
            if (errorMessage != null)
            {
                if (manageVmState) exportState.FailForGeneration(vmGeneration, status);
                if (failureException != null)
                {
                    opScope?.Fail(failureException, status);
                }
                else
                {
                    opScope?.Fail(status);
                }
            }
            else
            {
                if (manageVmState) exportState.CompleteForGeneration(vmGeneration, 0, statusText: status);
                opScope?.Complete(status);
            }
            _host.StatusUpdate(status);
        }
    }

    internal bool ExportModelGroupFbx(
        ModelGroupInfo group,
        IReadOnlyList<ModelGroupMeshInfo> groupMeshes,
        string exportFile,
        AnimationClip[]? animationClips = null)
    {
        if (group == null || groupMeshes == null || groupMeshes.Count == 0 || string.IsNullOrWhiteSpace(exportFile))
        {
            return false;
        }

        using var textureResolverScope = ModelConverter.PushTextureResolver(_preparation.ResolveTextureForModelConverter);
        using var compositeBakerScope = _preparation.PushCompositeAlbedoBakerScope();
        var resolved = _preparation.ResolveModelGroupForExport(group, groupMeshes);
        if (resolved.Meshes.Count == 0 && resolved.Root == null)
        {
            return false;
        }

        using var convert = ContextualModelExport.CreateGroupModel(
            resolved,
            Path.GetFileNameWithoutExtension(exportFile),
            _host.GetExportOptions(),
            animationClips,
            _preparation.ResolveTextureForModelConverter);
        if (convert.MeshList.Count == 0)
        {
            return false;
        }

        ExportFbx(convert, exportFile);
        return true;
    }

    public bool ExportModelGroupFbx(
        string groupName,
        GameObject? rootGameObject,
        IReadOnlyList<Mesh> meshes,
        IReadOnlyList<Renderer>? renderers,
        Avatar? avatar,
        AnimationClip[]? animationClips,
        string exportFile,
        IReadOnlyList<float[]?>? partTransforms = null,
        IReadOnlyList<IReadOnlyList<Material>>? partMaterials = null,
        IReadOnlyList<string>? partNames = null)
    {
        if (string.IsNullOrWhiteSpace(exportFile) || ((meshes == null || meshes.Count == 0) && rootGameObject == null))
        {
            return false;
        }

        if (_host.GetAssetsManager().LazyLoading && partMaterials != null)
        {
            for (int i = 0; i < partMaterials.Count; i++)
            {
                _preparation.EnsureMaterialTexturesLoadedForExport(partMaterials[i]);
            }
        }

        var group = new ModelExportGroup(
            groupName,
            rootGameObject,
            meshes ?? Array.Empty<Mesh>(),
            renderers,
            avatar,
            partTransforms,
            partMaterials,
            partNames);
        using var convert = ContextualModelExport.CreateGroupModel(group, fileName: null, _host.GetExportOptions(), animationClips);

        if (convert.MeshList.Count == 0)
        {
            return false;
        }

        ExportFbx(convert, exportFile);
        return true;
    }

    public void ExportFbx(
        IImported convert,
        string exportFile,
        ConcurrentDictionary<string, byte>? reservedPaths = null)
        => AssetExportService.ExportModel(convert, exportFile, _host.GetExportOptions(), reservedPaths);

    public async Task ExportObjectAsync()
    {
        var selected = await _preparation.ResolveSelectedAssetsForBulkExportAsync();
        var validation = _validation.ValidateObjectExportSelection(selected);
        if (!validation.IsValid)
        {
            await _host.ShowMessageAsync("Export selected object", validation.Message!);
            return;
        }

        var items = ExportPreparationService.BuildObjectExportItems(selected);
        var manager = _host.GetAssetsManager();
        var selection = await _host.ShowObjectExportDialogAsync(items, manager.assetsFileList);
        if (selection == null)
        {
            return;
        }

        string? assemblies = null;
        if (selection.ChooseAssemblies)
        {
            assemblies = await _host.PickLoadFolderAsync("Choose Managed assemblies folder");
            if (assemblies == null)
            {
                return;
            }
        }

        var options = ExportPreparationService.BuildObjectExportOptions(selection, assemblies);
        await RunObjectExportAsync(
            $"Export {selection.Primary.Name} ({selection.Mode})",
            ExportOperationMode.Convert,
            (folder, token) => ObjectExportService.Export(manager, selection.Primary.Reference, selection.Mode, folder, options, token));
    }

    public async Task ExtractBundleAsync()
    {
        var files = await _host.PickOpenFilesAsync("Choose bundle to extract", false);
        if (files.Count == 0)
        {
            return;
        }

        await RunObjectExportAsync(
            "Extract bundle",
            ExportOperationMode.ExtractBundle,
            (folder, token) => ObjectExportService.ExtractBundle(files.Single(), folder, token));
    }

    public async Task RunObjectExportAsync(
        string title,
        ExportOperationMode mode,
        Action<string, CancellationToken> write)
    {
        var folder = await _host.PickExportFolderAsync(title);
        if (!_validation.ValidateOutputFolder(folder).IsValid)
        {
            return;
        }

        _host.SaveExportFolder(folder!);
        var exportState = _host.GetExportState();
        var token = exportState.BeginExport(mode, 1, folder, title);
        _host.StatusUpdate(title);
        try
        {
            await Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(BackgroundExportWorkload, ct =>
            {
                using var ctScope = PushActiveExportCancellationToken(ct);
                write(folder!, ct);
                return Task.CompletedTask;
            }, token), token);
            var status = $"Exported to {folder}";
            exportState.Complete(1, statusText: status);
            _host.StatusUpdate(status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            exportState.Complete(0, statusText: "Export cancelled.", wasCancelled: true);
            _host.StatusUpdate("Export cancelled.");
        }
        catch (Exception ex)
        {
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            if (!DiagnosticExceptionClassifier.IsRecorded(ex))
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error($"{title} failed", ex);
                }
                DiagnosticExceptionClassifier.MarkRecorded(ex);
            }
            exportState.Fail(compact);
            _host.StatusUpdate(compact);
            await _host.ShowErrorAsync(title, compact);
        }
    }

    public async Task ExtractFileCommandAsync()
    {
        var files = await _host.PickOpenFilesAsync("Select bundle or web file", true);
        if (files.Count == 0)
        {
            return;
        }

        var savePath = await _host.PickExportFolderAsync("Select the save folder");
        if (!_validation.ValidateOutputFolder(savePath).IsValid)
        {
            return;
        }

        var filePaths = files.Where(File.Exists).ToArray();
        _host.SaveLoadFolder(filePaths.FirstOrDefault() ?? string.Empty);
        _host.SaveExportFolder(savePath!);

        var exportState = _host.GetExportState();
        var cancellationToken = exportState.BeginExport(
            ExportOperationMode.ExtractBundle,
            filePaths.Length,
            savePath,
            "Extracting files...");
        _host.StatusUpdate("Extracting files...");
        try
        {
            var extractedCount = await Task.Run(() =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                return ExtractFiles(filePaths, savePath!, cancellationToken);
            }, cancellationToken);
            var status = _validation.FormatExtractionSummary(extractedCount);
            exportState.Complete(extractedCount, statusText: status);
            _host.StatusUpdate(status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            exportState.Complete(0, statusText: "Extraction cancelled.", wasCancelled: true);
            _host.StatusUpdate("Extraction cancelled.");
        }
        catch (Exception ex)
        {
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            if (!DiagnosticExceptionClassifier.IsRecorded(ex))
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error("Error extracting files", ex);
                }
                DiagnosticExceptionClassifier.MarkRecorded(ex);
            }
            var errorStatus = $"Error extracting files: {compact}";
            exportState.Fail(errorStatus);
            _host.StatusUpdate(errorStatus);
        }
    }

    public async Task ExtractFolderCommandAsync()
    {
        var sourcePath = await _host.PickLoadFolderAsync("Select folder to extract");
        if (!_validation.ValidateOutputFolder(sourcePath).IsValid)
        {
            return;
        }

        var savePath = await _host.PickExportFolderAsync("Select the save folder");
        if (!_validation.ValidateOutputFolder(savePath).IsValid)
        {
            return;
        }

        _host.SaveLoadFolder(sourcePath!);
        _host.SaveExportFolder(savePath!);

        var exportState = _host.GetExportState();
        var cancellationToken = exportState.BeginExport(
            ExportOperationMode.ExtractBundle,
            totalCount: 0,
            targetFolder: savePath,
            initialStatusText: "Extracting folder...");
        _host.StatusUpdate("Extracting folder...");
        try
        {
            var extractedCount = await Task.Run(() =>
            {
                using var ctScope = PushActiveExportCancellationToken(cancellationToken);
                return ExtractFolder(sourcePath!, savePath!, cancellationToken);
            }, cancellationToken);
            var status = _validation.FormatExtractionSummary(extractedCount);
            exportState.Complete(extractedCount, statusText: status);
            _host.StatusUpdate(status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            exportState.Complete(0, statusText: "Folder extraction cancelled.", wasCancelled: true);
            _host.StatusUpdate("Folder extraction cancelled.");
        }
        catch (Exception ex)
        {
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            if (!DiagnosticExceptionClassifier.IsRecorded(ex))
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error("Error extracting folder", ex);
                }
                DiagnosticExceptionClassifier.MarkRecorded(ex);
            }
            var errorStatus = $"Error extracting folder: {compact}";
            exportState.Fail(errorStatus);
            _host.StatusUpdate(errorStatus);
        }
    }

    public int ExtractFolder(string path, string savePath, CancellationToken cancellationToken = default)
    {
        Progress.Reset();
        return AssetExportService.ExtractFolder(
            path,
            savePath,
            _host.StatusUpdate,
            Progress.Report,
            viewModel: _host.GetExportState(),
            maxDegreeOfParallelism: 0,
            cancellationToken: cancellationToken);
    }

    public static int ExtractFolderCore(
        string path,
        string savePath,
        Action<string>? statusUpdate = null,
        Action<int, int>? progressReport = null,
        int maxDegreeOfParallelism = 0,
        CancellationToken cancellationToken = default)
    {
        Progress.Reset();
        return AssetExportService.ExtractFolder(
            path,
            savePath,
            statusUpdate,
            progressReport,
            viewModel: null,
            maxDegreeOfParallelism: maxDegreeOfParallelism,
            cancellationToken: cancellationToken);
    }

    public int ExtractFiles(string[] fileNames, string savePath, CancellationToken cancellationToken = default)
    {
        Progress.Reset();
        return AssetExportService.ExtractFiles(
            fileNames,
            savePath,
            _host.StatusUpdate,
            Progress.Report,
            viewModel: _host.GetExportState(),
            maxDegreeOfParallelism: 0,
            cancellationToken: cancellationToken);
    }

    public static int ExtractFilesCore(
        string[] fileNames,
        string savePath,
        Action<string>? statusUpdate = null,
        Action<int, int>? progressReport = null,
        int maxDegreeOfParallelism = 0,
        CancellationToken cancellationToken = default)
    {
        Progress.Reset();
        return AssetExportService.ExtractFiles(
            fileNames,
            savePath,
            statusUpdate,
            progressReport,
            viewModel: null,
            maxDegreeOfParallelism: maxDegreeOfParallelism,
            cancellationToken: cancellationToken);
    }

    public int ExtractSingleFile(string fileName, string savePath)
        => AssetExportService.ExtractSingleFile(fileName, savePath, _host.StatusUpdate, reservedOutputPaths: null);

    public static int ExtractStreamFiles(
        string extractPath,
        StreamFile[] fileList,
        ConcurrentDictionary<string, byte>? reservedOutputPaths = null)
        => AssetExportService.ExtractStreamFiles(extractPath, fileList, reservedOutputPaths);

    public void ShowOriginalFile(AssetItem item)
    {
        if (item.SourceFile == null)
        {
            _host.StatusUpdate("Original file path is unavailable.");
            return;
        }

        var sourcePath = !string.IsNullOrEmpty(item.SourceFile.originalPath)
            ? item.SourceFile.originalPath
            : item.SourceFile.fullName;
        if (string.IsNullOrEmpty(sourcePath))
        {
            _host.StatusUpdate("Original file path is unavailable.");
            return;
        }

        var resolvedPath = sourcePath;
        if (!File.Exists(resolvedPath) && item.Handle != null)
        {
            var resolved = _host.ResolveLazyHandleSourcePath(item.Handle);
            if (resolved != null)
            {
                resolvedPath = resolved;
            }
        }

        if (!File.Exists(resolvedPath) && !Directory.Exists(resolvedPath))
        {
            _host.StatusUpdate($"Original file does not exist on disk: {resolvedPath}");
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                var cleanPath = resolvedPath.Replace("\"", "");
                if (cleanPath.EndsWith("\\", StringComparison.Ordinal))
                {
                    cleanPath += ".";
                }
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{cleanPath}\"") { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                var startInfo = new ProcessStartInfo("open") { UseShellExecute = false };
                startInfo.ArgumentList.Add("-R");
                startInfo.ArgumentList.Add(resolvedPath);
                Process.Start(startInfo);
            }
            else
            {
                var folder = Directory.Exists(resolvedPath) ? resolvedPath : Path.GetDirectoryName(resolvedPath);
                if (string.IsNullOrEmpty(folder))
                {
                    return;
                }
                var startInfo = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                startInfo.ArgumentList.Add(folder);
                Process.Start(startInfo);
            }
        }
        catch (Exception ex)
        {
            _host.StatusUpdate($"Unable to show original file: {ex.Message}");
        }
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warning($"Unable to open folder '{path}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }
}
