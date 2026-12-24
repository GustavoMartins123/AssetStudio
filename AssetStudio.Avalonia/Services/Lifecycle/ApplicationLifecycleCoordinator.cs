#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Updates;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed class ApplicationLifecycleCoordinator : IDisposable
{
    private readonly ApplicationScope _applicationScope;
    private readonly IPlatformCapabilitiesService _platformCapabilities;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Func<AppUpdateCoordinator?>? _updateCoordinatorProvider;
    private readonly RenderDeviceScope? _renderDeviceScope;
    private readonly object _promptCtsLock = new();
    private CancellationTokenSource _promptShutdownCts = new();
    private int _startupUpdateCheckScheduled;
    private int _isReturningToProjectManager;
    private int _disposed;

    public ApplicationLifecycleCoordinator(
        ApplicationScope applicationScope,
        RenderDeviceScope? renderDeviceScope = null,
        Func<AppUpdateCoordinator?>? updateCoordinatorProvider = null)
    {
        _applicationScope = applicationScope ?? throw new ArgumentNullException(nameof(applicationScope));
        _platformCapabilities = applicationScope.PlatformCapabilities;
        _uiDispatcher = applicationScope.UiDispatcher;
        _renderDeviceScope = renderDeviceScope;
        _updateCoordinatorProvider = updateCoordinatorProvider;
    }

    public ApplicationScope ApplicationScope => _applicationScope;
    public IPlatformCapabilitiesService PlatformCapabilities => _platformCapabilities;
    public IUiDispatcher UiDispatcher => _uiDispatcher;
    public RenderDeviceScope? RenderDeviceScope => _renderDeviceScope;
    public bool IsReturningToProjectManager => Volatile.Read(ref _isReturningToProjectManager) != 0;

    public static void InitializeThreadCulture()
    {
        Thread.CurrentThread.CurrentCulture = new CultureInfo("en-US");
    }

    public bool DetectGpuTexturePreviewSupport(Action<LoggerEvent, string>? log = null)
    {
        if (_platformCapabilities is DefaultPlatformCapabilitiesService)
        {
            var startupBackendName = ShaderPreviewRendererFactory.Default.ResolveStartupPreferredBackendName();
            if (!string.IsNullOrWhiteSpace(startupBackendName))
            {
                log?.Invoke(LoggerEvent.Info, $"GPU acceleration detected ({startupBackendName}).");
                return true;
            }
        }
        else if (_platformCapabilities.IsShaderPreviewAvailable)
        {
            var backendName = string.IsNullOrWhiteSpace(_platformCapabilities.PreferredShaderBackendName)
                ? "GPU"
                : _platformCapabilities.PreferredShaderBackendName;
            log?.Invoke(LoggerEvent.Info, $"GPU acceleration detected ({backendName}).");
            return true;
        }

        if (_platformCapabilities.IsWindows || _platformCapabilities.IsLinux || _platformCapabilities.IsMacOS)
        {
            log?.Invoke(LoggerEvent.Info, "GPU acceleration (OpenGL) enabled with automatic CPU fallback.");
            return true;
        }

        log?.Invoke(LoggerEvent.Info, "GPU acceleration not supported on this platform. Falling back to CPU.");
        return false;
    }

    public void ScheduleStartupUpdateCheck(AppUpdateCoordinator? updateCoordinator = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var coordinator = updateCoordinator ?? _updateCoordinatorProvider?.Invoke();
        if (coordinator == null)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _startupUpdateCheckScheduled, 1, 0) != 0)
        {
            return;
        }

        var startupTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(900), _applicationScope.CancellationToken).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) == 0 && !_applicationScope.CancellationToken.IsCancellationRequested)
                {
                    await coordinator.RunStartupCheckOnceAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Startup update check failed: {ex.Message}");
            }
        });
        AsyncTaskObserver.Observe(startupTask, "startup-update-check");
    }

    public Task CheckForUpdatesAsync(AppUpdateViewModel updateState)
    {
        ArgumentNullException.ThrowIfNull(updateState);
        return updateState.OpenUpdateDialogCommand.ExecuteAsync();
    }

    public static string BuildAboutDialogMessage(AppUpdateViewModel updateState)
    {
        ArgumentNullException.ThrowIfNull(updateState);
        var installKind = string.IsNullOrWhiteSpace(updateState.InstallKindDisplay)
            ? "Desktop"
            : updateState.InstallKindDisplay;
        return
            $"AssetStudio {AppVersionInfo.PrefixedDisplayVersion}\n" +
            $"Installation mode: {installKind}\n" +
            $"Updates source: GitHub Releases (GustavoMartins123/AssetStudio)\n\n" +
            "Updates are downloaded and verified (SHA-256) in the background and never overwrite a running instance.";
    }

    public static void ApplyThemePreference(
        AppThemePreference theme,
        AppSettings appSettings,
        Action saveAppSettings,
        Action<AppThemePreference> applyHostTheme,
        Action? refreshThemedPreview = null)
    {
        ArgumentNullException.ThrowIfNull(appSettings);
        ArgumentNullException.ThrowIfNull(saveAppSettings);
        ArgumentNullException.ThrowIfNull(applyHostTheme);

        appSettings.SelectedTheme = WindowOptionsViewModel.FormatThemePreference(theme);
        saveAppSettings();
        applyHostTheme(theme);
        refreshThemedPreview?.Invoke();
    }

    public async Task<bool> ExecuteReturnToProjectManagerAsync(
        Func<bool> isWindowClosingOrClosed,
        Func<Task<bool>> confirmLeaveScene3DSessionAsync,
        Func<Task> stopBackgroundWorkForNavigationAsync,
        Func<string?> resolveCurrentProjectId,
        Func<string?, bool> navigateToProjectManager)
    {
        ArgumentNullException.ThrowIfNull(isWindowClosingOrClosed);
        ArgumentNullException.ThrowIfNull(confirmLeaveScene3DSessionAsync);
        ArgumentNullException.ThrowIfNull(stopBackgroundWorkForNavigationAsync);
        ArgumentNullException.ThrowIfNull(resolveCurrentProjectId);
        ArgumentNullException.ThrowIfNull(navigateToProjectManager);

        if (IsReturningToProjectManager || isWindowClosingOrClosed())
        {
            return false;
        }

        if (!await confirmLeaveScene3DSessionAsync())
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _isReturningToProjectManager, 1, 0) != 0)
        {
            return false;
        }

        CancelPendingPrompts();
        var currentProjectId = resolveCurrentProjectId();
        try
        {
            await stopBackgroundWorkForNavigationAsync();
            if (isWindowClosingOrClosed())
            {
                return false;
            }

            var navigated = navigateToProjectManager(currentProjectId);
            if (!navigated)
            {
                Volatile.Write(ref _isReturningToProjectManager, 0);
                if (!isWindowClosingOrClosed())
                {
                    ResetPromptShutdownCts();
                }
            }

            return navigated;
        }
        catch
        {
            Volatile.Write(ref _isReturningToProjectManager, 0);
            if (!isWindowClosingOrClosed())
            {
                ResetPromptShutdownCts();
            }
            throw;
        }
    }

    public static FilePickerRequest CreateOpenFilesRequest(string title, bool allowMultiple, string? suggestedStartDirectory)
        => new(title: title, allowMultiple: allowMultiple, suggestedStartDirectory: suggestedStartDirectory);

    public static FolderPickerRequest CreateOpenFolderRequest(string title, string? suggestedStartDirectory)
        => new(title: title, allowMultiple: false, suggestedStartDirectory: suggestedStartDirectory);

    public static SaveFilePickerRequest CreateSaveModelRequest(
        string title,
        string suggestedFileName,
        ExportOptionsState exportOptions,
        string? suggestedStartDirectory)
    {
        ArgumentNullException.ThrowIfNull(exportOptions);

        var defaultExt = AssetExportService.GetModelFileExtension(exportOptions).TrimStart('.');
        var filters = exportOptions.ModelFormat switch
        {
            ModelExportFormat.Glb => new[]
            {
                new FileTypeFilterSpec("glTF Binary (.glb)", "*.glb"),
                new FileTypeFilterSpec("glTF Separate (.gltf)", "*.gltf"),
                new FileTypeFilterSpec("FBX file (.fbx)", "*.fbx")
            },
            ModelExportFormat.Gltf => new[]
            {
                new FileTypeFilterSpec("glTF Separate (.gltf)", "*.gltf"),
                new FileTypeFilterSpec("glTF Binary (.glb)", "*.glb"),
                new FileTypeFilterSpec("FBX file (.fbx)", "*.fbx")
            },
            _ => new[]
            {
                new FileTypeFilterSpec("FBX file (.fbx)", "*.fbx"),
                new FileTypeFilterSpec("glTF Binary (.glb)", "*.glb"),
                new FileTypeFilterSpec("glTF Separate (.gltf)", "*.gltf")
            }
        };

        return new SaveFilePickerRequest(
            title: title,
            suggestedFileName: suggestedFileName,
            defaultExtension: defaultExt,
            suggestedStartDirectory: suggestedStartDirectory,
            fileTypeFilters: filters);
    }

    public static void SaveLoadFolder(AppSettings appSettings, string path, Action saveAppSettings)
    {
        ArgumentNullException.ThrowIfNull(appSettings);
        ArgumentNullException.ThrowIfNull(saveAppSettings);

        var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return;
        }

        appSettings.LoadFolderPath = folder;
        saveAppSettings();
    }

    public static void SaveExportFolder(AppSettings appSettings, string path, Action saveAppSettings)
    {
        ArgumentNullException.ThrowIfNull(appSettings);
        ArgumentNullException.ThrowIfNull(saveAppSettings);

        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            return;
        }

        appSettings.ExportFolderPath = path;
        saveAppSettings();
    }

    public static async Task<RiskyLoadChoice> ConfirmFolderLoadIfRiskyAsync(
        string folderPath,
        IDialogService dialogService,
        Action<string> updateStatus,
        Action<ProjectScanResult> setCurrentScanResult)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(updateStatus);
        ArgumentNullException.ThrowIfNull(setCurrentScanResult);

        updateStatus("Scanning folder...");
        ProjectScanResult scanResult;
        using var scanCts = new CancellationTokenSource();
        var scanProgress = new Progress<ScanProgress>(p =>
        {
            if (p.TotalFiles > 0)
            {
                updateStatus($"Scanning folder... {p.ScannedFiles:N0}/{p.TotalFiles:N0} files ({FormatBytes(p.ScannedBytes)})");
            }
            else
            {
                updateStatus($"Scanning folder... {p.ScannedFiles:N0} files ({FormatBytes(p.ScannedBytes)})");
            }
        });

        try
        {
            scanResult = await Task.Run(() => ProjectScanner.ScanFolder(folderPath, scanCts.Token, scanProgress));
        }
        catch (OperationCanceledException)
        {
            updateStatus("Folder scan cancelled.");
            return RiskyLoadChoice.Cancel;
        }
        catch (Exception ex)
        {
            await dialogService.ShowErrorAsync("Folder scan failed", $"Unable to scan folder before loading:\n{ex.Message}");
            return RiskyLoadChoice.EagerLoad;
        }

        updateStatus($"Scan complete: {scanResult.TotalFiles:N0} files, {FormatBytes(scanResult.TotalBytes)}, {scanResult.UnityBundleCount:N0} bundles.");
        setCurrentScanResult(scanResult);

        if (!scanResult.IsRisky)
        {
            return RiskyLoadChoice.EagerLoad;
        }

        var message = BuildRiskyProjectMessage(scanResult);
        return await dialogService.ShowRiskyLoadDialogAsync("Large Unity project detected", message);
    }

    public static string BuildRiskyProjectMessage(ProjectScanResult scanResult)
    {
        ArgumentNullException.ThrowIfNull(scanResult);

        var sb = new StringBuilder();
        sb.AppendLine("This folder contains a very large number of Unity bundles.");
        sb.AppendLine();
        sb.AppendLine($"Files: {scanResult.TotalFiles:N0}");
        sb.AppendLine($"Size on disk: {FormatBytes(scanResult.TotalBytes)}");
        sb.AppendLine($"Unity bundles: {scanResult.UnityBundleCount:N0}");
        sb.AppendLine($"Serialized files: {scanResult.SerializedFileCount:N0}");
        sb.AppendLine($"Resource files: {scanResult.ResourceFileCount:N0}");
        if (scanResult.ErrorCount > 0)
        {
            sb.AppendLine($"Scan errors: {scanResult.ErrorCount:N0}");
        }
        sb.AppendLine();
        sb.AppendLine($"Estimated RAM to load: {FormatBytes(scanResult.EstimatedMemoryBytes)}");
        if (scanResult.AvailableMemoryBytes > 0)
        {
            sb.AppendLine($"Available RAM: {FormatBytes(scanResult.AvailableMemoryBytes)}");
        }
        if (scanResult.IsMemoryRisky)
        {
            sb.AppendLine();
            sb.AppendLine("⚠ The estimated memory exceeds available RAM. Loading may freeze the system or trigger the OOM killer.");
        }
        sb.AppendLine();
        sb.AppendLine("Loading all bundles at once can use far more memory than the project size on disk and may push Linux into swap.");
        sb.AppendLine("The safer alternative is Safe/Lazy Mode, which index-scans all files and only materializes assets on demand.");
        return sb.ToString();
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }

    public bool PromptConfirmExternalCascade(
        IDialogService dialogService,
        Func<bool> isClosingOrReturning,
        int enqueuedSoFar,
        int currentFileExternalsCount)
        => PromptConfirmExternalCascade(
            dialogService,
            isClosingOrReturning,
            enqueuedSoFar,
            currentFileExternalsCount,
            CancellationToken.None);

    public bool PromptConfirmExternalCascade(
        IDialogService dialogService,
        Func<bool> isClosingOrReturning,
        int enqueuedSoFar,
        int currentFileExternalsCount,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(isClosingOrReturning);

        if (isClosingOrReturning() || cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var message =
            $"The opened .assets file is pulling a large chain of external .assets dependencies " +
            $"({enqueuedSoFar:N0} external files already queued; current file references {currentFileExternalsCount:N0} externals).\n\n" +
            $"Loading the full cascade can take significant time and memory (similar to Load folder).\n\n" +
            $"Do you want to continue loading all remaining external .assets dependencies?\n" +
            $"(Click No to keep only the files queued so far. You can also toggle Options -> Auto-load .assets external dependencies.)";

        if (_uiDispatcher.CheckAccess())
        {
            return false;
        }

        using var linkedCts = TryCreateLinkedPromptCts(cancellationToken);
        if (linkedCts == null || linkedCts.IsCancellationRequested)
        {
            return false;
        }

        var linkedToken = linkedCts.Token;
        Task<bool> dialogTask;
        try
        {
            dialogTask = _uiDispatcher.InvokeAsync(async () =>
            {
                if (isClosingOrReturning() || linkedToken.IsCancellationRequested)
                {
                    return false;
                }

                return await dialogService.ConfirmAsync("External .assets cascade detected", message);
            });
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to dispatch external cascade confirmation dialog: {ex.Message}");
            return false;
        }

        return ResourceLifetimeCoordinator.WaitForDialogResultOrCancellation(
            dialogTask,
            () => isClosingOrReturning() || Volatile.Read(ref _disposed) != 0,
            linkedToken,
            fallbackResult: false,
            operationName: "external-cascade-confirm-dialog");
    }

    internal void CancelPendingPrompts()
    {
        lock (_promptCtsLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                _promptShutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void ResetPromptShutdownCts()
    {
        CancellationTokenSource? previous = null;
        lock (_promptCtsLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_promptShutdownCts.IsCancellationRequested)
            {
                return;
            }

            previous = _promptShutdownCts;
            _promptShutdownCts = new CancellationTokenSource();
        }

        try
        {
            previous.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private CancellationTokenSource? TryCreateLinkedPromptCts(CancellationToken externalToken)
    {
        lock (_promptCtsLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            var appToken = _applicationScope.CancellationToken;
            if (externalToken.CanBeCanceled && appToken.CanBeCanceled)
            {
                return CancellationTokenSource.CreateLinkedTokenSource(_promptShutdownCts.Token, appToken, externalToken);
            }
            if (externalToken.CanBeCanceled)
            {
                return CancellationTokenSource.CreateLinkedTokenSource(_promptShutdownCts.Token, externalToken);
            }
            if (appToken.CanBeCanceled)
            {
                return CancellationTokenSource.CreateLinkedTokenSource(_promptShutdownCts.Token, appToken);
            }

            return CancellationTokenSource.CreateLinkedTokenSource(_promptShutdownCts.Token);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_promptCtsLock)
        {
            try
            {
                _promptShutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            _promptShutdownCts.Dispose();
        }

        _renderDeviceScope?.Dispose();
    }
}
