#nullable enable
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Scripting;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private static readonly global::Avalonia.Media.FontFamily ScriptPreviewMonospaceFont = new("Consolas, Menlo, DejaVu Sans Mono, monospace");
    private StructuredAssetPreviewCoordinator? _structuredPreviewCoordinator;

    private StructuredAssetPreviewCoordinator StructuredPreview
    {
        get
        {
            var existing = Volatile.Read(ref _structuredPreviewCoordinator);
            if (existing != null) return existing;
            var created = CreateStructuredPreviewCoordinator();
            var winner = Interlocked.CompareExchange(ref _structuredPreviewCoordinator, created, null);
            if (winner != null) { created.Dispose(); return winner; }
            return created;
        }
    }

    private CSharpProjectExporterService _csharpProjectExporter => StructuredPreview.CSharpProjectExporter;
    private AsyncPreviewRequestCoordinator _scriptRequestCoordinator => PreviewSession.ScriptCoordinator;
    private string? _customScriptsDirectory { get => StructuredPreview.CustomScriptsDirectory; set => StructuredPreview.CustomScriptsDirectory = value; }
    private string? _lastLoadedAssemblyDirectory { get => StructuredPreview.LastLoadedAssemblyDirectory; set => StructuredPreview.LastLoadedAssemblyDirectory = value; }

    private StructuredAssetPreviewCoordinator CreateStructuredPreviewCoordinator() => new(new StructuredAssetPreviewHostCallbacks
    {
        GetAssetsManager = () => assetsManager, GetSqliteCache = () => _sqliteCache, GetCurrentScanResult = () => currentScanResult,
        GetCurrentCacheFolderPath = GetCurrentCacheFolderPath, GetCurrentProjectAnalysisReport = () => CurrentProjectAnalysisReport,
        GetProjectContextRoot = () => projectContext?.Project.ProjectRoot, GetProjectContextName = () => projectContext?.Project.Name,
        GetPreviewSession = () => PreviewSession, GetDialogService = () => ViewModel.DialogService, IsClosingOrClosed = () => IsWindowClosingOrClosed,
        GetLoadedFilesSnapshot = GetLoadedFilesSnapshot, EnsureLazyAssetReadyForPreview = EnsureLazyAssetReadyForPreview,
        ResolveAssetForPreview = ResolveAssetForPreview, MonoBehaviourToTypeTreeAsync = (mb, ct) => MonoBehaviourToTypeTree(mb, ct),
        SetActivePreviewDependencyFiles = assets => SetActivePreviewDependencyFiles(assets), LoadTexturePreviewThumbnail = (tex, maxDim) => LoadTexturePreviewThumbnail(tex, maxDim),
        MaxInlinePreviewTextureDimension = MaxInlinePreviewTextureDimension, ResolveTexturePPtrForOwnerPreview = ResolveTexturePPtrForOwnerPreview,
        FindTextureForMaterial = FindTextureForMaterial, EnhanceFontAtlasVisibility = image => FontAssetPreviewRenderer.EnhanceFontAtlasVisibility(image),
        ResolveSceneDependencyDiskPath = ResolveSceneDependencyDiskPath, RemovePendingFileFromProgressiveQueue = RemovePendingFileFromProgressiveQueue,
        AttachHydratedLazySceneFile = (sceneRoot, sf) => _hydratedLazySceneLru.AttachFiles(sceneRoot, new[] { sf }),
        PrioritizeUserInteraction = () => PrioritizeUserInteraction(UserPreviewPriorityMilliseconds),
        IncrementForegroundLazyLoad = () => Interlocked.Increment(ref foregroundLazyLoadCount),
        DecrementForegroundLazyLoad = () => Interlocked.Decrement(ref foregroundLazyLoadCount),
        UpdateStatus = StatusStripUpdate, Log = (evt, msg) => logger.Log(evt, msg),
        ExecuteSelectAssemblyExplorerTypeCommand = entry => ViewModel.SelectAssemblyExplorerTypeCommand.Execute(entry),
        IsScriptTabSelected = () => RightTabControl.SelectedIndex == 3, GetSelectedAssetItem = () => AssetListDataGrid.SelectedItem as AssetItem,
        PreviewSelectedAssetImmediately = PreviewSelectedAssetImmediately
    });

    private void WireScriptExplorerEvents() => StructuredPreview.WireScriptExplorerEvents();
    private string? ResolveEffectiveScriptProjectRoot() => StructuredPreview.ResolveEffectiveScriptProjectRoot();
    private DiscoveredScriptSources DiscoverCurrentScriptSources(out string sourceKey) => StructuredPreview.DiscoverCurrentScriptSources(out sourceKey);
    private Task UpdateScriptForSelectedAssetAsync(AssetItem? overrideAsset = null) => StructuredPreview.UpdateScriptForSelectedAssetAsync(overrideAsset ?? AssetListDataGrid.SelectedItem as AssetItem, isExplicitOverride: overrideAsset != null);
    private Task CopyScriptCodeCommandHandlerAsync() => StructuredPreview.CopyScriptCodeAsync();
    private Task SaveScriptCodeCommandHandlerAsync() => StructuredPreview.SaveScriptCodeAsync();
    private Task ExportGhidraScriptCommandHandlerAsync() => StructuredPreview.ExportGhidraScriptAsync();
    private Task SelectScriptsFolderCommandHandlerAsync() => StructuredPreview.SelectScriptsFolderAsync();
    private Task SelectAssemblyExplorerTypeCommandHandlerAsync(AssemblyTypeEntry? entry) => StructuredPreview.SelectAssemblyExplorerTypeAsync(entry);
    private Task ExportCSharpProjectCommandHandlerAsync() => StructuredPreview.ExportCSharpProjectAsync();
    private void ResetScriptDecompilerCaches() => StructuredPreview.ResetScriptDecompilerCaches();
    private Task ViewSelectedScriptCommandHandlerAsync() => IsWindowClosingOrClosed ? Task.CompletedTask : (RightTabControl.SelectedIndex != 3 ? SetScriptTabSelected() : UpdateScriptForSelectedAssetAsync());
    private Task SetScriptTabSelected() { RightTabControl.SelectedIndex = 3; return Task.CompletedTask; }
    private Task NavigateToScriptUsageCommandHandlerAsync(ScriptUsageItem? usage) => IsWindowClosingOrClosed || usage == null || !usage.IsNavigable ? Task.CompletedTask : NavigateToReferencedAssetCommandHandlerAsync(usage.ToAssetReferenceItem());

    private void PreviewMonoScript(AssetItem assetItem, MonoScript m_MonoScript)
    {
        if (IsWindowClosingOrClosed) return;
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        var fullName = ScriptDecompilerPreviewHelper.FormatMonoScriptFullName(m_MonoScript);
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Text, assetItem, title: string.IsNullOrWhiteSpace(fullName) ? assetItem.Name : fullName, isLoading: true, loadingStatusText: $"Decompiling script: {fullName}...");
        PreviewSession.TextContent = $"Decompiling {fullName}..."; ApplyMonoScriptTextSurface(PreviewSession.TextContent);
        StatusStripUpdate($"Resolving C# source for {fullName}...");
        _ = PreviewMonoScriptCoreAsync(assetItem, m_MonoScript, requestId, previewVersion, token);
    }

    private async Task PreviewMonoScriptCoreAsync(AssetItem assetItem, MonoScript m_MonoScript, long requestId, long previewVersion, CancellationToken token)
    {
        var capturedContext = CaptureCurrentExecutionToken();
        try
        {
            var prepared = await StructuredPreview.ResolveMonoScriptPreviewAsync(assetItem, m_MonoScript, token);
            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token) || !IsExecutionTokenCurrentForActiveContext(capturedContext)) return;
                PreviewSession.ShowScriptResult(prepared.Result);
                PreviewSession.ShowTextPreview(prepared.DisplayCode, PreviewSurfaceKind.Text, assetItem, title: prepared.Result.Title, truncate: false);
                ApplyMonoScriptTextSurface(prepared.DisplayCode);
                StatusStripUpdate(prepared.Result.Success ? $"Script loaded: {prepared.Result.Title} ({prepared.Result.BackendBadge})" : $"Script source unavailable: {prepared.Result.Title}");
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"MonoScript preview failed for {assetItem.Name}: {ex}");
            var fallback = ScriptDecompilerPreviewHelper.FormatMonoScriptErrorFallback(m_MonoScript, ex.Message);
            if (IsWindowClosingOrClosed) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token) || !IsExecutionTokenCurrentForActiveContext(capturedContext)) return;
                PreviewSession.ShowTextPreview(fallback, PreviewSurfaceKind.Text, assetItem, truncate: false);
                TextPreviewBox.Text = fallback; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false; StatusStripUpdate($"Script preview error: {ex.Message}");
            });
        }
    }

    private void ApplyMonoScriptTextSurface(string text) { TextPreviewBox.FontFamily = ScriptPreviewMonospaceFont; TextPreviewBox.FontSize = 12; TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false; }

    private void DisposeScriptDecompilerService()
    {
        if (Interlocked.Exchange(ref _structuredPreviewCoordinator, null) is { } coordinator) { coordinator.Dispose(); return; }
        _scriptRequestCoordinator.CancelCurrent(); PreviewSession.AssemblyExplorerCoordinator.CancelCurrent(); PreviewSession.ScriptUsageCoordinator.CancelCurrent();
    }
}

public sealed class BoolToTextWrappingConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? TextWrapping.Wrap : TextWrapping.NoWrap;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is TextWrapping wrapping && wrapping != TextWrapping.NoWrap;
}
