using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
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
            TryRestoreUnreadableFiles(_sqliteCache.GetDbPath(folderPath), scan, filesReadAgain: null);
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
        var restored = TryRestoreUnreadableFiles(dbPath, scan, filesReadThisTime);
        ViewModel.UnreadableFiles.Publish();
        if (!restored)
        {
            return;
        }

        try
        {
            UnreadableFilesSidecar.Save(dbPath, UnreadableFilesHistory.ToRecords(ViewModel.UnreadableFiles.PublishedFailures, scan));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error($"Could not save unreadable file history at '{UnreadableFilesSidecar.GetPath(dbPath)}'.", ex);
        }
    }

    private bool TryRestoreUnreadableFiles(string dbPath, ProjectScanResult scan, IReadOnlyCollection<string>? filesReadAgain)
    {
        try
        {
            var saved = UnreadableFilesSidecar.Load(dbPath);
            foreach (var failure in UnreadableFilesHistory.StillUnreadable(saved, scan, filesReadAgain))
            {
                ViewModel.UnreadableFiles.Record(failure);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Error($"Could not read unreadable file history at '{UnreadableFilesSidecar.GetPath(dbPath)}'.", ex);
            return false;
        }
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
