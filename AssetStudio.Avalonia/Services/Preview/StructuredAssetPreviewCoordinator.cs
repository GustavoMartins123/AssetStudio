#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;
using AssetStudio.Scheduling;
using AssetStudio.Scripting;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Preview;

internal sealed class PreparedTmpFontPreviewResult : IDisposable
{
    public required TexturePreviewImageResult PreviewImage { get; init; }
    public SKBitmap Image => PreviewImage.Image;
    public required string InfoText { get; init; }
    public required string StatusMessage { get; init; }

    public void Dispose()
    {
        PreviewImage.Dispose();
    }
}

public sealed class PreparedMonoBehaviourTreeResult
{
    public required MonoBehaviourTreeBuildResult TreeResult { get; init; }
    public required string FullJsonText { get; init; }
    public required string DisplayJsonText { get; init; }
    public required string StatusMessage { get; init; }
    public Func<CancellationToken, (string FullText, string DisplayText)>? DeferredJsonFactory { get; init; }
}

internal sealed record PreparedMonoBehaviourPreviewOutcome(
    PreparedMonoBehaviourTreeResult? Tree,
    PreparedTmpFontPreviewResult? Font);

public sealed record PreparedMonoScriptPreviewResult(
    ScriptDecompilationResult Result,
    string DisplayCode);

public sealed record StructuredInspectorSelection(
    AssetReferenceItem? ReferenceItem,
    GameObjectNode? SceneNode,
    AssetItem? AssetItem)
{
    public bool IsEmpty => ReferenceItem == null && SceneNode == null && AssetItem == null;
}

public sealed record StructuredLivePreviewOverrides(
    IReadOnlyList<MaterialLivePreviewOverride> MaterialOverrides,
    IReadOnlyList<Scene3DLiveTransformOverride> TransformOverrides)
{
    public static readonly StructuredLivePreviewOverrides Empty = new(
        Array.Empty<MaterialLivePreviewOverride>(),
        Array.Empty<Scene3DLiveTransformOverride>());
}

internal sealed class StructuredAssetPreviewHostCallbacks
{
    public required Func<AssetsManager> GetAssetsManager { get; init; }
    public required Func<SQLiteProjectIndexCache> GetSqliteCache { get; init; }
    public required Func<ProjectScanResult?> GetCurrentScanResult { get; init; }
    public required Func<string> GetCurrentCacheFolderPath { get; init; }
    public required Func<ProjectAnalysisReport?> GetCurrentProjectAnalysisReport { get; init; }
    public required Func<string?> GetProjectContextRoot { get; init; }
    public required Func<string?> GetProjectContextName { get; init; }
    public required Func<PreviewSessionViewModel> GetPreviewSession { get; init; }
    public required Func<IDialogService> GetDialogService { get; init; }
    public required Func<bool> IsClosingOrClosed { get; init; }
    public required Func<List<SerializedFile>> GetLoadedFilesSnapshot { get; init; }
    public required Action<AssetItem> EnsureLazyAssetReadyForPreview { get; init; }
    public required Func<AssetItem, AssetStudio.Object?> ResolveAssetForPreview { get; init; }
    public required Func<MonoBehaviour, CancellationToken, Task<TypeTree>> MonoBehaviourToTypeTreeAsync { get; init; }
    public required Action<AssetStudio.Object?[]> SetActivePreviewDependencyFiles { get; init; }
    public required Func<Texture2D, int, TexturePreviewImageResult?> LoadTexturePreviewThumbnail { get; init; }
    public required int MaxInlinePreviewTextureDimension { get; init; }
    public required Func<AssetStudio.Object, PPtr<Texture>, Texture2D?> ResolveTexturePPtrForOwnerPreview { get; init; }
    public required Func<Material, Texture2D?> FindTextureForMaterial { get; init; }
    public required Action<SKBitmap> EnhanceFontAtlasVisibility { get; init; }
    public required Func<string, string?> ResolveSceneDependencyDiskPath { get; init; }
    public required Action<string> RemovePendingFileFromProgressiveQueue { get; init; }
    public required Action<GameObjectNode, SerializedFile> AttachHydratedLazySceneFile { get; init; }
    public required Action PrioritizeUserInteraction { get; init; }
    public required Action IncrementForegroundLazyLoad { get; init; }
    public required Action DecrementForegroundLazyLoad { get; init; }
    public required Action<string> UpdateStatus { get; init; }
    public required Action<LoggerEvent, string> Log { get; init; }
    public required Action<AssemblyTypeEntry> ExecuteSelectAssemblyExplorerTypeCommand { get; init; }
    public required Func<bool> IsScriptTabSelected { get; init; }
    public required Func<AssetItem?> GetSelectedAssetItem { get; init; }
    public required Action PreviewSelectedAssetImmediately { get; init; }
}

public sealed class StructuredAssetPreviewCoordinator : IDisposable
{
    private static readonly WorkloadDescriptor InteractivePreviewWorkload = new(
        WorkloadKind.LatencySensitive,
        WorkloadPriority.Interactive,
        Source: "StructuredAssetPreview");

