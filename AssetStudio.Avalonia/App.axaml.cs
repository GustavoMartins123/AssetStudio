using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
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
    private int _windowTransitionGate;
    private int _startupUpdateCheckScheduled;
    private GitHubReleaseClient? _releaseClient;
    private AppUpdateCoordinator? _updateCoordinator;
    private AppUpdateViewModel? _updateViewModel;
    private AppUpdateDialog? _activeUpdateDialog;

    internal AppUpdateViewModel UpdateViewModel => EnsureUpdateViewModel();

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            var logPath = Program.WriteCrashLog("Dispatcher unhandled exception", e.Exception);
            e.Handled = true;
            UnexpectedErrorDialog.Show("Dispatcher unhandled exception", e.Exception, logPath);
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
        var coordinator = _updateCoordinator;
        if (coordinator == null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(900)).ConfigureAwait(false);
                await coordinator.RunStartupCheckOnceAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        });
    }

    internal Task ShowUpdateDialogAsync(Window? owner = null, bool checkIfIdle = false)
    {
        var vm = EnsureUpdateViewModel();
        vm.LoadPreferencesFromSettings();

        if (checkIfIdle && vm.Stage is AppUpdateSessionStage.Idle or AppUpdateSessionStage.UpToDate or AppUpdateSessionStage.Error)
        {
            _ = vm.CheckForUpdatesAsync();
        }

        return Dispatcher.UIThread.InvokeAsync(async () =>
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
            var dialog = new AppUpdateDialog(vm);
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

    private AppUpdateViewModel EnsureUpdateViewModel()
    {
        if (_updateViewModel != null)
        {
            return _updateViewModel;
        }

        var environment = AppUpdateEnvironmentDetector.DetectCurrent(AppVersionInfo.Version);
        _releaseClient = new GitHubReleaseClient(userAgentVersion: AppVersionInfo.Version);
        _updateCoordinator = new AppUpdateCoordinator(
            releaseClient: _releaseClient,
            environment: environment,
            loadSettings: static () => ProjectManagerStore.Shared.LoadGlobalSettings(),
            saveSettings: static settings => ProjectManagerStore.Shared.SaveGlobalSettings(settings));

        _updateCoordinator.StartupUpdatePromptRequested += OnStartupUpdatePromptRequested;

        _updateViewModel = new AppUpdateViewModel(
            coordinator: _updateCoordinator,
            loadSettings: static () => ProjectManagerStore.Shared.LoadGlobalSettings(),
            dispatchToUi: static action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    action();
                }
                else
                {
                    Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
                }
            })
        {
            ShowUpdateDialogAsync = () => ShowUpdateDialogAsync(owner: null, checkIfIdle: true),
            OpenUrlAsync = OpenExternalUrlAsync,
            PrepareForShutdownAsync = PrepareForUpdateShutdownAsync,
            ShutdownApplication = ShutdownForUpdate
        };

        return _updateViewModel;
    }

    private void OnStartupUpdatePromptRequested(AppUpdateSnapshot snapshot)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_activeUpdateDialog != null)
            {
                return;
            }

            _ = ShowUpdateDialogAsync(owner: null, checkIfIdle: false);
        }, DispatcherPriority.Background);
    }

    private async Task PrepareForUpdateShutdownAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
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
                    }
                }
            }
        });

        await Task.Run(static () => ProjectManagerStore.Shared.PrepareForApplicationShutdown()).ConfigureAwait(false);
    }

    private void ShutdownForUpdate()
    {
        Dispatcher.UIThread.Post(() =>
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

    private static Task OpenExternalUrlAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Task.CompletedTask;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch
        {
        }

        return Task.CompletedTask;
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        if (_updateCoordinator != null)
        {
            _updateCoordinator.StartupUpdatePromptRequested -= OnStartupUpdatePromptRequested;
        }

        _updateViewModel?.Dispose();
        _updateCoordinator?.Dispose();
        _releaseClient?.Dispose();
    }

    internal bool NavigateToMainWindow(ProjectManagerWindow currentWindow, ProjectLaunchContext? context)
    {
        ArgumentNullException.ThrowIfNull(currentWindow);

        return AppWindowNavigation.TryTransition(
            ref _windowTransitionGate,
            createNextWindow: () => context == null ? new MainWindow() : new MainWindow(context),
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
                _ = ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync();
            });
    }

    private void AssignDesktopMainWindow(Window nextWindow)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            desktop.MainWindow = nextWindow;
        }
    }

    private static ProjectManagerWindow CreateProjectManagerWindow(string? initialSelectedProjectId, bool autoRefresh)
    {
        return new ProjectManagerWindow(initialSelectedProjectId, autoRefresh);
    }
}
