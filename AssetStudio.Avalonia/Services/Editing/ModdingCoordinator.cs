#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Editing;

public enum ModEditDispatchChoice
{
    Cancel,
    SaveImmediate,
    AddToBatchQueue
}

public interface IModdingWorkflowHost
{
    AssetsManager AssetsManager { get; }
    IDialogService Dialogs { get; }
    bool IsUiVisible { get; }
    bool IsShuttingDown { get; }
    string? ProjectFolderPath { get; }
    string? CacheFolderPath { get; }

    void UpdateStatus(string text);
    Task<string?> PickExportFolderAsync(string title);
    Task<MessageBoxResult> ShowMessageBoxAsync(MessageBoxViewModel viewModel);
    Task<bool> ShowConfirmationAsync(string message, string title, string confirmLabel, string cancelLabel);
    Task OpenModdingHubAsync(int initialTabIndex);
    string? FindMatchingAddressablesCatalog(string sourcePath);
    ModBatchQueueService? SessionBatchQueue => null;
}

public sealed record ResolvedLocalTextureEditTarget(
    MaterialPendingLocalTextureEdit Edit,
    string SourceDiskPath,
    string? SerializedEntryName);

public sealed record LocalTextureTargetResolutionResult(
    IReadOnlyList<ResolvedLocalTextureEditTarget> Targets,
    string? ErrorTitle,
    string? ErrorMessage)
{
    public bool IsSuccess => string.IsNullOrEmpty(ErrorMessage);
}

public sealed record BatchEnqueueOutcome(
    ModBatchQueuedItem QueuedItem,
    int TotalQueued,
    int DistinctFiles,
    string StatusMessage,
    string ConfirmationTitle,
    string ConfirmationMessage);

public sealed record MultiBatchEnqueueSummary(
    int AddedCount,
    int TotalQueued,
    int DistinctFiles,
    string StatusMessage,
    string ConfirmationTitle,
    string ConfirmationMessage);

public sealed record ExternalTypeTreeSchemaBatchResult(
    int TotalLoaded,
    int FileCount,
    int ActiveExternalSchemaEntries,
    string StatusMessage,
    string DialogTitle,
    string DialogMessage);

public sealed record ModPackageOperationReport(
    string StatusMessage,
    string DialogTitle,
    string DialogMessage);

public sealed class ModdingCoordinator
{
    private ModBatchQueueService? _defaultBatchQueue;

    public ModdingCoordinator()
        : this(batchQueue: null)
    {
    }

    public ModdingCoordinator(ModBatchQueueService? batchQueue)
    {
        _defaultBatchQueue = batchQueue;
    }

    public ModBatchQueueService? DefaultBatchQueue
    {
        get => _defaultBatchQueue;
        set => _defaultBatchQueue = value;
    }

    public ModBatchQueueService ResolveBatchQueue(
        IModdingWorkflowHost? host = null,
        ModBatchQueueService? explicitQueue = null)
        => ResolveBatchQueueOrThrow(explicitQueue ?? host?.SessionBatchQueue ?? _defaultBatchQueue);

    private static ModBatchQueueService ResolveBatchQueueOrThrow(ModBatchQueueService? candidate)
    {
        if (candidate != null)
        {
            return candidate;
        }

        var singleActive = ActiveSessionRegistry.TryGetSingleActiveSessionBatchQueue();
        if (singleActive != null)
        {
            return singleActive;
        }

        if (ActiveSessionRegistry.GlobalActiveSessionCount > 1)
        {
            throw new InvalidOperationException(
                "Multiple project sessions are active; a session-bound ModBatchQueueService must be supplied instead of falling back to the global queue.");
        }

        return ModBatchQueueService.Default;
    }

    public string? ResolveCurrentProjectRootForHistory(string? projectFolderPath, string? cacheFolderPath)
    {
        if (!string.IsNullOrWhiteSpace(projectFolderPath))
        {
            return projectFolderPath;
        }

        return string.IsNullOrWhiteSpace(cacheFolderPath) ? null : cacheFolderPath;
    }

