#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Processes;
using AssetStudio.Updates;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

internal static class AppWindowNavigation
{
    public static bool TryTransition<TNext>(
        ref int transitionGate,
        Func<TNext> createNextWindow,
        Action<TNext> setMainWindow,
        Action<TNext> showAndActivateNextWindow,
        Action? teardownCurrentWindow,
        Action closeCurrentWindow,
        Action<TNext>? onAfterTransition = null)
        where TNext : class
    {
        ArgumentNullException.ThrowIfNull(createNextWindow);
        ArgumentNullException.ThrowIfNull(setMainWindow);
        ArgumentNullException.ThrowIfNull(showAndActivateNextWindow);
        ArgumentNullException.ThrowIfNull(closeCurrentWindow);

        if (Interlocked.CompareExchange(ref transitionGate, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            var nextWindow = createNextWindow();
            setMainWindow(nextWindow);
            showAndActivateNextWindow(nextWindow);
            teardownCurrentWindow?.Invoke();
            closeCurrentWindow();
            onAfterTransition?.Invoke(nextWindow);
            return true;
        }
        finally
        {
            Volatile.Write(ref transitionGate, 0);
        }
    }
}

public partial class App : Application
{
    private readonly object _compositionLock = new();
    private int _windowTransitionGate;
    private int _startupUpdateCheckScheduled;
    private int _processExitHooked;
    private int _isExiting;
    private int _isPumpingDesktopExit;
    private DispatcherUnhandledExceptionEventHandler? _dispatcherUnhandledExceptionHandler;
    private IClassicDesktopStyleApplicationLifetime? _subscribedDesktopLifetime;
    private ApplicationCompositionRoot? _compositionRoot;
    private AppUpdateDialog? _activeUpdateDialog;

    internal ApplicationCompositionRoot CompositionRoot => EnsureCompositionRoot();

    internal AppUpdateViewModel UpdateViewModel => EnsureUpdateViewModel();

    internal static ApplicationCompositionRoot? TryGetCompositionRoot()
        => (Current as App)?.CompositionRoot;

    internal static IClassicDesktopStyleApplicationLifetime? TryGetDesktopLifetime()
        => Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    internal static Window? TryGetActiveMainWindow()
        => TryGetDesktopLifetime()?.MainWindow;

    internal static void TryEnsureStartupUpdateCheckStarted()
    {
        if (Current is App app)
        {
            app.EnsureStartupUpdateCheckStarted();
        }
    }

    internal static bool TryNavigateFromProjectManagerToMainWindow(
        ProjectManagerWindow currentWindow,
        ProjectLaunchContext? context)
    {
        if (Current is App app)
        {
            return app.NavigateToMainWindow(currentWindow, context);
        }

        return false;
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var root = EnsureCompositionRoot();
        MessageBox.ConfigureDispatcher(root.UiDispatcher);
        UnexpectedErrorDialog.AttachPresenter(root.UnexpectedErrors);

        _dispatcherUnhandledExceptionHandler = OnDispatcherUnhandledException;
        Dispatcher.UIThread.UnhandledException += _dispatcherUnhandledExceptionHandler;

        if (Interlocked.CompareExchange(ref _processExitHooked, 1, 0) == 0)
        {
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            _subscribedDesktopLifetime = desktop;
            desktop.Exit += OnDesktopExit;
            desktop.MainWindow = CreateProjectManagerWindow(initialSelectedProjectId: null, autoRefresh: true);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        ManagedChildProcessRegistry.KillAll();
    }

    private void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = Program.WriteCrashLog("Dispatcher unhandled exception", e.Exception);
        e.Handled = true;
        ApplicationCompositionRoot? activeRoot;
        lock (_compositionLock)
        {
            activeRoot = _compositionRoot;
        }

        activeRoot?.UnexpectedErrors.Report("Dispatcher unhandled exception", e.Exception, logPath);
    }

