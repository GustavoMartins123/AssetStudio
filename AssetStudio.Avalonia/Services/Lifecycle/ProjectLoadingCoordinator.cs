#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services.Lifecycle;

internal sealed class ProjectAssetStructuresBuildResult
{
    public string? ProductName { get; init; }
    public required List<AssetItem> ExportableAssets { get; init; }
    public required List<AssetItem> NewExportableAssets { get; init; }
    public required List<GameObjectNode> SceneTreeNodes { get; init; }
    public required Dictionary<AssetStudio.Object, AssetItem> ObjectToAssetItemCache { get; init; }
    public required Dictionary<Mesh, List<Material?>> MeshToMaterialsCache { get; init; }
    public required Dictionary<Mesh, List<string>> MeshAssociatedRenderersCache { get; init; }
    public required Dictionary<Mesh, HashSet<string>> MeshSourceTypesCache { get; init; }
    public required Dictionary<Material, Texture2D?> MaterialMainTextureCache { get; init; }
    public required Dictionary<Material, Material?> MaterialPreviewMaterialCache { get; init; }
    public required Dictionary<Material, Dictionary<string, Texture2D?>> MaterialTextureSlotsCache { get; init; }
    public required SemanticAssetRelations SemanticRelations { get; init; }
    public required Dictionary<AnimationClip, Avatar?> AnimationClipAvatarCache { get; init; }
    public required Dictionary<Avatar, Mesh?> AvatarMeshCache { get; init; }
    public required Dictionary<Mesh, Avatar?> MeshAvatarCache { get; init; }
    public required Dictionary<AnimationClip, HashSet<uint>> AnimationClipTransformBindingsCache { get; init; }
    public required List<AssetClassItem> AssetClassItems { get; init; }
    public required Dictionary<AssetHandleKey, AssetItem> LazyAssetItemsByHandleId { get; init; }
    public required HashSet<AssetHandleKey> ExportableAssetHandleIds { get; init; }
    public required HashSet<ClassIDType> ExportableAssetTypes { get; init; }
}

internal interface IProjectLoadingHost
{
    MainWindowViewModel ViewModel { get; }
    AssetsManager AssetsManager { get; }
    SQLiteProjectIndexCache SqliteCache { get; }
    AppSettings AppSettings { get; }
    ProjectLaunchContext? ProjectContext { get; }
    IUiDispatcher UiDispatcher { get; }

    ProjectScanResult? CurrentScanResult { get; set; }
    bool IsWindowClosingOrClosed { get; }
    bool IsReturningToProjectManager { get; }
    long LazyIndexingSessionId { get; }
    int LastReadableAssetFileCount { get; }
    int LastEncryptedFileCount { get; }
    bool IsArenaAssetListMode { get; set; }
    bool IsBuildingAssetStructures { get; set; }
    bool IsBuildingLazyConnections { get; set; }
    int ExportableAssetCount { get; }
    int VisibleAssetCount { get; }
    IReadOnlyList<AssetItem> VisibleAssets { get; }
    VirtualAssetList VisibleAssetItems { get; }
    IReadOnlyList<AssetClassItem> AssetClassItems { get; }
    AssetClassItem? ClassFilterOverride { get; }
    string? AssetListSortMember { get; }
    bool AssetListSortDescending { get; }
    string? CurrentSearchText { get; }
    string? CurrentlySelectedUniqueId { get; }
    int ForegroundLazyLoadCount { get; }
    bool ActiveMeshMaterialsLoading { get; }
    bool IsVideoPreviewBusyForPreload { get; }

    ConcurrentDictionary<string, string> LazySourcePathBySerializedFile { get; }
    ConcurrentDictionary<string, string> LazySourceFileSearchCache { get; }
    ConcurrentDictionary<string, string> ResolvedSourcePathCache { get; }
    object PreviewCacheLock { get; }
    object PreloaderLock { get; }
    HashSet<string> PreloadedUniqueIds { get; }

    HashSet<ClassIDType>? GetSelectedFilterTypesIfNotAll();
    List<ClassIDType> GetActiveFilterTypesList();

    Task<IReadOnlyList<string>> PickOpenFilesDialogAsync(string title, bool allowMultiple);
    Task<string?> PickLoadFolderDialogAsync(string title);
    Task<string?> PickExportFolderDialogAsync(string title);
    Task<RiskyLoadChoice> ConfirmFolderLoadIfRiskyAsync(string folderPath);
    Task<(int ReadableCount, int EncryptedCount, IReadOnlyList<StreamEncryptionBarrier> Barriers)> InspectSingleFilesForEncryptionAsync(string[] filePaths, bool allowPrompt);
    Task<ProjectScanResult> PromptForDecryptionKeyOnScanIfNeededAsync(string folderPath, ProjectScanResult scanResult, string statusPrefix);

    void EnsureLocalDecryptionLoaded(string? projectRoot);
    void RecordLoadedSourcePaths(string[] paths, bool isEager, bool isSingleFiles, string statusPrefix);
    void ApplyManualCoverageToUi(int readableCount, int encryptedCount, IReadOnlyList<StreamEncryptionBarrier> barriers);
    void ApplyScanCoverageToUi(ProjectScanResult? scanResult);
    double ComputeEffectiveLoadingProgress(double stagePercent);
    string FormatPartialCoverageSuffix();
    void SaveLoadFolder(string path);
    void SaveExportFolder(string path);
    void ResetFormPreservingWorkspaceTabs();
    void PrepareWorkspaceTabsForLoadedProject();
    void ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad();
    void ApplyUnityVersionOption();
    void StartProjectAnalysisAsync(string folderPath, bool forceRefresh);
    bool PromptConfirmExternalCascade(int enqueuedSoFar, int currentFileExternalsCount);
    void ShowMemoryPressureError(MemoryPressureException ex);
    void StatusStripUpdate(string text);
    void Log(LoggerEvent loggerEvent, string message);
    void ShowIndexingProgressPanel(IndexingProgressUpdate update, int percentDecimals = 1);
    void ShowIndexingProgressPanel(ProjectIndexingState state, int percentDecimals = 1);
    void ShowIndexingProgressPanel(string status, int processedFiles, int totalFiles, int pendingFiles, double percentComplete, string currentFile, string lastReadFile, DateTime? updatedAt, int percentDecimals = 1);
    void BuildFilterTypeMenu();
    void EnsureAssetListItemsSource();
    void SyncFilterInputsToAssetListViewModel();
    Task FilterAssetListAsync(CancellationToken token);
    void FilterAssetClasses();
    void UpdateAssetClassesIncremental(List<AssetClassItem> items);
    void RefreshLazySceneHierarchyAsync(long sessionId);
    void ResetAssetGalleryThumbnails();
    void TriggerAutoRefreshActivePreviewIfNeeded();
    void SaveCurrentProjectAfterLoad(string? productName, int assetCount, int exportableAssetCount);
    void ClearObjectToAssetItemCache();
    void ClearPreviewSessionCachesAfterCacheClear();
    void ApplyEagerBuildResult(ProjectAssetStructuresBuildResult result, bool incremental);
    void ApplyEagerSceneHierarchy(List<GameObjectNode> eagerRoots);
    bool IsIdentityArenaIndices(int[] indices, int count);
    bool IsStrictlyIncreasingIndices(int[] indices, int count);
    bool ShouldPauseBackgroundWork();
    Task WaitForUserInteractionPriorityToClearAsync(CancellationToken token);
    void YieldBackgroundWorkForUserInteraction();
    string FormatAssetClass(AssetClassItem item);
    bool ShouldSkipPreloadWindowForVideo(AssetItem currentItem);
    void RemovePendingFileFromProgressiveQueue(string sourcePath);
    string? ResolveLazyHandleSourcePath(AssetHandle handle);
    void RememberLazySourcePath(string? sourcePath);
    void RememberLazyHandleSourcePath(AssetHandle handle);
    void RememberLazySourcePathForSerializedFile(string? serializedFileName, string? sourcePath);
    OperationScope? BeginScopedOperation(TaskCenterCategory category, string title, string? detail = null, bool canCancel = true, CancellationToken externalCancellationToken = default);
    ExecutionContextToken CaptureExecutionContextToken() => ExecutionContextToken.Empty;
    ShaderPreviewSceneCache? SessionShaderSceneCache => null;
    ProjectSessionScope? ProjectSessionScope => null;
}

internal sealed class ProjectLoadingCoordinator : IDisposable
{
    private static readonly WorkloadDescriptor BackgroundLoadingWorkload = new(
        WorkloadKind.Background,
        WorkloadPriority.Background,
        Source: "ProjectLoading");

