#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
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

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            var logPath = Program.WriteCrashLog("Dispatcher unhandled exception", e.Exception);
            e.Handled = true;
            root.UnexpectedErrors.Report("Dispatcher unhandled exception", e.Exception, logPath);
        };

        try
        {
            DecryptionHelper.LoadLocalProfilesAndPlugins();
        }
        catch
        {
        }

        EnsureUpdateViewModel();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            desktop.Exit += OnDesktopExit;
            desktop.MainWindow = CreateProjectManagerWindow(initialSelectedProjectId: null, autoRefresh: true);
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal void EnsureStartupUpdateCheckStarted()
    {
        if (Interlocked.CompareExchange(ref _startupUpdateCheckScheduled, 1, 0) != 0)
        {
            return;
        }

        EnsureUpdateViewModel();
        var coordinator = CompositionRoot.UpdateCoordinator;
        if (coordinator == null)
        {
            return;
        }

        var appToken = CompositionRoot.Scope.CancellationToken;
        var startupTask = Task.Run(async () =>
        {
            try
            {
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
        var root = EnsureCompositionRoot();
        var vm = EnsureUpdateViewModel();
        vm.LoadPreferencesFromSettings();

        if (checkIfIdle && vm.Stage is AppUpdateSessionStage.Idle or AppUpdateSessionStage.UpToDate or AppUpdateSessionStage.Error)
        {
            _ = vm.CheckForUpdatesAsync();
        }

        return root.UiDispatcher.InvokeAsync(async () =>
        {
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
        CompositionRoot.UiDispatcher.Post(() =>
        {
            if (_activeUpdateDialog != null)
            {
                return;
            }

            _ = ShowUpdateDialogAsync(owner: null, checkIfIdle: false);
        }, UiDispatchPriority.Background);
    }

    private async Task PrepareForUpdateShutdownAsync()
    {
        var root = EnsureCompositionRoot();
        var mainWindows = new List<MainWindow>();
        var teardownTasks = new List<Task>();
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
                        mainWindows.Add(mainWindow);
                        teardownTasks.Add(mainWindow.ProjectSessionTeardown);
                    }
                }
            }
        }).ConfigureAwait(false);

        if (teardownTasks.Count > 0)
        {
            var allTeardowns = Task.WhenAll(teardownTasks);
            try
            {
                await allTeardowns.WaitAsync(MainWindow.GpuPresentationShutdownTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                AsyncTaskObserver.Observe(allTeardowns, "update-shutdown-teardown-drain");
                Logger.Warning($"Timed out waiting {MainWindow.GpuPresentationShutdownTimeout.TotalSeconds:0.#}s for project session teardown before update exit.");
            }
            catch (Exception ex)
            {
                Logger.Warning($"Error while waiting for project session teardown before update exit: {ex.Message}");
            }
        }

        if (mainWindows.Count > 0)
        {
            var gpuShutdowns = new List<Task>(mainWindows.Count);
            foreach (var mainWindow in mainWindows)
            {
                var gpuTask = mainWindow.GpuPresentationShutdown;
                if (!gpuTask.IsCompleted)
                {
                    gpuShutdowns.Add(gpuTask);
                }
            }

            if (gpuShutdowns.Count > 0)
            {
                var allGpuShutdowns = Task.WhenAll(gpuShutdowns);
                try
                {
                    await allGpuShutdowns.WaitAsync(MainWindow.GpuPresentationShutdownTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    AsyncTaskObserver.Observe(allGpuShutdowns, "update-shutdown-gpu-drain");
                    Logger.Warning($"Timed out waiting {MainWindow.GpuPresentationShutdownTimeout.TotalSeconds:0.#}s for GPU presentation shutdown before update exit.");
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Error while waiting for GPU presentation shutdown before update exit: {ex.Message}");
                }
            }
        }

        await Task.Run(root.Settings.PrepareForApplicationShutdown).ConfigureAwait(false);
    }

    private void ShutdownForUpdate()
    {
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

        UnexpectedErrorDialog.AttachPresenter(null);
        rootToDispose?.Dispose();
    }

    internal bool NavigateToMainWindow(ProjectManagerWindow currentWindow, ProjectLaunchContext? context)
    {
        ArgumentNullException.ThrowIfNull(currentWindow);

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
                currentWindow.TeardownProjectSession();
                currentWindow.DataContext = null;
            },
            closeCurrentWindow: currentWindow.Close,
            onAfterTransition: nextWindow =>
            {
                nextWindow.BeginRefreshProjects(selectedProjectId);
                AsyncTaskObserver.Observe(
                    ReclaimAfterWindowTeardownAsync(currentWindow),
                    "post-close-memory-reclaim");
            });
    }

    private static async Task ReclaimAfterWindowTeardownAsync(MainWindow window)
    {
        var teardown = window.ProjectSessionTeardown;
        if (!teardown.IsCompleted)
        {
            try
            {
                await teardown.WaitAsync(MainWindow.GpuPresentationShutdownTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                AsyncTaskObserver.Observe(teardown, "navigate-pm-teardown-drain");
            }
            catch
            {
            }
        }

        var gpuShutdown = window.GpuPresentationShutdown;
        if (!gpuShutdown.IsCompleted)
        {
            try
            {
                await gpuShutdown.WaitAsync(MainWindow.GpuPresentationShutdownTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                AsyncTaskObserver.Observe(gpuShutdown, "navigate-pm-gpu-drain");
            }
            catch
            {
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
        EnsureUpdateViewModel();
        return EnsureCompositionRoot().CreateProjectManagerWindow(
            initialSelectedProjectId: initialSelectedProjectId,
            autoRefresh: autoRefresh,
            onOpenedStartupUpdateCheck: EnsureStartupUpdateCheckStarted,
            navigateToMainWindow: NavigateToMainWindow);
    }
}
