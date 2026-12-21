#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private string[]? _lastLoadedPaths
    {
        get => OperationCoordinator.LastLoadedPaths;
        set => OperationCoordinator.LastLoadedPaths = value;
    }

    private int _lastReadableAssetFileCount
    {
        get => OperationCoordinator.LastReadableAssetFileCount;
        set => OperationCoordinator.LastReadableAssetFileCount = value;
    }

    private int _lastEncryptedFileCount
    {
        get => OperationCoordinator.LastEncryptedFileCount;
        set => OperationCoordinator.LastEncryptedFileCount = value;
    }

    private List<StreamEncryptionBarrier> _lastDetectedBarriers
    {
        get => OperationCoordinator.LastDetectedBarriers;
        set => OperationCoordinator.LastDetectedBarriers = value;
    }

    private void EnsureLocalDecryptionLoaded(string? projectRoot = null)
        => OperationCoordinator.EnsureLocalDecryptionLoaded(projectRoot);

    private void RecordLoadedSourcePaths(string[] paths, bool isEager, bool isSingleFiles, string statusPrefix)
        => OperationCoordinator.RecordLoadedSourcePaths(paths, isEager, isSingleFiles, statusPrefix);

    private void ApplyScanCoverageToUi(ProjectScanResult? scanResult)
        => OperationCoordinator.ApplyScanCoverage(scanResult, ViewModel.ProjectSession, ViewModel.IndexingProgress);

    private void ApplyManualCoverageToUi(
        int readableAssetFiles,
        int encryptedFiles,
        IReadOnlyList<StreamEncryptionBarrier> barriers)
        => OperationCoordinator.ApplyManualCoverage(
            readableAssetFiles,
            encryptedFiles,
            barriers,
            ViewModel.ProjectSession,
            ViewModel.IndexingProgress);

    private double ComputeEffectiveLoadingProgress(double stagePercent)
        => OperationCoordinator.ComputeEffectiveLoadingProgress(stagePercent);

    private string FormatPartialCoverageSuffix()
        => OperationCoordinator.FormatPartialCoverageSuffix();

    private Task<ProjectScanResult> PromptForDecryptionKeyOnScanIfNeededAsync(
        string folderPath,
        ProjectScanResult scanResult,
        string statusPrefix)
        => OperationCoordinator.PromptForDecryptionKeyOnScanIfNeededAsync(
            folderPath,
            scanResult,
            statusPrefix,
            ViewModel.DialogService,
            ViewModel.ProjectSession,
            ViewModel.IndexingProgress,
            projectContext,
            _sqliteCache,
            (path, prefix) => GetLoadingCoordinator().ScanFolderForProgressiveIndexAsync(this, path, prefix),
            isCancelledOrClosing: () => IsWindowClosingOrClosed || _isReturningToProjectManager);

    private Task<(int ReadableCount, int EncryptedCount, IReadOnlyList<StreamEncryptionBarrier> Barriers)> InspectSingleFilesForEncryptionAsync(
        string[] filePaths,
        bool allowPrompt)
        => OperationCoordinator.InspectSingleFilesForEncryptionAsync(
            filePaths,
            allowPrompt,
            ViewModel.DialogService,
            ViewModel.ProjectSession,
            ViewModel.IndexingProgress,
            projectContext,
            isCancelledOrClosing: () => IsWindowClosingOrClosed || _isReturningToProjectManager);

    private Task OpenDecryptionSettingsCommandHandlerAsync()
        => OperationCoordinator.OpenDecryptionSettingsAsync(
            ViewModel.DialogService,
            ViewModel.ProjectSession,
            projectContext,
            _sqliteCache,
            GetCurrentCacheFolderPath(),
            StatusStripUpdate,
            loadSingleFilesAsync: (paths, allowPrompt, prefix) =>
                LoadSingleFilesCoreAsync(paths, allowPrompt: allowPrompt, statusPrefix: prefix),
            loadFolderEagerAsync: (folder, promptForKey, forceRefresh) =>
                LoadFolderEagerAsync(folder, promptForDecryptionKey: promptForKey, forceProjectAnalysisRefresh: forceRefresh),
            beginProgressiveLoadAsync: (paths, prefix, promptForKey, forceRefresh) =>
                BeginProgressiveLoadAsync(paths, prefix, promptForDecryptionKey: promptForKey, forceProjectAnalysisRefresh: forceRefresh),
            isCancelledOrClosing: () => IsWindowClosingOrClosed || _isReturningToProjectManager);

    private string? ResolveCurrentDecryptionTargetRoot()
        => OperationCoordinator.ResolveCurrentDecryptionTargetRoot(
            ViewModel.ProjectSession.ProjectFolderPath,
            GetCurrentCacheFolderPath());
}