    private static Task RunBackgroundAsync(Action work, CancellationToken token = default) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(BackgroundLoadingWorkload, _ =>
        {
            work();
            return Task.CompletedTask;
        }, token), token);

    private static Task<T> RunBackgroundAsync<T>(Func<T> work, CancellationToken token = default) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(BackgroundLoadingWorkload, _ => Task.FromResult(work()), token), token);

    private static Task RunBackgroundAsync(Func<CancellationToken, Task> work, CancellationToken token = default) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(BackgroundLoadingWorkload, work, token), token);

    private static Task<T> RunBackgroundAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token = default) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(BackgroundLoadingWorkload, work, token), token);

    private static void YieldBackgroundWork(IProjectLoadingHost host, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            host.WaitForUserInteractionPriorityToClearAsync(cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
    private readonly object _progressiveScanGate = new();
    private CancellationTokenSource? _progressiveScanCts;
    private bool _disposed;
    private long _lastConnectionDbWriteTicks;
    private long _loadGeneration;

    private static void ClearAssetsManagerForSession(IProjectLoadingHost host)
    {
        var hasOtherSessions = host.ProjectSessionScope != null
            ? ActiveSessionRegistry.HasOtherActiveSessions(host.ProjectSessionScope)
            : ActiveSessionRegistry.HasOtherActiveSessionsForAssetsManager(host.AssetsManager);
        host.AssetsManager.Clear(resetSharedState: !hasOtherSessions);
    }

    public void InvalidateActiveLoads() => Interlocked.Increment(ref _loadGeneration);

    private bool IsLoadSessionCurrent(
        IProjectLoadingHost host,
        ExecutionContextToken capturedToken,
        long expectedLoadGeneration,
        long expectedLazySessionId)
    {
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return false;
        }

        if (expectedLoadGeneration != 0L && Volatile.Read(ref _loadGeneration) != expectedLoadGeneration)
        {
            return false;
        }

        if (expectedLazySessionId != host.LazyIndexingSessionId)
        {
            return false;
        }

        if (capturedToken.HasSession)
        {
            var current = host.CaptureExecutionContextToken();
            if (!ExecutionContextValidator.IsSessionCurrent(capturedToken, current))
            {
                return false;
            }
        }

        return true;
    }

    public void CancelProgressiveScan()
    {
        lock (_progressiveScanGate)
        {
            CancelProgressiveScanLocked();
        }
    }

    private void CancelProgressiveScanLocked()
    {
        var previous = _progressiveScanCts;
        _progressiveScanCts = null;
        if (previous == null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_progressiveScanGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelProgressiveScanLocked();
        }
    }

    public async Task LoadFileAsync(IProjectLoadingHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        var files = await host.PickOpenFilesDialogAsync("Select Game File", true);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        if (files.Count > 0)
        {
            await LoadSingleFilesCoreAsync(host, files.ToArray(), allowPrompt: true, statusPrefix: "Loading files");
        }
    }

    public async Task LoadSingleFilesCoreAsync(
        IProjectLoadingHost host,
        string[] filePaths,
        bool allowPrompt,
        string statusPrefix)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager || filePaths == null || filePaths.Length == 0)
        {
            return;
        }

        var loadGeneration = Interlocked.Increment(ref _loadGeneration);
        var preResetToken = host.CaptureExecutionContextToken();
        var preResetSessionId = host.LazyIndexingSessionId;

        var parentFolder = Path.GetDirectoryName(filePaths[0]);
        host.EnsureLocalDecryptionLoaded(parentFolder);
        host.RecordLoadedSourcePaths(filePaths, isEager: true, isSingleFiles: true, statusPrefix: statusPrefix);

        var (readableCount, encryptedCount, barriers) = await host.InspectSingleFilesForEncryptionAsync(filePaths, allowPrompt);
        if (!IsLoadSessionCurrent(host, preResetToken, loadGeneration, preResetSessionId))
        {
            return;
        }

        host.CurrentScanResult = null;
        host.SaveLoadFolder(filePaths[0]);
        host.ResetFormPreservingWorkspaceTabs();
        var activeToken = host.CaptureExecutionContextToken();
        var activeSessionId = host.LazyIndexingSessionId;
        host.PrepareWorkspaceTabsForLoadedProject();
        host.ViewModel.UnreadableFiles.BeginLoad(parentFolder);
        host.ApplyManualCoverageToUi(readableCount, encryptedCount, barriers);
        host.StatusStripUpdate($"{statusPrefix}...");
        ClearAssetsManagerForSession(host);
        host.AssetsManager.ProjectRoot = host.AppSettings.ProjectRoot;
        host.AssetsManager.LazyLoading = false;
        host.AssetsManager.DecompressionCache = null;
        host.AssetsManager.InstanceCacheDirectory = string.Empty;
        host.ApplyUnityVersionOption();
        host.AssetsManager.ConfirmExternalCascadeCallback = allowPrompt ? host.PromptConfirmExternalCascade : null;
        try
        {
            await RunBackgroundAsync(() => host.AssetsManager.LoadFiles(filePaths));
        }
        catch (MemoryPressureException ex)
        {
            if (!IsLoadSessionCurrent(host, activeToken, loadGeneration, activeSessionId))
            {
                return;
            }
            host.ShowMemoryPressureError(ex);
            return;
        }
        catch (Exception ex)
        {
            if (!IsLoadSessionCurrent(host, activeToken, loadGeneration, activeSessionId))
            {
                return;
            }
            await host.ViewModel.DialogService.ShowErrorAsync("Load failed", $"Error loading files:\n{ex.Message}");
            host.StatusStripUpdate("Load failed.");
            return;
        }
        finally
        {
            host.AssetsManager.ConfirmExternalCascadeCallback = null;
            if (IsLoadSessionCurrent(host, activeToken, loadGeneration, activeSessionId))
            {
                host.ViewModel.UnreadableFiles.Publish();
            }
        }

        if (!IsLoadSessionCurrent(host, activeToken, loadGeneration, activeSessionId))
        {
            return;
        }

        await BuildAssetStructuresCoreAsync(host, incremental: false, showStructureProgress: false, expectedLoadGeneration: loadGeneration);
    }

    public async Task LoadFolderAsync(IProjectLoadingHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        var folderPath = await host.PickLoadFolderDialogAsync("Select Game Folder");
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(folderPath))
        {
            await BeginProgressiveLoadAsync(host, new[] { folderPath }, "Indexing folder");
        }
    }

    public async Task LoadFolderEagerCommandAsync(IProjectLoadingHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        var folderPath = await host.PickLoadFolderDialogAsync("Select Game Folder (Full / Scene Hierarchy)");
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(folderPath))
        {
            await LoadFolderEagerAsync(host, folderPath);
        }
    }

    public async Task LoadFolderEagerAsync(
        IProjectLoadingHost host,
        string folderPath,
        bool promptForDecryptionKey = true,
        bool forceProjectAnalysisRefresh = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        var loadGeneration = Interlocked.Increment(ref _loadGeneration);
        var preResetToken = host.CaptureExecutionContextToken();
        var preResetSessionId = host.LazyIndexingSessionId;

        host.EnsureLocalDecryptionLoaded(folderPath);
        host.RecordLoadedSourcePaths(new[] { folderPath }, isEager: true, isSingleFiles: false, statusPrefix: "Loading folder (Full / Scene Hierarchy)");

        var choice = await host.ConfirmFolderLoadIfRiskyAsync(folderPath);
        if (!IsLoadSessionCurrent(host, preResetToken, loadGeneration, preResetSessionId))
        {
            return;
        }

        if (choice == RiskyLoadChoice.Cancel)
        {
            host.StatusStripUpdate("Folder load cancelled.");
            return;
        }

        if (promptForDecryptionKey && host.CurrentScanResult != null && host.CurrentScanResult.HasEncryptedFiles)
        {
            host.CurrentScanResult = await host.PromptForDecryptionKeyOnScanIfNeededAsync(folderPath, host.CurrentScanResult, "Loading folder");
            if (!IsLoadSessionCurrent(host, preResetToken, loadGeneration, preResetSessionId))
            {
                return;
            }
        }

        if (choice == RiskyLoadChoice.LazyLoad)
        {
            host.RecordLoadedSourcePaths(new[] { folderPath }, isEager: false, isSingleFiles: false, statusPrefix: "Indexing folder");
            AsyncTaskObserver.Observe(
                LoadPathsProgressiveAsync(host, new[] { folderPath }, forceProjectAnalysisRefresh),
                "load-paths-progressive");
            return;
        }

        host.SaveLoadFolder(folderPath);
        host.ResetFormPreservingWorkspaceTabs();
        var activeToken = host.CaptureExecutionContextToken();
        var activeSessionId = host.LazyIndexingSessionId;
        var sessionCancellationToken = host.ProjectSessionScope?.CancellationToken ?? CancellationToken.None;
        host.PrepareWorkspaceTabsForLoadedProject();
        host.ViewModel.UnreadableFiles.BeginLoad(folderPath);
        host.ApplyScanCoverageToUi(host.CurrentScanResult);
        host.StatusStripUpdate("Loading folder (Full / Scene Hierarchy)...");
        ClearAssetsManagerForSession(host);
        host.AssetsManager.LazyLoading = false;
        host.AssetsManager.DecompressionCache = null;
        host.AssetsManager.InstanceCacheDirectory = string.Empty;
        host.AssetsManager.ProjectRoot = !string.IsNullOrWhiteSpace(host.AppSettings.ProjectRoot)
            ? host.AppSettings.ProjectRoot
            : folderPath;
        host.ApplyUnityVersionOption();
        host.StartProjectAnalysisAsync(folderPath, forceProjectAnalysisRefresh);
        using var loadScope = host.BeginScopedOperation(
            TaskCenterCategory.Loading,
            "Load folder",
            detail: folderPath,
            canCancel: true,
            externalCancellationToken: sessionCancellationToken);
        var loadToken = loadScope?.CancellationToken ?? sessionCancellationToken;
        try
        {
            await RunBackgroundAsync(ct => host.AssetsManager.LoadFolderAsync(folderPath, ct), loadToken);
            loadScope?.Complete($"Loaded folder: {folderPath}");
        }
        catch (OperationCanceledException) when (loadToken.IsCancellationRequested)
        {
            loadScope?.MarkCancelled("Folder load cancelled.");
            if (IsLoadSessionCurrent(host, activeToken, loadGeneration, activeSessionId))
            {
                host.StatusStripUpdate("Folder load cancelled.");
            }
            return;
        }
        catch (MemoryPressureException ex)
        {
            loadScope?.Fail(ex, ex.Message);
            if (!IsLoadSessionCurrent(host, activeToken, loadGeneration, activeSessionId))
            {
                return;
            }
            host.ShowMemoryPressureError(ex);
            return;
        }
        catch (Exception ex)
        {
            bool alreadyRecorded = DiagnosticExceptionClassifier.IsRecorded(ex);
            loadScope?.Fail(ex, ex.Message);
            if (!IsLoadSessionCurrent(host, activeToken, loadGeneration, activeSessionId))
            {
                return;
            }
            string compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            if (!alreadyRecorded)
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error($"Error loading folder '{folderPath}': {compact}", ex);
                }
            }
            await host.ViewModel.DialogService.ShowErrorAsync("Load failed", $"Error loading folder:\n{compact}");
            host.StatusStripUpdate($"Folder load failed: {ex.Message}");
            return;
        }
        finally
        {
            if (IsLoadSessionCurrent(host, activeToken, loadGeneration, activeSessionId))
            {
                host.ViewModel.UnreadableFiles.Publish();
            }
        }

        if (!IsLoadSessionCurrent(host, activeToken, loadGeneration, activeSessionId))
        {
            return;
        }

        await BuildAssetStructuresCoreAsync(host, incremental: false, showStructureProgress: false, expectedLoadGeneration: loadGeneration);
    }

    public Task LoadDroppedPathsAsync(IProjectLoadingHost host, string[] paths)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (paths.Length == 1 && Directory.Exists(paths[0]))
        {
            return BeginProgressiveLoadAsync(host, paths, "Indexing dropped folder");
        }

        if (paths.Any(Directory.Exists))
        {
            return BeginProgressiveLoadAsync(host, paths, "Indexing dropped paths");
        }

        return LoadSingleFilesCoreAsync(host, paths, allowPrompt: true, statusPrefix: "Loading dropped files");
    }

    public async Task BeginProgressiveLoadAsync(
        IProjectLoadingHost host,
        string[] paths,
        string statusPrefix,
        bool promptForDecryptionKey = true,
        bool forceProjectAnalysisRefresh = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        string? projectRoot = paths.Length == 1 && Directory.Exists(paths[0])
            ? paths[0]
            : (paths.Length > 0 ? Path.GetDirectoryName(Path.GetFullPath(paths[0])) : null);
        host.EnsureLocalDecryptionLoaded(projectRoot);
        host.RecordLoadedSourcePaths(paths, isEager: false, isSingleFiles: false, statusPrefix: statusPrefix);

        var preScanLoadGeneration = Volatile.Read(ref _loadGeneration);
        var preScanToken = host.CaptureExecutionContextToken();
        var preScanSessionId = host.LazyIndexingSessionId;

        host.CurrentScanResult = null;
        if (paths.Length == 1 && Directory.Exists(paths[0]))
        {
            host.CurrentScanResult = await ScanFolderForProgressiveIndexAsync(host, paths[0], statusPrefix);
            if (!IsLoadSessionCurrent(host, preScanToken, preScanLoadGeneration, preScanSessionId))
            {
                return;
            }

            if (host.CurrentScanResult == null)
            {
                return;
            }

            if (promptForDecryptionKey && host.CurrentScanResult.HasEncryptedFiles)
            {
                host.CurrentScanResult = await host.PromptForDecryptionKeyOnScanIfNeededAsync(paths[0], host.CurrentScanResult, statusPrefix);
                if (!IsLoadSessionCurrent(host, preScanToken, preScanLoadGeneration, preScanSessionId))
                {
                    return;
                }
            }
        }

        if (!IsLoadSessionCurrent(host, preScanToken, preScanLoadGeneration, preScanSessionId))
        {
            return;
        }

        await LoadPathsProgressiveAsync(host, paths, forceProjectAnalysisRefresh);
    }

    public async Task<ProjectScanResult?> ScanFolderForProgressiveIndexAsync(
        IProjectLoadingHost host,
        string folderPath,
        string statusPrefix)
    {
        ArgumentNullException.ThrowIfNull(host);

        CancellationTokenSource scanCts;
        CancellationToken token;
        lock (_progressiveScanGate)
        {
            if (_disposed)
            {
                return null;
            }

            CancelProgressiveScanLocked();
            scanCts = new CancellationTokenSource();
            _progressiveScanCts = scanCts;
            token = scanCts.Token;
        }

        try
        {
            host.StatusStripUpdate($"{statusPrefix}: scanning folder...");
            var scanProgress = new Progress<ScanProgress>(p =>
            {
                if (token.IsCancellationRequested || host.IsWindowClosingOrClosed)
                {
                    return;
                }
                if (p.TotalFiles > 0)
                {
                    host.StatusStripUpdate($"{statusPrefix}: scanning... {p.ScannedFiles:N0}/{p.TotalFiles:N0} files ({ApplicationLifecycleCoordinator.FormatBytes(p.ScannedBytes)})");
                }
                else
                {
                    host.StatusStripUpdate($"{statusPrefix}: scanning... {p.ScannedFiles:N0} files ({ApplicationLifecycleCoordinator.FormatBytes(p.ScannedBytes)})");
                }
            });

            var scanResult = await RunBackgroundAsync(() => ProjectScanner.ScanFolder(folderPath, token, scanProgress), token);
            if (!token.IsCancellationRequested && !host.IsWindowClosingOrClosed)
            {
                var encryptedPart = scanResult.EncryptedFileCount > 0
                    ? $", {scanResult.EncryptedFileCount:N0} encrypted ({scanResult.CoveragePercent:0.#}% readable)"
                    : string.Empty;
                host.StatusStripUpdate($"{statusPrefix}: scan complete. {scanResult.TotalFiles:N0} files, {ApplicationLifecycleCoordinator.FormatBytes(scanResult.TotalBytes)}, {scanResult.UnityBundleCount:N0} bundles{encryptedPart}.");
            }
            return scanResult;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            if (!host.IsWindowClosingOrClosed)
            {
                Logger.Warning($"{statusPrefix}: folder scan failed; continuing without SQLite cache validation. {ex.Message}");
                host.StatusStripUpdate($"{statusPrefix}: scan failed; indexing without cache validation.");
            }
            return null;
        }
        finally
        {
            lock (_progressiveScanGate)
            {
                if (ReferenceEquals(_progressiveScanCts, scanCts))
                {
                    _progressiveScanCts = null;
                }
            }
            scanCts.Dispose();
        }
    }

    public static List<string> ResolveColdIndexFiles(
        string folderPath,
        ProjectScanResult? scanResult,
        Action<string>? mergeSplitAssets = null,
        Func<string, string[]>? enumerateFiles = null) =>
        ProjectLoadingService.ResolveColdIndexFiles(folderPath, scanResult, mergeSplitAssets, enumerateFiles);

    public async Task LoadPathsProgressiveAsync(
        IProjectLoadingHost host,
        string[] paths,
        bool forceProjectAnalysisRefresh = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        var loadGeneration = Interlocked.Increment(ref _loadGeneration);
        host.ResetFormPreservingWorkspaceTabs();
        host.ViewModel.UnreadableFiles.BeginLoad(paths.Length > 0 && Directory.Exists(paths[0]) ? paths[0] : Path.GetDirectoryName(paths.FirstOrDefault() ?? string.Empty));
        host.ApplyScanCoverageToUi(host.CurrentScanResult);
        ClearAssetsManagerForSession(host);
        host.AssetsManager.LazyLoading = true;
        host.IsArenaAssetListMode = true;
        host.ApplyUnityVersionOption();
        host.StatusStripUpdate("Indexing assets with SQLite cache...");

        string cacheTargetFolder = string.Empty;
        if (paths.Length == 1 && Directory.Exists(paths[0]))
        {
            cacheTargetFolder = paths[0];
        }
        else if (paths.Length > 0)
        {
            cacheTargetFolder = Path.GetDirectoryName(Path.GetFullPath(paths[0])) ?? string.Empty;
        }

        host.AssetsManager.InstanceCacheDirectory = string.Empty;
        if (!string.IsNullOrEmpty(cacheTargetFolder))
        {
            host.AssetsManager.DecompressionCache = host.AppSettings.UseDiskDecompressionCache
                ? new DecompressedBundleCache(gameScopePath: cacheTargetFolder)
                : null;
            host.StartProjectAnalysisAsync(cacheTargetFolder, forceProjectAnalysisRefresh);
        }
        else
        {
            host.AssetsManager.DecompressionCache = null;
        }

        var sessionId = host.LazyIndexingSessionId;
        var capturedToken = host.CaptureExecutionContextToken();
        try
        {
            if (paths.Length == 1 && Directory.Exists(paths[0]))
            {
                var folderPath = paths[0];
                host.SaveLoadFolder(folderPath);
                host.PrepareWorkspaceTabsForLoadedProject();

                if (host.CurrentScanResult != null)
                {
                    var previousIndexingState = ProjectLoadingService.TryLoadIndexingProgress(host.SqliteCache, folderPath, host.CurrentScanResult);
                    if (previousIndexingState != null
                        && !ProjectLoadingService.IsCompletedLazyIndexingStatus(previousIndexingState.Status))
                    {
                        host.ViewModel.IndexingProgress.SetIncompletePreviousSession(previousIndexingState);
                        host.StatusStripUpdate(host.ViewModel.IndexingProgress.IncompleteSessionSummary);
                    }

                    var displayAllChecked = host.ViewModel.Options.DisplayAll;
                    var filterText = host.CurrentSearchText;
                    var classFilter = host.ClassFilterOverride;
                    var selectedTypes = host.GetSelectedFilterTypesIfNotAll();
                    var sortMember = host.AssetListSortMember;
                    var sortDescending = host.AssetListSortDescending;
                    var scanResultSnapshot = host.CurrentScanResult;
                    var signature = host.SqliteCache.GetFolderSignature(scanResultSnapshot);

                    host.StatusStripUpdate("Loading project index from cache...");
                    var warmResult = await RunBackgroundAsync(() =>
                    {
                        if (previousIndexingState != null
                            && (string.Equals(previousIndexingState.Status, "running", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(previousIndexingState.Status, "saving_index", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(previousIndexingState.Status, "cancelling", StringComparison.OrdinalIgnoreCase)))
                        {
                            host.SqliteCache.TryRecoverInterruptedIndexing(folderPath, signature);
                        }

                        if (!host.SqliteCache.LoadIndexCacheIntoProjectIndex(
                            folderPath,
                            signature,
                            host.AssetsManager.ProjectIndex,
                            out var loadedSources,
                            out var missingPaths))
                        {
                            return (Loaded: false, MissingPaths: false, ExportableIndices: (List<int>?)null, ExportableBitset: (ulong[]?)null, ExportableTypes: (HashSet<ClassIDType>?)null, ClassItems: (List<AssetClassItem>?)null, VisibleIndices: (int[]?)null);
                        }

                        if (missingPaths)
                        {
                            host.AssetsManager.ProjectIndex.Clear();
                            host.UiDispatcher.Post(() =>
                            {
                                if (IsLoadSessionCurrent(host, capturedToken, loadGeneration, sessionId))
                                {
                                    host.ResetAssetGalleryThumbnails();
                                }
                            });
                            return (Loaded: false, MissingPaths: true, ExportableIndices: (List<int>?)null, ExportableBitset: (ulong[]?)null, ExportableTypes: (HashSet<ClassIDType>?)null, ClassItems: (List<AssetClassItem>?)null, VisibleIndices: (int[]?)null);
                        }

                        if (loadedSources != null)
                        {
                            for (var i = 0; i < loadedSources.Count; i++)
                            {
                                var src = loadedSources[i];
                                if (!string.IsNullOrWhiteSpace(src.OriginalPath))
                                {
                                    host.RememberLazySourcePathForSerializedFile(src.SerializedFileName, src.OriginalPath);
                                    host.RememberLazySourcePathForSerializedFile(LazyAssetResolutionService.GetSafeFileName(src.OriginalPath), src.OriginalPath);
                                }
                            }
                        }

                        for (var i = 0; i < scanResultSnapshot.Files.Count; i++)
                        {
                            host.RememberLazySourcePath(scanResultSnapshot.Files[i].Path);
                        }

                        _ = host.AssetsManager.ProjectIndex.DrainPendingIndices();

                        var arena = host.AssetsManager.ProjectIndex.Arena;
                        var snapshotCt = host.ProjectSessionScope?.CancellationToken ?? CancellationToken.None;
                        var (localExportable, bitset, localTypes) = BuildExportableArenaSnapshot(arena, displayAllChecked, snapshotCt);

                        var classItems = AssetListQuery.BuildArenaAssetClassItems(arena);
                        var visible = AssetListQuery.FilterArena(arena, CollectionsMarshal.AsSpan(localExportable), classFilter, selectedTypes, filterText, snapshotCt);
                        AssetListQuery.SortArenaInPlace(arena, visible, visible.Length, sortMember, sortDescending);

                        AvaloniaAdaptiveMemoryBridge.TryEvaluateActivePressure(snapshotCt);
                        return (Loaded: true, MissingPaths: false, ExportableIndices: localExportable, ExportableBitset: bitset, ExportableTypes: localTypes, ClassItems: classItems, VisibleIndices: visible);
                    });

                    if (!IsLoadSessionCurrent(host, capturedToken, loadGeneration, sessionId))
                    {
                        return;
                    }

                    if (warmResult.MissingPaths)
                    {
                        Logger.Info("SQLite index cache is missing source paths; rebuilding it once.");
                    }
                    else if (warmResult.Loaded && warmResult.ExportableIndices != null && warmResult.VisibleIndices != null)
                    {
                        host.ViewModel.IsIndexingActive = true;
                        host.ViewModel.IsPauseEnabled = false;
                        host.ViewModel.IsResumeEnabled = false;
                        host.ViewModel.IsStopEnabled = false;

                        try
                        {
                            var isSorted = !string.IsNullOrEmpty(sortMember);
                            var isIdentity = !isSorted && host.IsIdentityArenaIndices(warmResult.VisibleIndices, warmResult.VisibleIndices.Length);
                            var isStrictlyIncreasing = !isSorted && (isIdentity || host.IsStrictlyIncreasingIndices(warmResult.VisibleIndices, warmResult.VisibleIndices.Length));

                            host.ViewModel.AssetList.ApplyWarmArenaState(
                                host.AssetsManager.ProjectIndex,
                                warmResult.ExportableIndices,
                                warmResult.ExportableBitset!,
                                warmResult.ExportableTypes!,
                                warmResult.ClassItems!,
                                warmResult.VisibleIndices,
                                isStrictlyIncreasing,
                                isIdentity);

                            host.BuildFilterTypeMenu();
                            host.EnsureAssetListItemsSource();
                            host.FilterAssetClasses();
                            host.RefreshLazySceneHierarchyAsync(sessionId);
                            host.ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad();

                            host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(100);
                            host.StatusStripUpdate($"Loaded from cache. Showing {host.VisibleAssetCount:N0} assets.{host.FormatPartialCoverageSuffix()}");
                            RestoreUnreadableFilesFromCache(host.SqliteCache, host.ViewModel.UnreadableFiles, folderPath, scanResultSnapshot);

                            if (host.CurrentScanResult == null
                                || !string.Equals(host.SqliteCache.GetFolderSignature(host.CurrentScanResult), signature, StringComparison.Ordinal))
                            {
                                Logger.Warning($"Skipping lazy connection build for '{folderPath}': scan signature changed after warm cache load.");
                                return;
                            }

                            await BuildLazyConnectionsIfNeededAsync(host, paths);
                            if (!IsLoadSessionCurrent(host, capturedToken, loadGeneration, sessionId))
                            {
                                return;
                            }

                            if (ProjectLoadingService.ShouldSkipLazyStructureBuildUntilConnectionsAreSaved(
                                host.SqliteCache,
                                host.AssetsManager.LazyLoading,
                                host.CurrentScanResult,
                                paths,
                                state => host.ShowIndexingProgressPanel(state),
                                host.StatusStripUpdate))
                            {
                                return;
                            }

                            if (ProjectLoadingService.HasCompletedLazyStructureBuild(host.SqliteCache, folderPath, scanResultSnapshot))
                            {
                                var completedStructureState = ProjectLoadingService.TryLoadIndexingProgress(host.SqliteCache, folderPath, scanResultSnapshot);
                                if (completedStructureState != null)
                                {
                                    host.ShowIndexingProgressPanel(completedStructureState);
                                }
                                host.SaveCurrentProjectAfterLoad(null, host.AssetsManager.ProjectIndex.Count, host.ExportableAssetCount);
                                return;
                            }

                            await BuildAssetStructuresCoreAsync(host, incremental: true, showStructureProgress: true, expectedLoadGeneration: loadGeneration);
                            return;
                        }
                        finally
                        {
                            if (!host.IsWindowClosingOrClosed)
                            {
                                host.ViewModel.IsIndexingActive = false;
                                host.ViewModel.IsPauseEnabled = false;
                                host.ViewModel.IsResumeEnabled = false;
                                host.ViewModel.IsStopEnabled = false;
                            }
                        }
                    }
                }

                var incDisplayAll = host.ViewModel.Options.DisplayAll;
                var incClassFilter = host.ClassFilterOverride;
                var incSelectedTypes = host.GetSelectedFilterTypesIfNotAll();
                var incFilterText = host.CurrentSearchText;
                var incSortMember = host.AssetListSortMember;
                var incSortDescending = host.AssetListSortDescending;
                var incScanSnapshot = host.CurrentScanResult;

                host.StatusStripUpdate("Checking incremental index cache delta...");
                var coldPlanResult = await RunBackgroundAsync(() =>
                {
                    SQLiteProjectIndexCache.IncrementalProjectDeltaPlan? plan = null;
                    List<SourceFileMetadata>? unchangedSources = null;
                    List<string> filesToIndex;

                    if (incScanSnapshot != null)
                    {
                        filesToIndex = ProjectLoadingService.ResolveSelectiveColdIndexFiles(
                            host.SqliteCache,
                            folderPath,
                            incScanSnapshot,
                            host.AssetsManager.ProjectIndex,
                            out plan,
                            out unchangedSources,
                            maxDirtyRatio: 0.50);
                    }
                    else
                    {
                        filesToIndex = ResolveColdIndexFiles(folderPath, incScanSnapshot);
                    }

                    if (plan == null || !plan.CanApplyIncremental || host.AssetsManager.ProjectIndex.Count == 0)
                    {
                        return (
                            FilesToIndex: filesToIndex,
                            DeltaPlan: (SQLiteProjectIndexCache.IncrementalProjectDeltaPlan?)null,
                            HasHydratedUnchanged: false,
                            ExportableIndices: (List<int>?)null,
                            ExportableBitset: (ulong[]?)null,
                            ExportableTypes: (HashSet<ClassIDType>?)null,
                            ClassItems: (List<AssetClassItem>?)null,
                            VisibleIndices: (int[]?)null);
                    }

                    if (unchangedSources != null)
                    {
                        for (var i = 0; i < unchangedSources.Count; i++)
                        {
                            var src = unchangedSources[i];
                            if (!string.IsNullOrWhiteSpace(src.OriginalPath))
                            {
                                host.RememberLazySourcePathForSerializedFile(src.SerializedFileName, src.OriginalPath);
                                host.RememberLazySourcePathForSerializedFile(LazyAssetResolutionService.GetSafeFileName(src.OriginalPath), src.OriginalPath);
                            }
                        }
                    }

                    if (incScanSnapshot != null)
                    {
                        for (var i = 0; i < incScanSnapshot.Files.Count; i++)
                        {
                            host.RememberLazySourcePath(incScanSnapshot.Files[i].Path);
                        }
                    }

                    _ = host.AssetsManager.ProjectIndex.DrainPendingIndices();

                    var arena = host.AssetsManager.ProjectIndex.Arena;
                    var incCt = host.ProjectSessionScope?.CancellationToken ?? CancellationToken.None;
                    var (localExportable, bitset, localTypes) = BuildExportableArenaSnapshot(arena, incDisplayAll, incCt);

                    var classItems = AssetListQuery.BuildArenaAssetClassItems(arena);
                    var visible = AssetListQuery.FilterArena(arena, CollectionsMarshal.AsSpan(localExportable), incClassFilter, incSelectedTypes, incFilterText, incCt);
                    AssetListQuery.SortArenaInPlace(arena, visible, visible.Length, incSortMember, incSortDescending);

                    AvaloniaAdaptiveMemoryBridge.TryEvaluateActivePressure(incCt);

                    return (
                        FilesToIndex: filesToIndex,
                        DeltaPlan: plan,
                        HasHydratedUnchanged: true,
                        ExportableIndices: (List<int>?)localExportable,
                        ExportableBitset: (ulong[]?)bitset,
                        ExportableTypes: (HashSet<ClassIDType>?)localTypes,
                        ClassItems: (List<AssetClassItem>?)classItems,
                        VisibleIndices: (int[]?)visible);
                });

                if (!IsLoadSessionCurrent(host, capturedToken, loadGeneration, sessionId))
                {
                    return;
                }

                if (coldPlanResult.HasHydratedUnchanged
                    && coldPlanResult.DeltaPlan != null
                    && coldPlanResult.ExportableIndices != null
                    && coldPlanResult.VisibleIndices != null)
                {
                    var isSorted = !string.IsNullOrEmpty(incSortMember);
                    var isIdentity = !isSorted && host.IsIdentityArenaIndices(coldPlanResult.VisibleIndices, coldPlanResult.VisibleIndices.Length);
                    var isStrictlyIncreasing = !isSorted && (isIdentity || host.IsStrictlyIncreasingIndices(coldPlanResult.VisibleIndices, coldPlanResult.VisibleIndices.Length));

                    host.ViewModel.AssetList.ApplyWarmArenaState(
                        host.AssetsManager.ProjectIndex,
                        coldPlanResult.ExportableIndices,
                        coldPlanResult.ExportableBitset!,
                        coldPlanResult.ExportableTypes!,
                        coldPlanResult.ClassItems!,
                        coldPlanResult.VisibleIndices,
                        isStrictlyIncreasing,
                        isIdentity);

                    host.BuildFilterTypeMenu();
                    host.EnsureAssetListItemsSource();
                    host.FilterAssetClasses();
                    host.RefreshLazySceneHierarchyAsync(sessionId);

                    if (coldPlanResult.FilesToIndex.Count == 0 && incScanSnapshot != null)
                    {
                        var currentIncSignature = host.SqliteCache.GetFolderSignature(incScanSnapshot);
                        var hasUnexplainedSignatureDrift = coldPlanResult.DeltaPlan.HasUnmappedResourceChanges
                            || (coldPlanResult.DeltaPlan.DeletedFilePaths.Count == 0
                                && (coldPlanResult.DeltaPlan.HasResourceFileChanges
                                    || !string.Equals(coldPlanResult.DeltaPlan.PreviousSignature, currentIncSignature, StringComparison.Ordinal)));
                        if (hasUnexplainedSignatureDrift)
                        {
                            Logger.Warning(
                                $"Folder signature changed for '{folderPath}' with no dirty serialized/bundle files; rebuilding index to avoid stamping stale previews or dependents.");
                            host.AssetsManager.ProjectIndex.Clear();
                            var fallbackFiles = ResolveColdIndexFiles(folderPath, incScanSnapshot);
                            if (fallbackFiles.Count == 0)
                            {
                                host.StatusStripUpdate("No Unity files found.");
                                return;
                            }

                            foreach (var file in fallbackFiles)
                            {
                                host.RememberLazySourcePath(file);
                            }

                            StartProgressiveIndexing(host, fallbackFiles, paths);
                            return;
                        }

                        host.ViewModel.IsIndexingActive = true;
                        host.ViewModel.IsPauseEnabled = false;
                        host.ViewModel.IsResumeEnabled = false;
                        host.ViewModel.IsStopEnabled = false;
                        try
                        {
                            host.StatusStripUpdate($"Updating index cache incrementally ({coldPlanResult.DeltaPlan.DeletedFilePaths.Count:N0} removed file(s))...");
                            await RunBackgroundAsync(() => ProjectLoadingService.SaveIncrementalIndexDelta(
                                host.SqliteCache,
                                host.AssetsManager,
                                folderPath,
                                incScanSnapshot,
                                coldPlanResult.DeltaPlan,
                                reindexedFilePaths: Array.Empty<string>(),
                                showProgressPanel: (update, decimals) => host.ShowIndexingProgressPanel(update, decimals)));

                            if (!IsLoadSessionCurrent(host, capturedToken, loadGeneration, sessionId))
                            {
                                return;
                            }

                            FinishUnreadableFilesAfterIndexing(host.SqliteCache, host.ViewModel.UnreadableFiles, new[] { folderPath }, Array.Empty<string>(), incScanSnapshot, wasCancelled: false);
                            host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(100);
                            host.StatusStripUpdate($"Updated index incrementally. Showing {host.VisibleAssetCount:N0} assets.{host.FormatPartialCoverageSuffix()}");

                            if (coldPlanResult.DeltaPlan.RequiresFullSemanticRebuild)
                            {
                                await BuildLazyConnectionsIfNeededAsync(host, paths, force: true);
                            }
                            else if (ProjectLoadingService.HasSavedSemanticRelations(host.SqliteCache, folderPath, incScanSnapshot))
                            {
                                await BuildLazyConnectionsIfNeededAsync(
                                    host,
                                    paths,
                                    force: true,
                                    incrementalSourcePaths: coldPlanResult.DeltaPlan.AffectedSemanticFilePaths,
                                    replaceExisting: false);
                            }
                            else
                            {
                                await BuildLazyConnectionsIfNeededAsync(host, paths);
                            }

                            if (!IsLoadSessionCurrent(host, capturedToken, loadGeneration, sessionId))
                            {
                                return;
                            }

                            await BuildAssetStructuresCoreAsync(host, incremental: true, showStructureProgress: true, expectedLoadGeneration: loadGeneration);
                            return;
                        }
                        finally
                        {
                            if (!host.IsWindowClosingOrClosed)
                            {
                                host.ViewModel.IsIndexingActive = false;
                                host.ViewModel.IsPauseEnabled = false;
                                host.ViewModel.IsResumeEnabled = false;
                                host.ViewModel.IsStopEnabled = false;
                            }
                        }
                    }

                    host.StatusStripUpdate($"Reusing {coldPlanResult.DeltaPlan.UnchangedFilePaths.Count:N0} cached file(s); indexing {coldPlanResult.FilesToIndex.Count:N0} new/changed file(s)...");
                }

                var coldFiles = coldPlanResult.FilesToIndex;
                if (coldFiles.Count == 0)
                {
                    host.StatusStripUpdate("No Unity files found.");
                    return;
                }

                foreach (var file in coldFiles)
                {
                    host.RememberLazySourcePath(file);
                }

                StartProgressiveIndexing(host, coldFiles, paths, coldPlanResult.DeltaPlan, coldPlanResult.DeltaPlan != null ? coldFiles : null);
                return;
            }

            var targetFolder = Path.GetDirectoryName(Path.GetFullPath(paths[0])) ?? string.Empty;
            if (!string.IsNullOrEmpty(targetFolder))
            {
                host.SaveLoadFolder(targetFolder);
                await Task.Run(() => ImportHelper.MergeSplitAssets(targetFolder, false));
            }

            host.PrepareWorkspaceTabsForLoadedProject();

            var list = paths
                .SelectMany(path => Directory.Exists(path)
                    ? ImportHelper.GetFilesSafe(path, "*.*", true)
                    : new[] { path })
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var files = await Task.Run(() => ImportHelper.ProcessingSplitFiles(list).ToList());

            if (!IsLoadSessionCurrent(host, capturedToken, loadGeneration, sessionId))
            {
                return;
            }

            if (files.Count == 0)
            {
                host.StatusStripUpdate("No Unity files found.");
                return;
            }

            foreach (var file in files)
            {
                host.RememberLazySourcePath(file);
            }

            StartProgressiveIndexing(host, files, paths);
        }
        catch (Exception ex)
        {
            if (!IsLoadSessionCurrent(host, capturedToken, loadGeneration, sessionId))
            {
                return;
            }
            await host.ViewModel.DialogService.ShowErrorAsync("Load failed", $"Error during progressive load:\n{ex.Message}");
            host.StatusStripUpdate("Progressive load failed.");
        }
    }

    public void StartProgressiveIndexing(
        IProjectLoadingHost host,
        List<string> files,
        string[] paths,
        SQLiteProjectIndexCache.IncrementalProjectDeltaPlan? incrementalDeltaPlan = null,
        IReadOnlyCollection<string>? incrementalTargetFiles = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        host.ViewModel.IsIndexingActive = true;
        host.ViewModel.IsPauseEnabled = true;
        host.ViewModel.IsResumeEnabled = false;
        host.ViewModel.IsStopEnabled = true;
        host.ShowIndexingProgressPanel("running", 0, files.Count, files.Count, 0, string.Empty, string.Empty, null);

        var indexingSessionId = host.LazyIndexingSessionId;
        var indexingLoadGeneration = Volatile.Read(ref _loadGeneration);
        var indexingExecutionToken = host.CaptureExecutionContextToken();
        string? committedIndexSignature = null;
        var activeFilters = host.GetActiveFilterTypesList();

        host.ViewModel.LoadingService.StartProgressiveIndexing(
            host.AssetsManager,
            files,
            paths,
            host.CurrentScanResult,
            activeFilters,
            host.ShouldPauseBackgroundWork,
            host.WaitForUserInteractionPriorityToClearAsync,
            (progressPercent, statusText) =>
            {
                host.UiDispatcher.Post(() =>
                {
                    if (!IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
                    {
                        return;
                    }

                    host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(progressPercent);
                    var addedAssets = AppendNewLazyAssetsFromProjectIndex(host);
                    host.StatusStripUpdate(addedAssets > 0
                        ? $"{statusText} | Showing {host.VisibleAssetCount:N0} assets (+{addedAssets:N0}){host.FormatPartialCoverageSuffix()}"
                        : $"{statusText} | Showing {host.VisibleAssetCount:N0} assets{host.FormatPartialCoverageSuffix()}");
                });
            },
            ex =>
            {
                host.UiDispatcher.Post(() =>
                {
                    if (!IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
                    {
                        return;
                    }
                    host.ShowMemoryPressureError(ex);
                    host.ViewModel.IsPauseEnabled = false;
                    host.ViewModel.IsResumeEnabled = true;
                    host.StatusStripUpdate("Indexing paused due to high memory pressure.");
                });
            },
            () =>
            {
                host.UiDispatcher.Post(() =>
                {
                    if (IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
                    {
                        AppendNewLazyAssetsFromProjectIndex(host);
                    }
                });
            },
            (folderPath, scanResult) =>
            {
                if (!IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
                {
                    return;
                }

                host.CurrentScanResult = scanResult;
                if (incrementalDeltaPlan != null)
                {
                    ProjectLoadingService.SaveIncrementalIndexDelta(
                        host.SqliteCache,
                        host.AssetsManager,
                        folderPath,
                        scanResult,
                        incrementalDeltaPlan,
                        incrementalTargetFiles,
                        showProgressPanel: (update, decimals) => host.ShowIndexingProgressPanel(update, decimals));
                }
                else
                {
                    ProjectLoadingService.SaveIndexCache(
                        host.SqliteCache,
                        host.AssetsManager,
                        folderPath,
                        scanResult,
                        preserveSemanticRelations: false,
                        progress: null,
                        showProgressPanel: (update, decimals) => host.ShowIndexingProgressPanel(update, decimals));
                }
                Volatile.Write(ref committedIndexSignature, host.SqliteCache.GetFolderSignature(scanResult));
            },
            update =>
            {
                if (!IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
                {
                    return;
                }
                ProjectLoadingService.TrySaveIndexingProgress(host.SqliteCache, paths, host.CurrentScanResult, update);
                host.ShowIndexingProgressPanel(update);
            },
            (wasCancelled, finalLoadedCount, originalTotal) =>
            {
                host.UiDispatcher.Post(() => AsyncTaskObserver.Observe(
                    FinalizeProgressiveIndexingOnUiAsync(
                        host,
                        indexingSessionId,
                        indexingLoadGeneration,
                        indexingExecutionToken,
                        paths,
                        files,
                        incrementalDeltaPlan,
                        Volatile.Read(ref committedIndexSignature),
                        wasCancelled,
                        finalLoadedCount,
                        originalTotal),
                    "finalize-progressive-indexing"));
            },
            onHandleBatchReady: batch =>
            {
                if (batch == null || batch.Count == 0)
                {
                    return;
                }

                var arenaIndices = new int[batch.Count];
                var validCount = 0;
                string? lastOriginalPath = null;
                string? lastSerializedFile = null;
                for (var i = 0; i < batch.Count; i++)
                {
                    var handle = batch[i];
                    if (handle == null)
                    {
                        continue;
                    }

                    var originalPath = handle.OriginalPath;
                    var serializedFile = handle.SerializedFileName;
                    if (!string.Equals(originalPath, lastOriginalPath, StringComparison.Ordinal)
                        || !string.Equals(serializedFile, lastSerializedFile, StringComparison.Ordinal))
                    {
                        host.RememberLazyHandleSourcePath(handle);
                        lastOriginalPath = originalPath;
                        lastSerializedFile = serializedFile;
                    }

                    var arenaIndex = handle.ArenaIndex;
                    if (arenaIndex < 0 && handle.TryGetKey(out var key))
                    {
                        host.AssetsManager.ProjectIndex.TryGetIndex(key, out arenaIndex);
                    }

                    if (arenaIndex >= 0)
                    {
                        arenaIndices[validCount++] = arenaIndex;
                    }
                }

                if (validCount == 0)
                {
                    return;
                }

                if (validCount < arenaIndices.Length)
                {
                    Array.Resize(ref arenaIndices, validCount);
                }

                host.UiDispatcher.Post(() =>
                {
                    if (IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
                    {
                        AppendLazyArenaIndices(host, arenaIndices);
                    }
                });
            },
            handleFlushBatchSize: AssetLoadingService.DefaultHandleFlushBatchSize,
            saveReconciledCacheCallback: (folderPath, validatedScanResult, reconciledHandles) =>
            {
                if (!IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
                {
                    return;
                }

                host.CurrentScanResult = validatedScanResult;
                if (incrementalDeltaPlan != null && reconciledHandles == null)
                {
                    ProjectLoadingService.SaveIncrementalIndexDelta(
                        host.SqliteCache,
                        host.AssetsManager,
                        folderPath,
                        validatedScanResult,
                        incrementalDeltaPlan,
                        incrementalTargetFiles,
                        showProgressPanel: (update, decimals) => host.ShowIndexingProgressPanel(update, decimals));
                }
                else
                {
                    ProjectLoadingService.SaveIndexCache(
                        host.SqliteCache,
                        host.AssetsManager,
                        folderPath,
                        validatedScanResult,
                        preserveSemanticRelations: false,
                        progress: null,
                        showProgressPanel: (update, decimals) => host.ShowIndexingProgressPanel(update, decimals),
                        handlesOverride: reconciledHandles);
                }
                Volatile.Write(ref committedIndexSignature, host.SqliteCache.GetFolderSignature(validatedScanResult));
            });
    }

    private async Task FinalizeProgressiveIndexingOnUiAsync(
        IProjectLoadingHost host,
        long indexingSessionId,
        long indexingLoadGeneration,
        ExecutionContextToken indexingExecutionToken,
        string[] paths,
        List<string> files,
        SQLiteProjectIndexCache.IncrementalProjectDeltaPlan? incrementalDeltaPlan,
        string? expectedSig,
        bool wasCancelled,
        int finalLoadedCount,
        int originalTotal)
    {
        if (!IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
        {
            return;
        }

        try
        {
            host.ViewModel.IsIndexingActive = false;
            FinishUnreadableFilesAfterIndexing(host.SqliteCache, host.ViewModel.UnreadableFiles, paths, files, host.CurrentScanResult, wasCancelled);
            var rawFinalPercent = originalTotal == 0 ? 100.0 : (double)finalLoadedCount / originalTotal * 100.0;
            var effectiveFinalPercent = host.ComputeEffectiveLoadingProgress(wasCancelled ? rawFinalPercent : 100.0);
            host.ViewModel.LoadingProgress = effectiveFinalPercent;
            host.StatusStripUpdate(wasCancelled
                ? $"Indexing cancelled. Indexed: {finalLoadedCount:N0} / {originalTotal:N0} files ({effectiveFinalPercent:0.#}%){host.FormatPartialCoverageSuffix()}"
                : $"Indexing finished. Total files: {originalTotal:N0}{host.FormatPartialCoverageSuffix()}");
            AppendNewLazyAssetsFromProjectIndex(host);

            if (!wasCancelled)
            {
                var hasDirectoryTarget = paths.Length == 1 && Directory.Exists(paths[0]);
                if (hasDirectoryTarget
                    && (string.IsNullOrEmpty(expectedSig)
                        || host.CurrentScanResult == null
                        || !string.Equals(host.SqliteCache.GetFolderSignature(host.CurrentScanResult), expectedSig, StringComparison.Ordinal)
                        || !host.SqliteCache.HasCompletedIndexForSignature(paths[0], expectedSig)))
                {
                    Logger.Warning($"Skipping lazy connection build for '{paths[0]}': index cache was not committed cleanly for the current folder signature.");
                    return;
                }

                if (incrementalDeltaPlan != null
                    && !incrementalDeltaPlan.RequiresFullSemanticRebuild
                    && host.CurrentScanResult != null
                    && hasDirectoryTarget
                    && ProjectLoadingService.HasSavedSemanticRelations(host.SqliteCache, paths[0], host.CurrentScanResult))
                {
                    await BuildLazyConnectionsIfNeededAsync(
                        host,
                        paths,
                        force: true,
                        incrementalSourcePaths: incrementalDeltaPlan.AffectedSemanticFilePaths,
                        replaceExisting: false);
                }
                else
                {
                    await BuildLazyConnectionsIfNeededAsync(host, paths, force: true);
                }

                if (!IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
                {
                    return;
                }

                if (ProjectLoadingService.ShouldSkipLazyStructureBuildUntilConnectionsAreSaved(
                    host.SqliteCache,
                    host.AssetsManager.LazyLoading,
                    host.CurrentScanResult,
                    paths,
                    state => host.ShowIndexingProgressPanel(state),
                    host.StatusStripUpdate))
                {
                    return;
                }
            }

            if (!IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
            {
                return;
            }

            await BuildAssetStructuresCoreAsync(host, incremental: true, showStructureProgress: !wasCancelled, expectedLoadGeneration: indexingLoadGeneration);
        }
        catch (Exception ex)
        {
            if (!IsLoadSessionCurrent(host, indexingExecutionToken, indexingLoadGeneration, indexingSessionId))
            {
                return;
            }
            Logger.Error($"Failed to finish lazy indexing: {ex}", ex);
            host.StatusStripUpdate("Lazy indexing finalization failed.");
        }
    }

    public int AppendNewLazyAssetsFromProjectIndex(IProjectLoadingHost host, int? maxHandlesToDrain = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.AssetsManager.LazyLoading)
        {
            return 0;
        }

        var pendingIndices = maxHandlesToDrain.HasValue
            ? host.AssetsManager.ProjectIndex.DrainPendingIndices(maxHandlesToDrain.Value)
            : host.AssetsManager.ProjectIndex.DrainPendingIndices();

        return AppendLazyArenaIndices(host, pendingIndices);
    }

    public int AppendLazyArenaIndices(IProjectLoadingHost host, ReadOnlySpan<int> pendingIndices)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.AssetsManager.LazyLoading || pendingIndices.IsEmpty)
        {
            return 0;
        }

        host.EnsureAssetListItemsSource();
        host.SyncFilterInputsToAssetListViewModel();
        var addedCount = host.ViewModel.AssetList.AppendLazyArenaIndices(
            pendingIndices,
            host.ViewModel.Options.DisplayAll,
            ProjectLoadingService.IsLazyExportableType,
            (serializedFileName, originalPath) =>
            {
                host.RememberLazySourcePathForSerializedFile(serializedFileName, originalPath);
                host.RememberLazySourcePathForSerializedFile(LazyAssetResolutionService.GetSafeFileName(originalPath), originalPath);
            },
            out var filterTypesChanged);

        if (filterTypesChanged)
        {
            host.BuildFilterTypeMenu();
        }

        if (addedCount > 0)
        {
            host.StatusStripUpdate(host.ViewModel.AssetList.StatusSummary);
        }

        return addedCount;
    }

    public static void UpdateLazyAssetItemHandle(AssetItem assetItem, AssetHandle handle)
    {
        assetItem.Handle = handle;
        assetItem.SourceFile = handle.SourceFile;
        assetItem.Type = handle.Type;
        assetItem.PathID = handle.PathID;
        assetItem.Size = handle.ByteSize;
        assetItem.FullSize = handle.ByteSize;
        assetItem.Name = handle.Name ?? string.Empty;
        assetItem.Container = handle.Container ?? string.Empty;
    }

    public Task BuildAssetStructuresAsync(
        IProjectLoadingHost host,
        bool incremental = false,
        bool showStructureProgress = false) =>
        BuildAssetStructuresCoreAsync(host, incremental, showStructureProgress, expectedLoadGeneration: 0L);

    private async Task BuildAssetStructuresCoreAsync(
        IProjectLoadingHost host,
        bool incremental,
        bool showStructureProgress,
        long expectedLoadGeneration)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsBuildingAssetStructures || host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        host.IsBuildingAssetStructures = true;
        var structureSessionId = host.LazyIndexingSessionId;
        var structureExecutionToken = host.CaptureExecutionContextToken();
        var isLazyStructure = host.AssetsManager.LazyLoading;
        var publishStructureProgress = showStructureProgress && isLazyStructure && host.CurrentScanResult != null;
        const int structureBuildSteps = 6;

        bool IsStructureAborted() =>
            !IsLoadSessionCurrent(host, structureExecutionToken, expectedLoadGeneration, structureSessionId);

        void PublishStructureStage(int processedSteps, string stage)
        {
            if (publishStructureProgress && !IsStructureAborted())
            {
                PublishStructureBuildProgress(host, "building_structure", processedSteps, structureBuildSteps, stage);
            }
        }

        try
        {
            if (host.AssetsManager.assetsFileList.Count == 0 && (!host.AssetsManager.LazyLoading || host.AssetsManager.ProjectIndex.Count == 0))
            {
                if (host.LastEncryptedFileCount > 0)
                {
                    host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(100);
                    host.ShowIndexingProgressPanel(
                        "completed",
                        host.LastReadableAssetFileCount,
                        host.LastReadableAssetFileCount + host.LastEncryptedFileCount,
                        0,
                        0,
                        "Encrypted files require a decryption key",
                        string.Empty,
                        null);
                    host.StatusStripUpdate($"0% loaded — {host.LastEncryptedFileCount:N0} encrypted file(s) skipped. Use 'Set Decryption Key...' to unlock and re-analyze.");
                }
                else
                {
                    host.StatusStripUpdate("No Unity file can be loaded.");
                }
                return;
            }

            host.StatusStripUpdate("Building asset structures...");
            PublishStructureStage(0, "Preparing asset structure build");

            bool displayAllChecked = host.ViewModel.Options.DisplayAll;
            List<SerializedFile> filesListSnapshot;
            lock (host.AssetsManager.loadLock)
            {
                filesListSnapshot = host.AssetsManager.assetsFileList.ToList();
            }

            if (host.AssetsManager.LazyLoading)
            {
                var lazySessionCt = host.ProjectSessionScope?.CancellationToken ?? CancellationToken.None;
                var lazyResult = await RunBackgroundAsync(() =>
                {
                    PublishStructureStage(1, "Collecting containers and arena indices");
                    var localContainers = new List<AssetContainerReference>();
                    foreach (var assetsFile in filesListSnapshot)
                    {
                        YieldBackgroundWork(host, lazySessionCt);

                        foreach (var asset in assetsFile.SnapshotObjects())
                        {
                            if (asset is AssetBundle or ResourceManager)
                            {
                                localContainers.AddRange(AssetContainerProjection.CollectReferences(asset));
                            }
                        }
                    }

                    PublishStructureStage(2, "Linking container paths");
                    host.AssetsManager.ApplyIndexedAssetContainers(localContainers);
                    localContainers.Clear();

                    PublishStructureStage(3, "Indexing arena records");
                    var projectIndex = host.AssetsManager.ProjectIndex;
                    var arena = projectIndex.Arena;
                    _ = projectIndex.DrainPendingIndices();
                    var (localExportable, localBitset, localTypes) = BuildExportableArenaSnapshot(arena, displayAllChecked, lazySessionCt);
                    AvaloniaAdaptiveMemoryBridge.TryEvaluateActivePressure(lazySessionCt);

                    PublishStructureStage(4, "Building class structures");
                    List<AssetClassItem> localAssetClassItems;
                    if (filesListSnapshot.Count > 0)
                    {
                        localAssetClassItems = new List<AssetClassItem>();
                        var objectCounts = filesListSnapshot
                            .SelectMany(file => file.m_Objects.Select(obj => new { file.unityVersion, ClassID = (int)obj.classID }))
                            .GroupBy(x => (x.unityVersion, x.ClassID))
                            .ToDictionary(x => x.Key, x => x.Count());

                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var assetsFile in filesListSnapshot)
                        {
                            YieldBackgroundWork(host, lazySessionCt);
                            ProjectLoadingService.AddSerializedTypesBackground(assetsFile, assetsFile.m_Types, "Native", objectCounts, seen, localAssetClassItems);
                            ProjectLoadingService.AddSerializedTypesBackground(assetsFile, assetsFile.m_RefTypes, "Reference", objectCounts, seen, localAssetClassItems);
                        }

                        localAssetClassItems = localAssetClassItems
                            .OrderBy(x => x.UnityVersion, StringComparer.OrdinalIgnoreCase)
                            .ThenBy(x => x.ClassID)
                            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    }
                    else
                    {
                        localAssetClassItems = AssetListQuery.BuildArenaAssetClassItems(arena);
                    }

                    return (
                        ExportableIndices: localExportable,
                        ExportableBitset: localBitset,
                        ExportableTypes: localTypes,
                        AssetClassItems: localAssetClassItems);
                });

                if (IsStructureAborted()) return;
                var sessionCt = host.ProjectSessionScope?.CancellationToken ?? CancellationToken.None;
                await host.WaitForUserInteractionPriorityToClearAsync(sessionCt);
                if (IsStructureAborted()) return;
                PublishStructureStage(5, "Applying asset structure to UI");

                var previousExportableCount = host.ViewModel.AssetList.TotalAssetCount;
                var needsFullRefresh = !incremental
                    || previousExportableCount == 0
                    || lazyResult.ExportableIndices.Count != previousExportableCount
                    || host.ViewModel.AssetList.HasPendingArenaCoalescedSort;

                host.ViewModel.AssetList.SetArenaAssets(
                    host.AssetsManager.ProjectIndex,
                    lazyResult.ExportableIndices,
                    lazyResult.ExportableBitset,
                    lazyResult.ExportableTypes,
                    lazyResult.AssetClassItems,
                    applyFilterImmediately: false);

                host.BuildFilterTypeMenu();
                if (needsFullRefresh)
                {
                    await host.FilterAssetListAsync(sessionCt);
                    if (IsStructureAborted()) return;
                    host.FilterAssetClasses();
                }
                else
                {
                    host.UpdateAssetClassesIncremental(lazyResult.AssetClassItems);
                }

                if (IsStructureAborted()) return;
                host.RefreshLazySceneHierarchyAsync(structureSessionId);
                host.ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad();
                var lazyLog = $"Finished loading {host.AssetsManager.assetsFileList.Count} files with {host.ExportableAssetCount:N0} exportable assets";
                var lazyObjCount = host.AssetsManager.ProjectIndex.Count;
                if (lazyObjCount > 0)
                {
                    lazyLog += $" ({lazyObjCount:N0} indexed in arena)";
                }
                lazyLog += host.FormatPartialCoverageSuffix();
                host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(100);
                host.StatusStripUpdate(lazyLog);

                if (host.AssetsManager.assetsFileList.Count > 0)
                {
                    host.ViewModel.ProjectSession.UpdateWindowTitle(null, host.AssetsManager.assetsFileList[0]);
                }
                else
                {
                    host.ViewModel.ProjectSession.UpdateWindowTitle(host.ProjectContext?.Project.DisplayName);
                }

                PublishStructureStage(6, "Saving project metadata");
                var finalExportableCount = host.ExportableAssetCount;
                await RunBackgroundAsync(() => host.SaveCurrentProjectAfterLoad(null, lazyObjCount, finalExportableCount));
                if (IsStructureAborted()) return;

                if (publishStructureProgress)
                {
                    var folderPath = GetCurrentCacheFolderPath(host.AppSettings, host.AssetsManager);
                    if (host.CurrentScanResult != null && ProjectLoadingService.HasSavedSemanticRelations(host.SqliteCache, folderPath, host.CurrentScanResult))
                    {
                        PublishStructureBuildProgress(host, "structure_completed", structureBuildSteps, structureBuildSteps, "Asset structure ready");
                        host.TriggerAutoRefreshActivePreviewIfNeeded();
                    }
                    else
                    {
                        PublishStructureBuildProgress(host, "structure_failed", structureBuildSteps, structureBuildSteps, "Asset structure built without saved connections");
                    }
                }

                return;
            }

            var eagerLoadCt = host.ProjectSessionScope?.CancellationToken ?? CancellationToken.None;
            var result = await RunBackgroundAsync(() =>
            {
                PublishStructureStage(1, "Collecting containers and asset items");
                string? localProductName = null;
                var localExportableAssets = new List<AssetItem>();
                var localSceneTreeNodes = new List<GameObjectNode>();

                var localTreeNodeDictionary = new Dictionary<GameObject, GameObjectNode>();
                var localObjectAssetItemDic = new Dictionary<AssetStudio.Object, AssetItem>();
                var localContainers = new List<AssetContainerReference>();
                var localNewExportableAssets = new List<AssetItem>();

                ProjectLoadingService.BuildEagerAssetItemsBackground(
                    filesListSnapshot,
                    displayAllChecked,
                    localTreeNodeDictionary,
                    localObjectAssetItemDic,
                    localContainers,
                    localExportableAssets,
                    localSceneTreeNodes,
                    out localProductName);

                PublishStructureStage(2, "Linking asset items");
                ProjectLoadingService.LinkAssetItemsToSceneNodesBackground(filesListSnapshot, localTreeNodeDictionary, localObjectAssetItemDic);
                ProjectLoadingService.ApplyAssetContainers(filesListSnapshot, localContainers, localObjectAssetItemDic);
                ProjectLoadingService.LinkFbxSubAssetsToSceneNodesBackground(localExportableAssets, localSceneTreeNodes);
                localContainers.Clear();

                var localObjectToAssetItemCache = new Dictionary<AssetStudio.Object, AssetItem>();
                var localMeshToMaterialsCache = new Dictionary<Mesh, List<Material?>>();
                var localMeshAssociatedRenderersCache = new Dictionary<Mesh, List<string>>();
                var localMeshSourceTypesCache = new Dictionary<Mesh, HashSet<string>>();
                var localMaterialMainTextureCache = new Dictionary<Material, Texture2D?>();
                var localMaterialPreviewMaterialCache = new Dictionary<Material, Material?>();
                var localMaterialTextureSlotsCache = new Dictionary<Material, Dictionary<string, Texture2D?>>();
                var localSemanticRelations = new SemanticAssetRelations();

                var localAnimationClipAvatarCache = new Dictionary<AnimationClip, Avatar?>();
                var localAvatarMeshCache = new Dictionary<Avatar, Mesh?>();
                var localMeshAvatarCache = new Dictionary<Mesh, Avatar?>();
                var localAnimationClipTransformBindingsCache = new Dictionary<AnimationClip, HashSet<uint>>();

                PublishStructureStage(3, "Building reference indexes");
                var structureParallelOptions = ProjectLoadingService.CreateStructureBuildParallelOptions();
                GlobalWorkloadCoordinator.Default.RunParallelFor(
                    0,
                    2,
                    BackgroundLoadingWorkload,
                    branch =>
                    {
                        if (branch == 0)
                        {
                            SemanticGraphService.BuildAssetReferenceIndexesBackground(
                                filesListSnapshot,
                                localExportableAssets,
                                out localObjectToAssetItemCache,
                                out localMeshToMaterialsCache,
                                out localMeshAssociatedRenderersCache,
                                out localMeshSourceTypesCache,
                                out localMaterialMainTextureCache,
                                out localMaterialPreviewMaterialCache,
                                out localMaterialTextureSlotsCache,
                                out localSemanticRelations);
                        }
                        else
                        {
                            SemanticGraphService.BuildAnimationPreviewIndexesBackground(
                                filesListSnapshot,
                                out localAnimationClipAvatarCache,
                                out localAvatarMeshCache,
                                out localMeshAvatarCache,
                                out localAnimationClipTransformBindingsCache);
                        }
                    },
                    maxDegreeOfParallelism: structureParallelOptions.MaxDegreeOfParallelism,
                    cancellationToken: structureParallelOptions.CancellationToken);

                PublishStructureStage(4, "Building class structures");
                var localAssetClassItems = new List<AssetClassItem>();
                var objectCounts = filesListSnapshot
                    .SelectMany(file => file.m_Objects.Select(obj => new { file.unityVersion, ClassID = (int)obj.classID }))
                    .GroupBy(x => (x.unityVersion, x.ClassID))
                    .ToDictionary(x => x.Key, x => x.Count());

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var assetsFile in filesListSnapshot)
                {
                    YieldBackgroundWork(host, eagerLoadCt);
                    ProjectLoadingService.AddSerializedTypesBackground(assetsFile, assetsFile.m_Types, "Native", objectCounts, seen, localAssetClassItems);
                    ProjectLoadingService.AddSerializedTypesBackground(assetsFile, assetsFile.m_RefTypes, "Reference", objectCounts, seen, localAssetClassItems);
                }

                localAssetClassItems = localAssetClassItems
                    .OrderBy(x => x.UnityVersion, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.ClassID)
                    .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                ProjectLoadingService.BuildExportableAssetIndexesBackground(
                    localExportableAssets,
                    out var localLazyAssetItemsByHandleId,
                    out var localExportableAssetHandleIds,
                    out var localExportableAssetTypes);

                return new ProjectAssetStructuresBuildResult
                {
                    ProductName = localProductName,
                    ExportableAssets = localExportableAssets,
                    NewExportableAssets = localNewExportableAssets,
                    SceneTreeNodes = localSceneTreeNodes,
                    ObjectToAssetItemCache = localObjectToAssetItemCache,
                    MeshToMaterialsCache = localMeshToMaterialsCache,
                    MeshAssociatedRenderersCache = localMeshAssociatedRenderersCache,
                    MeshSourceTypesCache = localMeshSourceTypesCache,
                    MaterialMainTextureCache = localMaterialMainTextureCache,
                    MaterialPreviewMaterialCache = localMaterialPreviewMaterialCache,
                    MaterialTextureSlotsCache = localMaterialTextureSlotsCache,
                    SemanticRelations = localSemanticRelations,
                    AnimationClipAvatarCache = localAnimationClipAvatarCache,
                    AvatarMeshCache = localAvatarMeshCache,
                    MeshAvatarCache = localMeshAvatarCache,
                    AnimationClipTransformBindingsCache = localAnimationClipTransformBindingsCache,
                    AssetClassItems = localAssetClassItems,
                    LazyAssetItemsByHandleId = localLazyAssetItemsByHandleId,
                    ExportableAssetHandleIds = localExportableAssetHandleIds,
                    ExportableAssetTypes = localExportableAssetTypes
                };
            });

            if (IsStructureAborted()) return;
            var eagerSessionCt = host.ProjectSessionScope?.CancellationToken ?? CancellationToken.None;
            await host.WaitForUserInteractionPriorityToClearAsync(eagerSessionCt);
            if (IsStructureAborted()) return;
            PublishStructureStage(5, "Applying asset structure to UI");

            host.IsArenaAssetListMode = false;
            bool useIncrementalPath = incremental && host.ViewModel.AssetList.EagerExportableAssets.Count > 0 && result.NewExportableAssets != null;
            if (useIncrementalPath)
            {
                host.ApplyEagerBuildResult(result, incremental: true);
            }
            else
            {
                host.ApplyEagerBuildResult(result, incremental: false);
                await host.FilterAssetListAsync(eagerSessionCt);
                if (IsStructureAborted()) return;
                host.FilterAssetClasses();
                if (IsStructureAborted()) return;
                host.ApplyEagerSceneHierarchy(result.SceneTreeNodes);
                if (IsStructureAborted()) return;
            }

            var log = $"Finished loading {host.AssetsManager.assetsFileList.Count} files with {host.ExportableAssetCount} exportable assets";
            var m_ObjectsCount = host.AssetsManager.assetsFileList.Sum(x => x.m_Objects.Count);
            var objectsCount = host.AssetsManager.assetsFileList.Sum(x => x.Objects.Count);
            if (m_ObjectsCount != objectsCount)
            {
                var deferredCount = m_ObjectsCount - objectsCount;
                log += $" and {deferredCount:N0} assets failed to read";
            }
            if (host.AssetsManager.LastSkippedExternalDependencyCount > 0)
            {
                log += $" | Skipped {host.AssetsManager.LastSkippedExternalDependencyCount:N0} external .assets dependencies";
            }
            log += host.FormatPartialCoverageSuffix();
            host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(100);
            host.StatusStripUpdate(log);

            if (host.AssetsManager.assetsFileList.Count > 0)
            {
                host.ViewModel.ProjectSession.UpdateWindowTitle(result.ProductName, host.AssetsManager.assetsFileList[0]);
            }
            else
            {
                host.ViewModel.ProjectSession.UpdateWindowTitle(host.ProjectContext?.Project.DisplayName);
            }

            PublishStructureStage(6, "Saving project metadata");
            var eagerExportableCount = host.ExportableAssetCount;
            await RunBackgroundAsync(() => host.SaveCurrentProjectAfterLoad(result.ProductName, m_ObjectsCount, eagerExportableCount));
            if (IsStructureAborted()) return;
            await RunBackgroundAsync(() => ProjectLoadingService.TrySaveSemanticRelations(
                host.SqliteCache,
                GetCurrentCacheFolderPath(host.AppSettings, host.AssetsManager),
                host.CurrentScanResult,
                result.SemanticRelations,
                replaceExisting: false,
                (update, decimals) => host.ShowIndexingProgressPanel(update, decimals)));
            if (IsStructureAborted()) return;
            if (publishStructureProgress)
            {
                PublishStructureBuildProgress(host, "structure_completed", structureBuildSteps, structureBuildSteps, "Asset structure ready");
                host.TriggerAutoRefreshActivePreviewIfNeeded();
            }
        }
        catch
        {
            if (IsStructureAborted())
            {
                return;
            }
            if (publishStructureProgress)
            {
                PublishStructureBuildProgress(host, "structure_failed", structureBuildSteps, structureBuildSteps, "Asset structure build failed");
            }
            throw;
        }
        finally
        {
            host.IsBuildingAssetStructures = false;
        }
    }

    public static string GetCurrentCacheFolderPath(AppSettings appSettings, AssetsManager assetsManager)
        => ProjectLoadingService.ResolveCacheFolderPath(appSettings.LoadFolderPath, assetsManager.ProjectRoot);

    public async Task ClearCurrentProjectCacheAsync(IProjectLoadingHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var folderPath = GetCurrentCacheFolderPath(host.AppSettings, host.AssetsManager);
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            await host.ViewModel.DialogService.ShowMessageAsync("Clear project cache", "No loaded project folder was found to clear.");
            return;
        }

        try
        {
            var clearResult = new CacheObservabilityService(host.SqliteCache.CacheDirectory)
                .SafeClearProjectCache(host.SqliteCache, folderPath);
            var currentSessionId = host.CaptureExecutionContextToken().SessionId;
            var hasOtherSessions = host.ProjectSessionScope != null
                ? ActiveSessionRegistry.HasOtherActiveSessions(host.ProjectSessionScope)
                : ActiveSessionRegistry.HasOtherActiveSessions(currentSessionId);
            host.SessionShaderSceneCache?.Clear(clearSharedSegmentCache: !hasOtherSessions);
            host.ClearPreviewSessionCachesAfterCacheClear();

            if (!hasOtherSessions)
            {
                SpriteHelper.ClearAtlasCache();
                AssetExportHelper.ClearShaderGuidCache();
                ShaderPreviewSceneCache.Shared.Clear();
            }

            host.StatusStripUpdate($"Cleared project cache for: {folderPath} ({CacheObservabilityService.FormatBytes(clearResult.ReclaimedBytes)} freed)");
        }
        catch (Exception ex)
        {
            await host.ViewModel.DialogService.ShowErrorAsync("Clear project cache", $"Failed to clear project cache:\n{ex.Message}");
            host.StatusStripUpdate("Failed to clear project cache.");
        }
    }

    public static MeshPreviewGeometryCache? LoadMeshPreviewGeometryCache(
        SQLiteProjectIndexCache sqliteCache,
        string cacheFolderPath,
        ProjectScanResult? scanResult,
        Mesh mesh,
        float densityPercent)
    {
        var bytes = ProjectLoadingService.LoadMeshPreviewGeometryBytes(
            sqliteCache,
            cacheFolderPath,
            scanResult,
            mesh,
            densityPercent,
            MeshPreviewGeometryCache.AlgorithmVersion);
        if (bytes == null)
        {
            return null;
        }

        try
        {
            return MeshPreviewGeometryCacheSerializer.Deserialize(bytes);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to load mesh preview geometry cache: {ex.Message}");
            return null;
        }
    }

    public static void SaveMeshPreviewGeometryCache(
        SQLiteProjectIndexCache sqliteCache,
        string cacheFolderPath,
        ProjectScanResult? scanResult,
        Mesh mesh,
        float densityPercent,
        MeshPreviewGeometryCache? cache)
    {
        if (cache == null)
        {
            return;
        }

        ProjectLoadingService.EnqueueSaveMeshPreviewGeometryBytes(
            sqliteCache,
            cacheFolderPath,
            scanResult,
            mesh,
            densityPercent,
            MeshPreviewGeometryCacheSerializer.Serialize(cache),
            MeshPreviewGeometryCache.AlgorithmVersion);
    }

    public async Task BuildLazyConnectionsIfNeededAsync(
        IProjectLoadingHost host,
        string[] paths,
        bool force = false,
        IReadOnlyList<string>? incrementalSourcePaths = null,
        bool replaceExisting = true)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.AssetsManager.LazyLoading || host.CurrentScanResult == null || paths.Length != 1 || !Directory.Exists(paths[0]))
        {
            return;
        }

        var folderPath = paths[0];
        if (!force && ProjectLoadingService.HasCompletedLazyConnectionBuild(host.SqliteCache, folderPath, host.CurrentScanResult))
        {
            host.StatusStripUpdate("Connections already built for this index.");
            return;
        }

        await BuildLazyConnectionsAsync(host, folderPath, host.CurrentScanResult, incrementalSourcePaths, replaceExisting);
    }

    public async Task BuildLazyConnectionsAsync(
        IProjectLoadingHost host,
        string folderPath,
        ProjectScanResult scanResult,
        IReadOnlyList<string>? incrementalSourcePaths = null,
        bool replaceExisting = true)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsBuildingLazyConnections || host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        var connectionSessionId = host.LazyIndexingSessionId;
        var connectionToken = host.CaptureExecutionContextToken();
        bool IsConnectionAborted() =>
            !IsLoadSessionCurrent(host, connectionToken, expectedLoadGeneration: 0L, connectionSessionId);

        host.IsBuildingLazyConnections = true;
        host.ViewModel.IsIndexingActive = true;
        host.ViewModel.IsPauseEnabled = false;
        host.ViewModel.IsResumeEnabled = false;
        host.ViewModel.IsStopEnabled = false;
        host.ViewModel.LoadingProgress = 0;

        host.ShowIndexingProgressPanel("connecting", 0, 100, 100, 0, string.Empty, string.Empty, null);

        var lastSourcePath = string.Empty;
        var lastProcessedFiles = 0;
        var sourcePaths = new List<string>();
        var isIncrementalMerge = incrementalSourcePaths != null && !replaceExisting;

        try
        {
            host.StatusStripUpdate("Preparing connection build...");
            var allCandidatePaths = await RunBackgroundAsync(() => SemanticGraphService.GetLazyConnectionSourcePaths(
                host.AssetsManager.ProjectIndex,
                host.RememberLazyHandleSourcePath,
                host.ResolveLazyHandleSourcePath));
            if (IsConnectionAborted())
            {
                return;
            }

            if (isIncrementalMerge)
            {
                var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
                var targetSet = new HashSet<string>(comparer);
                for (var idx = 0; idx < incrementalSourcePaths!.Count; idx++)
                {
                    var p = incrementalSourcePaths[idx];
                    if (string.IsNullOrWhiteSpace(p))
                    {
                        continue;
                    }

                    targetSet.Add(p);
                    try
                    {
                        targetSet.Add(Path.GetFullPath(p));
                    }
                    catch
                    {
                    }
                }

                for (var idx = 0; idx < allCandidatePaths.Count; idx++)
                {
                    if (targetSet.Contains(allCandidatePaths[idx]))
                    {
                        sourcePaths.Add(allCandidatePaths[idx]);
                    }
                }

                if (sourcePaths.Count == 0)
                {
                    if (ProjectLoadingService.HasSavedSemanticRelations(host.SqliteCache, folderPath, scanResult))
                    {
                        PublishLazyConnectionProgress(host, folderPath, scanResult, "connections_completed", 0, 0, string.Empty, string.Empty);
                        host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(100);
                        host.StatusStripUpdate($"Connections up to date (preserved cached relations for unchanged files).{host.FormatPartialCoverageSuffix()}");
                        host.TriggerAutoRefreshActivePreviewIfNeeded();
                        return;
                    }

                    isIncrementalMerge = false;
                    replaceExisting = true;
                    sourcePaths = allCandidatePaths;
                }
            }
            else
            {
                sourcePaths = allCandidatePaths;
            }

            if (sourcePaths.Count == 0)
            {
                Logger.Warning("Unable to build lazy connections: no source files could be resolved from the project index.");
                PublishLazyConnectionProgress(host, folderPath, scanResult, "connections_failed", 0, 0, string.Empty, string.Empty);
                host.StatusStripUpdate("Connections build skipped: no source files resolved.");
                return;
            }

            host.StatusStripUpdate(isIncrementalMerge
                ? $"Updating connections incrementally... 0/{sourcePaths.Count:N0} affected file(s)"
                : $"Building connections... 0/{sourcePaths.Count:N0} files");
            PublishLazyConnectionProgress(host, folderPath, scanResult, "connecting", 0, sourcePaths.Count, string.Empty, string.Empty);

            var signature = host.SqliteCache.GetFolderSignature(scanResult);
            using var stagingSession = await RunBackgroundAsync(() => host.SqliteCache.BeginSemanticStagingSession(folderPath, signature));
            if (IsConnectionAborted())
            {
                stagingSession.Abort();
                return;
            }

            var buildResult = await RunBackgroundAsync(_ => BuildLazySemanticRelationsForSourcesAsync(
                host,
                sourcePaths,
                (processedFiles, currentSourcePath) =>
                {
                    if (IsConnectionAborted())
                    {
                        return;
                    }

                    lastSourcePath = currentSourcePath;
                    lastProcessedFiles = processedFiles;
                    PublishLazyConnectionProgress(
                        host,
                        folderPath,
                        scanResult,
                        "connecting",
                        processedFiles,
                        sourcePaths.Count,
                        currentSourcePath,
                        currentSourcePath);

                    var percent = sourcePaths.Count == 0
                        ? 100
                        : Math.Min(100, Math.Max(0, processedFiles * 100.0 / sourcePaths.Count));
                    host.UiDispatcher.Post(() =>
                    {
                        if (IsConnectionAborted())
                        {
                            return;
                        }
                        host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(percent);
                        host.StatusStripUpdate($"Building connections... {processedFiles:N0}/{sourcePaths.Count:N0} files ({host.ComputeEffectiveLoadingProgress(percent):0.#}%){host.FormatPartialCoverageSuffix()}");
                    }, UiDispatchPriority.Background);
                },
                stagingSession,
                SemanticGraphService.LazyConnectionStagingFlushRowThreshold));
            if (IsConnectionAborted())
            {
                stagingSession.Abort();
                return;
            }

            var relations = buildResult.Relations;
            var diagnostics = buildResult.Diagnostics;
            var diagnosticSummary = SemanticGraphService.FormatLazyConnectionStatusSummary(sourcePaths.Count, diagnostics);
            Logger.Info($"Lazy connection diagnostics: {SemanticGraphService.FormatLazyConnectionDetailedSummary(sourcePaths.Count, diagnostics, relations)}");

            if (!stagingSession.HasStagedMaterialRelations)
            {
                stagingSession.Abort();
                if (isIncrementalMerge && ProjectLoadingService.HasSavedSemanticRelations(host.SqliteCache, folderPath, scanResult))
                {
                    PublishLazyConnectionProgress(host, folderPath, scanResult, "connections_completed", sourcePaths.Count, sourcePaths.Count, string.Empty, lastSourcePath);
                    host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(100);
                    host.StatusStripUpdate($"Connections updated incrementally ({sourcePaths.Count:N0} file(s) checked; cached relations preserved).{host.FormatPartialCoverageSuffix()}");
                    host.TriggerAutoRefreshActivePreviewIfNeeded();
                    return;
                }

                PublishLazyConnectionProgress(host, folderPath, scanResult, "connections_failed", sourcePaths.Count, sourcePaths.Count, diagnosticSummary, lastSourcePath);
                host.StatusStripUpdate($"Connections build produced no mesh/material/texture relations. {diagnosticSummary}");
                return;
            }

            var saved = await RunBackgroundAsync(() => ProjectLoadingService.TryCommitSemanticStagingSession(
                host.SqliteCache,
                folderPath,
                scanResult,
                stagingSession,
                (update, decimals) => host.ShowIndexingProgressPanel(update, decimals),
                replaceExisting));
            if (IsConnectionAborted())
            {
                return;
            }

            if (!saved)
            {
                stagingSession.Abort();
                PublishLazyConnectionProgress(host, folderPath, scanResult, "connections_failed", sourcePaths.Count, sourcePaths.Count, diagnosticSummary, lastSourcePath);
                host.StatusStripUpdate($"Connections build finished, but saving to SQLite failed. {diagnosticSummary}");
                return;
            }

            PublishLazyConnectionProgress(host, folderPath, scanResult, "connections_completed", sourcePaths.Count, sourcePaths.Count, string.Empty, lastSourcePath);
            host.ViewModel.LoadingProgress = host.ComputeEffectiveLoadingProgress(100);
            host.StatusStripUpdate(
                $"Connections complete. Model groups: {diagnostics.ModelGroups:N0}, group meshes: {diagnostics.ModelGroupMeshes:N0}, edges: {diagnostics.AssetEdges:N0}, mesh materials: {diagnostics.MeshMaterials:N0}, material textures: {diagnostics.MaterialTextures:N0}.{host.FormatPartialCoverageSuffix()}");
            host.TriggerAutoRefreshActivePreviewIfNeeded();
        }
        catch (MemoryPressureException ex)
        {
            if (IsConnectionAborted())
            {
                return;
            }
            PublishLazyConnectionProgress(host, folderPath, scanResult, "connections_failed", lastProcessedFiles, sourcePaths.Count, string.Empty, lastSourcePath);
            host.ShowMemoryPressureError(ex);
        }
        catch (Exception ex)
        {
            if (IsConnectionAborted())
            {
                return;
            }
            PublishLazyConnectionProgress(host, folderPath, scanResult, "connections_failed", lastProcessedFiles, sourcePaths.Count, string.Empty, lastSourcePath);
            Logger.Error($"Failed to build lazy asset connections: {ex}", ex);
            host.StatusStripUpdate("Connections build failed.");
        }
        finally
        {
            if (!host.IsWindowClosingOrClosed)
            {
                host.ViewModel.IsIndexingActive = false;
                host.ViewModel.IsPauseEnabled = false;
                host.ViewModel.IsResumeEnabled = false;
                host.ViewModel.IsStopEnabled = false;
            }
            host.IsBuildingLazyConnections = false;
        }
    }

    public void PublishLazyConnectionProgress(
        IProjectLoadingHost host,
        string folderPath,
        ProjectScanResult scanResult,
        string status,
        int processedFiles,
        int totalFiles,
        string currentFile,
        string lastReadFile)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        ProjectLoadingService.PublishLazyConnectionProgress(
            host.SqliteCache,
            folderPath,
            scanResult,
            status,
            processedFiles,
            totalFiles,
            currentFile,
            lastReadFile,
            ref _lastConnectionDbWriteTicks,
            update => host.ShowIndexingProgressPanel(update));
    }

    public void PublishStructureBuildProgress(
        IProjectLoadingHost host,
        string status,
        int processedSteps,
        int totalSteps,
        string currentStage,
        bool persist = true,
        int percentDecimals = 1)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.IsWindowClosingOrClosed || host.IsReturningToProjectManager)
        {
            return;
        }

        ProjectLoadingService.PublishStructureBuildProgress(
            host.SqliteCache,
            GetCurrentCacheFolderPath(host.AppSettings, host.AssetsManager),
            host.CurrentScanResult,
            status,
            processedSteps,
            totalSteps,
            currentStage,
            persist,
            percentDecimals,
            (update, decimals) => host.ShowIndexingProgressPanel(update, decimals));
    }

    public Task<LazyConnectionBuildResult> BuildLazySemanticRelationsForSourcesAsync(
        IProjectLoadingHost host,
        IReadOnlyList<string> sourcePaths,
        Action<int, string> reportProgress,
        SQLiteProjectIndexCache.SemanticStagingSession? stagingSession = null,
        int stagingFlushRowThreshold = SemanticGraphService.LazyConnectionStagingFlushRowThreshold)
    {
        ArgumentNullException.ThrowIfNull(host);
        return SemanticGraphService.BuildLazySemanticRelationsForSourcesAsync(
            host.AssetsManager,
            sourcePaths,
            reportProgress,
            stagingSession,
            stagingFlushRowThreshold,
            host.WaitForUserInteractionPriorityToClearAsync,
            handle => ProjectLoadingService.IsLazyHandlePinnedForPreview(
                handle,
                host.PreloaderLock,
                host.PreloadedUniqueIds,
                host.CurrentlySelectedUniqueId));
    }

    public void EnsureLazyAssetReadyForPreview(IProjectLoadingHost host, AssetItem assetItem)
    {
        ArgumentNullException.ThrowIfNull(host);
        var capturedToken = host.CaptureExecutionContextToken();
        var capturedSessionId = host.LazyIndexingSessionId;
        LazyAssetResolutionService.EnsureLazyAssetReadyForPreview(
            host.AssetsManager,
            assetItem,
            host.LazySourcePathBySerializedFile,
            host.LazySourceFileSearchCache,
            host.ResolvedSourcePathCache,
            host.ViewModel.LoadingService.PendingFilesToIndex,
            host.RemovePendingFileFromProgressiveQueue,
            sourcePath => host.UiDispatcher.Post(() =>
            {
                if (IsLoadSessionCurrent(host, capturedToken, expectedLoadGeneration: 0L, capturedSessionId))
                {
                    host.StatusStripUpdate($"Loading preview source: {Path.GetFileName(sourcePath)}");
                }
            }),
            host.Log,
            sourcePath =>
            {
                if (!IsLoadSessionCurrent(host, capturedToken, expectedLoadGeneration: 0L, capturedSessionId))
                {
                    return;
                }

                host.ClearObjectToAssetItemCache();
                host.UiDispatcher.Post(() =>
                {
                    if (!IsLoadSessionCurrent(host, capturedToken, expectedLoadGeneration: 0L, capturedSessionId))
                    {
                        return;
                    }

                    var addedAssets = AppendNewLazyAssetsFromProjectIndex(host);
                    if (addedAssets > 0)
                    {
                        host.StatusStripUpdate($"Loaded preview source: {Path.GetFileName(sourcePath)} | Showing {host.VisibleAssets.Count:N0} assets (+{addedAssets:N0})");
                    }
                });
            });
    }

    public void EnsureLazyAssetReadyForPreload(IProjectLoadingHost host, AssetItem assetItem)
    {
        ArgumentNullException.ThrowIfNull(host);
        var capturedToken = host.CaptureExecutionContextToken();
        var capturedSessionId = host.LazyIndexingSessionId;
        LazyAssetResolutionService.EnsureLazyAssetReadyForPreview(
            host.AssetsManager,
            assetItem,
            host.LazySourcePathBySerializedFile,
            host.LazySourceFileSearchCache,
            host.ResolvedSourcePathCache,
            host.ViewModel.LoadingService.PendingFilesToIndex,
            host.RemovePendingFileFromProgressiveQueue,
            notifyLoadingSource: null,
            logWarning: null,
            onSourceLoaded: _ =>
            {
                host.UiDispatcher.Post(() =>
                {
                    if (IsLoadSessionCurrent(host, capturedToken, expectedLoadGeneration: 0L, capturedSessionId))
                    {
                        AppendNewLazyAssetsFromProjectIndex(host);
                    }
                });
            });
    }

    public void UpdatePreloadWindow(
        IProjectLoadingHost host,
        AssetItem currentItem,
        ref CancellationTokenSource? preloaderCts)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.ShouldSkipPreloadWindowForVideo(currentItem))
        {
            lock (host.PreloaderLock)
            {
                preloaderCts?.Cancel();
            }
            return;
        }

        ProjectLoadingService.UpdatePreloadWindow(
            host.AssetsManager,
            host.ViewModel.LoadingService.IsIndexingActive,
            host.VisibleAssetItems,
            currentItem,
            host.PreloaderLock,
            host.PreloadedUniqueIds,
            ref preloaderCts,
            item => EnsureLazyAssetReadyForPreload(host, item),
            ProjectLoadingService.AssetPreloadWindowSize,
            shouldPausePreload: () => host.IsBuildingLazyConnections
                || host.ForegroundLazyLoadCount > 0
                || host.ActiveMeshMaterialsLoading
                || host.IsVideoPreviewBusyForPreload
                || host.ShouldPauseBackgroundWork(),
            maxTotalPreloadBytes: ProjectLoadingService.DefaultMaxPreloadWindowBytes,
            maxSingleItemPreloadBytes: ProjectLoadingService.DefaultMaxSinglePreloadItemBytes);
    }

    public static void RestoreUnreadableFilesFromCache(
        SQLiteProjectIndexCache sqliteCache,
        UnreadableFilesViewModel unreadableFiles,
        string folderPath,
        ProjectScanResult? scan)
    {
        ArgumentNullException.ThrowIfNull(sqliteCache);
        ArgumentNullException.ThrowIfNull(unreadableFiles);

        if (scan != null)
        {
            TryRestoreUnreadableFiles(unreadableFiles, sqliteCache.GetDbPath(folderPath), scan, filesReadAgain: null);
        }

        unreadableFiles.Publish();
    }

    public static void FinishUnreadableFilesAfterIndexing(
        SQLiteProjectIndexCache sqliteCache,
        UnreadableFilesViewModel unreadableFiles,
        string[] paths,
        IReadOnlyCollection<string> filesReadThisTime,
        ProjectScanResult? scan,
        bool wasCancelled)
    {
        ArgumentNullException.ThrowIfNull(sqliteCache);
        ArgumentNullException.ThrowIfNull(unreadableFiles);

        var folderPath = paths.Length == 1 && Directory.Exists(paths[0]) ? paths[0] : null;
        if (folderPath == null || scan == null || wasCancelled)
        {
            unreadableFiles.Publish();
            return;
        }

        var dbPath = sqliteCache.GetDbPath(folderPath);
        var restored = TryRestoreUnreadableFiles(unreadableFiles, dbPath, scan, filesReadThisTime);
        unreadableFiles.Publish();
        if (!restored)
        {
            return;
        }

        try
        {
            UnreadableFilesSidecar.Save(dbPath, UnreadableFilesHistory.ToRecords(unreadableFiles.PublishedFailures, scan));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error($"Could not save unreadable file history at '{UnreadableFilesSidecar.GetPath(dbPath)}'.", ex);
        }
    }

    public static bool TryRestoreUnreadableFiles(
        UnreadableFilesViewModel unreadableFiles,
        string dbPath,
        ProjectScanResult scan,
        IReadOnlyCollection<string>? filesReadAgain)
    {
        ArgumentNullException.ThrowIfNull(unreadableFiles);

        try
        {
            var saved = UnreadableFilesSidecar.Load(dbPath);
            foreach (var failure in UnreadableFilesHistory.StillUnreadable(saved, scan, filesReadAgain))
            {
                unreadableFiles.Record(failure);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Error($"Could not read unreadable file history at '{UnreadableFilesSidecar.GetPath(dbPath)}'.", ex);
            return false;
        }
    }

    public static string BuildSafeClassStructurePath(string savePath, string? unityVersion, string? typeName)
    {
        if (string.IsNullOrWhiteSpace(savePath))
        {
            throw new ArgumentException("Save path must not be empty.", nameof(savePath));
        }

        var rootFullPath = Path.GetFullPath(savePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var safeVersion = ExportPreparationService.FixFileName(unityVersion);
        if (string.IsNullOrWhiteSpace(safeVersion) || safeVersion is "." or "..")
        {
            throw new IOException($"Blocked invalid Unity version directory segment: '{unityVersion}'");
        }

        var safeTypeName = ExportPreparationService.FixFileName(typeName);
        if (string.IsNullOrWhiteSpace(safeTypeName) || safeTypeName is "." or "..")
        {
            throw new IOException($"Blocked invalid class structure file name: '{typeName}'");
        }

        var fileName = safeTypeName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? safeTypeName
            : safeTypeName + ".txt";

        var versionDirectory = Path.GetFullPath(Path.Combine(rootFullPath, safeVersion));
        var versionDirectoryWithSeparator = versionDirectory
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!versionDirectoryWithSeparator.StartsWith(rootFullPath, comparison)
            || string.Equals(versionDirectoryWithSeparator, rootFullPath, comparison))
        {
            throw new IOException($"Blocked class structure version directory outside destination root: '{unityVersion}'");
        }

        var fullPath = Path.GetFullPath(Path.Combine(versionDirectory, fileName));
        if (!fullPath.StartsWith(versionDirectoryWithSeparator, comparison)
            || !fullPath.StartsWith(rootFullPath, comparison))
        {
            throw new IOException($"Blocked class structure output path outside destination root: '{unityVersion}/{typeName}'");
        }

        return fullPath;
    }

    public static int ExportClassStructuresToDisk(
        string savePath,
        IEnumerable<(string UnityVersion, string TypeName, string Content)> items,
        Action<int, int>? progressCallback = null)
    {
        if (string.IsNullOrWhiteSpace(savePath))
        {
            throw new ArgumentException("Save path must not be empty.", nameof(savePath));
        }

        ArgumentNullException.ThrowIfNull(items);

        var itemList = items as IReadOnlyList<(string UnityVersion, string TypeName, string Content)> ?? items.ToList();
        var totalCount = itemList.Count;
        var exportedCount = 0;

        foreach (var item in itemList)
        {
            var saveFile = BuildSafeClassStructurePath(savePath, item.UnityVersion, item.TypeName);
            var versionPath = Path.GetDirectoryName(saveFile);
            if (!string.IsNullOrEmpty(versionPath))
            {
                Directory.CreateDirectory(versionPath);
            }

            ExportPreparationService.WriteTextExport(saveFile, item.Content ?? string.Empty);
            exportedCount++;
            progressCallback?.Invoke(exportedCount, totalCount);
        }

        return exportedCount;
    }

    public async Task ExportClassStructuresAsync(IProjectLoadingHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var itemsSnapshot = host.AssetClassItems.ToList();
        if (itemsSnapshot.Count == 0)
        {
            return;
        }

        var savePath = await host.PickExportFolderDialogAsync("Select folder to export class structures");
        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        host.SaveExportFolder(savePath);
        host.StatusStripUpdate("Exporting class structures...");
        Progress.Reset();

        using var operationScope = host.BeginScopedOperation(
            TaskCenterCategory.Export,
            "Export class structures",
            detail: savePath,
            canCancel: false);
        try
        {
            var exportedCount = await RunBackgroundAsync(() =>
            {
                var exportItems = itemsSnapshot.Select(item => (
                    item.UnityVersion,
                    TypeName: $"{item.ClassID.ToString(CultureInfo.InvariantCulture)} {item.Name}",
                    Content: host.FormatAssetClass(item)));
                return ExportClassStructuresToDisk(savePath, exportItems, (current, total) =>
                {
                    Progress.Report(current, total);
                    if (total > 0)
                    {
                        operationScope?.ReportProgress(current * 100.0 / total, $"{current}/{total}");
                    }
                });
            });

            operationScope?.Complete($"Exported {exportedCount} class structures");
            host.StatusStripUpdate($"Finished exporting {exportedCount} class structures");
        }
        catch (Exception ex)
        {
            bool alreadyRecorded = DiagnosticExceptionClassifier.IsRecorded(ex);
            operationScope?.Fail(ex, ex.Message);
            if (!alreadyRecorded)
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error("Error exporting class structures", ex);
                }
            }
            host.StatusStripUpdate($"Error exporting class structures: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private static (List<int> ExportableIndices, ulong[] Bitset, HashSet<ClassIDType> Types) BuildExportableArenaSnapshot(
        AssetIndexArena arena,
        bool displayAllChecked,
        CancellationToken cancellationToken)
    {
        var totalCount = arena.Count;
        var localExportable = new List<int>(totalCount);
        var bitset = new ulong[(totalCount + 63) >> 6];
        var localTypes = new HashSet<ClassIDType>();
        const int chunkSize = 16384;

        for (var chunkStart = 0; chunkStart < totalCount; chunkStart += chunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunkEnd = Math.Min(chunkStart + chunkSize, totalCount);
            arena.ExecuteReadLocked(
                (
                    Start: chunkStart,
                    End: chunkEnd,
                    DisplayAll: displayAllChecked,
                    Exportable: localExportable,
                    Bitset: bitset,
                    Types: localTypes
                ),
                static (view, state) =>
                {
                    var limit = Math.Min(state.End, view.Count);
                    for (var idx = state.Start; idx < limit; idx++)
                    {
                        var type = view.GetType(idx);
                        if (!state.DisplayAll && !ProjectLoadingService.IsLazyExportableType(type))
                        {
                            continue;
                        }

                        state.Exportable.Add(idx);
                        state.Bitset[idx >> 6] |= 1UL << (idx & 63);
                        state.Types.Add(type);
                    }
                });
        }

        return (localExportable, bitset, localTypes);
    }
}
