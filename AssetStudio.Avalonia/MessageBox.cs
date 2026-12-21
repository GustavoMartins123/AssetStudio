#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public static class MessageBox
{
    private static readonly object ActiveLock = new();
    private static MessageBoxWindow? _activeInstance;
    private static volatile IUiDispatcher _uiDispatcher = AvaloniaUiDispatcher.Instance;

    internal static void ConfigureDispatcher(IUiDispatcher? uiDispatcher)
    {
        _uiDispatcher = uiDispatcher ?? AvaloniaUiDispatcher.Instance;
    }

    public static void Show(INotificationService notificationService, string text, string title = "Message", NotificationSeverity severity = NotificationSeverity.Info)
    {
        ArgumentNullException.ThrowIfNull(notificationService);
        notificationService.Show(title, text, severity);
    }

    public static Task ShowAsync(IDialogService dialogService, string text, string title = "Message", bool isError = false)
    {
        ArgumentNullException.ThrowIfNull(dialogService);
        return isError
            ? dialogService.ShowErrorAsync(title, text)
            : dialogService.ShowMessageAsync(title, text);
    }

    public static void Show(Window? owner, string text, string title = "Message")
    {
        var dispatcher = _uiDispatcher;
        dispatcher.Post(() =>
        {
            lock (ActiveLock)
            {
                if (_activeInstance != null)
                {
                    _activeInstance.ViewModel.AppendMessage(text);
                    return;
                }

                var viewModel = MessageBoxViewModel.CreateOk(
                    message: text,
                    title: title,
                    showCopyButton: true,
                    useMonospaceLines: true,
                    dispatchToUi: action => dispatcher.Post(action, UiDispatchPriority.Background));

                var window = new MessageBoxWindow(viewModel)
                {
                    WindowStartupLocation = owner != null && owner.IsVisible
                        ? WindowStartupLocation.CenterOwner
                        : WindowStartupLocation.CenterScreen
                };

                _activeInstance = window;
                window.Closed += (_, _) =>
                {
                    lock (ActiveLock)
                    {
                        if (ReferenceEquals(_activeInstance, window))
                        {
                            _activeInstance = null;
                        }
                    }
                };

                if (owner != null && owner.IsVisible)
                {
                    window.ShowDialog(owner);
                }
                else
                {
                    window.Show();
                }
            }
        });
    }

    public static async Task<MessageBoxResult> ShowDialogAsync(Window owner, MessageBoxViewModel viewModel)
    {
        var window = new MessageBoxWindow(viewModel);
        var result = await window.ShowDialog<MessageBoxResult?>(owner);
        return result ?? MessageBoxResult.None;
    }

    public static async Task<bool> ShowOkCancelAsync(
        Window owner,
        string text,
        string title = "Confirm",
        string okLabel = "OK",
        string cancelLabel = "Cancel")
    {
        var viewModel = MessageBoxViewModel.CreateOkCancel(text, title, okLabel, cancelLabel);
        var result = await ShowDialogAsync(owner, viewModel);
        return result == MessageBoxResult.Ok;
    }

    public static async Task<bool> ShowYesNoAsync(
        Window owner,
        string text,
        string title = "Confirm",
        string yesLabel = "Yes",
        string noLabel = "No")
    {
        var viewModel = MessageBoxViewModel.CreateYesNo(text, title, yesLabel, noLabel);
        var result = await ShowDialogAsync(owner, viewModel);
        return result == MessageBoxResult.Yes;
    }

    public static async Task<bool> ShowConfirmationAsync(
        Window owner,
        string text,
        string title = "Confirm",
        string confirmLabel = "OK",
        string cancelLabel = "Cancel",
        bool isDestructive = false)
    {
        var viewModel = MessageBoxViewModel.CreateOkCancel(
            message: text,
            title: title,
            okLabel: confirmLabel,
            cancelLabel: cancelLabel,
            isDestructive: isDestructive);
        var result = await ShowDialogAsync(owner, viewModel);
        return result == MessageBoxResult.Ok;
    }

    public static async Task<RiskyLoadChoice> ShowRiskyLoadAsync(
        Window owner,
        string message,
        string title = "Large Unity project detected")
    {
        var viewModel = MessageBoxViewModel.CreateRiskyLoad(message, title);
        await ShowDialogAsync(owner, viewModel);
        return viewModel.RiskyLoadResult;
    }

    public static async Task<MemoryPressureResult> ShowMemoryPressureWarningAsync(
        Window owner,
        string message,
        string title = "Memory pressure warning")
    {
        var viewModel = MessageBoxViewModel.CreateMemoryPressureWarning(message, title);
        await ShowDialogAsync(owner, viewModel);
        return viewModel.MemoryPressureChoiceResult;
    }
}
