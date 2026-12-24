#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed partial class OperationCoordinator
{
    public const int MaxOpenedFileBarrierSamples = 64;

    private string[]? _lastLoadedPaths;
    private bool _lastLoadWasEager;
    private bool _lastLoadWasSingleFiles;
    private string _lastLoadStatusPrefix = "Indexing folder";
    private int _lastReadableAssetFileCount;
    private int _lastEncryptedFileCount;
    private readonly object _decryptionInitLock = new();
    private readonly HashSet<string> _inFlightDecryptionRoots = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private List<StreamEncryptionBarrier> _lastDetectedBarriers = new();
    private Task? _localDecryptionLoadTask;

    public string[]? LastLoadedPaths
    {
        get => _lastLoadedPaths;
        set => _lastLoadedPaths = value;
    }

    public bool LastLoadWasEager => _lastLoadWasEager;

    public bool LastLoadWasSingleFiles => _lastLoadWasSingleFiles;

    public string LastLoadStatusPrefix => _lastLoadStatusPrefix;

    public int LastReadableAssetFileCount
    {
        get => _lastReadableAssetFileCount;
        set => _lastReadableAssetFileCount = Math.Max(0, value);
    }

    public int LastEncryptedFileCount
    {
        get => _lastEncryptedFileCount;
        set => _lastEncryptedFileCount = Math.Max(0, value);
    }

    public List<StreamEncryptionBarrier> LastDetectedBarriers
    {
        get => _lastDetectedBarriers;
        set => _lastDetectedBarriers = value ?? new List<StreamEncryptionBarrier>();
    }

    public void ScheduleLocalDecryptionLoad(string? projectRoot = null)
    {
        if (IsDisposed)
        {
            return;
        }

        AsyncTaskObserver.Observe(
            EnsureLocalDecryptionLoadedAsync(projectRoot),
            "OperationCoordinator.EnsureLocalDecryptionLoaded");
    }

    public Task EnsureLocalDecryptionLoadedAsync(string? projectRoot = null, CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
        {
            return Task.CompletedTask;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        string? normalizedRoot = NormalizeDecryptionProjectRoot(projectRoot);
        Task task;
        lock (_decryptionInitLock)
        {
            if (_localDecryptionLoadTask is { IsCompleted: false } inFlight)
            {
                if (normalizedRoot == null || _inFlightDecryptionRoots.Contains(normalizedRoot))
                {
                    task = inFlight;
                }
                else
                {
                    _inFlightDecryptionRoots.Add(normalizedRoot);
                    string? capturedProjectRoot = projectRoot;
                    string capturedNormalizedRoot = normalizedRoot;
                    task = RunChainedDecryptionLoadAsync(inFlight, capturedProjectRoot, capturedNormalizedRoot);
                    _localDecryptionLoadTask = task;
                }
            }
            else
            {
                if (normalizedRoot != null)
                {
                    _inFlightDecryptionRoots.Add(normalizedRoot);
                }

                string? capturedProjectRoot = projectRoot;
                string? capturedNormalizedRoot = normalizedRoot;
                task = Task.Run(() => RunDecryptionLoadCore(capturedProjectRoot, capturedNormalizedRoot), CancellationToken.None);
                _localDecryptionLoadTask = task;
            }
        }

        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    private async Task RunChainedDecryptionLoadAsync(Task priorTask, string? projectRoot, string normalizedRoot)
    {
        try
        {
            await priorTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Prior local decryption load failed before loading '{normalizedRoot}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }

        RunDecryptionLoadCore(projectRoot, normalizedRoot);
    }

    private void RunDecryptionLoadCore(string? projectRoot, string? normalizedRoot)
    {
        try
        {
            EnsureLocalDecryptionLoaded(projectRoot);
        }
        finally
        {
            if (normalizedRoot != null)
            {
                lock (_decryptionInitLock)
                {
                    _inFlightDecryptionRoots.Remove(normalizedRoot);
                }
            }
        }
    }

    private static string? NormalizeDecryptionProjectRoot(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return null;
        }

        string trimmed = projectRoot.Trim();
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    public void EnsureLocalDecryptionLoaded(string? projectRoot = null)
    {
        try
        {
            lock (_decryptionInitLock)
            {
                DecryptionHelper.EnsureLocalProfilesAndPluginsLoaded(projectRoot);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to load local decryption profiles/plugins: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public void RecordLoadedSourcePaths(string[]? paths, bool isEager, bool isSingleFiles, string statusPrefix)
    {
        _lastLoadedPaths = paths?.ToArray();
        _lastLoadWasEager = isEager;
        _lastLoadWasSingleFiles = isSingleFiles;
        _lastLoadStatusPrefix = string.IsNullOrWhiteSpace(statusPrefix) ? "Indexing folder" : statusPrefix;
    }

    public void ApplyScanCoverage(
        ProjectScanResult? scanResult,
        ProjectSessionViewModel projectSession,
        IndexingProgressViewModel indexingProgress)
    {
        ArgumentNullException.ThrowIfNull(projectSession);
        ArgumentNullException.ThrowIfNull(indexingProgress);

        if (scanResult is null)
        {
            ApplyManualCoverage(0, 0, Array.Empty<StreamEncryptionBarrier>(), projectSession, indexingProgress);
            return;
        }

        ApplyManualCoverage(
            scanResult.ReadableAssetFileCount,
            scanResult.EncryptedFileCount,
            scanResult.EncryptionBarriers,
            projectSession,
            indexingProgress);
    }

    public void ApplyManualCoverage(
        int readableAssetFiles,
        int encryptedFiles,
        IReadOnlyList<StreamEncryptionBarrier>? barriers,
        ProjectSessionViewModel projectSession,
        IndexingProgressViewModel indexingProgress)
    {
        ArgumentNullException.ThrowIfNull(projectSession);
        ArgumentNullException.ThrowIfNull(indexingProgress);

        _lastReadableAssetFileCount = Math.Max(0, readableAssetFiles);
        _lastEncryptedFileCount = Math.Max(0, encryptedFiles);
        _lastDetectedBarriers = barriers is not null ? barriers.ToList() : new List<StreamEncryptionBarrier>();

        projectSession.UpdateEncryptionCoverage(_lastReadableAssetFileCount, _lastEncryptedFileCount);
        indexingProgress.SetEncryptionCoverage(_lastReadableAssetFileCount, _lastEncryptedFileCount);
    }

    public double ComputeEffectiveLoadingProgress(double stagePercent)
    {
        return ProjectScanResult.ScaleProgressToCoverage(
            stagePercent,
            _lastReadableAssetFileCount,
            _lastEncryptedFileCount);
    }

    public string FormatPartialCoverageSuffix()
    {
        if (_lastEncryptedFileCount <= 0)
        {
            return string.Empty;
        }

        double pct = ProjectScanResult.ComputeCoveragePercent(_lastReadableAssetFileCount, _lastEncryptedFileCount);
        int total = _lastReadableAssetFileCount + _lastEncryptedFileCount;
        return string.Create(
            CultureInfo.InvariantCulture,
            $" | Coverage: {pct:0.#}% ({_lastReadableAssetFileCount:N0}/{total:N0} files, {_lastEncryptedFileCount:N0} encrypted — set key anytime)");
    }

    public async Task<ProjectScanResult> PromptForDecryptionKeyOnScanIfNeededAsync(
        string folderPath,
        ProjectScanResult scanResult,
        string statusPrefix,
        IDialogService dialogService,
        ProjectSessionViewModel projectSession,
        IndexingProgressViewModel indexingProgress,
        ProjectLaunchContext? projectContext,
        SQLiteProjectIndexCache sqliteCache,
        Func<string, string, Task<ProjectScanResult?>> rescanFolderAsync,
        Func<bool>? isCancelledOrClosing = null)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(projectSession);
        ArgumentNullException.ThrowIfNull(indexingProgress);
        ArgumentNullException.ThrowIfNull(sqliteCache);
        ArgumentNullException.ThrowIfNull(rescanFolderAsync);

        if (scanResult is null || !scanResult.HasEncryptedFiles || isCancelledOrClosing?.Invoke() == true)
        {
            return scanResult!;
        }

        ApplyScanCoverage(scanResult, projectSession, indexingProgress);

        IReadOnlyList<DecryptionHintEntry> catalogHints = await CollectCatalogDecryptionHintsAsync(
            projectSession,
            folderPath,
            scanResult.EncryptionBarriers.Select(static b => b.FilePath));
        if (isCancelledOrClosing?.Invoke() == true)
        {
            return scanResult;
        }

        var context = new DecryptionDialogContext(
            IsInitialLoadPrompt: true,
            ProjectRoot: folderPath,
            ReadableAssetFileCount: scanResult.ReadableAssetFileCount,
            EncryptedFileCount: scanResult.EncryptedFileCount,
            CoveragePercent: scanResult.CoveragePercent,
            DetectedBarriers: scanResult.EncryptionBarriers,
            CatalogHints: catalogHints,
            KnownGameExecutablePath: ResolveKnownGameExecutablePathForDecryption(projectContext, folderPath),
            OnGameExecutableSelected: exe => PersistChosenGameExecutablePath(projectContext, folderPath, exe));

        DecryptionKeyDialogResult? dialogResult = await dialogService.ShowDecryptionKeyDialogAsync(context);
        if (isCancelledOrClosing?.Invoke() == true)
        {
            return scanResult;
        }

        if (dialogResult?.Action == DecryptionDialogAction.ApplyAndReanalyze)
        {
            EnsureLocalDecryptionLoaded(folderPath);
            if (!string.IsNullOrWhiteSpace(folderPath) && _fileSystem.DirectoryExists(folderPath))
            {
                try
                {
                    ProjectLoadingService.ClearProjectCache(sqliteCache, folderPath);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to clear cached project index before decryption rescan: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }

            ProjectScanResult? rescanned = await rescanFolderAsync(folderPath, statusPrefix);
            if (rescanned is not null)
            {
                ApplyScanCoverage(rescanned, projectSession, indexingProgress);
                return rescanned;
            }
        }

        return scanResult;
    }

    public async Task<(int ReadableCount, int EncryptedCount, IReadOnlyList<StreamEncryptionBarrier> Barriers)> InspectSingleFilesForEncryptionAsync(
        string[] filePaths,
        bool allowPrompt,
        IDialogService dialogService,
        ProjectSessionViewModel projectSession,
        IndexingProgressViewModel indexingProgress,
        ProjectLaunchContext? projectContext,
        Func<bool>? isCancelledOrClosing = null)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(projectSession);
        ArgumentNullException.ThrowIfNull(indexingProgress);

        var (readable, encrypted, barriers) = await Task.Run(() => InspectFilePathsEncryption(filePaths));
        if (isCancelledOrClosing?.Invoke() == true)
        {
            return (readable, encrypted, barriers);
        }

        if (allowPrompt && encrypted > 0)
        {
            ApplyManualCoverage(readable, encrypted, barriers, projectSession, indexingProgress);
            string? folder = filePaths.Length > 0 ? Path.GetDirectoryName(filePaths[0]) : null;
            IReadOnlyList<DecryptionHintEntry> catalogHints = await CollectCatalogDecryptionHintsAsync(projectSession, folder, filePaths);
            if (isCancelledOrClosing?.Invoke() == true)
            {
                return (readable, encrypted, barriers);
            }

            var context = new DecryptionDialogContext(
                IsInitialLoadPrompt: true,
                ProjectRoot: folder,
                ReadableAssetFileCount: readable,
                EncryptedFileCount: encrypted,
                CoveragePercent: ProjectScanResult.ComputeCoveragePercent(readable, encrypted),
                DetectedBarriers: barriers,
                CatalogHints: catalogHints,
                KnownGameExecutablePath: ResolveKnownGameExecutablePathForDecryption(projectContext, folder),
                OnGameExecutableSelected: exe => PersistChosenGameExecutablePath(projectContext, folder, exe));

            DecryptionKeyDialogResult? dialogResult = await dialogService.ShowDecryptionKeyDialogAsync(context);
            if (dialogResult?.Action == DecryptionDialogAction.ApplyAndReanalyze)
            {
                EnsureLocalDecryptionLoaded(folder);
                (readable, encrypted, barriers) = await Task.Run(() => InspectFilePathsEncryption(filePaths));
            }
        }

        return (readable, encrypted, barriers);
    }

    public (int ReadableCount, int EncryptedCount, List<StreamEncryptionBarrier> Barriers) InspectFilePathsEncryption(string[] filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        int readable = 0;
        int encrypted = 0;
        var barriers = new List<StreamEncryptionBarrier>();

        for (int i = 0; i < filePaths.Length; i++)
        {
            string path = filePaths[i];
            if (string.IsNullOrWhiteSpace(path) || !_fileSystem.FileExists(path))
            {
                continue;
            }

            if (DecryptionHelper.InspectFileBarrier(path, out StreamEncryptionBarrier barrier))
            {
                encrypted++;
                barriers.Add(barrier);
            }
            else
            {
                readable++;
            }
        }

        return (
            readable,
            encrypted,
            EncryptionBarrierSamples.Select(barriers, MaxOpenedFileBarrierSamples, EncryptionBarrierSamples.PlatformPathComparer));
    }

    public async Task OpenDecryptionSettingsAsync(
        IDialogService dialogService,
        ProjectSessionViewModel projectSession,
        ProjectLaunchContext? projectContext,
        SQLiteProjectIndexCache sqliteCache,
        string? cacheFolderPath,
        Action<string>? reportStatus,
        Func<string[], bool, string, Task> loadSingleFilesAsync,
        Func<string, bool, bool, Task> loadFolderEagerAsync,
        Func<string[], string, bool, bool, Task> beginProgressiveLoadAsync,
        Func<bool>? isCancelledOrClosing = null)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(projectSession);
        ArgumentNullException.ThrowIfNull(sqliteCache);
        ArgumentNullException.ThrowIfNull(loadSingleFilesAsync);
        ArgumentNullException.ThrowIfNull(loadFolderEagerAsync);
        ArgumentNullException.ThrowIfNull(beginProgressiveLoadAsync);

        if (isCancelledOrClosing?.Invoke() == true)
        {
            return;
        }

        string? currentRoot = ResolveCurrentDecryptionTargetRoot(projectSession.ProjectFolderPath, cacheFolderPath);
        EnsureLocalDecryptionLoaded(currentRoot);

        var barriers = new List<StreamEncryptionBarrier>(_lastDetectedBarriers);
        IReadOnlyList<DecryptionHintEntry> catalogHints = await CollectCatalogDecryptionHintsAsync(
            projectSession,
            currentRoot,
            barriers.Select(static b => b.FilePath));
        if (isCancelledOrClosing?.Invoke() == true)
        {
            return;
        }

        if (barriers.Count == 0 && catalogHints.Count > 0)
        {
            barriers = CatalogHintBarriers.Select(catalogHints);
        }

        var context = new DecryptionDialogContext(
            IsInitialLoadPrompt: false,
            ProjectRoot: currentRoot,
            ReadableAssetFileCount: _lastReadableAssetFileCount,
            EncryptedFileCount: _lastEncryptedFileCount,
            CoveragePercent: ProjectScanResult.ComputeCoveragePercent(_lastReadableAssetFileCount, _lastEncryptedFileCount),
            DetectedBarriers: barriers,
            CatalogHints: catalogHints,
            KnownGameExecutablePath: ResolveKnownGameExecutablePathForDecryption(projectContext, currentRoot),
            OnGameExecutableSelected: exe => PersistChosenGameExecutablePath(projectContext, currentRoot, exe));

        DecryptionKeyDialogResult? result = await dialogService.ShowDecryptionKeyDialogAsync(context);
        if (result is null || isCancelledOrClosing?.Invoke() == true)
        {
            return;
        }

        if (result.Action == DecryptionDialogAction.ApplyAndReanalyze)
        {
            await ReanalyzeWithCurrentDecryptionSettingsAsync(
                currentRoot,
                projectContext,
                sqliteCache,
                reportStatus,
                loadSingleFilesAsync,
                loadFolderEagerAsync,
                beginProgressiveLoadAsync);
        }
    }

    public async Task ReanalyzeWithCurrentDecryptionSettingsAsync(
        string? currentRoot,
        ProjectLaunchContext? projectContext,
        SQLiteProjectIndexCache sqliteCache,
        Action<string>? reportStatus,
        Func<string[], bool, string, Task> loadSingleFilesAsync,
        Func<string, bool, bool, Task> loadFolderEagerAsync,
        Func<string[], string, bool, bool, Task> beginProgressiveLoadAsync)
    {
        ArgumentNullException.ThrowIfNull(sqliteCache);
        ArgumentNullException.ThrowIfNull(loadSingleFilesAsync);
        ArgumentNullException.ThrowIfNull(loadFolderEagerAsync);
        ArgumentNullException.ThrowIfNull(beginProgressiveLoadAsync);

        using OperationScope? scope = BeginOperationScope(new OperationDescriptor
        {
            Category = TaskCenterCategory.Loading,
            Title = "Apply Decryption Settings",
            Detail = !string.IsNullOrWhiteSpace(currentRoot) ? Path.GetFileName(currentRoot) : null,
            OperationKind = "loading.decryption-reanalyze",
            ProjectRootPath = currentRoot ?? string.Empty,
            CompletionStrategy = OperationCompletionStrategy.CommitIfCurrent,
            CanCancel = false,
            Lane = ConcurrencyLane.Io,
            Priority = WorkPriority.Interactive
        });

        try
        {
            reportStatus?.Invoke("Applying decryption settings and re-analyzing...");
            DecryptionHelper.ReloadLocalProfilesAndPlugins(currentRoot);

            if (!string.IsNullOrWhiteSpace(currentRoot) && _fileSystem.DirectoryExists(currentRoot))
            {
                try
                {
                    ProjectLoadingService.ClearProjectCache(sqliteCache, currentRoot);
                    ProjectAnalysisService analysisService = projectContext?.Store.AnalysisService ?? _projectAnalysisService;
                    analysisService.DeleteProjectAnalysisCache(currentRoot);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to clear cached project index before decryption re-analysis: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }

            if (_lastLoadedPaths is not null && _lastLoadedPaths.Length > 0)
            {
                string[] pathsCopy = _lastLoadedPaths.ToArray();
                if (_lastLoadWasSingleFiles)
                {
                    await loadSingleFilesAsync(pathsCopy, false, _lastLoadStatusPrefix);
                }
                else if (_lastLoadWasEager && pathsCopy.Length == 1 && _fileSystem.DirectoryExists(pathsCopy[0]))
                {
                    await loadFolderEagerAsync(pathsCopy[0], false, true);
                }
                else
                {
                    await beginProgressiveLoadAsync(pathsCopy, _lastLoadStatusPrefix, false, true);
                }

                scope?.Complete("Decryption settings applied.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(currentRoot) && _fileSystem.DirectoryExists(currentRoot))
            {
                await beginProgressiveLoadAsync(new[] { currentRoot }, "Re-analyzing project", false, true);
                scope?.Complete("Decryption settings applied.");
                return;
            }

            reportStatus?.Invoke("Decryption settings saved.");
            scope?.Complete("Decryption settings saved.");
        }
        catch (Exception ex)
        {
            scope?.Fail(ex);
            throw;
        }
    }

    public string? ResolveCurrentDecryptionTargetRoot(string? projectFolderPath, string? cacheFolderPath)
    {
        if (!string.IsNullOrWhiteSpace(projectFolderPath) && _fileSystem.DirectoryExists(projectFolderPath))
        {
            return projectFolderPath;
        }

        if (!string.IsNullOrWhiteSpace(cacheFolderPath) && _fileSystem.DirectoryExists(cacheFolderPath))
        {
            return cacheFolderPath;
        }

        if (_lastLoadedPaths is not null && _lastLoadedPaths.Length > 0)
        {
            if (_fileSystem.DirectoryExists(_lastLoadedPaths[0]))
            {
                return _lastLoadedPaths[0];
            }

            return Path.GetDirectoryName(_lastLoadedPaths[0]);
        }

        return null;
    }

    public string? ResolveKnownGameExecutablePathForDecryption(ProjectLaunchContext? projectContext, string? currentRoot)
    {
        try
        {
            ProjectManagerStore store = projectContext?.Store ?? ProjectManagerStore.Shared;
            if (projectContext?.Project is not null)
            {
                string? fromProject = store.ResolveProjectExecutablePath(projectContext.Project, currentRoot);
                if (!string.IsNullOrWhiteSpace(fromProject))
                {
                    return fromProject;
                }
            }

            return store.ResolveProjectExecutablePathByRoot(currentRoot);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to resolve known game executable path for decryption: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return null;
        }
    }

    public void PersistChosenGameExecutablePath(ProjectLaunchContext? projectContext, string? currentRoot, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return;
        }

        try
        {
            ProjectManagerStore store = projectContext?.Store ?? ProjectManagerStore.Shared;
            if (projectContext?.Project is not null)
            {
                projectContext.Project.GameExecutablePath = _fileSystem.GetFullPath(executablePath);
                store.SaveProjectExecutablePath(projectContext.Project.Id, projectContext.Project.GameExecutablePath);
                return;
            }

            store.SaveProjectExecutablePathByRoot(currentRoot, executablePath);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to persist chosen game executable path for decryption: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private async Task<IReadOnlyList<DecryptionHintEntry>> CollectCatalogDecryptionHintsAsync(
        ProjectSessionViewModel projectSession,
        string? projectRoot,
        IEnumerable<string>? sampleFilePaths)
    {
        IReadOnlyList<DecryptionHintEntry>? existingHints = _currentProjectAnalysis?.DecryptionHints?.Hints
            ?? projectSession.CurrentAnalysisResult?.DecryptionHints?.Hints;
        if (existingHints is not null && existingHints.Count > 0)
        {
            return existingHints;
        }

        string[]? filesSnapshot = sampleFilePaths?.ToArray();
        return await Task.Run(() => CatalogDecryptionHints.FindForFiles(projectRoot, filesSnapshot));
    }
}
