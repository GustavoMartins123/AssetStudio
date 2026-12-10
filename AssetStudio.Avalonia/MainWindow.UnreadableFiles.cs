using AssetStudio;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public partial class MainWindow : Window
{
    private UnreadableFilesWindow? _unreadableFilesWindow;

    private void WireUnreadableFiles()
    {
        assetsManager.FileReadFailed += OnFileReadFailed;
        ViewModel.UnreadableFiles.ShowRequested += ShowUnreadableFilesWindow;
    }

    private void UnwireUnreadableFiles()
    {
        assetsManager.FileReadFailed -= OnFileReadFailed;
        ViewModel.UnreadableFiles.ShowRequested -= ShowUnreadableFilesWindow;
    }

    private void OnFileReadFailed(AssetDiagnostic diagnostic)
    {
        ViewModel.UnreadableFiles.Record(diagnostic);
    }

    private void ShowUnreadableFilesWindow()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (_unreadableFilesWindow != null)
        {
            _unreadableFilesWindow.Activate();
            return;
        }

        var window = new UnreadableFilesWindow(ViewModel.UnreadableFiles);
        window.Closed += (_, _) => _unreadableFilesWindow = null;
        _unreadableFilesWindow = window;
        window.Show(this);
    }
}
