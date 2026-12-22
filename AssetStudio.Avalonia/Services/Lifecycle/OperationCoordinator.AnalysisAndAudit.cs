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
using AssetStudio.ExternalMiddleware;
using AssetStudio.Scripting;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed record GlobalSearchSessionPlan(
    bool ReuseExisting,
    string ContextKey,
    GlobalSearchDialogViewModel? ViewModel);

public sealed record AssetGraphUsageQueryTarget(
    string UniqueId,
    ClassIDType AssetType,
    string Name);

public sealed record ExternalMiddlewareSessionLaunch(
    ExternalMiddlewareViewModel ViewModel,
    bool AutoScanOnOpen);

public sealed partial class OperationCoordinator
{
    private ExternalMiddlewareRegistry? _externalMiddlewareRegistry;
    private string? _activeGlobalSearchContextKey;

    public BuildDiffDialogViewModel CreateBuildDiffViewModel(string? initialBaselinePath)
        => new(initialBaselinePath: initialBaselinePath);

    public GlobalSearchSessionPlan PrepareGlobalSearchSession(
        bool hasActiveDialog,
        AssetsManager assetsManager,
        SQLiteProjectIndexCache sqliteCache,
        string? folderPath,
        ProjectScanResult? currentScanResult)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(sqliteCache);

        string? signature = currentScanResult is not null && !string.IsNullOrWhiteSpace(folderPath)
            ? sqliteCache.GetFolderSignature(currentScanResult)
            : null;
        string contextKey = $"{folderPath}|{signature}|{assetsManager.ProjectIndex.Count}";

        if (hasActiveDialog && string.Equals(_activeGlobalSearchContextKey, contextKey, StringComparison.Ordinal))
        {
            return new GlobalSearchSessionPlan(ReuseExisting: true, ContextKey: contextKey, ViewModel: null);
        }

        var vm = new GlobalSearchDialogViewModel(
            projectIndex: assetsManager.ProjectIndex,
            assetsManager: assetsManager,
            sqliteCache: sqliteCache,
            folderPath: folderPath,
            signature: signature);

