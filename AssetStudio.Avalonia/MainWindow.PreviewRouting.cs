using Avalonia.Controls;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

internal sealed class AsyncPreviewRequestCoordinator : IDisposable
{
    private readonly GenerationCancellationGate _gate = new();

    public long CurrentRequestId => _gate.CurrentGeneration;
    public long CancelledRequestCount => _gate.CancelledGenerationCount;

    public CancellationToken BeginNewRequest(out long requestId)
    {
        return _gate.BeginNext(out requestId);
    }

    public void CancelCurrent()
    {
        _gate.CancelAll();
    }

    public bool IsCurrent(long requestId)
    {
        return _gate.IsCurrent(requestId);
    }

    public async Task<(bool Applied, long RequestId, T? Result)> RunLatestAsync<T>(
        Func<long, CancellationToken, Task<T>> backgroundWork,
        Action<long, T>? onCompleted = null)
    {
        var token = BeginNewRequest(out var requestId);
        try
        {
            var result = await Task.Run(() => backgroundWork(requestId, token), token).ConfigureAwait(false);
            if (token.IsCancellationRequested || !IsCurrent(requestId))
            {
                return (false, requestId, default);
            }

            onCompleted?.Invoke(requestId, result);
            return (true, requestId, result);
        }
        catch (OperationCanceledException)
        {
            return (false, requestId, default);
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
    }
}

public partial class MainWindow : Window
{
    private const int MaxPreviewTextChars = PreviewSessionViewModel.MaxPreviewTextChars;
    internal PreviewSessionViewModel PreviewSession => ViewModel.PreviewSession;
    private AsyncPreviewRequestCoordinator _previewRequestCoordinator => PreviewSession.PreviewCoordinator;
    private AsyncPreviewRequestCoordinator _dumpRequestCoordinator => PreviewSession.DumpCoordinator;
    private readonly SemaphoreSlim _assemblyLoaderGate = new(1, 1);
    private string? _lastPreviewedAssetUniqueId;
    private bool _suppressNextRightTabSelectionPreview;
    private bool _2dAnimWasPlayingBeforeTabSwitch;
    private bool _scene3DAnimWasPlayingBeforeTabSwitch;

    private CancellationToken BeginAsyncPreviewRequest(out long requestId, out long previewVersion)
    {
        previewVersion = Volatile.Read(ref texturePreviewIdCounter);
        PreviewSession.SyncPreviewVersion(previewVersion);
        return _previewRequestCoordinator.BeginNewRequest(out requestId);
    }

    private bool IsPreviewRequestCurrent(long requestId, long previewVersion, CancellationToken token)
    {
        return !token.IsCancellationRequested
            && _previewRequestCoordinator.IsCurrent(requestId)
            && Volatile.Read(ref texturePreviewIdCounter) == previewVersion;
    }

    internal static string TruncatePreviewText(string? text, string fallbackText = "")
    {
        return PreviewSessionViewModel.TruncatePreviewText(text, fallbackText);
    }

    private async void AssetListDataGrid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (isRefreshingFilterList) return;

        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        _scene3DInspectOverrideTarget = null;
        var selectedItem = sender is DataGrid grid ? grid.SelectedItem : AssetListDataGrid.SelectedItem;
        if (selectedItem is AssetItem assetItem)
        {
            var id = assetItem.Handle != null ? assetItem.Handle.UniqueID : assetItem.UniqueID;
            if (!string.Equals(_currentlySelectedUniqueID, id, StringComparison.Ordinal))
            {
                PreviewSession.ShaderPreview.Clear();
                PreviewSession.ClearComputeShaderPreview();
            }
            _currentlySelectedUniqueID = id;
            RecordRecentAssetSelection(assetItem);

            if (RightTabControl.SelectedIndex == 1)
            {
                await UpdateDumpForSelectedAsset();
            }
            else if (RightTabControl.SelectedIndex == 2)
            {
                await UpdateReferencesForActiveSelectionAsync();
            }
            else if (RightTabControl.SelectedIndex == 3)
            {
                await UpdateScriptForActiveSelectionAsync();
            }
            UpdatePreloadWindow(assetItem);
            QueuePreviewAsset(assetItem);
        }
        else
        {
            _currentlySelectedUniqueID = null;
            _dumpRequestCoordinator.CancelCurrent();
            _referencesRequestCoordinator.CancelCurrent();
            _scriptRequestCoordinator.CancelCurrent();
            PreviewSession.DumpTextContent = string.Empty;
            PreviewSession.ClearReferences();
            PreviewSession.ClearScript();
            CancelPendingPreview();
            if (!ViewModel.Scene3DPreview.IsSceneModeActive
                && !ViewModel.Scene3DPreview.IsLoading
                && !ViewModel.Live2DPreview.IsActive
                && !IsUiOrParticlePreviewActive)
            {
                ClearPreview("Preview Panel");
            }
            else if (!ViewModel.Scene3DPreview.IsLoading)
            {
                ScheduleLazyLruEviction(keepAtLeastOne: false);
            }
            lock (preloaderLock)
            {
                preloaderCts?.Cancel();
            }
        }
    }

    private void SuspendPreviewMediaAndTimersForHiddenTab()
    {
        try
        {
            if (FfmpegVideoPlayer?.IsPlaying == true)
            {
                Interlocked.Exchange(ref _autoPlayRequestedSessionId, -1);
                FfmpegVideoPlayer.Pause();
                if (MediaPlayback.IsVideoActive)
                {
                    MediaPlayback.SetPaused();
                }
            }
            _ffmpegVideoTimer?.Stop();
        }
        catch
        {
        }

        try
        {
            var audioService = _audioPlaybackService;
            if (audioService != null && audioService.HasActiveBackend && audioService.IsPlaying)
            {
                audioService.Pause();
                if (MediaPlayback.IsAudioActive)
                {
                    MediaPlayback.SetPaused();
                }
            }
            _audioTimer?.Stop();
        }
        catch
        {
        }

        if (_is2dAnimationPreviewActive && !_2dAnimPaused)
        {
            _2dAnimWasPlayingBeforeTabSwitch = true;
            _2dAnimClock.Pause();
        }
        else
        {
            _2dAnimWasPlayingBeforeTabSwitch = false;
        }
        _2dAnimTimer?.Stop();

        _live2DPreviewTimer?.Stop();

        if (_scene3DAnimationPlayback != null && _scene3DAnimationClock.IsPlaying)
        {
            _scene3DAnimWasPlayingBeforeTabSwitch = true;
            _scene3DAnimationClock.Pause();
        }
        else
        {
            _scene3DAnimWasPlayingBeforeTabSwitch = false;
        }
        _scene3DAnimationTimer?.Stop();
        _scene3DShaderTimer?.Stop();
    }

