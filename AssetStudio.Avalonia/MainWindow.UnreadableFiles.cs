using System;
using System.Collections.Generic;
using System.IO;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Indexing;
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

    private void RestoreUnreadableFilesFromCache(string folderPath, ProjectScanResult? scan)
    {
        if (scan != null)
        {
            var saved = UnreadableFilesSidecar.Load(_sqliteCache.GetDbPath(folderPath));
            foreach (var failure in UnreadableFilesHistory.StillUnreadable(saved, scan, filesReadAgain: null))
            {
                ViewModel.UnreadableFiles.Record(failure);
            }
        }

        ViewModel.UnreadableFiles.Publish();
    }

    private void FinishUnreadableFilesAfterIndexing(
        string[] paths,
        IReadOnlyCollection<string> filesReadThisTime,
        ProjectScanResult? scan,
        bool wasCancelled)
    {
        var folderPath = paths.Length == 1 && Directory.Exists(paths[0]) ? paths[0] : null;
        if (folderPath == null || scan == null || wasCancelled)
        {
            ViewModel.UnreadableFiles.Publish();
            return;
        }

        var dbPath = _sqliteCache.GetDbPath(folderPath);
        foreach (var failure in UnreadableFilesHistory.StillUnreadable(UnreadableFilesSidecar.Load(dbPath), scan, filesReadThisTime))
        {
            ViewModel.UnreadableFiles.Record(failure);
        }

        ViewModel.UnreadableFiles.Publish();
        UnreadableFilesSidecar.Save(dbPath, UnreadableFilesHistory.ToRecords(ViewModel.UnreadableFiles.PublishedFailures, scan));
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
