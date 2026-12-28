#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.ViewModels;
using Object = AssetStudio.Object;

namespace AssetStudio.Avalonia.Services.Preview;

public sealed class UiAndParticlePreviewHost
{
    public required Func<AssetsManager> GetAssetsManager { get; init; }
    public required Func<AssemblyLoader> GetAssemblyLoader { get; init; }
    public required Func<ILogger> GetLogger { get; init; }
    public required Func<UnityProjectExporterService> GetUnityProjectExporterService { get; init; }
    public required Func<UiCanvasPreviewViewModel> GetUiCanvasPreview { get; init; }
    public required Func<ParticleSystemPreviewViewModel> GetParticleSystemPreview { get; init; }
    public required Func<PreviewSessionViewModel> GetPreviewSession { get; init; }
    public required Func<SceneHierarchyViewModel> GetSceneHierarchy { get; init; }
    public required Func<ExportViewModel> GetExportState { get; init; }
    public required Func<IDialogService> GetDialogService { get; init; }
    public required Func<bool> IsClosingOrClosed { get; init; }
    public required Action<Action> PostToUi { get; init; }
    public required Action<string> StatusStripUpdate { get; init; }
    public required Action<int> PrioritizeUserInteraction { get; init; }
    public required Func<Task<bool>> ConfirmLeaveScene3DSessionAsync { get; init; }
    public required Func<CancellationToken, Task> EnsureAssemblyLoaderReadyAsync { get; init; }
    public required Func<(CancellationToken Token, long RequestId, long PreviewVersion)> BeginAsyncPreviewRequest { get; init; }
    public required Func<long, long, CancellationToken, bool> IsPreviewRequestCurrent { get; init; }
    public required Action ClearScene3DAndLive2DPreviewState { get; init; }
    public required Action HideStandardPreviewSurfacesForInteractivePanel { get; init; }
    public required Action StartParticleAnimationLoop { get; init; }
    public required Action<AssetItem, Object, string> PreviewDefaultDumpAsync { get; init; }
    public required Func<string, string?> ResolveSceneDependencyDiskPath { get; init; }
    public required Action<string> RemovePendingFileFromProgressiveQueue { get; init; }
    public required Func<string?, long, ClassIDType, string?, AssetItem?> ResolveScene3DAssetItem { get; init; }
    public required Func<AssetItem, Object?> ResolveAssetForPreview { get; init; }
    public required Func<string, Task<string?>> PickExportFolderDialogAsync { get; init; }
    public required Action<string> SaveExportFolder { get; init; }
    public required Func<SceneExportMemoryCleanupScope> BeginSceneExportMemoryScope { get; init; }
    public required Action<int, string> ReportSceneExportProgress { get; init; }
    public required Func<Material, string, PPtr<Texture>?, Texture2D?> ResolveTextureForModelConverter { get; init; }
    public required Func<(Func<Renderer, Mesh?> MeshResolver, Func<Renderer, Mesh, int, Material?> MaterialResolver)> CreateSceneExportResolvers { get; init; }
    public required Func<UnityProjectExportResult?, string?, string, Task> CompleteUnityProjectExportUiAsync { get; init; }
    public int UserPreviewPriorityMilliseconds { get; init; } = 1800;
}

public sealed record SceneUiPreviewPreparationResult(
    UiPreviewDocument Document,
    GameObject? RootGameObject,
    List<UiOrParticleTargetDescriptor> Targets,
    int SelectedIndex,
    string TargetNodeName);

public sealed record SceneParticlePreviewPreparationResult(
    ParticleEffectDocument Document,
    GameObject? RootGameObject,
    List<UiOrParticleTargetDescriptor> Targets,
    int SelectedIndex,
    string TargetNodeName);

public sealed record NonMeshPreviewPreparationResult(
    ParticleEffectDocument? ParticleDocument,
    GameObject? ParticleRoot,
    UiPreviewDocument? UiDocument,
    GameObject? UiRoot)
{
    public static NonMeshPreviewPreparationResult Empty { get; } = new(null, null, null, null);
}

public sealed class UiAndParticlePreviewCoordinator : IDisposable
{
    private readonly UiAndParticlePreviewHost? _host;

    private UiCanvasPreviewViewModel? _attachedUiVm;
    private ParticleSystemPreviewViewModel? _attachedParticleVm;
    private System.ComponentModel.PropertyChangedEventHandler? _particleVmPropertyChangedHandler;
    private Action? _uiFrameInvalidatedHandler;
    private Action? _uiCloseRequestedHandler;
    private Action? _uiExportPngRequestedHandler;
    private Action? _uiExportUnityRequestedHandler;
    private Action<UiPreviewTargetOption>? _uiTargetOptionSelectedHandler;
    private Action? _particleFrameInvalidatedHandler;
    private Action? _particleCloseRequestedHandler;
    private Action? _particleExportPngRequestedHandler;
    private Action? _particleExportUnityRequestedHandler;
    private Action<ParticlePreviewTargetOption>? _particleTargetOptionSelectedHandler;
    private int _disposed;

    private GameObject? _activeUiRootGameObject;
    private string _activeUiExportName = "UI_Canvas";
    private List<UiOrParticleTargetDescriptor> _activeUiTargets = new();

    private GameObject? _activeParticleRootGameObject;
    private string _activeParticleExportName = "ParticleSystem";
    private List<UiOrParticleTargetDescriptor> _activeParticleTargets = new();

    private readonly ConcurrentDictionary<string, byte> _missingUiParticleExternalPaths = new(StringComparer.OrdinalIgnoreCase);

    private bool _particleWasPlayingBeforeTabSwitch;
    private bool _particleAnimationLoopActive;
    private long _particleRafGeneration;
    private long _scheduledParticleRafGeneration;
    private DateTime _particleLastTickUtc;
    private TimeSpan _particleLastFrameTimestamp;

    public UiAndParticlePreviewCoordinator(UiAndParticlePreviewHost? host = null)
    {
        _host = host;
    }

    public GameObject? ActiveUiRootGameObject => _activeUiRootGameObject;
    public string ActiveUiExportName => _activeUiExportName;
    public IReadOnlyList<UiOrParticleTargetDescriptor> ActiveUiTargets => _activeUiTargets;
    public GameObject? ActiveParticleRootGameObject => _activeParticleRootGameObject;
    public string ActiveParticleExportName => _activeParticleExportName;
    public IReadOnlyList<UiOrParticleTargetDescriptor> ActiveParticleTargets => _activeParticleTargets;
    public bool ParticleWasPlayingBeforeTabSwitch => _particleWasPlayingBeforeTabSwitch;
    public bool IsParticleAnimationLoopActive => _particleAnimationLoopActive;
    public long ParticleRafGeneration => Interlocked.Read(ref _particleRafGeneration);

    private UiAndParticlePreviewHost RequireHost() =>
        _host ?? throw new InvalidOperationException("UiAndParticlePreviewHost has not been configured.");

    public void AttachViewModelHooks(
        Action renderUiFrame,
        Action onUiClosed,
        Action renderParticleFrame,
        Action stopParticleLoop,
        Action onParticleClosed)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        DetachViewModelHooks();

        var host = RequireHost();
        var uiVm = host.GetUiCanvasPreview();
        _attachedUiVm = uiVm;
        _uiFrameInvalidatedHandler = renderUiFrame;
        _uiCloseRequestedHandler = () =>
        {
            if (Volatile.Read(ref _disposed) != 0 || host.IsClosingOrClosed())
            {
                return;
            }
            CloseUiPreview(onUiClosed);
        };
        _uiExportPngRequestedHandler = () =>
        {
            if (Volatile.Read(ref _disposed) != 0 || host.IsClosingOrClosed())
            {
                return;
            }
            AsyncTaskObserver.Observe(ExportUiCanvasPreviewPngAsync(), "UiAndParticlePreviewCoordinator.ExportUiCanvasPreviewPng");
        };
        _uiExportUnityRequestedHandler = () =>
        {
            if (Volatile.Read(ref _disposed) != 0 || host.IsClosingOrClosed())
            {
                return;
            }
            AsyncTaskObserver.Observe(ExportActiveUiCanvasToUnityAsync(), "UiAndParticlePreviewCoordinator.ExportActiveUiCanvasToUnity");
        };
        _uiTargetOptionSelectedHandler = option =>
        {
            if (Volatile.Read(ref _disposed) != 0 || host.IsClosingOrClosed())
            {
                return;
            }
            AsyncTaskObserver.Observe(SwitchUiPreviewTargetAsync(option), "UiAndParticlePreviewCoordinator.SwitchUiPreviewTarget");
        };

        uiVm.FrameInvalidated += _uiFrameInvalidatedHandler;
        uiVm.CloseRequested += _uiCloseRequestedHandler;
        uiVm.ExportPngRequested += _uiExportPngRequestedHandler;
        uiVm.ExportUnityRequested += _uiExportUnityRequestedHandler;
        uiVm.TargetOptionSelected += _uiTargetOptionSelectedHandler;

        var particleVm = host.GetParticleSystemPreview();
        _attachedParticleVm = particleVm;
        _particleFrameInvalidatedHandler = renderParticleFrame;
        _particleCloseRequestedHandler = () =>
        {
            if (Volatile.Read(ref _disposed) != 0 || host.IsClosingOrClosed())
            {
                return;
            }
            stopParticleLoop();
            CloseParticlePreview(onParticleClosed);
        };
        _particleExportPngRequestedHandler = () =>
        {
            if (Volatile.Read(ref _disposed) != 0 || host.IsClosingOrClosed())
            {
                return;
            }
            AsyncTaskObserver.Observe(ExportParticlePreviewPngAsync(), "UiAndParticlePreviewCoordinator.ExportParticlePreviewPng");
        };
        _particleExportUnityRequestedHandler = () =>
        {
            if (Volatile.Read(ref _disposed) != 0 || host.IsClosingOrClosed())
            {
                return;
            }
            AsyncTaskObserver.Observe(ExportActiveParticleSystemToUnityAsync(), "UiAndParticlePreviewCoordinator.ExportActiveParticleSystemToUnity");
        };
        _particleTargetOptionSelectedHandler = option =>
        {
            if (Volatile.Read(ref _disposed) != 0 || host.IsClosingOrClosed())
            {
                return;
            }
            AsyncTaskObserver.Observe(SwitchParticlePreviewTargetAsync(option), "UiAndParticlePreviewCoordinator.SwitchParticlePreviewTarget");
        };