    private static Task<T> RunInteractiveAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(InteractivePreviewWorkload, work, token), token);

    private static Task<T> RunInteractiveAsync<T>(Func<T> work, CancellationToken token) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(InteractivePreviewWorkload, _ => Task.FromResult(work()), token), token);
    private readonly StructuredAssetPreviewHostCallbacks _host;
    private readonly ScriptViewerService _scriptViewerService = new();
    private readonly AssemblyExplorerService _assemblyExplorerService = new();
    private readonly CSharpProjectExporterService _csharpProjectExporter = new();
    private sealed class InspectorCtsHolder
    {
        private readonly CancellationTokenSource _cts = new();
        private int _refCount;

        public InspectorCtsHolder(int initialRefCount)
        {
            _refCount = initialRefCount;
        }

        public CancellationTokenSource Cts => _cts;

        public bool TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                try
                {
                    _cts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private readonly struct InspectorTokenLease : IDisposable
    {
        private readonly InspectorCtsHolder? _holder;

        public InspectorTokenLease(InspectorCtsHolder? holder, CancellationToken token)
        {
            _holder = holder;
            Token = token;
        }

        public CancellationToken Token { get; }

        public void Dispose()
        {
            _holder?.Release();
        }
    }

    private readonly object _structuredInspectorCtsLock = new();
    private InspectorCtsHolder? _structuredInspectorLoadHolder;
    private string? _customScriptsDirectory;
    private string? _lastLoadedAssemblyDirectory;
    private string? _assemblyExplorerLoadedSourceKey;
    private bool _scriptExplorerEventsWired;
    private bool _suppressAssemblyTypeSelection;
    private int _disposed;

    internal StructuredAssetPreviewCoordinator(StructuredAssetPreviewHostCallbacks host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public ScriptViewerService ScriptViewerService => _scriptViewerService;
    public AssemblyExplorerService AssemblyExplorerService => _assemblyExplorerService;
    public CSharpProjectExporterService CSharpProjectExporter => _csharpProjectExporter;

    public string? CustomScriptsDirectory
    {
        get => _customScriptsDirectory;
        set => _customScriptsDirectory = value;
    }

    public string? LastLoadedAssemblyDirectory
    {
        get => _lastLoadedAssemblyDirectory;
        set => _lastLoadedAssemblyDirectory = value;
    }

    public void WireScriptExplorerEvents()
    {
        if (_scriptExplorerEventsWired)
        {
            return;
        }

        _scriptExplorerEventsWired = true;
        _host.GetPreviewSession().PropertyChanged += OnPreviewSessionPropertyChangedForScriptExplorer;
    }

    private void OnPreviewSessionPropertyChangedForScriptExplorer(object? sender, PropertyChangedEventArgs e)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var previewSession = _host.GetPreviewSession();
        if (e.PropertyName == nameof(PreviewSessionViewModel.SelectedAssemblyType))
        {
            if (!_suppressAssemblyTypeSelection && previewSession.SelectedAssemblyType is AssemblyTypeEntry entry)
            {
                _host.ExecuteSelectAssemblyExplorerTypeCommand(entry);
            }
        }
        else if (e.PropertyName == nameof(PreviewSessionViewModel.IsAssemblyExplorerVisible)
            && previewSession.IsAssemblyExplorerVisible)
        {
            EnsureAssemblyExplorerLoadedIfNeeded();
        }
    }

    public string? ResolveEffectiveScriptProjectRoot()
    {
        return ScriptDecompilerPreviewHelper.ResolveEffectiveScriptProjectRoot(
            _host.GetCurrentProjectAnalysisReport(),
            _host.GetProjectContextRoot(),
            _host.GetAssetsManager().ProjectRoot,
            _host.GetCurrentCacheFolderPath());
    }

    public DiscoveredScriptSources DiscoverCurrentScriptSources(out string sourceKey)
    {
        return ScriptDecompilerPreviewHelper.DiscoverScriptSources(
            ResolveEffectiveScriptProjectRoot(),
            _customScriptsDirectory,
            _lastLoadedAssemblyDirectory,
            _host.GetCurrentProjectAnalysisReport(),
            out sourceKey);
    }

    public Task<PreparedMonoScriptPreviewResult> ResolveMonoScriptPreviewAsync(
        AssetItem assetItem,
        MonoScript monoScript,
        CancellationToken token)
    {
        var scanSnapshot = _host.GetCurrentScanResult();
        var cacheFolder = _host.GetCurrentCacheFolderPath();

        return RunInteractiveAsync(async ct =>
        {
            ct.ThrowIfCancellationRequested();
            var (fallbackTypeTree, fallbackSourceFile) = ScriptDecompilerPreviewHelper.TryResolveTypeTreeForScriptBackground(
                _host.GetAssetsManager(),
                _host.GetSqliteCache(),
                assetItem,
                monoScript,
                monoScript.m_AssemblyName,
                monoScript.m_Namespace,
                monoScript.m_ClassName,
                scanSnapshot,
                cacheFolder,
                _host.EnsureLazyAssetReadyForPreview,
                ct);
            var lookupRequest = BuildScriptLookupRequest(
                assemblyName: monoScript.m_AssemblyName,
                ns: monoScript.m_Namespace,
                className: monoScript.m_ClassName,
                assetName: assetItem.Name,
                fallbackTypeTree: fallbackTypeTree,
                fallbackTypeTreeSourceFile: fallbackSourceFile);

            ct.ThrowIfCancellationRequested();
            var result = await _scriptViewerService.ResolveScriptAsync(lookupRequest, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var displayCode = PreviewSessionViewModel.TruncatePreviewText(result.SourceCode);
            return new PreparedMonoScriptPreviewResult(result, displayCode);
        }, token);
    }

    public async Task UpdateScriptForSelectedAssetAsync(AssetItem? assetItem, bool isExplicitOverride)
    {
        EnsureAssemblyExplorerLoadedIfNeeded();

        var previewSession = _host.GetPreviewSession();
        if (assetItem == null)
        {
            if (previewSession.SelectedAssemblyType == null)
            {
                previewSession.ClearScript();
            }

            return;
        }

        if (assetItem.Type != ClassIDType.MonoScript && assetItem.Type != ClassIDType.MonoBehaviour)
        {
            HandleNonScriptAssetSelection(previewSession, assetItem, isExplicitOverride);
            return;
        }

        await ResolveAndPublishScriptForAssetAsync(previewSession, assetItem);
    }

    private static void HandleNonScriptAssetSelection(
        PreviewSessionViewModel previewSession,
        AssetItem assetItem,
        bool isExplicitOverride)
    {
        if (previewSession.SelectedAssemblyType != null && !isExplicitOverride)
        {
            return;
        }

        var nonScriptRequest = new ScriptLookupRequest
        {
            ClassName = string.Empty,
            AssetName = assetItem.Name
        };
        previewSession.ShowScriptResult(ScriptDecompilationResult.Unavailable(
            nonScriptRequest,
            $"Selected asset '{assetItem.Name}' ({assetItem.DisplayType}) is not a MonoScript or MonoBehaviour. Select a script asset, browse the Assembly Explorer, or export a C# project.",
            fallbackCode: string.Empty));
        previewSession.ClearScriptUsages();
    }

    private async Task ResolveAndPublishScriptForAssetAsync(PreviewSessionViewModel previewSession, AssetItem assetItem)
    {
        var token = previewSession.BeginScriptRequest(out var requestId, assetItem.Name);
        _host.PrioritizeUserInteraction();

        var assetsManager = _host.GetAssetsManager();
        var shouldPauseIndexing = assetsManager.LazyLoading && assetItem.Handle != null;
        if (shouldPauseIndexing)
        {
            _host.IncrementForegroundLazyLoad();
        }

        var scanSnapshot = _host.GetCurrentScanResult();
        var cacheFolder = _host.GetCurrentCacheFolderPath();

        try
        {
            var resolved = await RunInteractiveAsync(
                () => ResolveScriptForAssetBackground(assetsManager, assetItem, scanSnapshot, cacheFolder, token),
                token);

            if (token.IsCancellationRequested || !previewSession.IsScriptRequestCurrent(requestId, token))
            {
                return;
            }

            previewSession.CompleteScriptRequest(requestId, resolved.Result);
            _host.UpdateStatus(resolved.Result.Success
                ? $"Script loaded: {resolved.Result.Title} ({resolved.Result.BackendBadge})"
                : $"Script source not found for {resolved.Result.Title}.");

            var effectiveAsm = !string.IsNullOrWhiteSpace(resolved.Result.AssemblyName)
                ? resolved.Result.AssemblyName
                : resolved.Identity.AssemblyName;
            var effectiveNs = !string.IsNullOrWhiteSpace(resolved.Result.Namespace)
                ? resolved.Result.Namespace
                : resolved.Identity.Namespace;
            var effectiveClass = !string.IsNullOrWhiteSpace(resolved.Result.ClassName)
                ? resolved.Result.ClassName
                : resolved.Identity.ClassName;
            var scriptHandle = assetItem.Type == ClassIDType.MonoScript ? assetItem.Handle : null;

            RefreshScriptUsagesAsync(effectiveAsm, effectiveNs, effectiveClass, scriptHandle, resolved.DirectMonoScript);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (previewSession.IsScriptRequestCurrent(requestId, token))
            {
                previewSession.FailScriptRequest(requestId, ex.Message);
                _host.UpdateStatus($"Script decompilation error: {ex.Message}");
            }
        }
        finally
        {
            if (shouldPauseIndexing)
            {
                _host.DecrementForegroundLazyLoad();
            }
        }
    }

    private (ScriptDecompilationResult Result, ScriptIdentity Identity, MonoScript? DirectMonoScript) ResolveScriptForAssetBackground(
        AssetsManager assetsManager,
        AssetItem assetItem,
        ProjectScanResult? scanSnapshot,
        string? cacheFolder,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (assetsManager.LazyLoading && assetItem.Handle != null && assetItem.Asset == null)
        {
            _host.EnsureLazyAssetReadyForPreview(assetItem);
        }

        token.ThrowIfCancellationRequested();
        var asset = assetItem.Asset;
        var scriptIdentity = ScriptDecompilerPreviewHelper.ResolveScriptIdentityBackground(
            assetsManager,
            assetItem,
            asset,
            _host.EnsureLazyAssetReadyForPreview,
            token);
        token.ThrowIfCancellationRequested();

        var (fallbackTypeTree, fallbackSourceFile) = ScriptDecompilerPreviewHelper.TryResolveTypeTreeForScriptBackground(
            assetsManager,
            _host.GetSqliteCache(),
            assetItem,
            asset,
            scriptIdentity.AssemblyName,
            scriptIdentity.Namespace,
            scriptIdentity.ClassName,
            scanSnapshot,
            cacheFolder,
            _host.EnsureLazyAssetReadyForPreview,
            token);

        var request = BuildScriptLookupRequest(
            assemblyName: scriptIdentity.AssemblyName,
            ns: scriptIdentity.Namespace,
            className: scriptIdentity.ClassName,
            assetName: assetItem.Name,
            fallbackTypeTree: fallbackTypeTree,
            fallbackTypeTreeSourceFile: fallbackSourceFile);

        var decompResult = _scriptViewerService.ResolveScript(request, token);
        return (decompResult, scriptIdentity, asset as MonoScript);
    }

    private ScriptLookupRequest BuildScriptLookupRequest(
        string? assemblyName,
        string? ns,
        string? className,
        string? assetName,
        TypeTree? fallbackTypeTree = null,
        string? fallbackTypeTreeSourceFile = null)
    {
        return ScriptDecompilerPreviewHelper.BuildScriptLookupRequest(
            ResolveEffectiveScriptProjectRoot(),
            _customScriptsDirectory,
            _lastLoadedAssemblyDirectory,
            _host.GetCurrentProjectAnalysisReport(),
            assemblyName,
            ns,
            className,
            assetName,
            fallbackTypeTree,
            fallbackTypeTreeSourceFile);
    }

    public void EnsureAssemblyExplorerLoadedIfNeeded(bool forceReload = false)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var discovered = DiscoverCurrentScriptSources(out var sourceKey);
        if (!forceReload && string.Equals(_assemblyExplorerLoadedSourceKey, sourceKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _assemblyExplorerLoadedSourceKey = sourceKey;
        var previewSession = _host.GetPreviewSession();
        var token = previewSession.BeginAssemblyExplorerLoad(out var requestId);

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var catalog = _assemblyExplorerService.ScanDiscoveredSources(discovered, token);
                if (token.IsCancellationRequested || !previewSession.IsAssemblyExplorerRequestCurrent(requestId, token))
                {
                    return;
                }

                previewSession.CompleteAssemblyExplorerLoad(requestId, catalog);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (previewSession.IsAssemblyExplorerRequestCurrent(requestId, token))
                {
                    previewSession.FailAssemblyExplorerLoad(requestId, ex.Message);
                }
            }
        }, token);
    }

    public async Task SelectAssemblyExplorerTypeAsync(AssemblyTypeEntry? entry)
    {
        if (_host.IsClosingOrClosed() || entry == null)
        {
            return;
        }

        var previewSession = _host.GetPreviewSession();
        var token = previewSession.BeginScriptRequest(out var requestId, entry.FullName);
        _host.PrioritizeUserInteraction();

        try
        {
            var result = await RunInteractiveAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                var discovered = DiscoverCurrentScriptSources(out _);
                var request = ScriptDecompilerPreviewHelper.BuildAssemblyEntryLookupRequest(
                    entry,
                    discovered,
                    ResolveEffectiveScriptProjectRoot(),
                    _customScriptsDirectory,
                    _host.GetCurrentProjectAnalysisReport());
                return _scriptViewerService.ResolveScript(request, token);
            }, token);

            if (token.IsCancellationRequested || !previewSession.IsScriptRequestCurrent(requestId, token))
            {
                return;
            }

            previewSession.CompleteScriptRequest(requestId, result);
            _host.UpdateStatus(result.Success
                ? $"Script loaded: {result.Title} ({result.BackendBadge})"
                : $"Script source not found for {entry.FullName}.");

            RefreshScriptUsagesAsync(entry.AssemblyName, entry.Namespace, entry.ClassName, selectedMonoScriptHandle: null, selectedMonoScript: null);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (previewSession.IsScriptRequestCurrent(requestId, token))
            {
                previewSession.FailScriptRequest(requestId, ex.Message);
                _host.UpdateStatus($"Script decompilation error: {ex.Message}");
            }
        }
    }

    public void RefreshScriptUsagesAsync(
        string? assemblyName,
        string? ns,
        string? className,
        AssetHandle? selectedMonoScriptHandle,
        MonoScript? selectedMonoScript)
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var previewSession = _host.GetPreviewSession();
        if (string.IsNullOrWhiteSpace(className) && selectedMonoScript == null && selectedMonoScriptHandle == null)
        {
            previewSession.ClearScriptUsages();
            return;
        }

        var token = previewSession.BeginScriptUsageRequest(out var requestId);
        var loadedFilesSnapshot = _host.GetLoadedFilesSnapshot();
        var scanSnapshot = _host.GetCurrentScanResult();
        var cacheFolder = _host.GetCurrentCacheFolderPath();
        var assetsManager = _host.GetAssetsManager();
        var isLazy = assetsManager.LazyLoading;

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var ctx = ScriptDecompilerPreviewHelper.BuildScriptUsageLookupContext(
                    assetsManager,
                    loadedFilesSnapshot,
                    _host.GetSqliteCache(),
                    scanSnapshot,
                    cacheFolder,
                    isLazy,
                    _host.EnsureLazyAssetReadyForPreview);

                var usageResult = ScriptUsageLookupService.FindUsages(
                    assemblyName,
                    ns,
                    className,
                    selectedMonoScriptHandle,
                    selectedMonoScript,
                    ctx,
                    token);

                if (token.IsCancellationRequested || !previewSession.IsScriptUsageRequestCurrent(requestId, token))
                {
                    return;
                }

                previewSession.CompleteScriptUsageRequest(requestId, usageResult);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (previewSession.IsScriptUsageRequestCurrent(requestId, token))
                {
                    previewSession.CompleteScriptUsageRequest(requestId, ScriptUsageLookupResult.Empty);
                }
            }
        }, token);
    }

    public async Task CopyScriptCodeAsync()
    {
        var previewSession = _host.GetPreviewSession();
        var code = previewSession.ScriptFullSourceCode;
        if (string.IsNullOrWhiteSpace(code))
        {
            return;
        }

        if (await _host.GetDialogService().CopyTextToClipboardAsync(code))
        {
            _host.UpdateStatus($"Copied C# source ({previewSession.ScriptTitle}) to clipboard.");
        }
    }

    public async Task SaveScriptCodeAsync()
    {
        var previewSession = _host.GetPreviewSession();
        var code = previewSession.ScriptFullSourceCode;
        if (string.IsNullOrWhiteSpace(code))
        {
            return;
        }

        var baseName = !string.IsNullOrWhiteSpace(previewSession.ScriptClassName)
            ? previewSession.ScriptClassName
            : (!string.IsNullOrWhiteSpace(previewSession.ScriptTitle) ? previewSession.ScriptTitle : "Script");
        var suggestedFileName = AssetExportService.FixFileName(baseName) + ".cs";

        var dialogService = _host.GetDialogService();
        var savePath = await dialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: "Save C# Script",
            suggestedFileName: suggestedFileName,
            defaultExtension: "cs",
            fileTypeFilters: new[] { new FileTypeFilterSpec("C# Source File", "*.cs") }));

        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(savePath, code, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _host.UpdateStatus($"Saved script to {savePath}");
        }
        catch (Exception ex)
        {
            await dialogService.ShowErrorAsync("Save Script Failed", $"Could not save C# script:\n{ex.Message}");
        }
    }

    public async Task ExportGhidraScriptAsync()
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var discovered = DiscoverCurrentScriptSources(out _);
        var previewSession = _host.GetPreviewSession();
        var dialogService = _host.GetDialogService();
        var hasSelectedScript = !string.IsNullOrWhiteSpace(previewSession.ScriptFullSourceCode);
        var scope = await ResolveGhidraExportScopeAsync(dialogService, discovered, previewSession, hasSelectedScript);

        var outFolder = await dialogService.PickOpenFolderAsync(new FolderPickerRequest(
            title: "Select Output Folder for Ghidra Export"));
        if (string.IsNullOrWhiteSpace(outFolder))
        {
            return;
        }

        var options = ScriptDecompilerPreviewHelper.BuildGhidraExportOptions(
            outFolder,
            scope,
            discovered,
            _host.GetCurrentProjectAnalysisReport(),
            previewSession,
            hasSelectedScript);

        _host.UpdateStatus("Exporting Ghidra symbol bundle...");
        var exportResult = await Task.Run(() => _scriptViewerService.ExportForGhidra(options));
        if (exportResult.Success)
        {
            _host.UpdateStatus(exportResult.SummaryMessage);
            await dialogService.ShowMessageAsync(
                "Ghidra Export Complete",
                ScriptDecompilerPreviewHelper.FormatGhidraExportSuccessMessage(exportResult));
        }
        else
        {
            var detail = string.IsNullOrWhiteSpace(exportResult.ErrorMessage)
                ? "Ghidra export returned failure without a diagnostic message."
                : exportResult.ErrorMessage;
            _host.UpdateStatus($"Ghidra export failed: {detail}");
            await dialogService.ShowErrorAsync("Ghidra Export Failed", detail);
        }
    }

    private static async Task<GhidraExportScope> ResolveGhidraExportScopeAsync(
        IDialogService dialogService,
        DiscoveredScriptSources discovered,
        PreviewSessionViewModel previewSession,
        bool hasSelectedScript)
    {
        var hasProjectScriptJson = !string.IsNullOrWhiteSpace(discovered.ScriptJsonPath)
            && File.Exists(discovered.ScriptJsonPath);
        if (hasProjectScriptJson && hasSelectedScript)
        {
            var exportAll = await dialogService.ConfirmAsync(
                "Export for Ghidra",
                $"Project script.json was detected ({Path.GetFileName(discovered.ScriptJsonPath)}).\n\n"
                + "Click Yes to export ALL project IL2CPP symbols (methods, strings, metadata) + Ghidra apply script.\n"
                + $"Click No to export only the currently selected class ({previewSession.ScriptTitle}).");
            return exportAll ? GhidraExportScope.FullProject : GhidraExportScope.SelectedClass;
        }

        return hasProjectScriptJson ? GhidraExportScope.FullProject : GhidraExportScope.SelectedClass;
    }

    public async Task SelectScriptsFolderAsync()
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var folder = await _host.GetDialogService().PickOpenFolderAsync(new FolderPickerRequest(
            title: "Select Scripts Folder (Managed / dump.cs / DummyDll)"));
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        _customScriptsDirectory = folder;
        _assemblyExplorerLoadedSourceKey = null;
        _scriptViewerService.ClearCaches();
        _host.UpdateStatus($"Scripts folder set to: {folder}");

        if (_host.IsScriptTabSelected())
        {
            EnsureAssemblyExplorerLoadedIfNeeded(forceReload: true);
            await UpdateScriptForSelectedAssetAsync(_host.GetSelectedAssetItem(), isExplicitOverride: false);
        }
        else if (_host.GetSelectedAssetItem() is AssetItem selected && selected.Type == ClassIDType.MonoScript)
        {
            _host.PreviewSelectedAssetImmediately();
        }
    }

    public async Task ExportCSharpProjectAsync()
    {
        if (_host.IsClosingOrClosed())
        {
            return;
        }

        var dialogService = _host.GetDialogService();
        var discovered = DiscoverCurrentScriptSources(out _);
        if (!discovered.HasAnySource)
        {
            await dialogService.ShowMessageAsync(
                "Export C# Script Project",
                "No managed assemblies, IL2CPP DummyDlls, dump.cs, or global-metadata.dat were detected for this project.\n\nUse 'Scripts Folder...' in the Script tab to point to a Managed or Il2CppDumper folder first.");
            return;
        }

        var projectRoot = ResolveEffectiveScriptProjectRoot();
        var defaultProjectName = ScriptDecompilerPreviewHelper.ResolveDefaultCSharpProjectName(
            _host.GetProjectContextName(),
            projectRoot);

        var catalog = await ScanAssembliesForCSharpExportAsync(dialogService, discovered);
        if (catalog == null || _host.IsClosingOrClosed())
        {
            return;
        }

        var isIl2CppStubMode = catalog.SourceKind == ScriptSourceKind.Il2CppDummyAssemblyDecompiled
            || catalog.SourceKind == ScriptSourceKind.Il2CppDumpCs
            || catalog.SourceKind == ScriptSourceKind.Il2CppGlobalMetadata;

        var dialogResult = await dialogService.ShowCSharpProjectExportDialogAsync(
            new CSharpProjectExportDialogRequest(
                assemblies: catalog.Assemblies,
                sourceDescription: catalog.SourceDescription,
                defaultProjectName: defaultProjectName,
                isIl2CppStubMode: isIl2CppStubMode));
        if (dialogResult == null || dialogResult.SelectedAssemblyNames.Count == 0 || _host.IsClosingOrClosed())
        {
            _host.UpdateStatus("C# script project export canceled.");
            return;
        }

        var folderPickerTitle = dialogResult.LayoutMode == CSharpProjectLayoutMode.UnityAssetsScripts
            ? "Select Output Folder for Unity Scripts (Assets/Scripts)"
            : "Select Output Folder for C# Script Project (.sln/.csproj)";
        var outFolder = await dialogService.PickOpenFolderAsync(new FolderPickerRequest(title: folderPickerTitle));
        if (string.IsNullOrWhiteSpace(outFolder) || _host.IsClosingOrClosed())
        {
            return;
        }

        var projectName = ScriptExportPathSanitizer.SanitizeSegment(dialogResult.ProjectName, defaultProjectName);
        var options = ScriptDecompilerPreviewHelper.BuildCSharpProjectExportOptions(
            outFolder,
            projectName,
            dialogResult,
            discovered,
            projectRoot,
            _customScriptsDirectory);

        await ExecuteCSharpProjectExportAsync(dialogService, projectName, dialogResult.SelectedAssemblyNames.Count, options);
    }

    private async Task<AssemblyCatalogSnapshot?> ScanAssembliesForCSharpExportAsync(
        IDialogService dialogService,
        DiscoveredScriptSources discovered)
    {
        _host.UpdateStatus("Scanning script assemblies...");
        AssemblyCatalogSnapshot catalog;
        try
        {
            catalog = await Task.Run(() => _assemblyExplorerService.ScanDiscoveredSources(discovered));
        }
        catch (Exception ex)
        {
            _host.UpdateStatus($"Assembly scan failed: {ex.Message}");
            await dialogService.ShowErrorAsync(
                "Export C# Script Project Failed",
                $"Could not scan script assemblies:\n{ex.Message}");
            return null;
        }

        if (_host.IsClosingOrClosed())
        {
            return null;
        }

        if (!catalog.HasAnyAssemblies)
        {
            await dialogService.ShowMessageAsync(
                "Export C# Script Project",
                "No readable managed assemblies, IL2CPP DummyDlls, dump.cs types, or global-metadata.dat images were found to export.");
            return null;
        }

        return catalog;
    }

    private async Task ExecuteCSharpProjectExportAsync(
        IDialogService dialogService,
        string projectName,
        int selectedAssemblyCount,
        CSharpProjectExportOptions options)
    {
        var progress = new Progress<CSharpProjectExportProgress>(p =>
        {
            _host.UpdateStatus($"Exporting C# project: {p.StatusMessage} ({p.CompletedTypes:N0} types)");
        });

        _host.UpdateStatus($"Exporting C# script project '{projectName}' ({selectedAssemblyCount:N0} assemblies)...");
        CSharpProjectExportResult exportResult;
        try
        {
            exportResult = await _csharpProjectExporter.ExportAsync(options, progress);
        }
        catch (Exception ex)
        {
            _host.UpdateStatus($"C# project export failed: {ex.Message}");
            await dialogService.ShowErrorAsync("Export C# Script Project Failed", ex.Message);
            return;
        }

        if (exportResult.Success)
        {
            _host.UpdateStatus(exportResult.SummaryMessage);
            await dialogService.ShowMessageAsync(
                "C# Script Project Export Complete",
                ScriptDecompilerPreviewHelper.FormatCSharpProjectExportSuccessMessage(exportResult));
        }
        else
        {
            _host.UpdateStatus($"C# project export failed: {exportResult.ErrorMessage}");
            await dialogService.ShowErrorAsync("Export C# Script Project Failed", exportResult.ErrorMessage);
        }
    }

    public void ResetScriptDecompilerCaches()
    {
        var previewSession = _host.GetPreviewSession();
        previewSession.ScriptCoordinator.CancelCurrent();
        previewSession.AssemblyExplorerCoordinator.CancelCurrent();
        previewSession.ScriptUsageCoordinator.CancelCurrent();
        _customScriptsDirectory = null;
        _lastLoadedAssemblyDirectory = null;
        _assemblyExplorerLoadedSourceKey = null;
        _scriptViewerService.ClearCaches();
        _suppressAssemblyTypeSelection = true;
        try
        {
            previewSession.ClearScript();
            previewSession.ClearAssemblyExplorer();
        }
        finally
        {
            _suppressAssemblyTypeSelection = false;
        }
    }

    internal async Task<PreparedMonoBehaviourPreviewOutcome?> PrepareMonoBehaviourPreviewAsync(
        AssetItem assetItem,
        MonoBehaviour monoBehaviour,
        string fbxHeader,
        Func<bool> isRequestCurrent,
        CancellationToken token)
    {
        var scanResultSnapshot = _host.GetCurrentScanResult();
        var folderPath = _host.GetCurrentCacheFolderPath();

        var tree = monoBehaviour.serializedType?.m_Type;
        if (tree == null)
        {
            tree = await _host.MonoBehaviourToTypeTreeAsync(monoBehaviour, token);
        }

        if (!isRequestCurrent())
        {
            return null;
        }

        return await RunInteractiveAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            var fields = monoBehaviour.ToType(tree);
            if (fields == null)
            {
                return new PreparedMonoBehaviourPreviewOutcome(null, null);
            }

            var font = TryPrepareTmpFontPreviewBackground(monoBehaviour, fields, token);
            if (font != null)
            {
                return new PreparedMonoBehaviourPreviewOutcome(null, font);
            }

            var preparedTree = BuildPreparedMonoBehaviourTreeBackground(
                assetItem,
                monoBehaviour,
                fields,
                fbxHeader,
                scanResultSnapshot,
                folderPath,
                token);
            return new PreparedMonoBehaviourPreviewOutcome(preparedTree, null);
        }, token);
    }

    public PreparedMonoBehaviourTreeResult BuildPreparedMonoBehaviourTreeBackground(
        AssetItem assetItem,
        MonoBehaviour monoBehaviour,
        OrderedDictionary fields,
        string fbxHeader,
        ProjectScanResult? scanResultSnapshot,
        string? folderPath,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var sourceFile = monoBehaviour.assetsFile;
        var semanticLookup = BuildSemanticOutgoingLookupBackground(sourceFile, monoBehaviour.m_PathID, scanResultSnapshot, folderPath);
        var scriptTitle = ResolveMonoBehaviourScriptTitle(monoBehaviour, assetItem, sourceFile);

        var treeResult = MonoBehaviourTreeBuilder.Build(
            fields,
            pptrResolver: (fileId, pathId) => ResolvePPtrMetadataForInspector(
                sourceFile,
                fileId,
                pathId,
                ClassIDType.UnknownType,
                relation: string.Empty,
                semanticLookup),
            scriptTitle: scriptTitle,
            options: MonoBehaviourTreeBuildOptions.Default,
            cancellationToken: token);

        token.ThrowIfCancellationRequested();
        var policy = sourceFile?.assetsManager?.MemoryBudget?.Policy ?? MemoryBudgetPolicy.Default;
        var capturedFields = fields;
        var capturedHeader = fbxHeader;
        var capturedBudgetBytes = policy.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Preview);

        return new PreparedMonoBehaviourTreeResult
        {
            TreeResult = treeResult,
            FullJsonText = string.Empty,
            DisplayJsonText = string.Empty,
            StatusMessage = $"MonoBehaviour loaded: {scriptTitle} ({treeResult.SummaryText})",
            DeferredJsonFactory = ct => BuildMonoBehaviourPreviewJson(
                capturedFields,
                capturedHeader,
                capturedBudgetBytes,
                ct)
        };
    }

    public static (string FullText, string DisplayText) BuildMonoBehaviourPreviewJson(
        OrderedDictionary fields,
        string header,
        long previewBudgetBytes,
        CancellationToken token)
    {
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        text.Write(header);
        try
        {
            long expansionBytes = Math.Min(previewBudgetBytes, PreviewSessionViewModel.MaxPreviewTextChars);
            TypeTreeJsonWriter.Write(text, fields, token, expansionBytes);
        }
        catch (InvalidDataException ex)
        {
            return (string.Empty, $"JSON preview unavailable: {ex.Message}{Environment.NewLine}Use Export to write the JSON to a file.");
        }

        var fullText = text.ToString();
        return (fullText, PreviewSessionViewModel.TruncatePreviewText(fullText));
    }

    public Dictionary<string, AssetReferenceItem>? BuildSemanticOutgoingLookupBackground(
        SerializedFile? sourceFile,
        long pathId,
        ProjectScanResult? scanResultSnapshot,
        string? folderPath)
    {
        if (sourceFile == null || pathId == 0 || scanResultSnapshot == null || string.IsNullOrWhiteSpace(folderPath))
        {
            return null;
        }

        try
        {
            var selfUid = AssetHandle.BuildUniqueID(sourceFile, pathId);
            if (string.IsNullOrWhiteSpace(selfUid))
            {
                return null;
            }

            var sqliteCache = _host.GetSqliteCache();
            var signature = sqliteCache.GetFolderSignature(scanResultSnapshot);
            var usedBy = new List<AssetReferenceItem>();
            var uses = new List<AssetReferenceItem>();
            sqliteCache.LoadAssetReferencesFromSemanticCache(folderPath, signature, selfUid, usedBy, uses, maxPerDirection: 256);
            if (uses.Count == 0)
            {
                return null;
            }

            var lookup = new Dictionary<string, AssetReferenceItem>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < uses.Count; i++)
            {
                var item = uses[i];
                if (!string.IsNullOrWhiteSpace(item.AssetUniqueId) && !lookup.ContainsKey(item.AssetUniqueId))
                {
                    lookup[item.AssetUniqueId] = item;
                }
            }

            return lookup.Count > 0 ? lookup : null;
        }
        catch
        {
            return null;
        }
    }

    public AssetReferenceItem? ResolvePPtrMetadataForInspector(
        SerializedFile? sourceFile,
        int fileId,
        long pathId,
        ClassIDType fallbackType,
        string relation,
        Dictionary<string, AssetReferenceItem>? semanticLookup)
    {
        if (pathId == 0)
        {
            return null;
        }

        var loadedObj = TryResolveInMemoryPPtrObject(
            sourceFile,
            fileId,
            pathId,
            out var serializedFileName,
            out var uniqueId);
        if (loadedObj != null)
        {
            return CreateReferenceItemFromLoadedObject(loadedObj, serializedFileName, uniqueId, relation);
        }

        string? extPath = fileId > 0 && sourceFile?.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count
            ? sourceFile.m_Externals[fileId - 1]?.pathName
            : null;
        var indexedRef = TryCreateReferenceFromProjectIndex(uniqueId, serializedFileName, pathId, relation, sourceFile?.originalPath, extPath);
        if (indexedRef != null)
        {
            return indexedRef;
        }

        if (semanticLookup != null
            && !string.IsNullOrWhiteSpace(uniqueId)
            && semanticLookup.TryGetValue(uniqueId, out var cachedRef))
        {
            return new AssetReferenceItem
            {
                AssetUniqueId = cachedRef.AssetUniqueId,
                Name = cachedRef.Name,
                AssetType = cachedRef.AssetType,
                TypeName = cachedRef.TypeName,
                Relation = !string.IsNullOrWhiteSpace(relation) ? relation : cachedRef.Relation,
                PathId = cachedRef.PathId != 0 ? cachedRef.PathId : pathId,
                SerializedFileName = !string.IsNullOrWhiteSpace(cachedRef.SerializedFileName)
                    ? cachedRef.SerializedFileName
                    : serializedFileName,
                Direction = AssetReferenceDirection.References
            };
        }

        var resolvedType = fallbackType;
        if (fileId == 0 && sourceFile?.ObjectInfoDic != null && sourceFile.ObjectInfoDic.TryGetValue(pathId, out var objInfo))
        {
            resolvedType = (ClassIDType)objInfo.classID;
        }

        var typeLabel = resolvedType != ClassIDType.UnknownType
            ? AssetItem.GetCachedTypeString(resolvedType)
            : "Object";
        return new AssetReferenceItem
        {
            AssetUniqueId = uniqueId,
            Name = $"{typeLabel} ({pathId.ToString(CultureInfo.InvariantCulture)})",
            AssetType = resolvedType,
            TypeName = typeLabel,
            Relation = relation,
            PathId = pathId,
            SerializedFileName = serializedFileName,
            Direction = AssetReferenceDirection.References
        };
    }

    private AssetStudio.Object? TryResolveInMemoryPPtrObject(
        SerializedFile? sourceFile,
        int fileId,
        long pathId,
        out string serializedFileName,
        out string uniqueId)
    {
        AssetStudio.Object? loadedObj = null;
        serializedFileName = string.Empty;
        uniqueId = string.Empty;

        if (sourceFile == null)
        {
            return null;
        }

        if (fileId == 0)
        {
            serializedFileName = sourceFile.fileName ?? string.Empty;
            uniqueId = AssetHandle.BuildUniqueID(sourceFile, pathId);
            sourceFile.TryGetObject(pathId, out loadedObj);
        }
        else if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fileId - 1];
            serializedFileName = ScriptDecompilerPreviewHelper.NormalizeExternalFileNameForInspector(ext?.fileName, ext?.pathName);
            if (_host.GetAssetsManager().TryFindSerializedFile(ext?.fileName, ext?.pathName, out var extFile) && extFile != null)
            {
                serializedFileName = extFile.fileName ?? serializedFileName;
                uniqueId = AssetHandle.BuildUniqueID(extFile, pathId);
                extFile.TryGetObject(pathId, out loadedObj);
            }
            else if (!string.IsNullOrWhiteSpace(serializedFileName))
            {
                uniqueId = $"{serializedFileName}#{pathId.ToString(CultureInfo.InvariantCulture)}";
            }
        }

        return loadedObj;
    }

    private static AssetReferenceItem CreateReferenceItemFromLoadedObject(
        AssetStudio.Object loadedObj,
        string serializedFileName,
        string uniqueId,
        string relation)
    {
        var objName = loadedObj switch
        {
            NamedObject named when !string.IsNullOrWhiteSpace(named.m_Name) => named.m_Name,
            GameObject go when !string.IsNullOrWhiteSpace(go.m_Name) => go.m_Name,
            MonoBehaviour mb when !string.IsNullOrWhiteSpace(mb.m_Name) => mb.m_Name,
            _ => $"{AssetItem.GetCachedTypeString(loadedObj.type)} ({loadedObj.m_PathID.ToString(CultureInfo.InvariantCulture)})"
        };

        return new AssetReferenceItem
        {
            AssetUniqueId = loadedObj.assetsFile != null ? AssetHandle.BuildUniqueID(loadedObj.assetsFile, loadedObj.m_PathID) : uniqueId,
            Name = objName,
            AssetType = loadedObj.type,
            TypeName = AssetItem.GetCachedTypeString(loadedObj.type),
            Relation = relation,
            PathId = loadedObj.m_PathID,
            SerializedFileName = loadedObj.assetsFile?.fileName ?? serializedFileName,
            Direction = AssetReferenceDirection.References
        };
    }

    private AssetReferenceItem? TryCreateReferenceFromProjectIndex(
        string uniqueId,
        string serializedFileName,
        long pathId,
        string relation,
        string? ownerOriginalPath = null,
        string? externalPath = null)
    {
        var projectIndex = _host.GetAssetsManager().ProjectIndex;
        AssetHandle? handle = !string.IsNullOrWhiteSpace(uniqueId)
            ? projectIndex.GetHandle(uniqueId)
            : null;
        if (handle == null && !string.IsNullOrWhiteSpace(serializedFileName))
        {
            handle = projectIndex.GetHandlesForFile(serializedFileName)
                .FirstOrDefault(h => h.PathID == pathId
                    && (ownerOriginalPath == null || UnityPlayerScope.MatchesReference(ownerOriginalPath, externalPath, h.OriginalPath)));
        }

        if (handle == null)
        {
            return null;
        }

        return new AssetReferenceItem
        {
            AssetUniqueId = handle.UniqueID,
            Name = !string.IsNullOrWhiteSpace(handle.Name) ? handle.Name : $"{handle.Type} ({handle.PathID})",
            AssetType = handle.Type,
            TypeName = AssetItem.GetCachedTypeString(handle.Type),
            Relation = relation,
            PathId = handle.PathID,
            SerializedFileName = handle.SerializedFileName ?? serializedFileName,
            Direction = AssetReferenceDirection.References
        };
    }

    public string ResolveMonoBehaviourScriptTitle(MonoBehaviour monoBehaviour, AssetItem assetItem, SerializedFile? sourceFile)
    {
        if (monoBehaviour.m_Script != null && !monoBehaviour.m_Script.IsNull && sourceFile != null)
        {
            AssetStudio.Object? scriptObj = null;
            if (monoBehaviour.m_Script.m_FileID == 0)
            {
                sourceFile.TryGetObject(monoBehaviour.m_Script.m_PathID, out scriptObj);
            }
            else if (monoBehaviour.m_Script.m_FileID > 0
                && sourceFile.m_Externals != null
                && monoBehaviour.m_Script.m_FileID - 1 < sourceFile.m_Externals.Count)
            {
                var ext = sourceFile.m_Externals[monoBehaviour.m_Script.m_FileID - 1];
                if (_host.GetAssetsManager().TryFindSerializedFile(ext?.fileName, ext?.pathName, out var extFile) && extFile != null)
                {
                    extFile.TryGetObject(monoBehaviour.m_Script.m_PathID, out scriptObj);
                }
            }

            if (scriptObj is MonoScript ms && !string.IsNullOrWhiteSpace(ms.m_ClassName))
            {
                var fullType = !string.IsNullOrWhiteSpace(ms.m_Namespace)
                    ? $"{ms.m_Namespace}.{ms.m_ClassName}"
                    : ms.m_ClassName;
                if (!string.IsNullOrWhiteSpace(assetItem.Name)
                    && !string.Equals(assetItem.Name, ms.m_ClassName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(assetItem.Name, fullType, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{assetItem.Name} ({fullType})";
                }

                return fullType;
            }
        }

        if (!string.IsNullOrWhiteSpace(assetItem.Name))
        {
            return assetItem.Name;
        }

        if (!string.IsNullOrWhiteSpace(monoBehaviour.m_Name))
        {
            return monoBehaviour.m_Name;
        }

        return "MonoBehaviour";
    }

    private PreparedTmpFontPreviewResult? TryPrepareTmpFontPreviewBackground(
        MonoBehaviour monoBehaviour,
        OrderedDictionary fields,
        CancellationToken token)
    {
        if (!TmpFontPreviewService.TryExtract(monoBehaviour, fields, out var tmpInfo) || tmpInfo == null)
        {
            return null;
        }

        token.ThrowIfCancellationRequested();
        var atlasTexture = ResolveTmpFontAtlasTexture(monoBehaviour, tmpInfo);
        if (atlasTexture == null)
        {
            return null;
        }

        token.ThrowIfCancellationRequested();
        _host.SetActivePreviewDependencyFiles(new AssetStudio.Object?[] { monoBehaviour, atlasTexture });

        var previewImage = _host.LoadTexturePreviewThumbnail(atlasTexture, _host.MaxInlinePreviewTextureDimension);
        if (previewImage?.Image == null)
        {
            previewImage?.Dispose();
            return null;
        }

        try
        {
            _host.EnhanceFontAtlasVisibility(previewImage.Image);
            token.ThrowIfCancellationRequested();

            var fallbackNames = ResolveTmpFallbackFontNames(monoBehaviour, tmpInfo);
            var infoText = tmpInfo.FormatInfoOverlay(atlasTexture, fallbackNames);
            var status = $"TMP_FontAsset loaded: {tmpInfo.DisplayName} ({atlasTexture.m_Width}x{atlasTexture.m_Height})";

            return new PreparedTmpFontPreviewResult
            {
                PreviewImage = previewImage,
                InfoText = infoText,
                StatusMessage = status
            };
        }
        catch
        {
            previewImage.Dispose();
            throw;
        }
    }

    private Texture2D? ResolveTmpFontAtlasTexture(MonoBehaviour monoBehaviour, TmpFontAssetInfo tmpInfo)
    {
        var sourceFile = monoBehaviour.assetsFile;
        if (sourceFile == null)
        {
            return null;
        }

        for (var i = 0; i < tmpInfo.AtlasTextureRefs.Count; i++)
        {
            var texRef = tmpInfo.AtlasTextureRefs[i];
            if (!texRef.IsValid)
            {
                continue;
            }

            var texPtr = new PPtr<Texture>(texRef.FileId, texRef.PathId, sourceFile);
            if (texPtr.TryGet<Texture2D>(out var directTex) && directTex != null)
            {
                return directTex;
            }

            var lazyTex = _host.ResolveTexturePPtrForOwnerPreview(monoBehaviour, texPtr);
            if (lazyTex != null)
            {
                return lazyTex;
            }
        }

        if (tmpInfo.MaterialRef is { IsValid: true } matRef)
        {
            var matPtr = new PPtr<Material>(matRef.FileId, matRef.PathId, sourceFile);
            if (matPtr.TryGet(out var mat) && mat != null)
            {
                var matTex = _host.FindTextureForMaterial(mat);
                if (matTex != null)
                {
                    return matTex;
                }
            }
        }

        return null;
    }

    private List<string> ResolveTmpFallbackFontNames(MonoBehaviour monoBehaviour, TmpFontAssetInfo tmpInfo)
    {
        var names = new List<string>();
        var sourceFile = monoBehaviour.assetsFile;
        if (sourceFile == null || tmpInfo.FallbackFontRefs.Count == 0)
        {
            return names;
        }

        var assetsManager = _host.GetAssetsManager();
        var maxNames = Math.Min(tmpInfo.FallbackFontRefs.Count, 8);
        for (var i = 0; i < maxNames; i++)
        {
            var fbRef = tmpInfo.FallbackFontRefs[i];
            if (!fbRef.IsValid)
            {
                continue;
            }

            var name = ResolveTmpFallbackFontName(assetsManager, sourceFile, fbRef);
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name!);
            }
        }

        return names;
    }

    private static string? ResolveTmpFallbackFontName(
        AssetsManager assetsManager,
        SerializedFile sourceFile,
        TmpPPtrRef fbRef)
    {
        static string? ExtractObjectName(AssetStudio.Object? obj) =>
            obj is MonoBehaviour fbMb && !string.IsNullOrWhiteSpace(fbMb.m_Name)
                ? fbMb.m_Name
                : (obj as NamedObject)?.m_Name;

        string? name = null;
        if (fbRef.FileId == 0)
        {
            if (sourceFile.TryGetObject(fbRef.PathId, out var obj))
            {
                name = ExtractObjectName(obj);
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                name = assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(sourceFile, fbRef.PathId))?.Name;
            }

            return name;
        }

        if (fbRef.FileId > 0 && sourceFile.m_Externals != null && fbRef.FileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fbRef.FileId - 1];
            if (assetsManager.TryFindSerializedFile(ext?.fileName, ext?.pathName, out var extFile) && extFile != null)
            {
                if (extFile.TryGetObject(fbRef.PathId, out var extObj))
                {
                    name = ExtractObjectName(extObj);
                }

                if (string.IsNullOrWhiteSpace(name))
                {
                    name = assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(extFile, fbRef.PathId))?.Name;
                }
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                var leaf = ScriptDecompilerPreviewHelper.NormalizeExternalFileNameForInspector(ext?.fileName, ext?.pathName);
                if (!string.IsNullOrWhiteSpace(leaf))
                {
                    name = assetsManager.ProjectIndex
                        .GetHandlesForFile(leaf)
                        .FirstOrDefault(h => h.PathID == fbRef.PathId
                            && UnityPlayerScope.MatchesReference(sourceFile.originalPath, ext?.pathName, h.OriginalPath))?.Name;
                }
            }
        }

        return name;
    }

    public CancellationToken BeginStructuredInspectorLoad()
    {
        InspectorCtsHolder? previousHolder;
        InspectorCtsHolder nextHolder;
        CancellationToken token;
        lock (_structuredInspectorCtsLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new CancellationToken(canceled: true);
            }

            nextHolder = new InspectorCtsHolder(initialRefCount: 1);
            token = nextHolder.Cts.Token;
            previousHolder = _structuredInspectorLoadHolder;
            _structuredInspectorLoadHolder = nextHolder;
        }

        if (previousHolder != null)
        {
            previousHolder.Cancel();
            previousHolder.Release();
        }

        return token;
    }

    public CancellationToken GetCurrentStructuredInspectorToken()
    {
        lock (_structuredInspectorCtsLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new CancellationToken(canceled: true);
            }

            var holder = _structuredInspectorLoadHolder;
            if (holder == null)
            {
                return CancellationToken.None;
            }

            return holder.Cts.IsCancellationRequested
                ? new CancellationToken(canceled: true)
                : holder.Cts.Token;
        }
    }

    private InspectorTokenLease BeginStructuredInspectorLoadLease()
    {
        InspectorCtsHolder? previousHolder;
        InspectorCtsHolder nextHolder;
        CancellationToken token;
        lock (_structuredInspectorCtsLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new InspectorTokenLease(null, new CancellationToken(canceled: true));
            }

            nextHolder = new InspectorCtsHolder(initialRefCount: 2);
            token = nextHolder.Cts.Token;
            previousHolder = _structuredInspectorLoadHolder;
            _structuredInspectorLoadHolder = nextHolder;
        }

        if (previousHolder != null)
        {
            previousHolder.Cancel();
            previousHolder.Release();
        }

        return new InspectorTokenLease(nextHolder, token);
    }

    private InspectorTokenLease AcquireStructuredInspectorTokenLease()
    {
        lock (_structuredInspectorCtsLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new InspectorTokenLease(null, new CancellationToken(canceled: true));
            }

            var holder = _structuredInspectorLoadHolder;
            if (holder == null)
            {
                return new InspectorTokenLease(null, CancellationToken.None);
            }

            if (holder.Cts.IsCancellationRequested || !holder.TryAddRef())
            {
                return new InspectorTokenLease(null, new CancellationToken(canceled: true));
            }

            return new InspectorTokenLease(holder, holder.Cts.Token);
        }
    }

    public async Task<StructuredInspectorDocument?> PrepareStructuredInspectorDocumentAsync(
        StructuredInspectorSelection selection)
    {
        if (Volatile.Read(ref _disposed) != 0 || _host.IsClosingOrClosed())
        {
            return null;
        }

        if (selection.IsEmpty)
        {
            _host.UpdateStatus("Select an asset, Reference Graph target, or GameObject to open the Structured Inspector.");
            return null;
        }

        using var tokenLease = BeginStructuredInspectorLoadLease();
        var token = tokenLease.Token;
        if (token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }
        _host.PrioritizeUserInteraction();
        var scanResultSnapshot = _host.GetCurrentScanResult();
        var folderPath = _host.GetCurrentCacheFolderPath();
        var loadedFilesSnapshot = _host.GetLoadedFilesSnapshot();
        var loadingLabel = ResolveStructuredInspectorLoadingLabel(selection);
        _host.UpdateStatus($"Building structured inspector for {loadingLabel}...");

        try
        {
            var resolved = await ResolveStructuredInspectorSelectionAsync(selection, loadingLabel, token);
            if (resolved.TargetObject == null)
            {
                if (!string.IsNullOrWhiteSpace(resolved.FailureStatus)
                    && !_host.IsClosingOrClosed()
                    && !token.IsCancellationRequested)
                {
                    _host.UpdateStatus(resolved.FailureStatus);
                }

                return null;
            }

            if (token.IsCancellationRequested || _host.IsClosingOrClosed())
            {
                return null;
            }

            var document = await BuildUnifiedInspectorDocumentAsync(
                resolved.TargetObject,
                resolved.SourceOrigin,
                resolved.Container,
                resolved.DisplayNameOverride,
                resolved.HierarchyPathOverride,
                loadedFilesSnapshot,
                scanResultSnapshot,
                folderPath,
                token);

            return token.IsCancellationRequested || _host.IsClosingOrClosed() ? null : document;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _host.Log(LoggerEvent.Error, $"Structured Inspector failed for {loadingLabel}: {ex}");
            if (!_host.IsClosingOrClosed())
            {
                _host.UpdateStatus($"Structured Inspector error: {ex.Message}");
            }

            return null;
        }
    }

    private static string ResolveStructuredInspectorLoadingLabel(StructuredInspectorSelection selection)
    {
        if (selection.ReferenceItem != null)
        {
            return !string.IsNullOrWhiteSpace(selection.ReferenceItem.Name)
                ? selection.ReferenceItem.Name
                : "Referenced Asset";
        }

        if (selection.SceneNode != null)
        {
            return !string.IsNullOrWhiteSpace(selection.SceneNode.Name)
                ? selection.SceneNode.Name
                : "GameObject";
        }

        return selection.AssetItem?.Name ?? "Asset";
    }

    private async Task<(AssetStudio.Object? TargetObject, StructuredInspectorSourceOrigin SourceOrigin, string? Container, string? DisplayNameOverride, string? HierarchyPathOverride, string? FailureStatus)>
        ResolveStructuredInspectorSelectionAsync(
            StructuredInspectorSelection selection,
            string loadingLabel,
            CancellationToken token)
    {
        if (selection.ReferenceItem != null)
        {
            var target = await ResolveReferenceItemForInspectorAsync(selection.ReferenceItem, token);
            return (
                target,
                StructuredInspectorSourceOrigin.ReferenceGraph,
                null,
                selection.ReferenceItem.Name,
                null,
                target == null ? $"Could not materialize reference '{loadingLabel}' for Structured Inspector." : null);
        }

        if (selection.SceneNode != null)
        {
            var target = await ResolveSceneNodeGameObjectForInspectorAsync(selection.SceneNode, token);
            return (
                target,
                StructuredInspectorSourceOrigin.SceneHierarchy,
                null,
                selection.SceneNode.Name,
                GameObjectInspectorService.BuildHierarchyPath(selection.SceneNode),
                target == null ? $"Selected scene node '{loadingLabel}' has no materialized GameObject to inspect." : null);
        }

        if (selection.AssetItem != null)
        {
            var assetItem = selection.AssetItem;
            var target = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return _host.ResolveAssetForPreview(assetItem);
            }, token);
            return (
                target,
                StructuredInspectorSourceOrigin.AssetList,
                assetItem.Container,
                assetItem.Name,
                null,
                target == null ? $"Could not materialize '{loadingLabel}' for Structured Inspector." : null);
        }

        return (null, StructuredInspectorSourceOrigin.DirectObject, null, null, null, null);
    }

    public async Task<StructuredInspectorDocument?> BuildInspectorDocumentForReferenceAsync(AssetReferenceItem? referenceItem)
    {
        if (referenceItem == null || !referenceItem.IsNavigable || _host.IsClosingOrClosed())
        {
            return null;
        }

        using var tokenLease = AcquireStructuredInspectorTokenLease();
        var token = tokenLease.Token;
        if (token.IsCancellationRequested)
        {
            return null;
        }
        var targetObj = await ResolveReferenceItemForInspectorAsync(referenceItem, token);
        if (targetObj == null || token.IsCancellationRequested || _host.IsClosingOrClosed())
        {
            return null;
        }

        return await BuildUnifiedInspectorDocumentAsync(
            targetObj,
            StructuredInspectorSourceOrigin.ReferenceGraph,
            container: null,
            displayNameOverride: referenceItem.Name,
            hierarchyPathOverride: null,
            loadedFilesSnapshot: _host.GetLoadedFilesSnapshot(),
            scanResultSnapshot: _host.GetCurrentScanResult(),
            folderPath: _host.GetCurrentCacheFolderPath(),
            token: token);
    }

    public async Task<StructuredInspectorDocument> BuildUnifiedInspectorDocumentAsync(
        AssetStudio.Object targetObject,
        StructuredInspectorSourceOrigin sourceOrigin,
        string? container,
        string? displayNameOverride,
        string? hierarchyPathOverride,
        IReadOnlyList<SerializedFile> loadedFilesSnapshot,
        ProjectScanResult? scanResultSnapshot,
        string? folderPath,
        CancellationToken token)
    {
        var preResolvedMonoBehaviourTrees = await ResolveMonoBehaviourTypeTreesForInspectorAsync(targetObject, token);
        token.ThrowIfCancellationRequested();

        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var semanticLookup = BuildSemanticOutgoingLookupBackground(
                targetObject.assetsFile,
                targetObject.m_PathID,
                scanResultSnapshot,
                folderPath);

            return StructuredInspectorService.Build(
                target: targetObject,
                container: container,
                displayNameOverride: displayNameOverride,
                pptrResolver: (srcFile, fileId, pathId, fallbackType, relation) =>
                    ResolvePPtrMetadataForInspector(srcFile, fileId, pathId, fallbackType, relation, semanticLookup),
                monoBehaviourTypeTreeResolver: mb =>
                    preResolvedMonoBehaviourTrees.TryGetValue(mb.m_PathID, out var tt) ? tt : null,
                componentObjectResolver: ResolveAttachedComponentForInspector,
                projectIndex: _host.GetAssetsManager().ProjectIndex,
                options: StructuredInspectorBuildOptions.Default,
                cancellationToken: token,
                sourceOrigin: sourceOrigin,
                hierarchyPathOverride: hierarchyPathOverride,
                loadedFiles: loadedFilesSnapshot);
        }, token);
    }

    public async Task<GameObject?> ResolveSceneNodeGameObjectForInspectorAsync(GameObjectNode node, CancellationToken token)
    {
        if (node.GameObject != null)
        {
            return node.GameObject;
        }

        if (node.CachedGameObjectPathId == 0)
        {
            return null;
        }

        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var hydratedGo = SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                _host.GetAssetsManager(),
                node,
                resolveSourcePathByFileName: _host.ResolveSceneDependencyDiskPath,
                beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
                cancellationToken: token);

            if (hydratedGo?.assetsFile != null)
            {
                var hydratedSceneRoot = SceneGlbExportService.FindSceneRootNode(node);
                if (hydratedSceneRoot.IsLazySceneRoot && hydratedSceneRoot.IsSceneLoaded)
                {
                    _host.AttachHydratedLazySceneFile(hydratedSceneRoot, hydratedGo.assetsFile);
                }
            }

            return hydratedGo ?? node.GameObject;
        }, token);
    }

    public async Task<AssetStudio.Object?> ResolveReferenceItemForInspectorAsync(
        AssetReferenceItem referenceItem,
        CancellationToken token)
    {
        var loadedFiles = _host.GetLoadedFilesSnapshot();
        var assetsManager = _host.GetAssetsManager();
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (referenceItem.PathId != 0)
            {
                for (var i = 0; i < loadedFiles.Count; i++)
                {
                    var sf = loadedFiles[i];
                    if (!string.IsNullOrWhiteSpace(referenceItem.SerializedFileName)
                        && !string.Equals(sf.fileName, referenceItem.SerializedFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (sf.TryGetObject(referenceItem.PathId, out var obj) && obj != null)
                    {
                        return obj;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(referenceItem.AssetUniqueId))
            {
                var handle = assetsManager.ProjectIndex.GetHandle(referenceItem.AssetUniqueId);
                if (handle?.SourceFile != null)
                {
                    return assetsManager.ResolveHandle(handle);
                }
            }

            return null;
        }, token);
    }

    public async Task<Dictionary<long, TypeTree>> ResolveMonoBehaviourTypeTreesForInspectorAsync(
        AssetStudio.Object targetObject,
        CancellationToken token)
    {
        var trees = new Dictionary<long, TypeTree>();

        if (targetObject is MonoBehaviour singleMb && singleMb.serializedType?.m_Type == null)
        {
            var tree = await TryResolveMonoBehaviourTypeTreeSafeAsync(singleMb, token);
            if (tree != null)
            {
                trees[singleMb.m_PathID] = tree;
            }

            return trees;
        }

        if (targetObject is GameObject gameObject && gameObject.m_Components != null)
        {
            var sourceFile = gameObject.assetsFile;
            for (var i = 0; i < gameObject.m_Components.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var compPtr = gameObject.m_Components[i];
                if (compPtr == null || compPtr.IsNull)
                {
                    continue;
                }

                var compObj = ResolveAttachedComponentForInspector(sourceFile, compPtr.m_FileID, compPtr.m_PathID);
                if (compObj is MonoBehaviour mb && mb.serializedType?.m_Type == null && !trees.ContainsKey(mb.m_PathID))
                {
                    var tree = await TryResolveMonoBehaviourTypeTreeSafeAsync(mb, token);
                    if (tree != null)
                    {
                        trees[mb.m_PathID] = tree;
                    }
                }
            }
        }

        return trees;
    }

    private async Task<TypeTree?> TryResolveMonoBehaviourTypeTreeSafeAsync(MonoBehaviour mb, CancellationToken token)
    {
        try
        {
            return await _host.MonoBehaviourToTypeTreeAsync(mb, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _host.Log(LoggerEvent.Warning, $"MonoBehaviour TypeTree fallback unavailable for PathID {mb.m_PathID}: {ex.Message}");
            return null;
        }
    }

    public AssetStudio.Object? ResolveAttachedComponentForInspector(SerializedFile? sourceFile, int fileId, long pathId)
    {
        if (sourceFile == null || pathId == 0)
        {
            return null;
        }

        var assetsManager = _host.GetAssetsManager();
        SerializedFile? targetFile = null;
        if (fileId == 0)
        {
            targetFile = sourceFile;
        }
        else if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fileId - 1];
            assetsManager.TryFindSerializedFile(ext?.fileName, ext?.pathName, out targetFile);
        }

        if (targetFile == null)
        {
            return null;
        }

        if (targetFile.TryGetObject(pathId, out var loadedObj) && loadedObj != null)
        {
            return loadedObj;
        }

        if (assetsManager.LazyLoading)
        {
            var uniqueId = AssetHandle.BuildUniqueID(targetFile, pathId);
            var handle = assetsManager.ProjectIndex.GetHandle(uniqueId);
            if (handle?.SourceFile != null)
            {
                return assetsManager.ResolveHandle(handle);
            }
        }

        return null;
    }

    public Task<StructuredLivePreviewOverrides> ComputeStructuredLivePreviewOverridesAsync(
        IReadOnlyList<AssetEditCommand> stagedCommands)
    {
        var loadedFiles = _host.GetLoadedFilesSnapshot();
        return Task.Run(() =>
        {
            var matList = new List<MaterialLivePreviewOverride>();
            var trList = new List<Scene3DLiveTransformOverride>();
            var seenTargets = new HashSet<(string File, long PathId)>();

            foreach (var cmd in stagedCommands)
            {
                var key = (cmd.Target.SerializedFileName ?? string.Empty, cmd.Target.PathId);
                if (!seenTargets.Add(key))
                {
                    continue;
                }

                var sf = loadedFiles.FirstOrDefault(f =>
                    string.Equals(f.fileName, key.Item1, StringComparison.OrdinalIgnoreCase))
                    ?? loadedFiles.FirstOrDefault(f => f.ObjectInfoDic != null && f.ObjectInfoDic.ContainsKey(key.PathId));
                if (sf == null || !sf.TryGetObject(key.PathId, out var obj) || obj == null)
                {
                    continue;
                }

                if (obj is Material mat)
                {
                    var liveMat = StructuredLivePreviewBridge.TryBuildMaterialLiveOverride(mat, stagedCommands, sf);
                    if (liveMat != null)
                    {
                        matList.Add(liveMat);
                    }
                }
                else if (obj is Transform tr)
                {
                    var liveTr = StructuredLivePreviewBridge.TryBuildTransformLiveOverride(tr, stagedCommands);
                    if (liveTr != null)
                    {
                        trList.Add(liveTr);
                    }
                }
            }

            return new StructuredLivePreviewOverrides(matList, trList);
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var previewSession = _host.GetPreviewSession();
        if (_scriptExplorerEventsWired)
        {
            _scriptExplorerEventsWired = false;
            previewSession.PropertyChanged -= OnPreviewSessionPropertyChangedForScriptExplorer;
        }

        previewSession.ScriptCoordinator.CancelCurrent();
        previewSession.AssemblyExplorerCoordinator.CancelCurrent();
        previewSession.ScriptUsageCoordinator.CancelCurrent();

        InspectorCtsHolder? inspectorHolder;
        lock (_structuredInspectorCtsLock)
        {
            inspectorHolder = _structuredInspectorLoadHolder;
            _structuredInspectorLoadHolder = null;
        }

        if (inspectorHolder != null)
        {
            inspectorHolder.Cancel();
            inspectorHolder.Release();
        }

        _scriptViewerService.Dispose();
    }
}