    internal void EnsureStartupUpdateCheckStarted()
    {
        if (Interlocked.CompareExchange(ref _startupUpdateCheckScheduled, 1, 0) != 0)
        {
            return;
        }

        var root = EnsureCompositionRoot();
        var appToken = root.Scope.CancellationToken;
        var startupTask = Task.Run(async () =>
        {
            try
            {
                _ = EnsureUpdateViewModel();
                var coordinator = root.UpdateCoordinator;
                if (coordinator == null)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(900), appToken).ConfigureAwait(false);
                if (!appToken.IsCancellationRequested)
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

    internal Task ShowUpdateDialogAsync(Window? owner = null, bool checkIfIdle = false)
    {
        if (Volatile.Read(ref _isExiting) != 0)
        {
            return Task.CompletedTask;
        }

        var root = EnsureCompositionRoot();
        var vm = EnsureUpdateViewModel();
        vm.LoadPreferencesFromSettings();

        if (checkIfIdle && vm.Stage is AppUpdateSessionStage.Idle or AppUpdateSessionStage.UpToDate or AppUpdateSessionStage.Error)
        {
            AsyncTaskObserver.Observe(vm.CheckForUpdatesAsync(), "update-check-for-updates");
        }

        return root.UiDispatcher.InvokeAsync(async () =>
        {
            if (Volatile.Read(ref _isExiting) != 0)
            {
                return;
            }

            if (_activeUpdateDialog != null)
            {
                try
                {
                    _activeUpdateDialog.Activate();
                }
                catch
                {
                }
                return;
            }

            var resolvedOwner = owner ?? ResolveActiveDesktopWindow();
            var dialog = root.CreateAppUpdateDialog();
            _activeUpdateDialog = dialog;
            try
            {
                if (resolvedOwner != null && resolvedOwner.IsVisible)
                {
                    await dialog.ShowDialog(resolvedOwner);
                }
                else
                {
                    dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    dialog.Show();
                    var closedTcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    dialog.Closed += (_, _) => closedTcs.TrySetResult(null);
                    await closedTcs.Task;
                }
            }
            finally
            {
                if (ReferenceEquals(_activeUpdateDialog, dialog))
                {
                    _activeUpdateDialog = null;
                }
            }
        });
    }

    private ApplicationCompositionRoot EnsureCompositionRoot()
    {
        lock (_compositionLock)
        {
            if (_compositionRoot != null)
            {
                return _compositionRoot;
            }

            var dispatcher = AvaloniaUiDispatcher.Instance;
            var windowHost = new DesktopWindowInteractionHost(
                lifetimeProvider: () => ApplicationLifetime as IClassicDesktopStyleApplicationLifetime,
                windowProvider: ResolveActiveDesktopWindow,
                uiDispatcher: dispatcher,
                dialogServiceFactory: owner => new AvaloniaDialogService(owner ?? ResolveActiveDesktopWindow(), _compositionRoot));

            var notifications = new AvaloniaNotificationService(ResolveActiveDesktopWindow, dispatcher);
            var unexpectedErrors = new UnexpectedErrorPresenter(
                uiDispatcher: dispatcher,
                clock: SystemClock.Instance,
                desktopLifetimeProvider: () => ApplicationLifetime as IClassicDesktopStyleApplicationLifetime,
                compositionRootProvider: () => _compositionRoot);

            _compositionRoot = new ApplicationCompositionRoot(new ApplicationCompositionOptions
            {
                UiDispatcher = dispatcher,
                Clock = SystemClock.Instance,
                FileSystem = SystemFileSystemService.Instance,
                ProcessLauncher = SystemProcessLauncher.Instance,
                Notifications = notifications,
                UnexpectedErrors = unexpectedErrors,
                WindowHost = windowHost
            });

            return _compositionRoot;
        }
    }

    private AppUpdateViewModel EnsureUpdateViewModel()
    {
        var root = EnsureCompositionRoot();
        return root.EnsureUpdateViewModel(
            showUpdateDialogAsync: () => ShowUpdateDialogAsync(owner: null, checkIfIdle: true),
            prepareForShutdownAsync: PrepareForUpdateShutdownAsync,
            shutdownApplication: ShutdownForUpdate,
            onStartupUpdatePromptRequested: OnStartupUpdatePromptRequested);
    }

    private void OnStartupUpdatePromptRequested(AppUpdateSnapshot snapshot)
    {
        if (Volatile.Read(ref _isExiting) != 0)
        {
            return;
        }

        CompositionRoot.UiDispatcher.Post(() =>
        {
            if (Volatile.Read(ref _isExiting) != 0 || _activeUpdateDialog != null)
            {
                return;
            }

            AsyncTaskObserver.Observe(ShowUpdateDialogAsync(owner: null, checkIfIdle: false), "startup-update-dialog");
        }, UiDispatchPriority.Background);
    }

    private async Task PrepareForUpdateShutdownAsync()
    {
        Interlocked.Exchange(ref _isExiting, 1);
        var root = EnsureCompositionRoot();
        var pendingShutdownTasks = new List<Task>();
        await root.UiDispatcher.InvokeAsync(() =>
        {
            if (_activeUpdateDialog != null)
            {
                try
                {
                    _activeUpdateDialog.Close();
                }
                catch
                {
                }
            }

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var window in desktop.Windows)
                {
                    if (window is MainWindow mainWindow)
                    {
                        mainWindow.TeardownProjectSession();
                        if (!mainWindow.ProjectSessionTeardown.IsCompleted)
                        {
                            pendingShutdownTasks.Add(mainWindow.ProjectSessionTeardown);
                        }

                        if (!mainWindow.GpuPresentationShutdownCompletion.IsCompleted)
                        {
                            pendingShutdownTasks.Add(mainWindow.GpuPresentationShutdownCompletion);
                        }
                    }
                }
            }
        }).ConfigureAwait(false);

        if (pendingShutdownTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(pendingShutdownTasks).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Error while waiting for window teardown and GPU shutdown before update exit: {ex.Message}");
            }
        }

        try
        {
            await Controls.VideoPlayerControl.ShutdownSharedTeardownQueueAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Error draining shared video teardown queue before update exit: {ex.Message}");
        }

        if (root.Scope.IsProjectManagerStoreCreated)
        {
            await Task.Run(root.Settings.PrepareForApplicationShutdown).ConfigureAwait(false);
        }
    }