        _particleVmPropertyChangedHandler = (_, e) =>
        {
            if (Volatile.Read(ref _disposed) != 0 || host.IsClosingOrClosed())
            {
                return;
            }
            if (e.PropertyName == nameof(ParticleSystemPreviewViewModel.IsPlaying))
            {
                if (particleVm.IsActive && particleVm.IsPlaying)
                {
                    host.StartParticleAnimationLoop();
                }
                else
                {
                    stopParticleLoop();
                }
            }
        };

        particleVm.FrameInvalidated += _particleFrameInvalidatedHandler;
        particleVm.CloseRequested += _particleCloseRequestedHandler;
        particleVm.ExportPngRequested += _particleExportPngRequestedHandler;
        particleVm.ExportUnityRequested += _particleExportUnityRequestedHandler;
        particleVm.TargetOptionSelected += _particleTargetOptionSelectedHandler;
        particleVm.PropertyChanged += _particleVmPropertyChangedHandler;
    }

    private void DetachViewModelHooks()
    {
        var uiVm = _attachedUiVm;
        _attachedUiVm = null;
        if (uiVm != null)
        {
            if (_uiFrameInvalidatedHandler != null) uiVm.FrameInvalidated -= _uiFrameInvalidatedHandler;
            if (_uiCloseRequestedHandler != null) uiVm.CloseRequested -= _uiCloseRequestedHandler;
            if (_uiExportPngRequestedHandler != null) uiVm.ExportPngRequested -= _uiExportPngRequestedHandler;
            if (_uiExportUnityRequestedHandler != null) uiVm.ExportUnityRequested -= _uiExportUnityRequestedHandler;
            if (_uiTargetOptionSelectedHandler != null) uiVm.TargetOptionSelected -= _uiTargetOptionSelectedHandler;
        }
        _uiFrameInvalidatedHandler = null;
        _uiCloseRequestedHandler = null;
        _uiExportPngRequestedHandler = null;
        _uiExportUnityRequestedHandler = null;
        _uiTargetOptionSelectedHandler = null;

        var particleVm = _attachedParticleVm;
        _attachedParticleVm = null;
        if (particleVm != null)
        {
            if (_particleFrameInvalidatedHandler != null) particleVm.FrameInvalidated -= _particleFrameInvalidatedHandler;
            if (_particleCloseRequestedHandler != null) particleVm.CloseRequested -= _particleCloseRequestedHandler;
            if (_particleExportPngRequestedHandler != null) particleVm.ExportPngRequested -= _particleExportPngRequestedHandler;
            if (_particleExportUnityRequestedHandler != null) particleVm.ExportUnityRequested -= _particleExportUnityRequestedHandler;
            if (_particleTargetOptionSelectedHandler != null) particleVm.TargetOptionSelected -= _particleTargetOptionSelectedHandler;
            if (_particleVmPropertyChangedHandler != null) particleVm.PropertyChanged -= _particleVmPropertyChangedHandler;
        }
        _particleFrameInvalidatedHandler = null;
        _particleCloseRequestedHandler = null;
        _particleExportPngRequestedHandler = null;
        _particleExportUnityRequestedHandler = null;
        _particleTargetOptionSelectedHandler = null;
        _particleVmPropertyChangedHandler = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopParticleRafLoop();
        DetachViewModelHooks();
        _activeUiRootGameObject = null;
        _activeUiTargets.Clear();
        _activeParticleRootGameObject = null;
        _activeParticleTargets.Clear();
        _missingUiParticleExternalPaths.Clear();
    }

    public void CloseUiPreview(Action? onClosedSurfaceUpdate = null)
    {
        var host = RequireHost();
        _activeUiRootGameObject = null;
        _activeUiTargets.Clear();
        host.GetUiCanvasPreview().Clear();
        onClosedSurfaceUpdate?.Invoke();
        host.StatusStripUpdate("Closed UI Canvas preview.");
    }

    public void CloseParticlePreview(Action? onClosedSurfaceUpdate = null)
    {
        var host = RequireHost();
        _activeParticleRootGameObject = null;
        _activeParticleTargets.Clear();
        host.GetParticleSystemPreview().Clear();
        onClosedSurfaceUpdate?.Invoke();
        host.StatusStripUpdate("Closed ParticleSystem preview.");
    }

    public void ClearAllState()
    {
        StopParticleRafLoop();
        _particleWasPlayingBeforeTabSwitch = false;
        _activeUiRootGameObject = null;
        _activeUiTargets.Clear();
        _activeParticleRootGameObject = null;
        _activeParticleTargets.Clear();
        _missingUiParticleExternalPaths.Clear();

        if (_host == null)
        {
            return;
        }

        var uiVm = _host.GetUiCanvasPreview();
        if (uiVm.IsActive || uiVm.Document != null)
        {
            uiVm.Clear();
        }

        var particleVm = _host.GetParticleSystemPreview();
        if (particleVm.IsActive || particleVm.Document != null)
        {
            particleVm.Clear();
        }
    }

    public bool IsParticleRafCurrent(long generation) =>
        _particleAnimationLoopActive
        && generation > 0L
        && Interlocked.Read(ref _particleRafGeneration) == generation;

    public bool BeginParticleRafLoop(out long generation)
    {
        _particleLastTickUtc = DateTime.UtcNow;
        var currentGen = Interlocked.Read(ref _particleRafGeneration);
        if (_particleAnimationLoopActive
            && currentGen > 0L
            && Interlocked.Read(ref _scheduledParticleRafGeneration) == currentGen)
        {
            generation = currentGen;
            return false;
        }

        generation = Interlocked.Increment(ref _particleRafGeneration);
        Interlocked.Exchange(ref _scheduledParticleRafGeneration, generation);
        _particleAnimationLoopActive = true;
        _particleLastFrameTimestamp = TimeSpan.Zero;
        return true;
    }

    public long StopParticleRafLoop()
    {
        _particleAnimationLoopActive = false;
        _particleLastFrameTimestamp = TimeSpan.Zero;
        Interlocked.Exchange(ref _scheduledParticleRafGeneration, 0L);
        return Interlocked.Increment(ref _particleRafGeneration);
    }

    public bool BeginParticleAnimationLoop(bool hasVSyncSurface)
    {
        _particleLastTickUtc = DateTime.UtcNow;
        if (!hasVSyncSurface)
        {
            return false;
        }

        return BeginParticleRafLoop(out _);
    }

    public void StopParticleAnimationLoop()
    {
        StopParticleRafLoop();
    }

    public void HandleFallbackTimerTick(bool isClosingOrClosed, Action stopLoop)
    {
        var particleVm = RequireHost().GetParticleSystemPreview();
        if (isClosingOrClosed || !particleVm.IsActive || !particleVm.IsPlaying)
        {
            stopLoop();
            return;
        }

        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _particleLastTickUtc).TotalSeconds, 0.0, 0.1);
        _particleLastTickUtc = now;
        particleVm.StepFrame(dt);
    }

    public bool HandleParticleAnimationFrame(TimeSpan frameTimestamp, bool isClosingOrClosed)
    {
        var particleVm = RequireHost().GetParticleSystemPreview();
        if (!_particleAnimationLoopActive || isClosingOrClosed || !particleVm.IsActive || !particleVm.IsPlaying)
        {
            StopParticleRafLoop();
            return false;
        }

        if (_particleLastFrameTimestamp != TimeSpan.Zero)
        {
            double dt = Math.Clamp((frameTimestamp - _particleLastFrameTimestamp).TotalSeconds, 0.0, 0.1);
            if (dt > 0.0)
            {
                particleVm.StepFrame(dt);
            }
        }

        _particleLastFrameTimestamp = frameTimestamp;
        return _particleAnimationLoopActive;
    }

    public bool HandleParticleAnimationFrame(long callbackGeneration, TimeSpan frameTimestamp, bool isClosingOrClosed)
    {
        if (!IsParticleRafCurrent(callbackGeneration))
        {
            Interlocked.CompareExchange(ref _scheduledParticleRafGeneration, 0L, callbackGeneration);
            return false;
        }

        Interlocked.CompareExchange(ref _scheduledParticleRafGeneration, 0L, callbackGeneration);
        var shouldContinue = HandleParticleAnimationFrame(frameTimestamp, isClosingOrClosed);
        if (!shouldContinue || !IsParticleRafCurrent(callbackGeneration))
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _scheduledParticleRafGeneration, callbackGeneration, 0L) == 0L;
    }

    public void MarkParticleAnimationLoopStopped()
    {
        StopParticleRafLoop();
    }

    public void SuspendForHiddenTab(Action stopParticleLoop)
    {
        var particleVm = RequireHost().GetParticleSystemPreview();
        _particleWasPlayingBeforeTabSwitch = particleVm.IsActive && particleVm.IsPlaying;
        StopParticleRafLoop();
        stopParticleLoop();
    }

    public void ResumeAfterHiddenTab(Action renderUiFrame, Action renderParticleFrame)
    {
        var host = RequireHost();
        if (host.GetUiCanvasPreview().IsActive)
        {
            host.HideStandardPreviewSurfacesForInteractivePanel();
            renderUiFrame();
        }
        else if (host.GetParticleSystemPreview().IsActive)
        {
            host.HideStandardPreviewSurfacesForInteractivePanel();
            if (_particleWasPlayingBeforeTabSwitch && host.GetParticleSystemPreview().IsPlaying)
            {
                host.StartParticleAnimationLoop();
            }

            renderParticleFrame();
        }
    }

    public void RecordParticleSuspendForHiddenTab(bool isPlaying)
    {
        _particleWasPlayingBeforeTabSwitch = isPlaying;
    }

    public bool ShouldResumeParticleLoopAfterHiddenTab(bool isPlaying) =>
        _particleWasPlayingBeforeTabSwitch && isPlaying;

    public static double ComputeUiCanvasZoomFactor(double wheelDeltaY) =>
        wheelDeltaY > 0 ? 1.15 : (1.0 / 1.15);

    public void ApplyUiCanvasWheelZoom(double wheelDeltaY, float pointerX, float pointerY, float viewportWidth, float viewportHeight)
    {
        RequireHost().GetUiCanvasPreview().ZoomAround(
            ComputeUiCanvasZoomFactor(wheelDeltaY),
            pointerX,
            pointerY,
            MathF.Max(1f, viewportWidth),
            MathF.Max(1f, viewportHeight));
    }

    public static string SanitizePngSnapshotFileName(string? rawTitle, string fallbackBaseName)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = string.Concat((rawTitle ?? fallbackBaseName)
            .Select(c => invalidChars.Contains(c) ? '_' : c)).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? fallbackBaseName : sanitized;
    }

    public async Task ExportUiCanvasPreviewPngAsync()
    {
        var host = RequireHost();
        var uiVm = host.GetUiCanvasPreview();
        if (!uiVm.IsActive)
        {
            return;
        }

        var bytes = await Task.Run(() => uiVm.RenderCurrentCanvasToPngBytes());
        if (bytes == null || bytes.Length == 0)
        {
            host.StatusStripUpdate("Unable to render UI Canvas PNG snapshot.");
            return;
        }

        await SavePreviewPngSnapshotAsync(uiVm.Title, "ui_preview", bytes);
    }

    public async Task ExportParticlePreviewPngAsync()
    {
        var host = RequireHost();
        var particleVm = host.GetParticleSystemPreview();
        if (!particleVm.IsActive)
        {
            return;
        }

        var bytes = await Task.Run(() => particleVm.RenderCurrentFrameToPngBytes(1280, 720));
        if (bytes == null || bytes.Length == 0)
        {
            host.StatusStripUpdate("Unable to render ParticleSystem PNG snapshot.");
            return;
        }

        await SavePreviewPngSnapshotAsync(particleVm.Title, "particles_preview", bytes);
    }

    private async Task SavePreviewPngSnapshotAsync(string rawTitle, string fallbackBaseName, byte[] pngBytes)
    {
        var host = RequireHost();
        try
        {
            var sanitized = SanitizePngSnapshotFileName(rawTitle, fallbackBaseName);
            var path = await host.GetDialogService().PickSaveFileAsync(new SaveFilePickerRequest(
                title: "Save Preview PNG",
                suggestedFileName: $"{sanitized}.png",
                defaultExtension: "png",
                fileTypeFilters: new[] { new FileTypeFilterSpec("PNG Image", "*.png") }));

            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            await File.WriteAllBytesAsync(path, pngBytes);
            host.StatusStripUpdate($"Saved preview PNG: {path}");
        }
        catch (Exception ex)
        {
            host.GetLogger().Log(LoggerEvent.Warning, $"Failed to save preview PNG: {ex.Message}");
            host.StatusStripUpdate($"Failed to save PNG: {ex.Message}");
        }
    }

    public Task ExportActiveUiCanvasToUnityAsync() =>
        ExportActivePreviewRootToUnityProjectAsync(
            _activeUiRootGameObject,
            _activeUiExportName,
            dialogTitle: "Select output folder for Unity UI Project & Prefab",
            label: "Unity UI Project");

    public Task ExportActiveParticleSystemToUnityAsync() =>
        ExportActivePreviewRootToUnityProjectAsync(
            _activeParticleRootGameObject,
            _activeParticleExportName,
            dialogTitle: "Select output folder for Unity ParticleSystem Project & Prefab",
            label: "Unity ParticleSystem Project");

    private async Task ExportActivePreviewRootToUnityProjectAsync(
        GameObject? rootGo,
        string exportName,
        string dialogTitle,
        string label)
    {
        var host = RequireHost();
        if (host.IsClosingOrClosed())
        {
            return;
        }

        if (rootGo == null)
        {
            host.StatusStripUpdate($"No active {label} root available to export.");
            return;
        }

        var outputRoot = await host.PickExportFolderDialogAsync(dialogTitle);
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        host.SaveExportFolder(outputRoot);

        string safeName = UnityProjectExporterService.SanitizeFileName(
            !string.IsNullOrWhiteSpace(rootGo.m_Name) ? rootGo.m_Name : exportName,
            "ExportedAsset");
        string projectOutputDir = Path.Combine(outputRoot, $"{safeName}_UnityProject");

        var ctsToken = host.GetExportState().BeginExport(
            ExportOperationMode.SplitObjects,
            100,
            projectOutputDir,
            $"Exporting '{safeName}' to Unity project...");
        host.StatusStripUpdate($"Exporting '{safeName}' to Unity project...");

        UnityProjectExportResult? result = null;
        try
        {
            await host.EnsureAssemblyLoaderReadyAsync(ctsToken);
            result = await Task.Run(
                () => RunUnityProjectExportCore(rootGo, safeName, projectOutputDir, ctsToken),
                ctsToken);
        }
        catch (OperationCanceledException)
        {
            result = new UnityProjectExportResult
            {
                Success = false,
                Status = ExportOutcomeStatus.Cancelled,
                OutputDirectory = projectOutputDir,
                SceneName = safeName,
                ErrorMessage = $"{label} export cancelled."
            };
        }
        catch (Exception ex)
        {
            host.GetLogger().Log(LoggerEvent.Error, $"{label} export failed: {ex.Message}");
            result = new UnityProjectExportResult
            {
                Success = false,
                Status = ExportOutcomeStatus.Failed,
                OutputDirectory = projectOutputDir,
                SceneName = safeName,
                ErrorMessage = ex.Message
            };
        }

        await host.CompleteUnityProjectExportUiAsync(result, projectOutputDir, label);
    }

    private UnityProjectExportResult RunUnityProjectExportCore(
        GameObject rootGo,
        string safeName,
        string projectOutputDir,
        CancellationToken ctsToken)
    {
        var host = RequireHost();
        var assetsManager = host.GetAssetsManager();

        using var exportMemoryScope = host.BeginSceneExportMemoryScope();
        using var lruSuspension = assetsManager.LazyLoading ? assetsManager.LruCache.SuspendEviction() : null;
        using var textureResolverScope = ModelConverter.PushTextureResolver(host.ResolveTextureForModelConverter);

        ctsToken.ThrowIfCancellationRequested();
        host.ReportSceneExportProgress(10, $"Preparing '{safeName}' hierarchy and assets...");

        UiAndParticleSceneLoader.MaterializeSubtreeOnly(
            rootGo,
            walkUpToCanvas: false,
            walkUpToParticleRoot: false,
            ctsToken);
        SceneGlbExportService.EnsureGameObjectComponentsLinked(rootGo);

        var (meshResolver, materialResolver) = host.CreateSceneExportResolvers();
        var unityOptions = new UnityProjectExportOptions
        {
            OutputDirectory = projectOutputDir,
            SceneName = safeName,
            UnityVersion = rootGo.assetsFile?.unityVersion,
            IncludeInactive = true,
            ExportMeshes = true,
            ExportTextures = true,
            ExportMaterials = true,
            ExportMonoBehaviours = true,
            ExportTerrains = false,
            ExportColliders = true,
            WriteManifest = true,
            MeshResolver = meshResolver,
            MaterialResolver = materialResolver,
            TextureResolver = host.ResolveTextureForModelConverter,
            ObjectResolver = ResolvePPtrObjectForUiOrParticles,
            MonoBehaviourFieldProvider = ReadMonoBehaviourFieldsSync,
            NativeObjectFieldProvider = ReadNativeObjectFieldsWithFallback,
            AssemblyLoader = host.GetAssemblyLoader()
        };

        return host.GetUnityProjectExporterService().ExportPrefabToUnityProject(
            rootGo,
            unityOptions,
            progressCallback: (pct, _, status) =>
            {
                var mappedPct = 15 + (int)(Math.Clamp(pct, 0, 100) * 0.85);
                host.ReportSceneExportProgress(mappedPct, status);
            },
            cancellationToken: ctsToken);
    }

    public Object? ResolvePPtrObjectForUiOrParticles(SerializedFile sourceFile, int fileId, long pathId)
    {
        if (sourceFile == null || pathId == 0)
        {
            return null;
        }

        if (fileId == 0)
        {
            return UiAndParticleSceneLoader.MaterializeSingleObject(sourceFile, pathId);
        }

        if (fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fileId - 1];
            if (ext != null)
            {
                return ResolveExternalPPtrObject(sourceFile, ext, pathId);
            }
        }

        return null;
    }

    private Object? ResolveExternalPPtrObject(SerializedFile sourceFile, FileIdentifier ext, long pathId)
    {
        var host = RequireHost();
        var assetsManager = host.GetAssetsManager();

        var extFile = UiAndParticleSceneLoader.ResolveExternalSerializedFileSameDirFirst(
            assetsManager,
            sourceFile,
            ext,
            _missingUiParticleExternalPaths,
            host.RemovePendingFileFromProgressiveQueue,
            CancellationToken.None);

        if (extFile != null)
        {
            return UiAndParticleSceneLoader.MaterializeSingleObject(extFile, pathId);
        }

        if (UiAndParticleSceneLoader.TryComputeStandaloneSiblingPath(sourceFile, ext) != null)
        {
            return null;
        }

        string? rawExtName = !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName;
        string? targetSfName = !string.IsNullOrWhiteSpace(rawExtName)
            ? Path.GetFileName(rawExtName.Replace('\\', '/'))
            : null;

        if (!string.IsNullOrWhiteSpace(targetSfName))
        {
            var resolvedByDisk = TryResolveBundleExternalFromDisk(assetsManager, targetSfName, pathId);
            if (resolvedByDisk != null)
            {
                return resolvedByDisk;
            }
        }

        var extItem = host.ResolveScene3DAssetItem(targetSfName, pathId, ClassIDType.UnknownType, null);
        return extItem != null ? extItem.Asset ?? host.ResolveAssetForPreview(extItem) : null;
    }

    private Object? TryResolveBundleExternalFromDisk(AssetsManager assetsManager, string targetSfName, long pathId)
    {
        var host = RequireHost();
        string? diskPath = host.ResolveSceneDependencyDiskPath(targetSfName);
        if (string.IsNullOrWhiteSpace(diskPath)
            || !File.Exists(diskPath)
            || _missingUiParticleExternalPaths.ContainsKey(diskPath))
        {
            return null;
        }

        var exactLoaded = UiAndParticleSceneLoader.FindLoadedSerializedFileByExactPath(
            assetsManager,
            diskPath,
            targetSfName);
        if (exactLoaded == null)
        {
            try
            {
                host.RemovePendingFileFromProgressiveQueue(diskPath);
                assetsManager.LoadFilesForPreview(new[] { diskPath }, CancellationToken.None, lazyBlockDecompression: assetsManager.LazyLoading);
            }
            catch
            {
                _missingUiParticleExternalPaths.TryAdd(diskPath, 1);
            }

            exactLoaded = UiAndParticleSceneLoader.FindLoadedSerializedFileByExactPath(
                assetsManager,
                diskPath,
                targetSfName);
        }

        return exactLoaded != null
            ? UiAndParticleSceneLoader.MaterializeSingleObject(exactLoaded, pathId)
            : null;
    }

    public OrderedDictionary? ReadNativeObjectFieldsWithFallback(Object obj)
    {
        if (obj == null)
        {
            return null;
        }

        var direct = obj.ToType();
        if (direct != null)
        {
            return direct;
        }

        var sf = obj.assetsFile;
        if (sf == null)
        {
            return null;
        }

        var assetsManager = RequireHost().GetAssetsManager();
        var store = assetsManager.TypeTreeStore;
        if (store != null && store.HasAnySchemas)
        {
            var st = obj.serializedType;
            var exact = store.GetExactTypeTree(st, sf.version, sf.buildType);
            if (exact != null)
            {
                try { return obj.ToType(exact); } catch { }
            }

            if (store.TryGetForType((int)obj.type, sf.version, st?.m_OldTypeHash, st?.m_ScriptID, out var fallbackTree) && fallbackTree != null)
            {
                try { return obj.ToType(fallbackTree); } catch { }
            }
        }

        return TryReadNativeFieldsFromLoadedFiles(assetsManager, obj, sf);
    }

    private static OrderedDictionary? TryReadNativeFieldsFromLoadedFiles(
        AssetsManager assetsManager,
        Object obj,
        SerializedFile sf)
    {
        SerializedFile[] loadedFiles;
        lock (assetsManager.loadLock)
        {
            loadedFiles = assetsManager.assetsFileList != null
                ? assetsManager.assetsFileList.ToArray()
                : Array.Empty<SerializedFile>();
        }

        if (loadedFiles.Length == 0 || sf.version is not { Length: >= 2 })
        {
            return null;
        }

        for (int i = 0; i < loadedFiles.Length; i++)
        {
            var other = loadedFiles[i];
            if (other == null || ReferenceEquals(other, sf) || other.m_Types == null)
            {
                continue;
            }

            if (other.version is not { Length: >= 2 } || other.version[0] != sf.version[0] || other.version[1] != sf.version[1])
            {
                continue;
            }

            for (int t = 0; t < other.m_Types.Count; t++)
            {
                var cand = other.m_Types[t];
                if (cand.classID == (int)obj.type && cand.m_Type?.m_Nodes is { Count: > 0 })
                {
                    try { return obj.ToType(cand.m_Type); } catch { }
                }
            }
        }

        return null;
    }

    public OrderedDictionary? ReadMonoBehaviourFieldsSync(MonoBehaviour mb)
    {
        if (mb == null)
        {
            return null;
        }

        var direct = mb.ToType();
        if (direct != null)
        {
            return direct;
        }

        var assemblyLoader = RequireHost().GetAssemblyLoader();
        if (!assemblyLoader.Loaded)
        {
            return null;
        }

        try
        {
            MonoScript? resolvedScript = null;
            if (mb.m_Script != null && !mb.m_Script.IsNull && mb.assetsFile != null)
            {
                resolvedScript = ResolvePPtrObjectForUiOrParticles(
                    mb.assetsFile,
                    mb.m_Script.m_FileID,
                    mb.m_Script.m_PathID) as MonoScript;
            }

            var tt = resolvedScript != null
                ? mb.ConvertToTypeTree(resolvedScript, assemblyLoader)
                : mb.ConvertToTypeTree(assemblyLoader);
            if (tt != null)
            {
                return mb.ToType(tt);
            }
        }
        catch
        {
        }

        return null;
    }

    public UiAssetResolver CreateUiAssetResolver() => new(
        ResolvePPtrObject: ResolvePPtrObjectForUiOrParticles,
        ReadMonoBehaviourFields: ReadMonoBehaviourFieldsSync,
        ReadObjectFields: ReadNativeObjectFieldsWithFallback);

    public ParticleAssetResolver CreateParticleAssetResolver()
    {
        var assetsManager = RequireHost().GetAssetsManager();
        SerializedFile[] loadedSnapshot;
        lock (assetsManager.loadLock)
        {
            loadedSnapshot = assetsManager.assetsFileList != null
                ? assetsManager.assetsFileList.ToArray()
                : Array.Empty<SerializedFile>();
        }

        return new ParticleAssetResolver
        {
            ResolvePPtrObject = ResolvePPtrObjectForUiOrParticles,
            ReadObjectFields = ReadNativeObjectFieldsWithFallback,
            ExternalTypeTreeStore = assetsManager.TypeTreeStore,
            LoadedFiles = loadedSnapshot
        };
    }

    public bool TryStartUiMonoBehaviourPreview(AssetItem assetItem, MonoBehaviour monoBehaviour)
    {
        if (monoBehaviour == null)
        {
            return false;
        }

        string? scriptName = null;
        if (monoBehaviour.m_Script != null && !monoBehaviour.m_Script.IsNull)
        {
            var resolvedScript = ResolvePPtrObjectForUiOrParticles(
                monoBehaviour.assetsFile,
                monoBehaviour.m_Script.m_FileID,
                monoBehaviour.m_Script.m_PathID) as MonoScript;
            scriptName = resolvedScript?.m_ClassName;
        }

        if (string.IsNullOrWhiteSpace(scriptName)
            || TmpFontPreviewService.IsTmpFontScriptName(scriptName)
            || !IsVisualUiMonoBehaviourScriptName(scriptName))
        {
            return false;
        }

        PreviewUiObjectAsync(assetItem, monoBehaviour);
        return true;
    }

    public static bool IsVisualUiMonoBehaviourScriptName(string scriptName)
    {
        var trimmed = scriptName.Trim();
        int dot = trimmed.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < trimmed.Length)
        {
            trimmed = trimmed.Substring(dot + 1);
        }

        return trimmed.Equals("Image", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("RawImage", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Text", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TextMeshProUGUI", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TextMeshPro", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TMP_Text", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("CanvasScaler", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Mask", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("RectMask2D", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("HorizontalLayoutGroup", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("VerticalLayoutGroup", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("GridLayoutGroup", StringComparison.OrdinalIgnoreCase);
    }

    public void PreviewUiObjectAsync(AssetItem assetItem, Object asset)
    {
        var host = RequireHost();
        var (token, requestId, previewVersion) = host.BeginAsyncPreviewRequest();
        var session = host.GetPreviewSession();
        session.ClearGameObjectInspector();
        session.ClearMonoBehaviourTree();
        session.ActivateSurface(
            PreviewSurfaceKind.UiCanvas,
            assetItem,
            isLoading: true,
            loadingStatusText: $"Loading UI Canvas preview: {assetItem.Name}...");
        host.StatusStripUpdate($"Loading UI Canvas preview: {assetItem.Name}...");

        _ = Task.Run(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await host.EnsureAssemblyLoaderReadyAsync(token);
                token.ThrowIfCancellationRequested();

                var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    asset,
                    walkUpToCanvas: true,
                    walkUpToParticleRoot: false,
                    token);

                var resolver = CreateUiAssetResolver();
                var doc = rootGo != null
                    ? UiCanvasPreviewBuilder.BuildFromGameObject(rootGo, resolver, token)
                    : UiCanvasPreviewBuilder.BuildFromObject(asset, resolver, token);
                token.ThrowIfCancellationRequested();

                host.PostToUi(() => ApplyUiObjectPreviewOnUiThread(assetItem, rootGo, doc, requestId, previewVersion, token));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                host.GetLogger().Log(LoggerEvent.Warning, $"UI Canvas preview failed for {assetItem.Name}: {ex.Message}");
                host.PostToUi(() =>
                {
                    if (!host.IsClosingOrClosed() && host.IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        host.PreviewDefaultDumpAsync(assetItem, asset, string.Empty);
                        host.StatusStripUpdate($"UI preview fallback to dump: {ex.Message}");
                    }
                });
            }
        }, token);
    }

    private void ApplyUiObjectPreviewOnUiThread(
        AssetItem assetItem,
        GameObject? rootGo,
        UiPreviewDocument doc,
        long requestId,
        long previewVersion,
        CancellationToken token)
    {
        var host = RequireHost();
        if (host.IsClosingOrClosed() || !host.IsPreviewRequestCurrent(requestId, previewVersion, token))
        {
            doc.Dispose();
            return;
        }

        host.ClearScene3DAndLive2DPreviewState();
        var session = host.GetPreviewSession();
        session.ClearGameObjectInspector();
        session.ClearMonoBehaviourTree();
        session.ActivateSurface(PreviewSurfaceKind.UiCanvas, assetItem, isLoading: false);
        host.HideStandardPreviewSurfacesForInteractivePanel();

        CommitSingleUiPreviewDocument(rootGo, doc, assetItem.Name);
    }

    public void PreviewParticleObjectAsync(AssetItem assetItem, Object asset)
    {
        var host = RequireHost();
        var (token, requestId, previewVersion) = host.BeginAsyncPreviewRequest();
        var session = host.GetPreviewSession();
        session.ClearGameObjectInspector();
        session.ClearMonoBehaviourTree();
        session.ActivateSurface(
            PreviewSurfaceKind.ParticleSystem,
            assetItem,
            isLoading: true,
            loadingStatusText: $"Loading ParticleSystem preview: {assetItem.Name}...");
        host.StatusStripUpdate($"Loading ParticleSystem preview: {assetItem.Name}...");

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    asset,
                    walkUpToCanvas: false,
                    walkUpToParticleRoot: true,
                    token);

                var resolver = CreateParticleAssetResolver();
                var doc = rootGo != null
                    ? ParticleSystemPreviewBuilder.BuildFromObject(rootGo, resolver)
                    : ParticleSystemPreviewBuilder.BuildFromObject(asset, resolver);
                token.ThrowIfCancellationRequested();

                host.PostToUi(() => ApplyParticleObjectPreviewOnUiThread(assetItem, asset, rootGo, doc, requestId, previewVersion, token));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                host.GetLogger().Log(LoggerEvent.Warning, $"ParticleSystem preview failed for {assetItem.Name}: {ex.Message}");
                host.PostToUi(() =>
                {
                    if (!host.IsClosingOrClosed() && host.IsPreviewRequestCurrent(requestId, previewVersion, token))
                    {
                        host.PreviewDefaultDumpAsync(assetItem, asset, string.Empty);
                        host.StatusStripUpdate($"ParticleSystem preview fallback to dump: {ex.Message}");
                    }
                });
            }
        }, token);
    }

    private void ApplyParticleObjectPreviewOnUiThread(
        AssetItem assetItem,
        Object asset,
        GameObject? rootGo,
        ParticleEffectDocument? doc,
        long requestId,
        long previewVersion,
        CancellationToken token)
    {
        var host = RequireHost();
        if (host.IsClosingOrClosed() || !host.IsPreviewRequestCurrent(requestId, previewVersion, token))
        {
            doc?.Dispose();
            return;
        }

        if (doc == null || doc.Emitters.Count == 0)
        {
            doc?.Dispose();
            host.PreviewDefaultDumpAsync(assetItem, asset, string.Empty);
            host.StatusStripUpdate($"ParticleSystem has no active emitters: {assetItem.Name}");
            return;
        }

        host.ClearScene3DAndLive2DPreviewState();
        var session = host.GetPreviewSession();
        session.ClearGameObjectInspector();
        session.ClearMonoBehaviourTree();
        session.ActivateSurface(PreviewSurfaceKind.ParticleSystem, assetItem, isLoading: false);
        host.HideStandardPreviewSurfacesForInteractivePanel();

        CommitSingleParticlePreviewDocument(rootGo, doc, assetItem.Name);
        host.StartParticleAnimationLoop();
    }

    public async Task<SceneUiPreviewPreparationResult?> PrepareSceneHierarchyUiPreviewAsync(
        GameObjectNode? selectedNode,
        GameObjectNode? treeSelectedNode)
    {
        var host = RequireHost();
        if (host.IsClosingOrClosed())
        {
            return null;
        }

        if (!await host.ConfirmLeaveScene3DSessionAsync() || host.IsClosingOrClosed())
        {
            return null;
        }

        var targetNode = ResolveActionableSceneHierarchyNode(selectedNode, treeSelectedNode);
        if (targetNode == null)
        {
            host.StatusStripUpdate("Select a Canvas or UI GameObject in Scene Hierarchy first.");
            return null;
        }

        var (token, requestId, previewVersion) = host.BeginAsyncPreviewRequest();
        host.PrioritizeUserInteraction(host.UserPreviewPriorityMilliseconds);
        host.StatusStripUpdate($"Loading UI Canvas preview for '{targetNode.Name}'...");

        try
        {
            await host.EnsureAssemblyLoaderReadyAsync(token);
            var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);
            var buildResult = await Task.Run(
                () => BuildSceneHierarchyUiDocument(targetNode, sceneRoot, token),
                token);

            if (host.IsClosingOrClosed() || !host.IsPreviewRequestCurrent(requestId, previewVersion, token))
            {
                buildResult.Document?.Dispose();
                return null;
            }

            if (buildResult.Document == null)
            {
                host.StatusStripUpdate($"No UI Canvas or RectTransform found under '{targetNode.Name}'.");
                await host.GetDialogService().ShowMessageAsync(
                    "UI Canvas Preview",
                    $"No UI Canvas or RectTransform was found in '{targetNode.Name}'.");
                return null;
            }

            return new SceneUiPreviewPreparationResult(
                buildResult.Document,
                buildResult.RootGo,
                buildResult.Targets,
                buildResult.SelectedIndex,
                targetNode.Name);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            host.GetLogger().Log(LoggerEvent.Warning, $"Scene UI preview failed for '{targetNode.Name}': {ex.Message}");
            host.StatusStripUpdate($"UI preview failed: {ex.Message}");
            return null;
        }
    }

    private (UiPreviewDocument? Document, GameObject? RootGo, List<UiOrParticleTargetDescriptor> Targets, int SelectedIndex)
        BuildSceneHierarchyUiDocument(GameObjectNode targetNode, GameObjectNode? sceneRoot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var directGo = TryHydrateSceneNodeGameObjectLightweight(targetNode, sceneRoot, token);
        if (directGo != null && !targetNode.IsLazySceneRoot && !ReferenceEquals(targetNode, sceneRoot))
        {
            var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                directGo,
                walkUpToCanvas: true,
                walkUpToParticleRoot: false,
                token);

            if (rootGo != null && UiCanvasPreviewBuilder.CanPreviewAsUi(rootGo))
            {
                var doc = UiCanvasPreviewBuilder.BuildFromGameObject(rootGo, CreateUiAssetResolver(), token);
                return (doc, rootGo, new List<UiOrParticleTargetDescriptor>(), 0);
            }
        }

        var sceneFiles = EnsureSceneFilesLoadedLightweight(targetNode, sceneRoot, token);
        var targets = UiAndParticleSceneLoader.DiscoverUiTargets(sceneFiles, token);
        if (targets.Count == 0)
        {
            return (null, null, targets, 0);
        }

        var best = targets[0];
        var seed = UiAndParticleSceneLoader.MaterializeSingleObject(best.SourceFile, best.GameObjectPathId);
        var materializedRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
            seed,
            walkUpToCanvas: true,
            walkUpToParticleRoot: false,
            token);
        if (materializedRoot == null)
        {
            return (null, null, targets, 0);
        }

        var builtDoc = UiCanvasPreviewBuilder.BuildFromGameObject(materializedRoot, CreateUiAssetResolver(), token);
        return (builtDoc, materializedRoot, targets, 0);
    }

    public void CommitSceneHierarchyUiPreview(SceneUiPreviewPreparationResult prepared)
    {
        var host = RequireHost();
        bool documentLoaded = false;
        try
        {
            var uiVm = host.GetUiCanvasPreview();
            _activeUiRootGameObject = prepared.RootGameObject;
            _activeUiExportName = !string.IsNullOrWhiteSpace(prepared.RootGameObject?.m_Name)
                ? prepared.RootGameObject.m_Name
                : prepared.TargetNodeName;
            _activeUiTargets = prepared.Targets;
            var uiOptions = prepared.Targets
                .Select(static t => new UiPreviewTargetOption(t.Label, t.GameObjectPathId, t.SourceFileKey))
                .ToList();
            uiVm.SetTargetOptions(uiOptions, prepared.SelectedIndex);
            uiVm.LoadDocument(prepared.Document);
            documentLoaded = true;
            host.StatusStripUpdate($"UI Preview: {prepared.Document.Title} ({uiVm.StatusSummary})");
        }
        catch (Exception ex)
        {
            if (!documentLoaded)
            {
                prepared.Document.Dispose();
            }

            host.GetLogger().Log(LoggerEvent.Warning, $"Scene UI preview failed for '{prepared.TargetNodeName}': {ex.Message}");
            host.StatusStripUpdate($"UI preview failed: {ex.Message}");
        }
    }

    public async Task<SceneParticlePreviewPreparationResult?> PrepareSceneHierarchyParticlePreviewAsync(
        GameObjectNode? selectedNode,
        GameObjectNode? treeSelectedNode)
    {
        var host = RequireHost();
        if (host.IsClosingOrClosed())
        {
            return null;
        }

        if (!await host.ConfirmLeaveScene3DSessionAsync() || host.IsClosingOrClosed())
        {
            return null;
        }

        var targetNode = ResolveActionableSceneHierarchyNode(selectedNode, treeSelectedNode);
        if (targetNode == null)
        {
            host.StatusStripUpdate("Select a ParticleSystem GameObject or Scene node in Scene Hierarchy first.");
            return null;
        }

        var (token, requestId, previewVersion) = host.BeginAsyncPreviewRequest();
        host.PrioritizeUserInteraction(host.UserPreviewPriorityMilliseconds);
        host.StatusStripUpdate($"Loading ParticleSystem preview for '{targetNode.Name}'...");

        try
        {
            var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);
            var buildResult = await Task.Run(
                () => BuildSceneHierarchyParticleDocument(targetNode, sceneRoot, token),
                token);

            if (host.IsClosingOrClosed() || !host.IsPreviewRequestCurrent(requestId, previewVersion, token))
            {
                buildResult.Document?.Dispose();
                return null;
            }

            if (buildResult.Document == null || buildResult.Document.Emitters.Count == 0)
            {
                buildResult.Document?.Dispose();
                host.StatusStripUpdate($"No ParticleSystem found under '{targetNode.Name}'.");
                await host.GetDialogService().ShowMessageAsync(
                    "ParticleSystem Preview",
                    $"No ParticleSystem component was found in '{targetNode.Name}'.");
                return null;
            }

            return new SceneParticlePreviewPreparationResult(
                buildResult.Document,
                buildResult.RootGo,
                buildResult.Targets,
                buildResult.SelectedIndex,
                targetNode.Name);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            host.GetLogger().Log(LoggerEvent.Warning, $"Scene ParticleSystem preview failed for '{targetNode.Name}': {ex.Message}");
            host.StatusStripUpdate($"ParticleSystem preview failed: {ex.Message}");
            return null;
        }
    }

    private (ParticleEffectDocument? Document, GameObject? RootGo, List<UiOrParticleTargetDescriptor> Targets, int SelectedIndex)
        BuildSceneHierarchyParticleDocument(GameObjectNode targetNode, GameObjectNode? sceneRoot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var directGo = TryHydrateSceneNodeGameObjectLightweight(targetNode, sceneRoot, token);
        if (directGo != null && !targetNode.IsLazySceneRoot && !ReferenceEquals(targetNode, sceneRoot))
        {
            var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                directGo,
                walkUpToCanvas: false,
                walkUpToParticleRoot: true,
                token);

            var resolver = CreateParticleAssetResolver();
            if (rootGo != null && ParticleSystemPreviewBuilder.CanPreviewObject(rootGo, resolver))
            {
                var doc = ParticleSystemPreviewBuilder.BuildFromObject(rootGo, resolver);
                if (doc != null && doc.Emitters.Count > 0)
                {
                    return (doc, rootGo, new List<UiOrParticleTargetDescriptor>(), 0);
                }

                doc?.Dispose();
            }
        }

        var sceneFiles = EnsureSceneFilesLoadedLightweight(targetNode, sceneRoot, token);
        var targets = UiAndParticleSceneLoader.DiscoverParticleTargets(sceneFiles, token);
        if (targets.Count == 0)
        {
            return (null, null, targets, 0);
        }

        var particleResolver = CreateParticleAssetResolver();
        for (int i = 0; i < targets.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var cand = targets[i];
            var seed = UiAndParticleSceneLoader.MaterializeSingleObject(cand.SourceFile, cand.GameObjectPathId);
            var materializedRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                seed,
                walkUpToCanvas: false,
                walkUpToParticleRoot: true,
                token);
            if (materializedRoot == null)
            {
                continue;
            }

            var builtDoc = ParticleSystemPreviewBuilder.BuildFromObject(materializedRoot, particleResolver);
            if (builtDoc != null && builtDoc.Emitters.Count > 0)
            {
                return (builtDoc, materializedRoot, targets, i);
            }

            builtDoc?.Dispose();
        }

        return (null, null, targets, 0);
    }

    public void CommitSceneHierarchyParticlePreview(SceneParticlePreviewPreparationResult prepared)
    {
        var host = RequireHost();
        bool documentLoaded = false;
        try
        {
            var particleVm = host.GetParticleSystemPreview();
            _activeParticleRootGameObject = prepared.RootGameObject;
            _activeParticleExportName = !string.IsNullOrWhiteSpace(prepared.RootGameObject?.m_Name)
                ? prepared.RootGameObject.m_Name
                : prepared.TargetNodeName;
            _activeParticleTargets = prepared.Targets;
            var fxOptions = prepared.Targets
                .Select(static t => new ParticlePreviewTargetOption(t.Label, t.GameObjectPathId, t.SourceFileKey))
                .ToList();
            particleVm.SetTargetOptions(fxOptions, prepared.SelectedIndex);
            particleVm.LoadDocument(prepared.Document);
            documentLoaded = true;
            host.StartParticleAnimationLoop();
            host.StatusStripUpdate($"ParticleSystem Preview: {prepared.Document.Title} ({particleVm.StatusSummary})");
        }
        catch (Exception ex)
        {
            if (!documentLoaded)
            {
                prepared.Document.Dispose();
            }

            host.GetLogger().Log(LoggerEvent.Warning, $"Scene ParticleSystem preview failed for '{prepared.TargetNodeName}': {ex.Message}");
            host.StatusStripUpdate($"ParticleSystem preview failed: {ex.Message}");
        }
    }

    public async Task SwitchUiPreviewTargetAsync(UiPreviewTargetOption? option)
    {
        var host = RequireHost();
        if (host.IsClosingOrClosed() || option == null)
        {
            return;
        }

        var descriptor = _activeUiTargets.FirstOrDefault(t =>
            t.GameObjectPathId == option.PathId
            && string.Equals(t.SourceFileKey, option.SourceFileKey, StringComparison.OrdinalIgnoreCase));
        if (descriptor == null)
        {
            return;
        }

        var (token, requestId, previewVersion) = host.BeginAsyncPreviewRequest();
        host.StatusStripUpdate($"Switching UI Canvas to '{option.Label}'...");

        try
        {
            await host.EnsureAssemblyLoaderReadyAsync(token);

            var result = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var seed = UiAndParticleSceneLoader.MaterializeSingleObject(descriptor.SourceFile, descriptor.GameObjectPathId);
                var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    seed,
                    walkUpToCanvas: true,
                    walkUpToParticleRoot: false,
                    token);
                if (rootGo == null)
                {
                    return (Document: (UiPreviewDocument?)null, RootGo: (GameObject?)null);
                }

                var doc = UiCanvasPreviewBuilder.BuildFromGameObject(rootGo, CreateUiAssetResolver(), token);
                return (Document: (UiPreviewDocument?)doc, RootGo: rootGo);
            }, token);

            if (host.IsClosingOrClosed() || !host.IsPreviewRequestCurrent(requestId, previewVersion, token))
            {
                result.Document?.Dispose();
                return;
            }

            if (result.Document != null)
            {
                var uiVm = host.GetUiCanvasPreview();
                _activeUiRootGameObject = result.RootGo;
                _activeUiExportName = !string.IsNullOrWhiteSpace(result.RootGo?.m_Name) ? result.RootGo.m_Name : option.Label;
                uiVm.LoadDocument(result.Document);
                host.StatusStripUpdate($"UI Preview: {result.Document.Title} ({uiVm.StatusSummary})");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            host.GetLogger().Log(LoggerEvent.Warning, $"Failed to switch UI Canvas target '{option.Label}': {ex.Message}");
            host.StatusStripUpdate($"UI switch failed: {ex.Message}");
        }
    }

    public async Task SwitchParticlePreviewTargetAsync(ParticlePreviewTargetOption? option)
    {
        var host = RequireHost();
        if (host.IsClosingOrClosed() || option == null)
        {
            return;
        }

        var descriptor = _activeParticleTargets.FirstOrDefault(t =>
            t.GameObjectPathId == option.PathId
            && string.Equals(t.SourceFileKey, option.SourceFileKey, StringComparison.OrdinalIgnoreCase));
        if (descriptor == null)
        {
            return;
        }

        var (token, requestId, previewVersion) = host.BeginAsyncPreviewRequest();
        host.StatusStripUpdate($"Switching ParticleSystem to '{option.Label}'...");

        try
        {
            var result = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var seed = UiAndParticleSceneLoader.MaterializeSingleObject(descriptor.SourceFile, descriptor.GameObjectPathId);
                var rootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                    seed,
                    walkUpToCanvas: false,
                    walkUpToParticleRoot: true,
                    token);
                if (rootGo == null)
                {
                    return (Document: (ParticleEffectDocument?)null, RootGo: (GameObject?)null);
                }

                var doc = ParticleSystemPreviewBuilder.BuildFromObject(rootGo, CreateParticleAssetResolver());
                return (Document: (ParticleEffectDocument?)doc, RootGo: rootGo);
            }, token);

            if (host.IsClosingOrClosed() || !host.IsPreviewRequestCurrent(requestId, previewVersion, token))
            {
                result.Document?.Dispose();
                return;
            }

            if (result.Document != null && result.Document.Emitters.Count > 0)
            {
                var particleVm = host.GetParticleSystemPreview();
                _activeParticleRootGameObject = result.RootGo;
                _activeParticleExportName = !string.IsNullOrWhiteSpace(result.RootGo?.m_Name) ? result.RootGo.m_Name : option.Label;
                particleVm.LoadDocument(result.Document);
                host.StartParticleAnimationLoop();
                host.StatusStripUpdate($"ParticleSystem Preview: {result.Document.Title} ({particleVm.StatusSummary})");
            }
            else
            {
                result.Document?.Dispose();
                host.StatusStripUpdate($"No active emitters found in '{option.Label}'.");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            host.GetLogger().Log(LoggerEvent.Warning, $"Failed to switch ParticleSystem target '{option.Label}': {ex.Message}");
            host.StatusStripUpdate($"ParticleSystem switch failed: {ex.Message}");
        }
    }

    public bool CanPossiblyPreviewNonMesh(GameObject rootGo, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var particleRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
            rootGo,
            walkUpToCanvas: false,
            walkUpToParticleRoot: true,
            token) ?? rootGo;

        if (ParticleSystemPreviewBuilder.CanPreviewObject(particleRoot, CreateParticleAssetResolver()))
        {
            return true;
        }

        var uiRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
            rootGo,
            walkUpToCanvas: true,
            walkUpToParticleRoot: false,
            token) ?? rootGo;

        return UiCanvasPreviewBuilder.CanPreviewAsUi(uiRoot);
    }

    public NonMeshPreviewPreparationResult TryPrepareNonMeshPreview(GameObject rootGo, CancellationToken token)
        => TryPrepareNonMeshPreviewAsync(rootGo, token).GetAwaiter().GetResult();

    public async Task<NonMeshPreviewPreparationResult> TryPrepareNonMeshPreviewAsync(GameObject rootGo, CancellationToken token)
    {
        var host = RequireHost();
        token.ThrowIfCancellationRequested();

        var particleRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
            rootGo,
            walkUpToCanvas: false,
            walkUpToParticleRoot: true,
            token) ?? rootGo;

        var particleResolver = CreateParticleAssetResolver();
        if (ParticleSystemPreviewBuilder.CanPreviewObject(particleRoot, particleResolver))
        {
            var particleDoc = ParticleSystemPreviewBuilder.BuildFromObject(particleRoot, particleResolver);
            if (particleDoc != null && particleDoc.Emitters.Count > 0)
            {
                return new NonMeshPreviewPreparationResult(particleDoc, particleRoot, null, null);
            }

            particleDoc?.Dispose();
        }

        var uiRoot = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
            rootGo,
            walkUpToCanvas: true,
            walkUpToParticleRoot: false,
            token) ?? rootGo;

        if (UiCanvasPreviewBuilder.CanPreviewAsUi(uiRoot))
        {
            if (!host.GetAssemblyLoader().Loaded)
            {
                try
                {
                    await host.EnsureAssemblyLoaderReadyAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    host.GetLogger().Log(LoggerEvent.Warning, $"Failed to initialize assembly loader for UI preview: {ex.Message}");
                }
            }

            var uiDoc = UiCanvasPreviewBuilder.BuildFromGameObject(uiRoot, CreateUiAssetResolver(), token);
            if (uiDoc.TotalNodeCount > 0)
            {
                return new NonMeshPreviewPreparationResult(null, null, uiDoc, uiRoot);
            }

            uiDoc.Dispose();
        }

        return NonMeshPreviewPreparationResult.Empty;
    }

    public void CommitNonMeshParticlePreview(GameObject particleRoot, ParticleEffectDocument particleDoc, string fallbackName)
    {
        CommitSingleParticlePreviewDocument(particleRoot, particleDoc, fallbackName);
    }

    public void CommitNonMeshUiPreview(GameObject uiRoot, UiPreviewDocument uiDoc, string fallbackName)
    {
        CommitSingleUiPreviewDocument(uiRoot, uiDoc, fallbackName);
    }

    private void CommitSingleUiPreviewDocument(GameObject? rootGo, UiPreviewDocument doc, string fallbackName)
    {
        var host = RequireHost();
        var uiVm = host.GetUiCanvasPreview();
        _activeUiRootGameObject = rootGo;
        _activeUiExportName = !string.IsNullOrWhiteSpace(rootGo?.m_Name) ? rootGo.m_Name : fallbackName;
        _activeUiTargets.Clear();
        uiVm.SetTargetOptions(Array.Empty<UiPreviewTargetOption>());
        try
        {
            uiVm.LoadDocument(doc);
        }
        catch
        {
            doc.Dispose();
            throw;
        }
        host.StatusStripUpdate($"UI Preview: {doc.Title} ({uiVm.StatusSummary})");
    }

    private void CommitSingleParticlePreviewDocument(GameObject? rootGo, ParticleEffectDocument doc, string fallbackName)
    {
        var host = RequireHost();
        var particleVm = host.GetParticleSystemPreview();
        _activeParticleRootGameObject = rootGo;
        _activeParticleExportName = !string.IsNullOrWhiteSpace(rootGo?.m_Name) ? rootGo.m_Name : fallbackName;
        _activeParticleTargets.Clear();
        particleVm.SetTargetOptions(Array.Empty<ParticlePreviewTargetOption>());
        try
        {
            particleVm.LoadDocument(doc);
        }
        catch
        {
            doc.Dispose();
            throw;
        }
        host.StatusStripUpdate($"ParticleSystem Preview: {doc.Title} ({particleVm.StatusSummary})");
    }

    public GameObjectNode? ResolveActionableSceneHierarchyNode(GameObjectNode? selectedNode, GameObjectNode? treeSelectedNode)
    {
        var node = selectedNode ?? treeSelectedNode ?? RequireHost().GetSceneHierarchy().SelectedNode;
        while (node != null && node.IsPlaceholder)
        {
            node = node.Parent;
        }

        return node;
    }

    private GameObject? TryHydrateSceneNodeGameObjectLightweight(
        GameObjectNode node,
        GameObjectNode? sceneRoot,
        CancellationToken token)
    {
        if (node.GameObject != null)
        {
            return node.GameObject;
        }

        if (node.CachedGameObjectPathId == 0)
        {
            return null;
        }

        var sceneFiles = EnsureSceneFilesLoadedLightweight(node, sceneRoot, token);
        for (int i = 0; i < sceneFiles.Count; i++)
        {
            var sf = sceneFiles[i];
            if (!string.IsNullOrWhiteSpace(node.CachedSerializedFileName)
                && !string.Equals(sf.fileName, node.CachedSerializedFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (UiAndParticleSceneLoader.MaterializeSingleObject(sf, node.CachedGameObjectPathId) is GameObject go)
            {
                return go;
            }
        }

        var host = RequireHost();
        return SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
            host.GetAssetsManager(),
            node,
            resolveSourcePathByFileName: host.ResolveSceneDependencyDiskPath,
            beforeLoadFile: host.RemovePendingFileFromProgressiveQueue,
            cancellationToken: token);
    }

    private List<SerializedFile> EnsureSceneFilesLoadedLightweight(
        GameObjectNode node,
        GameObjectNode? sceneRoot,
        CancellationToken token)
    {
        var host = RequireHost();
        var assetsManager = host.GetAssetsManager();
        var files = new List<SerializedFile>();
        var seen = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

        if (node.GameObject?.assetsFile != null && seen.Add(node.GameObject.assetsFile))
        {
            files.Add(node.GameObject.assetsFile);
        }

        var desc = sceneRoot?.LazyScene ?? node.LazyScene;
        if (desc != null)
        {
            EnsureExactSerializedFileLoaded(assetsManager, desc.OriginalPath, desc.SerializedFileName, host.RemovePendingFileFromProgressiveQueue, seen, files, token);
            if (desc.CompanionStageFiles != null)
            {
                for (int c = 0; c < desc.CompanionStageFiles.Count; c++)
                {
                    var comp = desc.CompanionStageFiles[c];
                    EnsureExactSerializedFileLoaded(assetsManager, comp.OriginalPath, comp.SerializedFileName, host.RemovePendingFileFromProgressiveQueue, seen, files, token);
                }
            }
        }

        if (files.Count == 0 && !string.IsNullOrWhiteSpace(node.CachedSerializedFileName))
        {
            var resolvedDiskPath = host.ResolveSceneDependencyDiskPath(node.CachedSerializedFileName);
            EnsureExactSerializedFileLoaded(
                assetsManager,
                resolvedDiskPath,
                node.CachedSerializedFileName,
                host.RemovePendingFileFromProgressiveQueue,
                seen,
                files,
                token,
                node.LazyScene?.OriginalPath ?? node.GameObject?.assetsFile?.originalPath);
        }

        return files;
    }

    private static void EnsureExactSerializedFileLoaded(
        AssetsManager assetsManager,
        string? originalPath,
        string? serializedFileName,
        Action<string> removePendingFile,
        HashSet<SerializedFile> seen,
        List<SerializedFile> files,
        CancellationToken token,
        string? referrerOriginalPath = null)
    {
        token.ThrowIfCancellationRequested();

        var loaded = UiAndParticleSceneLoader.FindLoadedSerializedFileByExactPath(
            assetsManager,
            originalPath,
            serializedFileName);
        if (loaded != null)
        {
            if (seen.Add(loaded))
            {
                files.Add(loaded);
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(originalPath) && File.Exists(originalPath))
        {
            try
            {
                removePendingFile(originalPath);
                assetsManager.LoadFilesForPreview(new[] { originalPath }, token, lazyBlockDecompression: assetsManager.LazyLoading);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }

            loaded = UiAndParticleSceneLoader.FindLoadedSerializedFileByExactPath(
                assetsManager,
                originalPath,
                serializedFileName);
            if (loaded != null)
            {
                if (seen.Add(loaded))
                {
                    files.Add(loaded);
                }
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(serializedFileName) && string.IsNullOrWhiteSpace(originalPath))
        {
            SerializedFile? byName = null;
            if (!string.IsNullOrEmpty(referrerOriginalPath))
            {
                var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                lock (assetsManager.loadLock)
                {
                    foreach (var candidate in assetsManager.assetsFileList)
                    {
                        if (candidate == null
                            || !string.Equals(candidate.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase)
                            || !UnityPlayerScope.IsSamePlayer(referrerOriginalPath, candidate.originalPath))
                        {
                            continue;
                        }

                        if (byName != null && !string.Equals(byName.originalPath, candidate.originalPath, pathComparison))
                        {
                            byName = null;
                            break;
                        }
                        byName = candidate;
                    }
                }
            }
            else
            {
                assetsManager.TryFindSerializedFile(serializedFileName, null, out byName);
            }

            if (byName != null && seen.Add(byName))
            {
                files.Add(byName);
            }
        }
    }

    public static Object? ResolvePPtr(object? pptrObj, SerializedFile file)
    {
        if (pptrObj is OrderedDictionary dict && dict.Contains("m_FileID") && dict.Contains("m_PathID"))
        {
            var fileIDObj = dict["m_FileID"];
            var pathIDObj = dict["m_PathID"];
            if (fileIDObj != null && pathIDObj != null)
            {
                int fileID = Convert.ToInt32(fileIDObj);
                long pathID = Convert.ToInt64(pathIDObj);
                if (pathID != 0)
                {
                    var pptr = new PPtr<Object>(fileID, pathID, file);
                    if (pptr.TryGet(out var target))
                    {
                        return target;
                    }
                }
            }
        }

        return null;
    }

    public static void TraverseGameObjectHierarchy(
        GameObject? root,
        List<GameObject> gameObjects,
        HashSet<GameObject> visitedGameObjects,
        List<Component> components,
        HashSet<Object> hierarchyObjects,
        CancellationToken cancellationToken = default)
    {
        if (root == null)
        {
            return;
        }

        var stack = new Stack<GameObject>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var go = stack.Pop();
            if (go == null || !visitedGameObjects.Add(go))
            {
                continue;
            }

            gameObjects.Add(go);
            hierarchyObjects.Add(go);

            if (go.m_Components == null)
            {
                continue;
            }

            var childGameObjects = new List<GameObject>();
            foreach (var pptrComp in go.m_Components)
            {
                if (pptrComp.TryGet(out var comp) && comp != null)
                {
                    components.Add(comp);
                    hierarchyObjects.Add(comp);

                    if (comp is Transform t && t.m_Children != null)
                    {
                        foreach (var childPtr in t.m_Children)
                        {
                            if (childPtr.TryGet(out var childTransform)
                                && childTransform.m_GameObject.TryGet(out var childGo)
                                && childGo != null)
                            {
                                childGameObjects.Add(childGo);
                            }
                        }
                    }
                }
            }

            for (int i = childGameObjects.Count - 1; i >= 0; i--)
            {
                stack.Push(childGameObjects[i]);
            }
        }
    }

    public static (List<Object> UniqueResolvedObjects, int TotalResolvedCount, List<string> UniqueUnresolvedPPtrs, int TotalUnresolvedCount)
        DeduplicatePrefabReferences(
            IEnumerable<Object?> resolvedCandidates,
            IEnumerable<string> unresolvedCandidates,
            IReadOnlySet<Object> excludedObjects,
            CancellationToken cancellationToken = default)
    {
        var uniqueResolved = new List<Object>();
        var seenResolved = new HashSet<Object>();
        int totalResolved = 0;

        foreach (var resolved in resolvedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (resolved == null || excludedObjects.Contains(resolved))
            {
                continue;
            }

            totalResolved++;
            if (seenResolved.Add(resolved))
            {
                uniqueResolved.Add(resolved);
            }
        }

        var uniqueUnresolved = new List<string>();
        var seenUnresolved = new HashSet<string>(StringComparer.Ordinal);
        int totalUnresolved = 0;

        foreach (var unresolved in unresolvedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(unresolved))
            {
                continue;
            }

            totalUnresolved++;
            if (seenUnresolved.Add(unresolved))
            {
                uniqueUnresolved.Add(unresolved);
            }
        }

        return (uniqueResolved, totalResolved, uniqueUnresolved, totalUnresolved);
    }

    public static string FormatPrefabCore(Object prefab, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sb = new StringBuilder();
        var dict = prefab.ToType();
        var rootGameObject = AppendPrefabHeader(sb, prefab, dict);

        var hierarchyObjects = new HashSet<Object> { prefab };
        AppendPrefabHierarchy(sb, rootGameObject, hierarchyObjects, cancellationToken);
        AppendPrefabReferences(sb, prefab, dict, hierarchyObjects, cancellationToken);

        return sb.ToString();
    }

    private static Object? AppendPrefabHeader(StringBuilder sb, Object prefab, OrderedDictionary? dict)
    {
        sb.AppendLine($"Prefab Instance Asset: {prefab.assetsFile.fileName} (PathID: {prefab.m_PathID})");
        sb.AppendLine("NOTE: This is a Composite/Referential Asset (Prefab).");
        sb.AppendLine("It is a logical layout composing GameObjects, Components, and PPtr references.");
        sb.AppendLine("It is not a raw geometry mesh. Its sub-assets (Meshes, Materials, etc.) are");
        sb.AppendLine("represented by their individual items in the hierarchy and asset lists.");
        sb.AppendLine("==================================================");

        Object? rootGameObject = null;
        Object? sourcePrefab = null;
        if (dict != null)
        {
            if (dict.Contains("m_RootGameObject"))
            {
                rootGameObject = ResolvePPtr(dict["m_RootGameObject"], prefab.assetsFile);
            }

            if (dict.Contains("m_SourcePrefab"))
            {
                sourcePrefab = ResolvePPtr(dict["m_SourcePrefab"], prefab.assetsFile);
            }
        }

        if (rootGameObject is GameObject rootGoHeader)
        {
            sb.AppendLine($"Root GameObject: {rootGoHeader.m_Name} (PathID: {rootGameObject.m_PathID})");
        }
        else if (rootGameObject != null)
        {
            sb.AppendLine($"Root GameObject: {rootGameObject.type} (PathID: {rootGameObject.m_PathID})");
        }
        else
        {
            sb.AppendLine("Root GameObject: [Not Resolved]");
        }

        if (sourcePrefab != null)
        {
            sb.AppendLine($"Source Prefab: {sourcePrefab.m_PathID} (Type: {sourcePrefab.type})");
        }

        sb.AppendLine();
        return rootGameObject;
    }

    private static void AppendPrefabHierarchy(
        StringBuilder sb,
        Object? rootGameObject,
        HashSet<Object> hierarchyObjects,
        CancellationToken cancellationToken)
    {
        var gameObjects = new List<GameObject>();
        var visitedGameObjects = new HashSet<GameObject>();
        var components = new List<Component>();

        if (rootGameObject is GameObject rootGo)
        {
            TraverseGameObjectHierarchy(rootGo, gameObjects, visitedGameObjects, components, hierarchyObjects, cancellationToken);
        }

        sb.AppendLine($"GameObjects in Hierarchy ({gameObjects.Count}):");
        foreach (var go in gameObjects)
        {
            sb.AppendLine($"  - Name: \"{go.m_Name}\" (PathID: {go.m_PathID})");
        }

        sb.AppendLine();
        sb.AppendLine($"Components attached to GameObjects ({components.Count}):");
        foreach (var comp in components)
        {
            var goName = comp.m_GameObject.TryGet(out var compGo)
                ? $" on GameObject \"{compGo.m_Name}\""
                : string.Empty;
            sb.AppendLine($"  - Type: {comp.type} (PathID: {comp.m_PathID}){goName}");
        }

        sb.AppendLine();
    }

    private static void AppendPrefabReferences(
        StringBuilder sb,
        Object prefab,
        OrderedDictionary? dict,
        HashSet<Object> hierarchyObjects,
        CancellationToken cancellationToken)
    {
        var allPPtrDicts = new List<OrderedDictionary>();
        FindAllPPtrs(dict, allPPtrDicts, cancellationToken);

        var uniqueResolvedObjects = new List<Object>();
        var seenResolvedObjects = new HashSet<Object>();
        int totalResolvedCount = 0;

        var uniqueUnresolvedPPtrs = new List<string>();
        var seenUnresolvedPPtrs = new HashSet<string>(StringComparer.Ordinal);
        int totalUnresolvedCount = 0;

        foreach (var pptrDict in allPPtrDicts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resolved = ResolvePPtr(pptrDict, prefab.assetsFile);
            if (resolved != null)
            {
                if (!hierarchyObjects.Contains(resolved))
                {
                    totalResolvedCount++;
                    if (seenResolvedObjects.Add(resolved))
                    {
                        uniqueResolvedObjects.Add(resolved);
                    }
                }
            }
            else
            {
                var fileID = pptrDict["m_FileID"];
                var pathID = pptrDict["m_PathID"];
                if (pathID != null && Convert.ToInt64(pathID) != 0)
                {
                    var key = $"FileID: {fileID}, PathID: {pathID}";
                    totalUnresolvedCount++;
                    if (seenUnresolvedPPtrs.Add(key))
                    {
                        uniqueUnresolvedPPtrs.Add(key);
                    }
                }
            }
        }

        if (totalResolvedCount > 0)
        {
            sb.AppendLine($"Other Resolved Referenced Assets ({totalResolvedCount}):");
            foreach (var resObj in uniqueResolvedObjects)
            {
                sb.AppendLine($"  - Type: {resObj.type} (PathID: {resObj.m_PathID})");
            }
            sb.AppendLine();
        }

        if (totalUnresolvedCount > 0)
        {
            sb.AppendLine($"Unresolved PPtr References ({totalUnresolvedCount}):");
            foreach (var unres in uniqueUnresolvedPPtrs)
            {
                sb.AppendLine($"  - {unres}");
            }
            sb.AppendLine();
        }
    }

    private static void FindAllPPtrs(object? obj, List<OrderedDictionary> pptrs, CancellationToken cancellationToken)
    {
        if (obj == null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (obj is OrderedDictionary dict)
        {
            if (dict.Contains("m_FileID") && dict.Contains("m_PathID"))
            {
                pptrs.Add(dict);
            }
            else
            {
                foreach (DictionaryEntry entry in dict)
                {
                    FindAllPPtrs(entry.Value, pptrs, cancellationToken);
                }
            }
        }
        else if (obj is IEnumerable list && obj is not string)
        {
            foreach (var item in list)
            {
                FindAllPPtrs(item, pptrs, cancellationToken);
            }
        }
    }
}