    private void SuspendPreviewForHiddenTab()
    {
        if (PreviewSession.IsLoading || IsVideoPreparationInFlight())
        {
            _lastPreviewedAssetUniqueId = null;
        }
        CancelPendingPreview();
        SuspendPreviewMediaAndTimersForHiddenTab();
        GLPreviewControl?.SuspendForHiddenTab();
        SuspendUiAndParticlePreviewForHiddenTab();
    }

    private async void RightTabControl_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source == RightTabControl)
        {
            PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
            if (RightTabControl.SelectedIndex == 1)
            {
                PreviewSession.ActiveRightTab = RightPanelTab.Dump;
                _referencesRequestCoordinator.CancelCurrent();
                _scriptRequestCoordinator.CancelCurrent();
                SuspendPreviewForHiddenTab();
                await UpdateDumpForSelectedAsset();
            }
            else if (RightTabControl.SelectedIndex == 2)
            {
                PreviewSession.ActiveRightTab = RightPanelTab.References;
                _dumpRequestCoordinator.CancelCurrent();
                _scriptRequestCoordinator.CancelCurrent();
                SuspendPreviewForHiddenTab();
                await UpdateReferencesForActiveSelectionAsync();
            }
            else if (RightTabControl.SelectedIndex == 3)
            {
                PreviewSession.ActiveRightTab = RightPanelTab.Script;
                _dumpRequestCoordinator.CancelCurrent();
                _referencesRequestCoordinator.CancelCurrent();
                SuspendPreviewForHiddenTab();
                await UpdateScriptForActiveSelectionAsync();
            }
            else if (RightTabControl.SelectedIndex == 0)
            {
                PreviewSession.ActiveRightTab = RightPanelTab.Preview;
                _dumpRequestCoordinator.CancelCurrent();
                _referencesRequestCoordinator.CancelCurrent();
                _scriptRequestCoordinator.CancelCurrent();
                if (_suppressNextRightTabSelectionPreview)
                {
                    _suppressNextRightTabSelectionPreview = false;
                    return;
                }

                if (ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading)
                {
                    TextPreviewBox.IsVisible = false;
                    PreviewLabel.IsVisible = false;
                    if (ImagePreviewBox != null)
                    {
                        ImagePreviewBox.IsVisible = false;
                    }
                    if (TextureGLPreview != null)
                    {
                        TextureGLPreview.IsVisible = false;
                    }
                    if (GLPreviewControl != null)
                    {
                        GLPreviewControl.IsVisible = true;
                        GLPreviewControl.ResumeAfterHiddenTab();
                    }
                    if (_scene3DShaderWorker != null)
                    {
                        _scene3DShaderTimer ??= CreateScene3DShaderTimer();
                        if (!_scene3DShaderTimer.IsEnabled)
                        {
                            _scene3DShaderTimer.Start();
                        }
                        TickScene3DShaderView();
                    }
                    if (_scene3DAnimWasPlayingBeforeTabSwitch && _scene3DAnimationPlayback != null)
                    {
                        _scene3DAnimWasPlayingBeforeTabSwitch = false;
                        ApplyScene3DAnimationTime(_scene3DAnimationClock.Play(), render: false);
                    }
                    return;
                }

                if (ViewModel.Live2DPreview.IsActive)
                {
                    TextPreviewBox.IsVisible = false;
                    PreviewLabel.IsVisible = false;
                    if (ImagePreviewBox != null)
                    {
                        ImagePreviewBox.IsVisible = false;
                    }
                    if (TextureGLPreview != null)
                    {
                        TextureGLPreview.IsVisible = false;
                    }
                    if (GLPreviewControl != null)
                    {
                        GLPreviewControl.IsVisible = false;
                    }
                    _live2DLastTickUtc = DateTime.UtcNow;
                    _live2DPreviewTimer?.Start();
                    RenderLive2DPreviewFrame();
                    return;
                }

                if (IsUiOrParticlePreviewActive)
                {
                    ResumeUiAndParticlePreviewAfterHiddenTab();
                    return;
                }

                if (!string.IsNullOrEmpty(_currentlySelectedUniqueID)
                    && string.Equals(_lastPreviewedAssetUniqueId, _currentlySelectedUniqueID, StringComparison.Ordinal))
                {
                    GLPreviewControl?.ResumeAfterHiddenTab();
                    TextureGLPreview?.RequestNextFrameRendering();
                    if (_2dAnimWasPlayingBeforeTabSwitch && _is2dAnimationPreviewActive && !_2dAnimPaused)
                    {
                        _2dAnimWasPlayingBeforeTabSwitch = false;
                        _2dAnimClock.Resume();
                        _2dAnimTimer?.Start();
                    }
                }
                else
                {
                    PreviewSelectedAssetImmediately();
                }
            }
        }
    }

    private void CancelPendingPreview()
    {
        _previewResolutionCoordinator.ClearActivePreview();
        CancelVideoPreviewLoad();
        PreviewSession.CancelPendingPreview();
        var nextVersion = Interlocked.Increment(ref texturePreviewIdCounter);
        PreviewSession.SyncPreviewVersion(nextVersion);
    }

    private void PreviewSelectedAssetImmediately()
    {
        if (AssetListDataGrid.SelectedItem is not AssetItem assetItem)
        {
            if (ViewModel.Scene3DPreview.IsSceneModeActive
                || ViewModel.Scene3DPreview.IsLoading
                || ViewModel.Live2DPreview.IsActive
                || IsUiOrParticlePreviewActive)
            {
                return;
            }

            ClearPreview("Preview Panel");
            return;
        }

        CancelPendingPreview();
        QueuePreviewAsset(assetItem, immediate: true);
    }

    private void QueuePreviewAsset(AssetItem assetItem, bool immediate = false)
    {
        if (RightTabControl.SelectedIndex != 0 || IsWindowClosingOrClosed)
        {
            return;
        }

        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        _previewRequestCoordinator.CancelCurrent();
        _animationPreviewCoordinator.CancelCurrent();
        OnPreviewAssetQueuedForVideo(assetItem);
        var previewId = Interlocked.Increment(ref texturePreviewIdCounter);

        if (PreviewLabel != null)
        {
            PreviewLabel.IsVisible = ViewModel.Options.DisplayInfo;
            PreviewLabel.Text = ViewModel.Options.DisplayInfo ? $"{assetItem.DisplayType}: {assetItem.Name}" : string.Empty;
        }

        _ = RunQueuedPreviewResolutionAsync(assetItem, previewId, immediate);
    }

    private async Task RunQueuedPreviewResolutionAsync(AssetItem assetItem, long previewId, bool immediate)
    {
        var assetKey = assetItem.Handle != null ? assetItem.Handle.UniqueID : assetItem.UniqueID;
        var debounceDelay = immediate ? TimeSpan.Zero : TimeSpan.FromMilliseconds(PreviewDebounceMilliseconds);

        try
        {
            var resolution = await _previewResolutionCoordinator.ResolveLatestAsync(
                assetKey,
                async context =>
                {
                    PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
                    return await Task.Run(() => ResolveAssetForPreview(assetItem), context.CancellationToken).ConfigureAwait(false);
                },
                debounceDelay).ConfigureAwait(false);

            if (resolution.IsCancelled || IsWindowClosingOrClosed)
            {
                return;
            }

            if (resolution.IsFailed)
            {
                var errorMessage = resolution.Diagnostics.Count > 0
                    ? resolution.Diagnostics[0].Message
                    : resolution.Summary;
                logger.Log(LoggerEvent.Error, $"Preview queue failed for {assetItem.Name}: {errorMessage}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed
                        && previewId == Volatile.Read(ref texturePreviewIdCounter)
                        && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                    {
                        StatusStripUpdate($"Preview error: {errorMessage}");
                    }
                });
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsWindowClosingOrClosed
                    && previewId == Volatile.Read(ref texturePreviewIdCounter)
                    && RightTabControl.SelectedIndex == 0
                    && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                {
                    PreviewAsset(assetItem, resolution.Value, assetResolutionAttempted: true);
                }
            });
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"Preview queue failed for {assetItem.Name}: {ex}");
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsWindowClosingOrClosed
                    && previewId == Volatile.Read(ref texturePreviewIdCounter)
                    && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem))
                {
                    StatusStripUpdate($"Preview error: {ex.Message}");
                }
            });
        }
    }

    private void SetTextWithTruncation(TextBox textBox, string? text, string fallbackText = "")
    {
        textBox.Text = TruncatePreviewText(text, fallbackText);
    }

    private bool IsInspectionTargetStillCurrent(AssetItem assetItem, bool isScene3DTarget, Scene3DRenderItem? pickedItemSnapshot)
    {
        if (isScene3DTarget)
        {
            return ViewModel.Scene3DPreview.IsSceneModeActive
                && ReferenceEquals(ViewModel.Scene3DPreview.SelectedItem, pickedItemSnapshot);
        }

        return ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem);
    }

    private async Task UpdateReferencesForActiveSelectionAsync()
    {
        var (target, isScene3DTarget, pickedItemSnapshot) = await ResolveInspectionTargetForRightTabAsync(preferScriptComponent: false);
        if (isScene3DTarget && target != null)
        {
            await UpdateReferencesForScene3DAssetItemAsync(target, pickedItemSnapshot);
            return;
        }

        await UpdateReferencesForSelectedAssetAsync();
    }

    private async Task UpdateReferencesForScene3DAssetItemAsync(AssetItem assetItem, Scene3DRenderItem? pickedItemSnapshot)
    {
        var token = PreviewSession.BeginReferencesRequest(out var requestId, assetItem);
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);

        var filesSnapshot = GetLoadedFilesSnapshot();
        var isLazy = assetsManager.LazyLoading;
        var scanResultSnapshot = currentScanResult;
        var folderPath = GetCurrentCacheFolderPath();

        try
        {
            var snapshot = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();

                AssetStudio.Object? resolvedObj = assetItem.Asset;
                if (resolvedObj == null && isLazy && assetItem.Handle != null)
                {
                    if (assetItem.Handle.RealObject != null)
                    {
                        resolvedObj = assetItem.Handle.RealObject;
                    }
                    else
                    {
                        EnsureLazyAssetReadyForPreview(assetItem);
                        resolvedObj = assetItem.Asset;
                    }
                }

                token.ThrowIfCancellationRequested();

                Action<string, List<AssetReferenceItem>, List<AssetReferenceItem>, int>? semanticLoader = null;
                if (scanResultSnapshot != null && !string.IsNullOrWhiteSpace(folderPath))
                {
                    var signature = _sqliteCache.GetFolderSignature(scanResultSnapshot);
                    semanticLoader = (uid, usedByOut, usesOut, limit) =>
                        _sqliteCache.LoadAssetReferencesFromSemanticCache(folderPath, signature, uid, usedByOut, usesOut, limit);
                }

                var context = new AssetReferencesQueryContext
                {
                    LoadedFiles = filesSnapshot,
                    ProjectIndex = assetsManager.ProjectIndex,
                    SemanticCacheLoader = semanticLoader,
                    MaxItemsPerDirection = 500
                };

                return AssetReferencesService.BuildReferences(assetItem, resolvedObj, context, token);
            }, token);

            if (token.IsCancellationRequested
                || !PreviewSession.IsReferencesRequestCurrent(requestId, token)
                || !IsInspectionTargetStillCurrent(assetItem, isScene3DTarget: true, pickedItemSnapshot))
            {
                return;
            }

            PreviewSession.CompleteReferencesRequest(requestId, snapshot);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Warning, $"Failed to build references for Scene 3D object {assetItem.Name}: {ex.Message}");
            if (PreviewSession.IsReferencesRequestCurrent(requestId, token)
                && IsInspectionTargetStillCurrent(assetItem, isScene3DTarget: true, pickedItemSnapshot))
            {
                PreviewSession.FailReferencesRequest(requestId, ex.Message);
            }
        }
    }

    private async Task UpdateScriptForActiveSelectionAsync()
    {
        var (target, isScene3DTarget, _) = await ResolveInspectionTargetForRightTabAsync(preferScriptComponent: true);
        if (isScene3DTarget && target != null)
        {
            await UpdateScriptForSelectedAssetAsync(overrideAsset: target);
            return;
        }

        await UpdateScriptForSelectedAssetAsync();
    }

    private async Task UpdateDumpForSelectedAsset()
    {
        var (assetItem, isScene3DTarget, pickedItemSnapshot) = await ResolveInspectionTargetForRightTabAsync(preferScriptComponent: false);
        if (assetItem == null)
        {
            PreviewSession.CancelPendingDump();
            PreviewSession.DumpTextContent = string.Empty;
            return;
        }

        var token = PreviewSession.BeginDumpRequest(out var requestId, "Loading dump...");
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        var shouldPauseIndexing = assetsManager.LazyLoading && assetItem.Handle != null;
        if (shouldPauseIndexing)
        {
            Interlocked.Increment(ref foregroundLazyLoadCount);
        }
        try
        {
            var asset = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (assetsManager.LazyLoading && assetItem.Handle != null)
                {
                    EnsureLazyAssetReadyForPreview(assetItem);
                }

                token.ThrowIfCancellationRequested();
                return assetItem.Asset;
            }, token);

            if (token.IsCancellationRequested
                || !_dumpRequestCoordinator.IsCurrent(requestId)
                || !IsInspectionTargetStillCurrent(assetItem, isScene3DTarget, pickedItemSnapshot))
            {
                return;
            }

            if (asset == null)
            {
                PreviewSession.CompleteDumpRequest(requestId, null, "No Dump Available", truncate: false);
                return;
            }

            var dump = await DumpAsset(asset, token);
            var truncatedDump = await Task.Run(() => TruncatePreviewText(dump, "No Dump Available"), token);
            if (token.IsCancellationRequested
                || !_dumpRequestCoordinator.IsCurrent(requestId)
                || !IsInspectionTargetStillCurrent(assetItem, isScene3DTarget, pickedItemSnapshot))
            {
                return;
            }
            PreviewSession.CompleteDumpRequest(requestId, truncatedDump, "No Dump Available", truncate: false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_dumpRequestCoordinator.IsCurrent(requestId)
                || !IsInspectionTargetStillCurrent(assetItem, isScene3DTarget, pickedItemSnapshot))
            {
                return;
            }
            var dumpError = $"Dump {assetItem.Type}:{assetItem.Name} error{Environment.NewLine}{ex.Message}{Environment.NewLine}{ex.StackTrace}";
            PreviewSession.FailDumpRequest(requestId, dumpError);
        }
        finally
        {
            if (shouldPauseIndexing)
            {
                Interlocked.Decrement(ref foregroundLazyLoadCount);
            }
        }
    }

    private async Task<string?> DumpAsset(Object asset, CancellationToken cancellationToken = default)
    {
        if (asset is MonoBehaviour monoBehaviour)
        {
            var dump = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return monoBehaviour.Dump();
            }, cancellationToken);

            if (dump == null)
            {
                var typeTree = await MonoBehaviourToTypeTree(monoBehaviour, cancellationToken);
                dump = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return monoBehaviour.Dump(typeTree);
                }, cancellationToken);
            }
            return dump;
        }
        else
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return asset.Dump();
            }, cancellationToken);
        }
    }

    private async Task EnsureAssemblyLoaderReadyAsync(CancellationToken cancellationToken = default)
    {
        if (assemblyLoader.Loaded)
        {
            return;
        }

        await _assemblyLoaderGate.WaitAsync(cancellationToken);
        try
        {
            if (assemblyLoader.Loaded)
            {
                return;
            }

            string? selectedFolder = TryAutoDiscoverManagedAssemblyDirectory();
            if (string.IsNullOrEmpty(selectedFolder))
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    selectedFolder = await PickAssemblyFolderOnUiThreadAsync();
                }
                else
                {
                    selectedFolder = await Dispatcher.UIThread.InvokeAsync(PickAssemblyFolderOnUiThreadAsync);
                }
            }
            else
            {
                _lastLoadedAssemblyDirectory = selectedFolder;
            }

            if (!string.IsNullOrEmpty(selectedFolder))
            {
                await Task.Run(() =>
                {
                    lock (assemblyLoader)
                    {
                        if (!assemblyLoader.Loaded)
                        {
                            assemblyLoader.Load(selectedFolder);
                        }
                    }
                }, cancellationToken);
            }
            else
            {
                lock (assemblyLoader)
                {
                    assemblyLoader.Loaded = true;
                }
            }
        }
        finally
        {
            _assemblyLoaderGate.Release();
        }
    }

    private string? TryAutoDiscoverManagedAssemblyDirectory()
    {
        static bool DirectoryHasDlls(string dir)
        {
            try
            {
                using var enumerator = Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).GetEnumerator();
                return enumerator.MoveNext();
            }
            catch
            {
                return false;
            }
        }

        var roots = new[]
        {
            _currentProjectAnalysis?.Report?.BackupManagedDirectory,
            GetCurrentCacheFolderPath(),
            assetsManager.ProjectRoot
        };

        for (var i = 0; i < roots.Length; i++)
        {
            var root = roots[i];
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            if (i == 0 && DirectoryHasDlls(root))
            {
                return root;
            }

            var directManaged = Path.Combine(root, "Managed");
            if (Directory.Exists(directManaged) && DirectoryHasDlls(directManaged))
            {
                return directManaged;
            }

            try
            {
                foreach (var dataDir in Directory.EnumerateDirectories(root, "*_Data", SearchOption.TopDirectoryOnly))
                {
                    var subManaged = Path.Combine(dataDir, "Managed");
                    if (Directory.Exists(subManaged) && DirectoryHasDlls(subManaged))
                    {
                        return subManaged;
                    }
                }
            }
            catch
            {
            }

            var backupDirs = ProjectRuntimeDetector.DiscoverBackupManagedDirectories(root);
            for (var b = 0; b < backupDirs.Count; b++)
            {
                if (DirectoryHasDlls(backupDirs[b]))
                {
                    return backupDirs[b];
                }
            }
        }

        return null;
    }

    private async Task<string?> PickAssemblyFolderOnUiThreadAsync()
    {
        var localPath = await PickLoadFolderDialogAsync("Select Assembly Folder");
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            _lastLoadedAssemblyDirectory = localPath;
            SaveLoadFolder(localPath);
            return localPath;
        }

        return null;
    }

    private async Task<TypeTree> MonoBehaviourToTypeTree(MonoBehaviour monoBehaviour, CancellationToken cancellationToken = default)
    {
        await EnsureAssemblyLoaderReadyAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (assemblyLoader)
            {
                return monoBehaviour.ConvertToTypeTree(assemblyLoader);
            }
        }, cancellationToken);
    }

    private AssetStudio.Object? ResolveAssetForPreview(AssetItem assetItem)
    {
        var shouldPauseIndexing = assetsManager.LazyLoading && assetItem.Handle != null;
        if (shouldPauseIndexing)
        {
            Interlocked.Increment(ref foregroundLazyLoadCount);
        }

        try
        {
            if (assetsManager.LazyLoading && assetItem.Handle != null)
            {
                EnsureLazyAssetReadyForPreview(assetItem);
            }

            var resolved = assetItem.Asset;
            if (assetsManager.LazyLoading)
            {
                var activeUniqueId = assetItem.Handle?.UniqueID;
                if (assetItem.Handle != null && assetItem.Handle.RealObject != null)
                {
                    assetsManager.LruCache.RecordAccess(assetItem.Handle);
                }

                assetsManager.LruCache.EvictOversizedEntriesExcept(activeUniqueId);
            }

            return resolved;
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"Error resolving asset for preview {assetItem.Name}: {ex}");
            return null;
        }
        finally
        {
            if (shouldPauseIndexing)
            {
                Interlocked.Decrement(ref foregroundLazyLoadCount);
            }
        }
    }

    private void PreviewPrefabInstanceAsync(AssetItem assetItem, Object prefab, string fbxHeader)
        => PreviewPrefabOrGameObject3DAsync(assetItem, directGameObject: null, prefabAsset: prefab, fbxHeader: fbxHeader);

    private void PreviewGameObject3DAsync(AssetItem assetItem, GameObject gameObject, string fbxHeader)
        => PreviewPrefabOrGameObject3DAsync(assetItem, directGameObject: gameObject, prefabAsset: null, fbxHeader: fbxHeader);

    private void PreviewPrefabOrGameObject3DAsync(
        AssetItem assetItem,
        GameObject? directGameObject,
        Object? prefabAsset,
        string fbxHeader)
    {
        bool isPrefab = prefabAsset != null;
        string kindLabel = isPrefab ? "prefab" : "GameObject";
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ActivateSurface(
            isPrefab ? PreviewSurfaceKind.Prefab : PreviewSurfaceKind.Mesh3D,
            assetItem,
            isLoading: true,
            loadingStatusText: $"Loading {kindLabel} 3D preview: {assetItem.Name}...");
        PreviewSession.TextContent = $"Loading {kindLabel} preview...";
        TextPreviewBox.Text = PreviewSession.TextContent;
        TextPreviewBox.IsVisible = true;
        PreviewLabel.IsVisible = false;
        StatusStripUpdate($"Loading {kindLabel} preview: {assetItem.Name}...");

        bool includeInfo = ViewModel.Options.DisplayInfo;

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();

                GameObject? rootGo = directGameObject;
                if (rootGo == null && prefabAsset != null)
                {
                    var dict = prefabAsset.ToType();
                    if (dict != null && dict.Contains("m_RootGameObject"))
                    {
                        var resolvedRoot = ResolvePPtr(dict["m_RootGameObject"], prefabAsset.assetsFile);
                        rootGo = resolvedRoot as GameObject;
                        if (rootGo == null && dict["m_RootGameObject"] is OrderedDictionary rootDict
                            && rootDict.Contains("m_FileID") && rootDict.Contains("m_PathID"))
                        {
                            int fileId = Convert.ToInt32(rootDict["m_FileID"], CultureInfo.InvariantCulture);
                            long pathId = Convert.ToInt64(rootDict["m_PathID"], CultureInfo.InvariantCulture);
                            if (pathId != 0 && prefabAsset.assetsFile != null)
                            {
                                string? targetSf = fileId == 0
                                    ? prefabAsset.assetsFile.fileName
                                    : (fileId > 0 && prefabAsset.assetsFile.m_Externals != null && fileId - 1 < prefabAsset.assetsFile.m_Externals.Count
                                        ? prefabAsset.assetsFile.m_Externals[fileId - 1]?.fileName
                                        : null);
                                var goItem = ResolveScene3DAssetItem(targetSf, pathId, ClassIDType.GameObject, assetItem.Name);
                                if (goItem != null)
                                {
                                    rootGo = goItem.Asset as GameObject ?? ResolveAssetForPreview(goItem) as GameObject;
                                }
                            }
                        }
                    }
                }

                if (rootGo != null)
                {
                    token.ThrowIfCancellationRequested();
                    EnsureLocalHierarchyObjectsLoadedForFile(rootGo.assetsFile);
                    SceneGlbExportService.EnsureGameObjectComponentsLinked(rootGo);

                    var gameObjects = new List<GameObject>();
                    var visitedGos = new HashSet<GameObject>();
                    var components = new List<Component>();
                    var hierarchyObjects = new HashSet<Object>();
                    TraverseGameObjectHierarchy(rootGo, gameObjects, visitedGos, components, hierarchyObjects, token);

                    var worldMatrixCache = new Dictionary<Transform, System.Numerics.Matrix4x4>();
                    var visitingScratch = new HashSet<Transform>();
                    var rawParts = new List<(GameObject Go, Mesh Mesh, Renderer Renderer, System.Numerics.Matrix4x4 WorldMatrix, bool IsActive)>();

                    bool IsActiveInSubtree(GameObject go)
                    {
                        if (!go.m_IsActive)
                        {
                            return false;
                        }
                        var cur = go.m_Transform;
                        int guard = 0;
                        while (cur != null && guard++ < 128)
                        {
                            if (cur.m_GameObject.TryGet(out var parentGo) && parentGo != null)
                            {
                                if (!parentGo.m_IsActive)
                                {
                                    return false;
                                }
                                if (ReferenceEquals(parentGo, rootGo))
                                {
                                    break;
                                }
                            }
                            if (cur.m_Father == null || cur.m_Father.IsNull || !cur.m_Father.TryGet(out var parentTr) || parentTr == null)
                            {
                                break;
                            }
                            cur = parentTr;
                        }
                        return true;
                    }

                    Mesh? ResolveMeshPtrForPrefabPreview(AssetStudio.Object owner, PPtr<Mesh>? meshPtr)
                    {
                        if (meshPtr == null || meshPtr.IsNull)
                        {
                            return null;
                        }
                        if (meshPtr.TryGet(out var directMesh) && directMesh != null)
                        {
                            return directMesh;
                        }
                        if (owner.assetsFile == null)
                        {
                            return null;
                        }
                        string? sfName = meshPtr.m_FileID == 0
                            ? owner.assetsFile.fileName
                            : (meshPtr.m_FileID > 0 && owner.assetsFile.m_Externals != null && meshPtr.m_FileID - 1 < owner.assetsFile.m_Externals.Count
                                ? owner.assetsFile.m_Externals[meshPtr.m_FileID - 1]?.fileName
                                : null);
                        var meshItem = ResolveScene3DAssetItem(sfName, meshPtr.m_PathID, ClassIDType.Mesh, null);
                        return meshItem != null
                            ? (meshItem.Asset as Mesh ?? ResolveAssetForPreview(meshItem) as Mesh)
                            : null;
                    }

                    for (int g = 0; g < gameObjects.Count; g++)
                    {
                        token.ThrowIfCancellationRequested();
                        var go = gameObjects[g];
                        SceneGlbExportService.EnsureGameObjectComponentsLinked(go);

                        Mesh? partMesh = null;
                        Renderer? partRenderer = null;

                        if (go.m_SkinnedMeshRenderer != null)
                        {
                            partRenderer = go.m_SkinnedMeshRenderer;
                            partMesh = ResolveMeshPtrForPrefabPreview(go.m_SkinnedMeshRenderer, go.m_SkinnedMeshRenderer.m_Mesh);
                        }
                        if (partMesh == null && go.m_MeshRenderer != null && go.m_MeshFilter != null)
                        {
                            partRenderer = go.m_MeshRenderer;
                            partMesh = ResolveMeshPtrForPrefabPreview(go.m_MeshFilter, go.m_MeshFilter.m_Mesh);
                        }
                        if (partMesh == null || partRenderer == null)
                        {
                            continue;
                        }

                        partMesh.EnsureProcessed();
                        if (partMesh.m_Vertices == null || partMesh.m_Vertices.Length == 0)
                        {
                            continue;
                        }

                        System.Numerics.Matrix4x4 worldRh = go.m_Transform != null
                            ? Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(
                                Scene3DSceneBuilder.ResolveWorldMatrix(go.m_Transform, worldMatrixCache, visitingScratch))
                            : System.Numerics.Matrix4x4.Identity;

                        rawParts.Add((go, partMesh, partRenderer, worldRh, IsActiveInSubtree(go)));
                    }

                    if (rawParts.Count > 0)
                    {
                        bool anyActive = rawParts.Any(p => p.IsActive);
                        var chosenParts = anyActive ? rawParts.Where(p => p.IsActive).ToList() : rawParts;

                        var cacheFolder = GetCurrentCacheFolderPath();
                        string? cacheSignature = currentScanResult != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder)
                            ? _sqliteCache.GetFolderSignature(currentScanResult)
                            : null;

                        var unifiedParts = new List<UnifiedMeshPartInput>(chosenParts.Count);
                        var allSurfaces = new List<Scene3DResolvedSurface>();
                        var fallbackSurface = new Scene3DResolvedSurface(
                            BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1f),
                            TextureAssetId: string.Empty,
                            UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                            PreserveAlpha: false,
                            MaterialName: string.Empty,
                            ShadingMode: Scene3DShadingMode.BasicFallback);

                        foreach (var part in chosenParts)
                        {
                            token.ThrowIfCancellationRequested();
                            int subCount = Math.Max(1, part.Mesh.m_SubMeshes?.Length ?? 0);
                            var partSurfaces = new List<Scene3DResolvedSurface>(subCount);

                            var mats = part.Renderer.m_Materials;
                            bool anyDirectMat = false;
                            if (mats != null && mats.Length > 0)
                            {
                                for (int s = 0; s < subCount; s++)
                                {
                                    var matPtr = mats[Math.Clamp(s, 0, mats.Length - 1)];
                                    Material? mat = null;
                                    if (matPtr != null && !matPtr.IsNull)
                                    {
                                        if (!matPtr.TryGet(out mat) || mat == null)
                                        {
                                            var matHandle = FindMaterialHandleForPPtr(part.Renderer, matPtr);
                                            if (matHandle != null)
                                            {
                                                mat = ResolveSemanticRelationHandleForPreview(matHandle) as Material;
                                            }
                                        }
                                    }

                                    if (mat != null)
                                    {
                                        anyDirectMat = true;
                                        partSurfaces.Add(ResolveUnifiedPbrSurfaceForMaterial(mat, cacheFolder, cacheSignature, part.Go.m_Name ?? part.Mesh.m_Name));
                                    }
                                    else
                                    {
                                        partSurfaces.Add(fallbackSurface);
                                    }
                                }
                            }

                            if (!anyDirectMat)
                            {
                                partSurfaces.Clear();
                                string? rendererId = part.Renderer.assetsFile != null
                                    ? AssetHandle.BuildUniqueID(part.Renderer.assetsFile, part.Renderer.m_PathID)
                                    : null;
                                var resolvedSlots = TryLoadResolvedMeshMaterialsForPreview(part.Mesh, rendererId);
                                if (resolvedSlots.Count > 0)
                                {
                                    var bySub = new Dictionary<int, ResolvedMeshSubMeshMaterial>(resolvedSlots.Count);
                                    foreach (var slot in resolvedSlots)
                                    {
                                        if (slot.SubMeshIndex >= 0 && !bySub.ContainsKey(slot.SubMeshIndex))
                                        {
                                            bySub[slot.SubMeshIndex] = slot;
                                        }
                                    }
                                    for (int s = 0; s < subCount; s++)
                                    {
                                        partSurfaces.Add(bySub.TryGetValue(s, out var resolved)
                                            ? BuildUnifiedPbrSurfaceFromResolvedSlot(resolved, cacheFolder, cacheSignature, part.Go.m_Name ?? part.Mesh.m_Name)
                                            : fallbackSurface);
                                    }
                                }
                                else
                                {
                                    for (int s = 0; s < subCount; s++)
                                    {
                                        partSurfaces.Add(fallbackSurface);
                                    }
                                }
                            }

                            allSurfaces.AddRange(partSurfaces);
                            unifiedParts.Add(new UnifiedMeshPartInput
                            {
                                Mesh = part.Mesh,
                                WorldMatrix = part.WorldMatrix,
                                Name = !string.IsNullOrWhiteSpace(part.Go.m_Name) ? part.Go.m_Name : (part.Mesh.m_Name ?? assetItem.Name),
                                SourceFileName = part.Go.assetsFile?.fileName ?? string.Empty,
                                GameObjectPathId = part.Go.m_PathID,
                                SubMeshSurfaces = partSurfaces
                            });
                        }

                        string title = !string.IsNullOrWhiteSpace(rootGo.m_Name) ? rootGo.m_Name : assetItem.Name;
                        var snapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(unifiedParts, title);
                        string overlayInfo = includeInfo
                            ? (isPrefab && prefabAsset != null
                                ? TruncatePreviewText(fbxHeader + FormatPrefabCore(prefabAsset, token))
                                : BuildGameObject3DPreviewInfo(rootGo, gameObjects.Count, components.Count, unifiedParts.Count))
                            : string.Empty;

                        var loadedReady = new ManualResetEventSlim(false);
                        Dispatcher.UIThread.Post(() =>
                        {
                            try
                            {
                                if (!IsPreviewRequestCurrent(requestId, previewVersion, token))
                                {
                                    return;
                                }

                                PreviewSession.ActivateSurface(
                                    isPrefab ? PreviewSurfaceKind.Prefab : PreviewSurfaceKind.Mesh3D,
                                    assetItem,
                                    isLoading: false);
                                PreviewSession.PreviewMetadataSummary = overlayInfo;
                                TextPreviewBox.IsVisible = false;
                                PreviewLabel.IsVisible = false;

                                if (GLPreviewControl != null)
                                {
                                    currentPreviewMesh = unifiedParts[0].Mesh;
                                    GLPreviewControl.LoadUnifiedAssetScene(snapshot);
                                    GLPreviewControl.IsVisible = true;
                                    BuildMeshMaterialControlsFromUnifiedSurfaces(allSurfaces);
                                    ShowPreviewGeometryControls(showBoneControls: false);
                                    GLPreviewControl.Focus();
                                }

                                if (includeInfo && !string.IsNullOrEmpty(overlayInfo))
                                {
                                    SetPreviewInfoOverlay(overlayInfo);
                                }

                                StatusStripUpdate(
                                    $"OpenGL PBR Preview | {(isPrefab ? "Prefab" : "GameObject")}: {title} | Parts: {unifiedParts.Count} | {snapshot.UniqueTextureCount} PBR texture(s)");
                            }
                            finally
                            {
                                loadedReady.Set();
                            }
                        });

                        if (snapshot.UniqueTextureCount > 0)
                        {
                            loadedReady.Wait(TimeSpan.FromSeconds(5));
                            if (IsPreviewRequestCurrent(requestId, previewVersion, token))
                            {
                                StreamSnapshotTexturesToGpu(
                                    snapshot,
                                    shouldCancel: () => IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token));
                            }
                        }
                        loadedReady.Dispose();
                        return;
                    }
                    if (rawParts.Count == 0
                        && TryOpenUiOrParticlePreviewForNonMeshGameObjectBackground(assetItem, rootGo, requestId, previewVersion, token))
                    {
                        return;
                    }
                }

                // Fallback to structured text summary when Prefab / GameObject has 0 renderable meshes
                string formatted = isPrefab && prefabAsset != null
                    ? FormatPrefabCore(prefabAsset, token)
                    : (directGameObject?.Dump() ?? "No Dump Available");
                token.ThrowIfCancellationRequested();
                var truncated = TruncatePreviewText(fbxHeader + formatted);

                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        return;
                    }

                    PreviewSession.ShowTextPreview(
                        truncated,
                        isPrefab ? PreviewSurfaceKind.Prefab : PreviewSurfaceKind.Text,
                        assetItem,
                        truncate: false);
                    TextPreviewBox.Text = truncated;
                    TextPreviewBox.IsVisible = true;
                    PreviewLabel.IsVisible = false;
                    StatusStripUpdate(isPrefab
                        ? $"Prefab preview loaded (no 3D meshes): {assetItem.Name}"
                        : $"GameObject dump loaded (no 3D meshes): {assetItem.Name}");
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Error, $"{kindLabel} preview failed for {assetItem.Name}: {ex}");
                var errorText = TruncatePreviewText($"Failed to preview {kindLabel} {assetItem.Name}:{Environment.NewLine}{ex.Message}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        return;
                    }

                    PreviewSession.ShowTextPreview(
                        errorText,
                        isPrefab ? PreviewSurfaceKind.Prefab : PreviewSurfaceKind.Text,
                        assetItem,
                        truncate: false);
                    TextPreviewBox.Text = errorText;
                    TextPreviewBox.IsVisible = true;
                    PreviewLabel.IsVisible = false;
                    StatusStripUpdate($"{kindLabel} preview error: {ex.Message}");
                });
            }
        }, token);
    }

    private static string BuildGameObject3DPreviewInfo(GameObject rootGo, int gameObjectCount, int componentCount, int rendererPartCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"GameObject: {rootGo.m_Name} (PathID: {rootGo.m_PathID})");
        sb.AppendLine("==================================================");
        sb.AppendLine($"Active: {rootGo.m_IsActive}");
        sb.AppendLine($"Layer: {rootGo.m_Layer}");
        sb.AppendLine($"Hierarchy GameObjects: {gameObjectCount}");
        sb.AppendLine($"Attached Components: {componentCount}");
        sb.AppendLine($"Renderable Mesh Parts: {rendererPartCount}");
        return sb.ToString();
    }

    private void PreviewDefaultDumpAsync(AssetItem assetItem, Object asset, string fbxHeader)
    {
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ActivateSurface(
            PreviewSurfaceKind.Text,
            assetItem,
            isLoading: true,
            loadingStatusText: $"Loading asset preview: {assetItem.Name}...");
        PreviewSession.TextContent = "Loading asset preview...";
        TextPreviewBox.Text = PreviewSession.TextContent;
        TextPreviewBox.IsVisible = true;
        PreviewLabel.IsVisible = false;

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                string? rawDump;
                try
                {
                    rawDump = asset.Dump();
                }
                catch (Exception dumpEx)
                {
                    rawDump = $"Failed to dump asset: {dumpEx.Message}";
                }

                token.ThrowIfCancellationRequested();
                string? truncated = rawDump != null ? TruncatePreviewText(fbxHeader + rawDump) : null;

                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        return;
                    }

                    if (truncated != null)
                    {
                        PreviewSession.ShowTextPreview(truncated, PreviewSurfaceKind.Text, assetItem, truncate: false);
                        TextPreviewBox.Text = truncated;
                        TextPreviewBox.IsVisible = true;
                        PreviewLabel.IsVisible = false;
                    }
                    else
                    {
                        PreviewSession.ShowTextPreview(string.Empty, PreviewSurfaceKind.None, assetItem, truncate: false);
                        TextPreviewBox.Text = string.Empty;
                        TextPreviewBox.IsVisible = false;
                        PreviewLabel.IsVisible = ViewModel.Options.DisplayInfo;
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Error, $"Asset dump preview failed for {assetItem.Name}: {ex}");
                var errorText = TruncatePreviewText($"Failed to dump asset {assetItem.Name}:{Environment.NewLine}{ex.Message}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        return;
                    }

                    PreviewSession.ShowTextPreview(errorText, PreviewSurfaceKind.Text, assetItem, truncate: false);
                    TextPreviewBox.Text = errorText;
                    TextPreviewBox.IsVisible = true;
                    PreviewLabel.IsVisible = false;
                    StatusStripUpdate($"Preview error: {ex.Message}");
                });
            }
        }, token);
    }

    private void PreviewAsset(AssetItem assetItem, AssetStudio.Object? resolvedAsset = null, bool assetResolutionAttempted = false)
    {
        if (DeferUntilScene3DSessionResolved(() => PreviewAsset(assetItem, resolvedAsset, assetResolutionAttempted)))
        {
            return;
        }

        _previewRequestCoordinator.CancelCurrent();
        _animationPreviewCoordinator.CancelCurrent();
        _2dAnimWasPlayingBeforeTabSwitch = false;
        _scene3DAnimWasPlayingBeforeTabSwitch = false;
        PreviewSession.ShaderPreview.Clear();
        PreviewSession.ClearComputeShaderPreview();
        Interlocked.Increment(ref texturePreviewIdCounter);
        _lastPreviewedAssetUniqueId = assetItem.Handle != null ? assetItem.Handle.UniqueID : assetItem.UniqueID;
        if (!ViewModel.Options.EnablePreview)
        {
            ClearPreview("Preview disabled");
            return;
        }

        var asset = assetResolutionAttempted ? resolvedAsset : (resolvedAsset ?? ResolveAssetForPreview(assetItem));
        if (asset == null)
        {
            ClearPreview("Preview Panel");
            SetTextWithTruncation(TextPreviewBox,
                $"Preview could not load this asset on demand.{Environment.NewLine}" +
                $"Asset: {assetItem.Name}{Environment.NewLine}" +
                $"Type: {assetItem.DisplayType}{Environment.NewLine}" +
                $"PathID: {assetItem.PathID}");
            TextPreviewBox.IsVisible = true;
            PreviewLabel.IsVisible = false;
            StatusStripUpdate($"Preview unavailable for {assetItem.Name}.");
            return;
        }

        ClearScene3DAndLive2DPreviewState();
        PreviewSession.ClearGameObjectInspector();

        TextPreviewBox.IsVisible = false;
        TextPreviewBox.FontFamily = global::Avalonia.Media.FontFamily.Default;
        TextPreviewBox.FontSize = 14;
        ClearTextAssetPreview();
        if (ImagePreviewBox != null)
        {
            ImagePreviewBox.Source = null;
            ImagePreviewBox.IsVisible = false;
        }
        if (GLPreviewControl != null && asset is not Material)
        {
            GLPreviewControl.IsVisible = false;
        }
        if (TextureGLPreview != null)
        {
            TextureGLPreview.IsVisible = false;
        }
        ClearPreviewInfoOverlay();
        if (asset is not AudioClip)
        {
            AudioReset();
        }
        if (asset is not VideoClip && asset is not VideoPlayer && asset is not MovieTexture)
        {
            VideoReset();
        }
        ClearMeshMaterialControls();
        ClearPreviewCandidateControls();
        ClearPreviewCacheBadge();
        PreviewSession.ClearShaderPreviewDiagnostic();
        Stop2DAnimation();
        HideAnimationPlayback();
        GLPreviewControl?.StopAnimation();
        if (GLPreviewControl != null
            && asset is not (Mesh or Avatar or AnimationClip or GameObject or Material)
            && asset.type != ClassIDType.PrefabInstance)
        {
            GLPreviewControl.ClearAvatarCompositeAndMediaBuffers();
        }
        currentPreviewMesh = null;
        currentPreviewAvatar = null;
        currentPreviewAnimationClip = null;
        currentPreviewTexture = null;
        currentPreviewSprite = null;
        ResetTextureArrayPreview();
        ResetTextureMipmapPreview();
        currentPreviewAudioClip = null;
        currentPreviewVideoClip = null;
        ScheduleLazyLruEviction(keepAtLeastOne: true);

        PreviewLabel.IsVisible = ViewModel.Options.DisplayInfo;
        PreviewLabel.Text = ViewModel.Options.DisplayInfo ? $"{assetItem.DisplayType}: {assetItem.Name}" : string.Empty;

        string fbxHeader = string.Empty;
        if (assetItem.DisplayType.Contains("FBX sub-asset"))
        {
            var fbxNodeName = assetItem.TreeNode != null ? assetItem.TreeNode.Name : "[None]";
            fbxHeader = $"[FBX Sub-Asset Container: {Path.GetFileName(assetItem.Container)}]" + Environment.NewLine +
                        $"Associated Scene Hierarchy Node: {fbxNodeName}" + Environment.NewLine +
                        $"(Right-click this item and choose 'Go to scene hierarchy' to view context)" + Environment.NewLine +
                        $"--------------------------------------------------" + Environment.NewLine + Environment.NewLine;
        }

        try
        {
            switch (asset)
            {
                case AudioClip m_AudioClip:
                    PreviewAudioClip(assetItem, m_AudioClip);
                    break;
                case Texture2D m_Texture2D:
                    PreviewTexture2D(assetItem, m_Texture2D);
                    break;
                case Texture2DArray m_Texture2DArray:
                    PreviewTexture2DArray(assetItem, new Texture2DArrayConverter(m_Texture2DArray));
                    break;
                case Cubemap cube:
                    PreviewTexture2DArray(assetItem, Texture2DArrayConverter.FromCubemap(cube));
                    break;
                case Sprite m_Sprite:
                    PreviewSprite(assetItem, m_Sprite);
                    break;
                case AssetStudio.Font m_Font:
                    PreviewFont(assetItem, m_Font);
                    break;
                case Material m_Material:
                    PreviewMaterial(assetItem, m_Material);
                    break;
                case TextAsset m_TextAsset:
                    PreviewTextAsset(assetItem, m_TextAsset, fbxHeader);
                    break;
                case Shader m_Shader:
                    PreviewShader(assetItem, m_Shader);
                    break;
                case ComputeShader m_ComputeShader:
                    ShowComputeShaderPreview(assetItem, m_ComputeShader);
                    break;
                case Object obj when obj.type == ClassIDType.ComputeShader:
                    ShowComputeShaderPreview(assetItem, obj);
                    break;
                case MonoBehaviour m_MonoBehaviour:
                    PreviewMonoBehaviour(assetItem, m_MonoBehaviour, fbxHeader);
                    break;
                case MonoScript m_MonoScript:
                    PreviewMonoScript(assetItem, m_MonoScript);
                    break;
                case Mesh m_Mesh:
                    PreviewMesh(assetItem, m_Mesh);
                    break;
                case GameObject m_GameObject:
                    PreviewGameObject3DAsync(assetItem, m_GameObject, fbxHeader);
                    break;
                case Object obj when obj.type == ClassIDType.PrefabInstance:
                    PreviewPrefabInstanceAsync(assetItem, obj, fbxHeader);
                    break;
                case VideoClip m_VideoClip:
                    PreviewVideoClip(assetItem, m_VideoClip);
                    break;
                case VideoPlayer m_VideoPlayer:
                    PreviewVideoPlayer(assetItem, m_VideoPlayer);
                    break;
                case MovieTexture m_MovieTexture:
                    PreviewMovieTexture(assetItem, m_MovieTexture);
                    break;
                case Animator m_Animator:
                    PreviewAnimatorGraph(m_Animator);
                    break;
                case AnimatorController m_AnimatorController:
                    PreviewAnimatorGraph(m_AnimatorController);
                    break;
                case AnimatorOverrideController m_AnimatorOverrideController:
                    PreviewAnimatorGraph(m_AnimatorOverrideController);
                    break;
                case Avatar m_Avatar:
                    PreviewAvatar(m_Avatar);
                    break;
                case AnimationClip m_AnimationClip:
                    PreviewAnimationClip(m_AnimationClip);
                    break;
                case RectTransform m_RectTransform:
                    PreviewUiObjectAsync(assetItem, m_RectTransform);
                    break;
                case Object obj when obj.type is ClassIDType.Canvas or ClassIDType.CanvasGroup or ClassIDType.CanvasRenderer:
                    PreviewUiObjectAsync(assetItem, obj);
                    break;
                case Object obj when obj.type is ClassIDType.ParticleSystem or ClassIDType.ParticleSystemRenderer:
                    PreviewParticleObjectAsync(assetItem, obj);
                    break;
                default:
                    PreviewDefaultDumpAsync(assetItem, asset, fbxHeader);
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"Error displaying preview for {assetItem.Name}: {ex.Message}");
            StatusStripUpdate($"Preview error: {ex.Message}");

            if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
            if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
            if (ImagePreviewBox != null)
            {
                ImagePreviewBox.Source = null;
                ImagePreviewBox.IsVisible = false;
            }
            ClearTextAssetPreview();

            var sb = new StringBuilder();
            sb.AppendLine($"Failed to load preview for asset: {assetItem.Name}");
            sb.AppendLine($"Type: {assetItem.DisplayType}");
            sb.AppendLine($"PathID: {assetItem.PathID}");
            sb.AppendLine();
            sb.AppendLine("Error details:");
            sb.AppendLine(ex.ToString());

            SetTextWithTruncation(TextPreviewBox, sb.ToString());
            TextPreviewBox.IsVisible = true;
            PreviewLabel.IsVisible = false;
        }
    }
}