        _activeGlobalSearchContextKey = contextKey;
        return new GlobalSearchSessionPlan(ReuseExisting: false, ContextKey: contextKey, ViewModel: vm);
    }

    public void ClearGlobalSearchContext()
    {
        _activeGlobalSearchContextKey = null;
    }

    public static AssetGraphUsageQueryTarget? ResolveAssetGraphUsageTarget(AssetItem? selectedItem)
    {
        if (selectedItem is null)
        {
            return null;
        }

        string uniqueId = selectedItem.Handle is not null && !string.IsNullOrWhiteSpace(selectedItem.Handle.UniqueID)
            ? selectedItem.Handle.UniqueID
            : selectedItem.UniqueID;

        return new AssetGraphUsageQueryTarget(uniqueId, selectedItem.Type, selectedItem.Name);
    }

    public static AssetReferenceItem? BuildNavigationReferenceItem(GlobalSearchResultItem? item)
    {
        if (item is null || !item.IsNavigable)
        {
            return null;
        }

        return new AssetReferenceItem
        {
            AssetUniqueId = item.AssetUniqueId,
            Name = item.Name,
            AssetType = item.AssetType,
            TypeName = item.TypeName,
            Relation = item.MatchReason,
            PathId = item.PathId,
            SerializedFileName = item.SourceFile,
            Direction = AssetReferenceDirection.ReferencedBy
        };
    }

    public async Task<Il2CppMetadataAuditReport?> AuditIl2CppMetadataAsync(
        string? projectRoot,
        ProjectAnalysisReport? analysisReport,
        string? customScriptsDirectory,
        string? loadedAssemblyDirectory,
        SerializedFile[] loadedFilesSnapshot,
        ProjectIndex? projectIndex,
        Func<SerializedFile, AssetStudio.Object[]>? snapshotFileObjects,
        PreviewSessionViewModel previewSession,
        IDialogService dialogService,
        Action<string>? reportStatus = null,
        Func<bool>? isCancelledOrClosing = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(loadedFilesSnapshot);
        ArgumentNullException.ThrowIfNull(previewSession);
        ArgumentNullException.ThrowIfNull(dialogService);

        if (isCancelledOrClosing?.Invoke() == true)
        {
            return null;
        }

        string? projectAnalysisCacheDir = !string.IsNullOrWhiteSpace(projectRoot)
            ? _projectAnalysisService.GetProjectCacheDirectory(projectRoot)
            : null;

        reportStatus?.Invoke("Auditing IL2CPP metadata & obfuscation...");

        var readCurrentToken = ExecutionContextProvider;
        var capturedToken = readCurrentToken?.Invoke() ?? ExecutionContextToken.Empty;
        using OperationScope? scope = BeginOperationScope(
            new OperationDescriptor
            {
                Category = TaskCenterCategory.Analysis,
                Title = "Audit IL2CPP Metadata",
                Detail = !string.IsNullOrWhiteSpace(projectRoot) ? Path.GetFileName(projectRoot) : null,
                OperationKind = "analysis.il2cpp-audit",
                ProjectRootPath = projectRoot ?? string.Empty,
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

        Func<SerializedFile, AssetStudio.Object[]> getObjects = snapshotFileObjects
            ?? (static file => file.SnapshotObjects());

        try
        {
            Il2CppMetadataAuditReport auditReport = await Task.Run(() =>
            {
                effectiveToken.ThrowIfCancellationRequested();

                var discovered = ScriptSourceDiscovery.Discover(
                    projectRoot: projectRoot,
                    customScriptsDirectory: customScriptsDirectory,
                    knownIl2CppArtifacts: analysisReport?.Il2CppDumperArtifactPaths,
                    gameAssemblyPath: analysisReport?.GameAssemblyPath,
                    loadedAssemblyDirectory: loadedAssemblyDirectory,
                    globalMetadataPath: analysisReport?.GlobalMetadataPath,
                    projectAnalysisCacheDirectory: projectAnalysisCacheDir);

                effectiveToken.ThrowIfCancellationRequested();

                var backupDirs = !string.IsNullOrWhiteSpace(projectRoot)
                    ? ProjectRuntimeDetector.DiscoverBackupManagedDirectories(projectRoot)
                    : null;
                bool hasBackupManaged = backupDirs is { Count: > 0 };

                var (loadedMonoScriptCount, loadedTypeTreeCount) = CountLoadedScriptsAndTypeTrees(
                    loadedFilesSnapshot,
                    projectIndex,
                    getObjects,
                    effectiveToken);

                var request = new Il2CppMetadataAuditRequest
                {
                    MetadataPath = discovered.GlobalMetadataPath,
                    GameAssemblyPath = discovered.GameAssemblyPath,
                    ProjectRoot = projectRoot,
                    HasBackupManagedDlls = hasBackupManaged,
                    LoadedMonoScriptCount = loadedMonoScriptCount,
                    LoadedTypeTreeCount = loadedTypeTreeCount
                };

                return _il2CppMetadataAuditService.Audit(request);
            }, effectiveToken);

            if (isCancelledOrClosing?.Invoke() == true)
            {
                scope?.MarkCancelled("IL2CPP audit discarded because session is closing.");
                return null;
            }

            if (capturedToken.HasSession
                && readCurrentToken != null
                && !ExecutionContextValidator.IsSessionCurrent(capturedToken, readCurrentToken, effectiveToken))
            {
                scope?.MarkSuperseded("IL2CPP audit superseded by session change.");
                return null;
            }

            previewSession.ShowScriptAuditReport(auditReport);
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"IL2CPP audit complete ({auditReport.ElapsedMs:N0} ms): {auditReport.ShortStatusBadge}");
            reportStatus?.Invoke(summary);
            scope?.Complete(summary);
            return auditReport;
        }
        catch (OperationCanceledException)
        {
            scope?.MarkCancelled("IL2CPP audit cancelled.");
            if (isCancelledOrClosing?.Invoke() != true)
            {
                reportStatus?.Invoke("IL2CPP audit cancelled.");
            }

            return null;
        }
        catch (Exception ex)
        {
            scope?.Fail(ex);
            if (isCancelledOrClosing?.Invoke() == true)
            {
                return null;
            }

            string summary = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            reportStatus?.Invoke($"IL2CPP audit failed: {summary}");
            await dialogService.ShowErrorAsync("IL2CPP Audit Failed", summary);
            return null;
        }
    }

    public ExternalMiddlewareRegistry EnsureExternalMiddlewareRegistry()
        => _externalMiddlewareRegistry ??= ExternalMiddlewareRegistry.CreateDefault();

    public string? ResolveProjectRootOrLoadedFolder(
        string? sessionProjectFolderPath,
        string? assetsManagerProjectRoot,
        string? cacheFolderPath,
        IReadOnlyList<SerializedFile>? loadedFiles)
    {
        if (!string.IsNullOrWhiteSpace(sessionProjectFolderPath) && _fileSystem.DirectoryExists(sessionProjectFolderPath))
        {
            return sessionProjectFolderPath;
        }

        if (!string.IsNullOrWhiteSpace(assetsManagerProjectRoot) && _fileSystem.DirectoryExists(assetsManagerProjectRoot))
        {
            return assetsManagerProjectRoot;
        }

        if (!string.IsNullOrWhiteSpace(cacheFolderPath) && _fileSystem.DirectoryExists(cacheFolderPath))
        {
            return cacheFolderPath;
        }

        if (loadedFiles is not null && loadedFiles.Count > 0)
        {
            for (int i = 0; i < loadedFiles.Count; i++)
            {
                SerializedFile sf = loadedFiles[i];
                string? candidatePath = !string.IsNullOrWhiteSpace(sf.originalPath)
                    ? sf.originalPath
                    : sf.fullName;
                if (string.IsNullOrWhiteSpace(candidatePath))
                {
                    continue;
                }

                string? dir = Path.GetDirectoryName(candidatePath);
                if (!string.IsNullOrWhiteSpace(dir) && _fileSystem.DirectoryExists(dir))
                {
                    return dir;
                }
            }
        }

        return null;
    }

    public ExternalMiddlewareSessionLaunch PrepareExternalMiddlewareSession(
        string? sessionProjectFolderPath,
        string? assetsManagerProjectRoot,
        string? cacheFolderPath,
        IReadOnlyList<SerializedFile>? loadedFiles)
    {
        string? initialRoot = ResolveProjectRootOrLoadedFolder(
            sessionProjectFolderPath,
            assetsManagerProjectRoot,
            cacheFolderPath,
            loadedFiles);
        bool hasExistingFolder = !string.IsNullOrWhiteSpace(initialRoot) && _fileSystem.DirectoryExists(initialRoot);

        EnsureLocalDecryptionLoaded(initialRoot);
        ExternalMiddlewareRegistry sharedRegistry = EnsureExternalMiddlewareRegistry();
        EnsurePluginRuntimeInitialized(sharedRegistry);

        var vm = new ExternalMiddlewareViewModel(
            registry: sharedRegistry,
            initialRootDirectory: initialRoot);
        vm.LoadKeyProfilesFromLoadedDecryptionProfiles();

        return new ExternalMiddlewareSessionLaunch(vm, hasExistingFolder);
    }

    private static (int MonoScriptCount, int TypeTreeCount) CountLoadedScriptsAndTypeTrees(
        SerializedFile[] loadedFilesSnapshot,
        ProjectIndex? projectIndex,
        Func<SerializedFile, AssetStudio.Object[]> getObjects,
        CancellationToken cancellationToken)
    {
        int loadedMonoScriptCount = 0;
        int loadedTypeTreeCount = 0;

        for (int f = 0; f < loadedFilesSnapshot.Length; f++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SerializedFile file = loadedFilesSnapshot[f];
            if (file is null)
            {
                continue;
            }

            if (file.m_Types is not null)
            {
                for (int t = 0; t < file.m_Types.Count; t++)
                {
                    SerializedType st = file.m_Types[t];
                    if (st?.m_Type?.m_Nodes is { Count: > 1 })
                    {
                        loadedTypeTreeCount++;
                    }
                }
            }

            AssetStudio.Object[] fileObjects = getObjects(file);
            for (int o = 0; o < fileObjects.Length; o++)
            {
                if (fileObjects[o] is MonoScript)
                {
                    loadedMonoScriptCount++;
                }
            }
        }

        if (loadedMonoScriptCount == 0 && projectIndex is not null)
        {
            loadedMonoScriptCount = projectIndex.GetHandles()
                .Count(static h => h.Type == ClassIDType.MonoScript);
        }

        return (loadedMonoScriptCount, loadedTypeTreeCount);
    }
}
