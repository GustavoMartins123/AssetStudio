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
    private static UnexpectedErrorWindow? _activeWindow;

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
                ShowOnUiThread(entry, logPath);
            }
            catch (Exception ex)
            {
                Program.WriteCrashLog("Unexpected error dialog failed", ex);
            }
        });
    }

    private static void ShowOnUiThread(UnexpectedErrorEntry entry, string? logPath)
    {
        if (_activeWindow != null)
        {
            _activeWindow.ViewModel.AddError(entry, logPath);
            return;
        }

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        var viewModel = new UnexpectedErrorViewModel(
            UnexpectedErrorEnvironment.Current(),
            UnexpectedErrorReport.CurrentPersonalNames());
        viewModel.AddError(entry, logPath);

        var owner = ResolveOwner(desktop);
        var window = new UnexpectedErrorWindow(viewModel)
        {
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window))
            {
                _activeWindow = null;
            }
        };

        if (owner != null)
        {
            _ = window.ShowDialog(owner);
        }
        else
        {
            window.Show();
        }

        _activeWindow = window;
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
