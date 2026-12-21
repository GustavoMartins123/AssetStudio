#nullable enable
using System;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace AssetStudio.Avalonia;

public sealed class UnexpectedErrorPresenter : IUnexpectedErrorPresenter
{
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IClock _clock;
    private readonly Action<string, Exception> _writeCrashLog;
    private readonly Func<IClassicDesktopStyleApplicationLifetime?> _desktopLifetimeProvider;
    private readonly Func<ApplicationCompositionRoot?>? _compositionRootProvider;
    private readonly UnexpectedErrorSession _session;
    private UnexpectedErrorWindow? _activeWindow;

    public UnexpectedErrorPresenter(
        IUiDispatcher? uiDispatcher = null,
        IClock? clock = null,
        Func<UnexpectedErrorViewModel, bool>? openWindow = null,
        Action? activateWindow = null,
        Action<string, Exception>? writeCrashLog = null,
        UnexpectedErrorViewModel? viewModel = null,
        Func<IClassicDesktopStyleApplicationLifetime?>? desktopLifetimeProvider = null,
        Func<ApplicationCompositionRoot?>? compositionRootProvider = null)
    {
        _uiDispatcher = uiDispatcher ?? AvaloniaUiDispatcher.Instance;
        _clock = clock ?? SystemClock.Instance;
        _writeCrashLog = writeCrashLog ?? (static (source, ex) => Program.WriteCrashLog(source, ex));
        _desktopLifetimeProvider = desktopLifetimeProvider ?? App.TryGetDesktopLifetime;
        _compositionRootProvider = compositionRootProvider;

        var effectiveViewModel = viewModel ?? new UnexpectedErrorViewModel(
            UnexpectedErrorEnvironment.Current(),
            UnexpectedErrorReport.CurrentPersonalNames());

        _session = new UnexpectedErrorSession(
            effectiveViewModel,
            openWindow ?? OpenDesktopWindow,
            activateWindow ?? ActivateDesktopWindow);
    }

    public UnexpectedErrorViewModel Errors => _session.Errors;

    public void Report(string source, Exception? exception, string? logPath)
    {
        var entry = new UnexpectedErrorEntry(
            _clock.Now,
            source,
            exception?.ToString() ?? "No managed exception object was available.");

        _uiDispatcher.Post(() =>
        {
            try
            {
                _session.Report(entry, logPath);
            }
            catch (Exception ex)
            {
                _writeCrashLog("Unexpected error dialog failed", ex);
            }
        });
    }

    public void ShowReport()
    {
        _uiDispatcher.Post(() =>
        {
            try
            {
                _session.ShowReport();
            }
            catch (Exception ex)
            {
                _writeCrashLog("Unexpected error dialog failed", ex);
            }
        });
    }

    private bool OpenDesktopWindow(UnexpectedErrorViewModel errors)
    {
        var desktop = _desktopLifetimeProvider();
        if (desktop == null)
        {
            return false;
        }

        var owner = ResolveOwner(desktop);
        var compositionRoot = _compositionRootProvider?.Invoke();
        var window = compositionRoot != null
            ? compositionRoot.CreateUnexpectedErrorWindow(errors)
            : new UnexpectedErrorWindow(errors);
        window.WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;

        var closedByUser = true;
        window.Closing += (_, e) =>
        {
            closedByUser = e.CloseReason is not (WindowCloseReason.OwnerWindowClosing
                or WindowCloseReason.ApplicationShutdown
                or WindowCloseReason.OSShutdown);
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window))
            {
                _activeWindow = null;
                _session.WindowClosed(closedByUser);
            }
        };

        _activeWindow = window;
        try
        {
            if (owner != null)
            {
                window.Show(owner);
            }
            else
            {
                window.Show();
            }
        }
        catch
        {
            _activeWindow = null;
            throw;
        }

        return true;
    }

    private void ActivateDesktopWindow()
    {
        _activeWindow?.Activate();
    }

    private static Window? ResolveOwner(IClassicDesktopStyleApplicationLifetime desktop)
    {
        foreach (var window in desktop.Windows)
        {
            if (window.IsActive && window.IsVisible && window is not UnexpectedErrorWindow)
            {
                return window;
            }
        }

        return desktop.MainWindow is { IsVisible: true } mainWindow ? mainWindow : null;
    }
}

internal static class UnexpectedErrorDialog
{
    private static readonly object PresenterLock = new();
    private static IUnexpectedErrorPresenter? _presenter;

    public static UnexpectedErrorViewModel Errors => GetOrCreatePresenter().Errors;

    internal static void AttachPresenter(IUnexpectedErrorPresenter? presenter)
    {
        lock (PresenterLock)
        {
            _presenter = presenter;
        }
    }

    public static void Show(string source, Exception? exception, string? logPath)
    {
        GetOrCreatePresenter().Report(source, exception, logPath);
    }

    private static IUnexpectedErrorPresenter GetOrCreatePresenter()
    {
        lock (PresenterLock)
        {
            return _presenter ??= new UnexpectedErrorPresenter();
        }
    }
}
