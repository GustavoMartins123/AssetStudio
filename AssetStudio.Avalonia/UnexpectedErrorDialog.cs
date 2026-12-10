using System;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

internal static class UnexpectedErrorDialog
{
    private static UnexpectedErrorSession? _session;
    private static UnexpectedErrorWindow? _activeWindow;

    public static UnexpectedErrorViewModel Errors => Session.Errors;

    private static UnexpectedErrorSession Session => _session ??= new UnexpectedErrorSession(
        new UnexpectedErrorViewModel(
            UnexpectedErrorEnvironment.Current(),
            UnexpectedErrorReport.CurrentPersonalNames()),
        OpenWindow,
        ActivateWindow);

    public static void Show(string source, Exception? exception, string? logPath)
    {
        var entry = new UnexpectedErrorEntry(
            DateTime.Now,
            source,
            exception?.ToString() ?? "No managed exception object was available.");

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                Session.Report(entry, logPath);
            }
            catch (Exception ex)
            {
                Program.WriteCrashLog("Unexpected error dialog failed", ex);
            }
        });
    }

    private static bool OpenWindow(UnexpectedErrorViewModel errors)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        var owner = ResolveOwner(desktop);
        var window = new UnexpectedErrorWindow(errors)
        {
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
        };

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
                Session.WindowClosed(closedByUser);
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

    private static void ActivateWindow()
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