    public ModdingHubViewModel CreateModdingHubViewModel(
        IModdingWorkflowHost host,
        int initialTabIndex = 0,
        ModHistoryStore? historyStore = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        return CreateModdingHubViewModel(
            currentProjectRoot: ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath),
            initialTabIndex: initialTabIndex,
            historyStore: historyStore,
            batchQueue: ResolveBatchQueue(host));
    }

    public ModdingHubViewModel CreateModdingHubViewModel(
        string? currentProjectRoot,
        int initialTabIndex = 0,
        ModHistoryStore? historyStore = null,
        ModBatchQueueService? batchQueue = null)
    {
        return new ModdingHubViewModel(
            historyStore: historyStore ?? ModHistoryStore.Default,
            currentProjectRoot: currentProjectRoot,
            batchQueue: ResolveBatchQueueOrThrow(batchQueue ?? _defaultBatchQueue))
        {
            SelectedTabIndex = initialTabIndex
        };
    }

    public MessageBoxViewModel BuildSaveNowOrQueueMessageBox(
        string dialogTitle,
        string assetLabel,
        string changeSummary,
        ModBatchQueueService? batchQueue = null)
    {
        int existingCount = ResolveBatchQueueOrThrow(batchQueue ?? _defaultBatchQueue).Count;
        string queueHint = existingCount > 0
            ? $"There are currently {existingCount} edit(s) staged in the Batch Queue."
            : "Use the Batch Queue to combine multiple edits into one single repack/re-encryption pass per bundle or build a .asmod package directly.";

        string prompt =
            $"Ready to apply edit to {assetLabel}:\n" +
            $"  {changeSummary}\n\n" +
            $"{queueHint}\n\n" +
            "How would you like to proceed?";

        return new MessageBoxViewModel(
            message: prompt,
            title: dialogTitle,
            variant: MessageBoxVariant.RiskyLoad,
            primaryButtonLabel: "Save Verified Copy Now...",
            secondaryButtonLabel: "Add to Batch Queue",
            cancelButtonLabel: "Cancel",
            showCopyButton: false,
            useMonospaceLines: false,
            isPrimaryBold: true,
            dialogWidth: 560,
            dialogHeight: 240,
            dialogMinWidth: 460,
            dialogMinHeight: 200,
            canResize: false);
    }

    public static ModEditDispatchChoice MapSaveNowOrQueueResult(MessageBoxResult result)
        => result switch
        {
            MessageBoxResult.Primary => ModEditDispatchChoice.SaveImmediate,
            MessageBoxResult.Secondary => ModEditDispatchChoice.AddToBatchQueue,
            _ => ModEditDispatchChoice.Cancel
        };

    public async Task<ModEditDispatchChoice> AskSaveNowOrQueueAsync(
        IModdingWorkflowHost host,
        string dialogTitle,
        string assetLabel,
        string changeSummary)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.IsUiVisible)
        {
            return ModEditDispatchChoice.SaveImmediate;
        }

        var vm = BuildSaveNowOrQueueMessageBox(dialogTitle, assetLabel, changeSummary, ResolveBatchQueue(host));
        var result = await host.ShowMessageBoxAsync(vm);
        return MapSaveNowOrQueueResult(result);
    }

    public BatchEnqueueOutcome EnqueueBatchEdit(
        string sourcePath,
        string? serializedEntryName,
        string assetType,
        string assetName,
        long pathId,
        string summary,
        BatchEditOperation operation,
        string? catalogPath,
        string? projectRoot,
        bool replaceExistingSameTarget = false,
        ModBatchQueueService? batchQueue = null)
    {
        var queue = ResolveBatchQueueOrThrow(batchQueue ?? _defaultBatchQueue);
        var queued = queue.Enqueue(ModBatchQueuedItem.Create(
            sourceFilePath: sourcePath,
            serializedEntryName: serializedEntryName,
            assetType: assetType,
            assetName: assetName,
            pathId: pathId,
            summary: summary,
            operation: operation,
            projectRoot: projectRoot,
            catalogPath: catalogPath), replaceExistingSameTarget);

        int totalQueued = queue.Count;
        int distinctFiles = queue.GroupBySourceFile().Count;
        string statusMessage =
            $"Queued {assetType} '{queued.AssetName}' for batch repack ({totalQueued} item(s) across {distinctFiles} file(s)). Open Modding Hub (Ctrl+Shift+M) to execute.";
        string confirmationMessage =
            $"Staged {assetType} '{queued.AssetName}' (PathID {pathId}) in the Batch Queue.\n\n" +
            $"Change: {summary}\n" +
            $"Source: {Path.GetFileName(sourcePath)}\n" +
            $"Queue total: {totalQueued} edit(s) across {distinctFiles} file(s).\n\n" +
            "Open Modding Hub now to review or execute the Batch Queue?";

        return new BatchEnqueueOutcome(
            QueuedItem: queued,
            TotalQueued: totalQueued,
            DistinctFiles: distinctFiles,
            StatusMessage: statusMessage,
            ConfirmationTitle: "Added to Batch Queue",
            ConfirmationMessage: confirmationMessage);
    }

    public async Task<ModBatchQueuedItem> EnqueueBatchEditAndNotifyAsync(
        IModdingWorkflowHost host,
        string sourcePath,
        string? serializedEntryName,
        string assetType,
        string assetName,
        long pathId,
        string summary,
        BatchEditOperation operation,
        bool replaceExistingSameTarget = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        var outcome = EnqueueBatchEdit(
            sourcePath,
            serializedEntryName,
            assetType,
            assetName,
            pathId,
            summary,
            operation,
            host.FindMatchingAddressablesCatalog(sourcePath),
            ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath),
            replaceExistingSameTarget,
            ResolveBatchQueue(host));

        host.UpdateStatus(outcome.StatusMessage);
        if (host.IsUiVisible && await host.ShowConfirmationAsync(
                outcome.ConfirmationMessage,
                outcome.ConfirmationTitle,
                confirmLabel: "Open Modding Hub",
                cancelLabel: "Keep Editing"))
        {
            await host.OpenModdingHubAsync(initialTabIndex: 2);
        }

        return outcome.QueuedItem;
    }

    public MultiBatchEnqueueSummary BuildMultiItemBatchSummary(
        IModdingWorkflowHost? host,
        string subjectLabel,
        string statusSubjectLabel,
        int addedCount,
        ModBatchQueueService? batchQueue = null)
    {
        return BuildMultiItemBatchSummary(
            subjectLabel,
            statusSubjectLabel,
            addedCount,
            ResolveBatchQueue(host, batchQueue));
    }

    public static MultiBatchEnqueueSummary BuildMultiItemBatchSummary(
        string subjectLabel,
        string statusSubjectLabel,
        int addedCount,
        ModBatchQueueService? batchQueue = null)
    {
        var queue = ResolveBatchQueueOrThrow(batchQueue);
        int totalQueued = queue.Count;
        int distinctFiles = queue.GroupBySourceFile().Count;
        string statusMessage =
            $"Queued {addedCount} edit(s) {statusSubjectLabel} ({totalQueued} total across {distinctFiles} file(s)).";
        string confirmationMessage =
            $"Staged {addedCount} edit(s) for {subjectLabel} in the Batch Queue.\n\n" +
            $"Queue total: {totalQueued} edit(s) across {distinctFiles} file(s).\n\n" +
            "Open Modding Hub now to review or execute the Batch Queue?";

        return new MultiBatchEnqueueSummary(
            AddedCount: addedCount,
            TotalQueued: totalQueued,
            DistinctFiles: distinctFiles,
            StatusMessage: statusMessage,
            ConfirmationTitle: "Added to Batch Queue",
            ConfirmationMessage: confirmationMessage);
    }

    public async Task NotifyMultiBatchQueuedAsync(IModdingWorkflowHost host, MultiBatchEnqueueSummary summary)
    {
        ArgumentNullException.ThrowIfNull(host);
        host.UpdateStatus(summary.StatusMessage);
        if (host.IsUiVisible && await host.ShowConfirmationAsync(
                summary.ConfirmationMessage,
                summary.ConfirmationTitle,
                confirmLabel: "Open Modding Hub",
                cancelLabel: "Keep Editing"))
        {
            await host.OpenModdingHubAsync(initialTabIndex: 2);
        }
    }

    public static string FormatEditedContainerKindLabel(
        bool isUnityFsBundle,
        string? containerSignature,
        bool isLegacyBundle,
        UnityFsCompressionMode compressionMode)
    {
        if (!string.IsNullOrWhiteSpace(containerSignature))
        {
            return $"{containerSignature} bundle ({compressionMode})";
        }

        if (isUnityFsBundle)
        {
            return $"UnityFS bundle ({compressionMode})";
        }

        if (isLegacyBundle)
        {
            return $"legacy bundle ({compressionMode})";
        }

        return "standalone serialized file";
    }

    public async Task LoadExternalTypeTreeSchemaWorkflowAsync(IModdingWorkflowHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var files = await host.Dialogs.PickOpenFilesAsync(new FilePickerRequest(
            title: "Select External TypeTree Schema (.tpk or .json)",
            allowMultiple: true,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("TypeTree Schemas (.tpk / .json)", "*.tpk", "*.json"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (files.Count == 0)
        {
            return;
        }

        try
        {
            var sessionId = (host as IWorkspaceHost)?.CaptureExecutionContextToken().SessionId;
            var result = await LoadExternalTypeTreeSchemasAsync(host.AssetsManager, files, sessionId: sessionId);
            host.UpdateStatus(result.StatusMessage);
            await host.Dialogs.ShowMessageAsync(result.DialogTitle, result.DialogMessage);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Failed to load external TypeTree schema", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"External TypeTree schema load failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Load External TypeTree Schema Failed", compact);
        }
    }

    public Task<ExternalTypeTreeSchemaBatchResult> LoadExternalTypeTreeSchemasAsync(
        AssetsManager assetsManager,
        IReadOnlyList<string> schemaFilePaths,
        CancellationToken cancellationToken = default)
        => LoadExternalTypeTreeSchemasAsync(assetsManager, schemaFilePaths, sessionId: null, cancellationToken);

    public async Task<ExternalTypeTreeSchemaBatchResult> LoadExternalTypeTreeSchemasAsync(
        AssetsManager assetsManager,
        IReadOnlyList<string> schemaFilePaths,
        string? sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(schemaFilePaths);

        var effectiveKey = !string.IsNullOrWhiteSpace(sessionId)
            ? sessionId
            : (!string.IsNullOrWhiteSpace(assetsManager.ProjectRoot)
                ? assetsManager.ProjectRoot
                : $"am-{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(assetsManager)}");

        using var schemaWriteLock = await ResourceAccessCoordinator.Shared.AcquireWriteAsync(
            ResourceAccessCoordinator.TypeTreeKey(effectiveKey),
            cancellationToken).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            int totalLoaded = 0;
            foreach (var file in schemaFilePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(file))
                {
                    continue;
                }

                var summary = TypeTreeSchemaUseCases.LoadExternalTypeTreeSchema(assetsManager, file);
                totalLoaded += summary.LoadedEntryCount;
            }

            int activeEntries = assetsManager.TypeTreeStore.ExternalSchemaEntryCount;
            string statusMessage =
                $"Loaded {totalLoaded} external TypeTree schema entry(ies) (total in store: {activeEntries}).";
            string dialogMessage =
                $"Loaded {totalLoaded} schema entry(ies) from {schemaFilePaths.Count} file(s).\n" +
                $"Active external schema entries: {activeEntries}.\n\n" +
                "Stripped serialized files already loaded have been refreshed automatically.";

            return new ExternalTypeTreeSchemaBatchResult(
                TotalLoaded: totalLoaded,
                FileCount: schemaFilePaths.Count,
                ActiveExternalSchemaEntries: activeEntries,
                StatusMessage: statusMessage,
                DialogTitle: "External TypeTree Schemas",
                DialogMessage: dialogMessage);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateModPatchPackageWorkflowAsync(IModdingWorkflowHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var originalDir = await host.PickExportFolderAsync("Step 1/3: Select ORIGINAL (unmodified) game folder");
        if (string.IsNullOrWhiteSpace(originalDir)) return;

        var modifiedDir = await host.PickExportFolderAsync("Step 2/3: Select MODIFIED folder containing edited files");
        if (string.IsNullOrWhiteSpace(modifiedDir)) return;

        var outputDir = await host.PickExportFolderAsync("Step 3/3: Select output folder for the .asmod patch package");
        if (string.IsNullOrWhiteSpace(outputDir)) return;

        host.UpdateStatus("Building non-destructive mod patch package...");
        try
        {
            var report = await CreateModPatchPackageAsync(originalDir, modifiedDir, outputDir);
            host.UpdateStatus(report.StatusMessage);
            await host.Dialogs.ShowMessageAsync(report.DialogTitle, report.DialogMessage);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Failed to create mod patch package", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"Mod patch packaging failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Create Mod Patch Package Failed", compact);
        }
    }

    public Task<ModPackageOperationReport> CreateModPatchPackageAsync(
        string originalDir,
        string modifiedDir,
        string outputDir,
        CancellationToken cancellationToken = default)
    {
        string modBaseName = Path.GetFileName(Path.TrimEndingDirectorySeparator(modifiedDir));
        if (string.IsNullOrWhiteSpace(modBaseName))
        {
            modBaseName = "mod_patch";
        }

        string modId = AssetExportHelper.FixFileName(modBaseName).ToLowerInvariant().Replace(' ', '-');
        string packagePath = Path.Combine(
            outputDir,
            $"{modId}_{DateTime.UtcNow:yyyyMMdd_HHmmss}{ModPatchPackage.DefaultPackageExtension}");

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var metadata = new ModPatchMetadata(modId, modBaseName, "1.0.0");
            var manifest = ModPackageUseCases.CreateModPatchPackageFromDiff(
                originalDir,
                modifiedDir,
                metadata,
                packagePath,
                asZipArchive: true);

            return new ModPackageOperationReport(
                StatusMessage: $"Created mod patch package ({manifest.Entries.Count} file(s)): {packagePath}",
                DialogTitle: "Create Mod Patch Package",
                DialogMessage:
                    $"Mod patch package created successfully.\n\n" +
                    $"Package: {packagePath}\n" +
                    $"Mod ID: {manifest.Id} v{manifest.Version}\n" +
                    $"Files included: {manifest.Entries.Count}");
        }, cancellationToken);
    }

    public async Task ApplyModPatchPackageWorkflowAsync(IModdingWorkflowHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var pkgFiles = await host.Dialogs.PickOpenFilesAsync(new FilePickerRequest(
            title: "Step 1/3: Select Mod Patch Package (.asmod / .zip)",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("AssetStudio Mod Package", "*.asmod", "*.zip"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (pkgFiles.Count == 0 || string.IsNullOrWhiteSpace(pkgFiles[0])) return;

        var targetGameDir = await host.PickExportFolderAsync("Step 2/3: Select target game folder to apply mod");
        if (string.IsNullOrWhiteSpace(targetGameDir)) return;

        var backupDir = await host.PickExportFolderAsync("Step 3/3: Select backup folder for original files & restore manifest");
        if (string.IsNullOrWhiteSpace(backupDir)) return;

        host.UpdateStatus("Validating and applying mod patch package...");
        try
        {
            var report = await ApplyModPatchPackageAsync(pkgFiles[0], targetGameDir, backupDir);
            host.UpdateStatus(report.StatusMessage);
            await host.Dialogs.ShowMessageAsync(report.DialogTitle, report.DialogMessage);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Failed to apply mod patch package", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"Mod apply failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Apply Mod Patch Package Failed", compact);
        }
    }

    public async Task<ModPackageOperationReport> ApplyModPatchPackageAsync(
        string packagePath,
        string targetGameDir,
        string backupDir,
        CancellationToken cancellationToken = default)
    {
        using var fileLocks = await ResourceAccessCoordinator.Shared.AcquireManyAsync(
            new[]
            {
                (ResourceAccessCoordinator.FileKey(packagePath), false),
                (ResourceAccessCoordinator.FileKey(targetGameDir), true)
            },
            cancellationToken).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = ModPackageUseCases.ApplyModPatchPackage(
                packagePath,
                targetGameDir,
                backupDir,
                allowOriginalHashMismatch: false);

            return new ModPackageOperationReport(
                StatusMessage: $"Applied mod '{result.Manifest.ModName}' ({result.Manifest.Entries.Count} file(s)).",
                DialogTitle: "Apply Mod Patch Package",
                DialogMessage:
                    $"Mod '{result.Manifest.ModName}' (v{result.Manifest.ModVersion}) applied safely.\n\n" +
                    $"Files applied: {result.Manifest.Entries.Count}\n" +
                    $"Restore manifest: {result.RestoreManifestPath}\n" +
                    $"Backup folder: {result.BackupDirectory}");
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RestoreModPatchPackageWorkflowAsync(IModdingWorkflowHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var manifestFiles = await host.Dialogs.PickOpenFilesAsync(new FilePickerRequest(
            title: "Step 1/2: Select restore-manifest.json from a mod backup",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Restore Manifest", "*.json"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (manifestFiles.Count == 0 || string.IsNullOrWhiteSpace(manifestFiles[0])) return;

        var targetGameDir = await host.PickExportFolderAsync("Step 2/2: Select target game folder to restore");
        if (string.IsNullOrWhiteSpace(targetGameDir)) return;

        host.UpdateStatus("Restoring original files from backup manifest...");
        try
        {
            var report = await RestoreModPatchPackageAsync(manifestFiles[0], targetGameDir);
            host.UpdateStatus(report.StatusMessage);
            await host.Dialogs.ShowMessageAsync(report.DialogTitle, report.DialogMessage);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Failed to restore mod backup", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"Mod restore failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Restore Mod Backup Failed", compact);
        }
    }

    public async Task<ModPackageOperationReport> RestoreModPatchPackageAsync(
        string manifestPath,
        string targetGameDir,
        CancellationToken cancellationToken = default)
    {
        using var fileLocks = await ResourceAccessCoordinator.Shared.AcquireManyAsync(
            new[]
            {
                (ResourceAccessCoordinator.FileKey(manifestPath), false),
                (ResourceAccessCoordinator.FileKey(targetGameDir), true)
            },
            cancellationToken).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = ModPackageUseCases.RestoreModPatchPackage(
                manifestPath,
                targetGameDir,
                deleteBackupAfterRestore: false);

            return new ModPackageOperationReport(
                StatusMessage: $"Restored {result.RestoredFileCount} file(s) and removed {result.RemovedAddedFileCount} added file(s).",
                DialogTitle: "Restore Mod Backup",
                DialogMessage:
                    $"Game folder restored successfully.\n\n" +
                    $"Original files restored: {result.RestoredFileCount}\n" +
                    $"Mod-added files removed: {result.RemovedAddedFileCount}");
        }, cancellationToken).ConfigureAwait(false);
    }

    public LocalTextureTargetResolutionResult ResolveLocalTextureTargets(
        AssetsManager assetsManager,
        IReadOnlyList<MaterialPendingLocalTextureEdit> localTexEdits,
        SerializedFile? materialSourceFile,
        string materialSourcePath,
        string? materialSerializedEntryName,
        Func<string?, string?> tryResolveExistingPath,
        Func<AssetHandle, string?> resolveLazyHandleSourcePath,
        Func<string, string?> resolveSceneDependencyDiskPath)
    {
        var resolved = new List<ResolvedLocalTextureEditTarget>(localTexEdits.Count);
        foreach (var texEdit in localTexEdits)
        {
            if (string.IsNullOrWhiteSpace(texEdit.LocalImageFilePath) || !File.Exists(texEdit.LocalImageFilePath))
            {
                return new LocalTextureTargetResolutionResult(
                    Array.Empty<ResolvedLocalTextureEditTarget>(),
                    ErrorTitle: "Replace Material Texture Failed",
                    ErrorMessage:
                        $"Replacement image file for slot '{texEdit.SlotPropertyName}' was not found:\n{texEdit.LocalImageFilePath}");
            }

            if (!TryResolveLocalTextureEditTarget(
                    assetsManager,
                    texEdit,
                    materialSourceFile,
                    materialSourcePath,
                    materialSerializedEntryName,
                    tryResolveExistingPath,
                    resolveLazyHandleSourcePath,
                    resolveSceneDependencyDiskPath,
                    out string? targetDiskPath,
                    out string? targetSerializedEntry)
                || string.IsNullOrWhiteSpace(targetDiskPath)
                || !File.Exists(targetDiskPath))
            {
                return new LocalTextureTargetResolutionResult(
                    Array.Empty<ResolvedLocalTextureEditTarget>(),
                    ErrorTitle: "Replace Material Texture Failed",
                    ErrorMessage:
                        $"Could not locate the physical source file on disk for Texture2D '{texEdit.TargetTextureName}' " +
                        $"(slot {texEdit.SlotPropertyName}, FileID {texEdit.TargetFileId}, PathID {texEdit.TargetPathId}).");
            }

            resolved.Add(new ResolvedLocalTextureEditTarget(texEdit, targetDiskPath, targetSerializedEntry));
        }

        return new LocalTextureTargetResolutionResult(resolved, ErrorTitle: null, ErrorMessage: null);
    }

    public bool TryResolveLocalTextureEditTarget(
        AssetsManager assetsManager,
        MaterialPendingLocalTextureEdit texEdit,
        SerializedFile? materialSourceFile,
        string materialSourcePath,
        string? materialSerializedEntryName,
        Func<string?, string?> tryResolveExistingPath,
        Func<AssetHandle, string?> resolveLazyHandleSourcePath,
        Func<string, string?> resolveSceneDependencyDiskPath,
        out string? diskPath,
        out string? serializedEntryName)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(texEdit);

        diskPath = tryResolveExistingPath(texEdit.TargetSourceDiskPath);
        serializedEntryName = texEdit.TargetSerializedFileName;

        if (texEdit.TargetFileId == 0)
        {
            serializedEntryName ??= materialSourceFile?.fileName ?? materialSerializedEntryName;
            diskPath ??= tryResolveExistingPath(materialSourcePath);
            return !string.IsNullOrWhiteSpace(diskPath);
        }

        if (materialSourceFile?.m_Externals != null
            && texEdit.TargetFileId > 0
            && texEdit.TargetFileId - 1 < materialSourceFile.m_Externals.Count)
        {
            var ext = materialSourceFile.m_Externals[texEdit.TargetFileId - 1];
            string? ownerSourcePath = materialSourceFile.originalPath ?? materialSourcePath;
            foreach (var candidateName in EnumerateExternalCandidateFileNames(ext))
            {
                serializedEntryName ??= candidateName;
                if (assetsManager.TryFindIndexedAssetForReference(
                    ownerSourcePath,
                    ext?.pathName,
                    candidateName,
                    texEdit.TargetPathId,
                    out _,
                    out _,
                    out var uniqueId,
                    out var origin))
                {
                    if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                    {
                        serializedEntryName = origin.SerializedFileName;
                    }
                    diskPath ??= tryResolveExistingPath(origin.OriginalPath);
                    if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(uniqueId))
                    {
                        var handle = assetsManager.ProjectIndex.GetHandle(uniqueId);
                        if (handle != null)
                        {
                            diskPath = resolveLazyHandleSourcePath(handle);
                        }
                    }
                }

                diskPath ??= resolveSceneDependencyDiskPath(candidateName);
                if (!string.IsNullOrWhiteSpace(diskPath))
                {
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(serializedEntryName))
        {
            diskPath = resolveSceneDependencyDiskPath(serializedEntryName);
        }

        return !string.IsNullOrWhiteSpace(diskPath);
    }

    public static IEnumerable<string> EnumerateExternalCandidateFileNames(FileIdentifier? ext)
    {
        if (ext == null)
        {
            yield break;
        }

        var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string? NormalizeCandidate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            string trimmed = raw.Trim().Replace('\\', '/');
            int lastSlash = trimmed.LastIndexOf('/');
            string leaf = lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed;
            return string.IsNullOrWhiteSpace(leaf) ? null : leaf;
        }

        string? rawFileName = string.IsNullOrWhiteSpace(ext.fileName) ? null : ext.fileName.Trim();
        if (!string.IsNullOrWhiteSpace(rawFileName) && yielded.Add(rawFileName))
        {
            yield return rawFileName;
        }

        string? normFileName = NormalizeCandidate(ext.fileName);
        if (!string.IsNullOrWhiteSpace(normFileName) && yielded.Add(normFileName))
        {
            yield return normFileName;
        }

        string? normPathLeaf = NormalizeCandidate(ext.pathName);
        if (!string.IsNullOrWhiteSpace(normPathLeaf) && yielded.Add(normPathLeaf))
        {
            yield return normPathLeaf;
        }
    }

    public static string FormatBatchExecutionFilesSummary(string headerLine, ModBatchQueueExecutionResult batchResult)
    {
        var sb = new StringBuilder();
        sb.AppendLine(headerLine);
        sb.AppendLine();
        foreach (var fileRes in batchResult.Files)
        {
            sb.AppendLine($"• Edited: {fileRes.EditedFilePath}");
            sb.AppendLine($"  Backup: {fileRes.BackupFilePath}");
            if (fileRes.SidecarPaths.Count > 0)
            {
                sb.AppendLine($"  Sidecars: {string.Join(", ", fileRes.SidecarPaths)}");
            }
            if (!string.IsNullOrWhiteSpace(fileRes.ReEncryptedProfileId))
            {
                sb.AppendLine($"  Re-encrypted profile: {fileRes.ReEncryptedProfileId}");
            }
            if (fileRes.CatalogUpdate != null)
            {
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  Catalog updated: {fileRes.CatalogUpdate.OutputCatalogPath} (CRC 0x{fileRes.CatalogUpdate.NewCrc32:X8}, {fileRes.CatalogUpdate.NewBundleSize:N0} bytes)"));
            }
        }

        return sb.ToString().TrimEnd();
    }
}