    private void ShutdownForUpdate()
    {
        Interlocked.Exchange(ref _isExiting, 1);
        var root = EnsureCompositionRoot();
        if (root.WindowHost != null)
        {
            root.WindowHost.RequestApplicationShutdown(0);
            return;
        }

        root.UiDispatcher.Post(() =>
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown(0);
            }
            else
            {
                Environment.Exit(0);
            }
        });
    }

    private Window? ResolveActiveDesktopWindow()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var window in desktop.Windows)
            {
                if (window.IsActive && window.IsVisible && window is not AppUpdateDialog)
                {
                    return window;
                }
            }

            if (desktop.MainWindow != null && desktop.MainWindow.IsVisible)
            {
                return desktop.MainWindow;
            }
        }

        return null;
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        Interlocked.Exchange(ref _isExiting, 1);

        if (_dispatcherUnhandledExceptionHandler != null)
        {
            Dispatcher.UIThread.UnhandledException -= _dispatcherUnhandledExceptionHandler;
            _dispatcherUnhandledExceptionHandler = null;
        }

        var exitingDesktop = _subscribedDesktopLifetime;
        if (_subscribedDesktopLifetime != null)
        {
            _subscribedDesktopLifetime.Exit -= OnDesktopExit;
            _subscribedDesktopLifetime = null;
        }

        if (Interlocked.Exchange(ref _processExitHooked, 0) != 0)
        {
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        }

        if (_activeUpdateDialog != null)
        {
            try
            {
                _activeUpdateDialog.Close();
            }
            catch
            {
            }
            _activeUpdateDialog = null;
        }

        var pendingWindowShutdowns = new List<Task>();
        if (exitingDesktop != null)
        {
            var windowsSnapshot = new List<Window>(exitingDesktop.Windows);
            foreach (var window in windowsSnapshot)
            {
                if (window is MainWindow mainWindow)
                {
                    mainWindow.TeardownProjectSession();
                    if (!mainWindow.ProjectSessionTeardown.IsCompleted)
                    {
                        pendingWindowShutdowns.Add(mainWindow.ProjectSessionTeardown);
                    }

                    if (!mainWindow.GpuPresentationShutdownCompletion.IsCompleted)
                    {
                        pendingWindowShutdowns.Add(mainWindow.GpuPresentationShutdownCompletion);
                    }
                }
            }
        }

        if (pendingWindowShutdowns.Count > 0)
        {
            bool canPumpUiLoop = exitingDesktop != null
                && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                && SynchronizationContext.Current != null;
            AwaitTasksPumpingUiThread(Task.WhenAll(pendingWindowShutdowns), "desktop-exit-window-teardown", canPumpUiLoop);
        }

        ApplicationCompositionRoot? rootToDispose;
        lock (_compositionLock)
        {
            rootToDispose = _compositionRoot;
            _compositionRoot = null;
        }

        if (rootToDispose?.UpdateCoordinator != null)
        {
            rootToDispose.UpdateCoordinator.StartupUpdatePromptRequested -= OnStartupUpdatePromptRequested;
        }

        try
        {
            var videoDrainTask = Controls.VideoPlayerControl.ShutdownSharedTeardownQueueAsync();
            if (!videoDrainTask.IsCompleted)
            {
                videoDrainTask.GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Error draining shared video teardown queue on exit: {ex.Message}");
        }

        UnexpectedErrorDialog.AttachPresenter(null);
        rootToDispose?.ShutdownForApplicationExit();
        ManagedChildProcessRegistry.KillAll();
    }

    private void AwaitTasksPumpingUiThread(Task task, string operationName, bool canPumpUiLoop)
    {
        if (task.IsCompleted)
        {
            AsyncTaskObserver.Observe(task, operationName);
            return;
        }

        if (!Dispatcher.UIThread.CheckAccess())
        {
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Error during '{operationName}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
            return;
        }

        if (!canPumpUiLoop || Interlocked.CompareExchange(ref _isPumpingDesktopExit, 1, 0) != 0)
        {
            try
            {
                Dispatcher.UIThread.RunJobs(null);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed draining UI jobs before '{operationName}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Error during '{operationName}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
            return;
        }

        using var pumpCts = new CancellationTokenSource();
        try
        {
            _ = task.ContinueWith(
                static (_, state) =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                },
                pumpCts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            try
            {
                Dispatcher.UIThread.MainLoop(pumpCts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Dispatcher pump faulted during '{operationName}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
        finally
        {
            Volatile.Write(ref _isPumpingDesktopExit, 0);
        }

        if (!task.IsCompleted)
        {
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Error during '{operationName}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
        else
        {
            AsyncTaskObserver.Observe(task, operationName);
        }
    }

    internal bool NavigateToMainWindow(ProjectManagerWindow currentWindow, ProjectLaunchContext? context)
    {
        ArgumentNullException.ThrowIfNull(currentWindow);
        ProjectSessionMemoryReclaimer.CancelPendingReclaim();

        return AppWindowNavigation.TryTransition(
            ref _windowTransitionGate,
            createNextWindow: () => new MainWindow(EnsureCompositionRoot(), context),
            setMainWindow: AssignDesktopMainWindow,
            showAndActivateNextWindow: static nextWindow =>
            {
                nextWindow.Show();
                nextWindow.Activate();
            },
            teardownCurrentWindow: null,
            closeCurrentWindow: currentWindow.Close,
            onAfterTransition: static nextWindow => nextWindow.StartProjectIndexingOnOpen());
    }

    internal bool NavigateToProjectManager(MainWindow currentWindow, string? selectedProjectId = null)
    {
        ArgumentNullException.ThrowIfNull(currentWindow);
        Task teardownTask = Task.CompletedTask;
        Task gpuShutdownTask = Task.CompletedTask;

        return AppWindowNavigation.TryTransition(
            ref _windowTransitionGate,
            createNextWindow: () => CreateProjectManagerWindow(selectedProjectId, autoRefresh: false),
            setMainWindow: AssignDesktopMainWindow,
            showAndActivateNextWindow: static nextWindow =>
            {
                nextWindow.Show();
                nextWindow.Activate();
            },
            teardownCurrentWindow: () =>
            {
                if (currentWindow.IsVisible)
                {
                    currentWindow.Hide();
                }
                currentWindow.TeardownProjectSession();
                teardownTask = currentWindow.ProjectSessionTeardown;
                gpuShutdownTask = currentWindow.GpuPresentationShutdownCompletion;
            },
            closeCurrentWindow: currentWindow.Close,
            onAfterTransition: nextWindow =>
            {
                nextWindow.BeginRefreshProjects(selectedProjectId);
                AsyncTaskObserver.Observe(
                    ReclaimAfterWindowTeardownAsync(teardownTask, gpuShutdownTask),
                    "post-close-memory-reclaim");
            });
    }

    private static async Task ReclaimAfterWindowTeardownAsync(Task teardown, Task gpuShutdown)
    {
        var pending = new List<Task>(2);
        if (!teardown.IsCompleted)
        {
            pending.Add(teardown);
        }

        if (!gpuShutdown.IsCompleted)
        {
            pending.Add(gpuShutdown);
        }

        if (pending.Count > 0)
        {
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Window teardown or GPU shutdown faulted before memory reclaim: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        await ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync().ConfigureAwait(false);
    }

    private void AssignDesktopMainWindow(Window nextWindow)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            desktop.MainWindow = nextWindow;
        }
    }

    private ProjectManagerWindow CreateProjectManagerWindow(string? initialSelectedProjectId, bool autoRefresh)
    {
        var root = EnsureCompositionRoot();
        var viewModel = new ProjectManagerViewModel(
            store: root.ProjectManagerStore,
            dispatchToUi: action => root.UiDispatcher.Post(action, UiDispatchPriority.Background),
            updateState: null,
            unexpectedErrors: root.UnexpectedErrors.Errors);
        viewModel.UpdateState.ShowUpdateDialogAsync = () => ShowUpdateDialogAsync(owner: null, checkIfIdle: true);
        return new ProjectManagerWindow(
            viewModel: viewModel,
            initialSelectedProjectId: initialSelectedProjectId,
            autoRefresh: autoRefresh,
            dialogService: null,
            compositionRoot: root,
            onOpenedStartupUpdateCheck: EnsureStartupUpdateCheckStarted,
            navigateToMainWindow: NavigateToMainWindow);
    }
}
