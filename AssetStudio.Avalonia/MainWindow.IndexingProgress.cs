#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    public void StartProjectIndexingOnOpen()
        => GetSessionLifecycleCoordinator().ScheduleProjectIndexingOnOpen(
            projectContext,
            () => IsWindowClosingOrClosed || _isReturningToProjectManager,
            StartProjectIndexingOnOpenAsync);

    private Task StartProjectIndexingOnOpenAsync()
        => GetSessionLifecycleCoordinator().StartProjectIndexingOnOpenAsync(
            projectContext,
            assetsManager,
            appSettings,
            () => IsWindowClosingOrClosed || _isReturningToProjectManager,
            StatusStripUpdate,
            SaveAppSettings,
            (paths, prefix) => BeginProgressiveLoadAsync(paths, prefix));

    private void StatusStripUpdate(string text)
    {
        if (IsWindowClosingOrClosed || (_projectSessionScope?.IsTearingDownOrDisposed ?? false))
        {
            return;
        }

        GetSessionLifecycleCoordinator().PostStatusUpdate(text, s =>
        {
            if (IsWindowClosingOrClosed || (_projectSessionScope?.IsTearingDownOrDisposed ?? false))
            {
                return;
            }

            ViewModel.StatusText = s;
        });
    }

    private void SetProgressBarValue(int value)
        => GetSessionLifecycleCoordinator().PostProgressBarValue(
            value,
            () => ViewModel.Export.IsExporting,
            ComputeEffectiveLoadingProgress,
            p => ViewModel.LoadingProgress = p);

    private void ShowIndexingProgressPanel(IndexingProgressUpdate update, int percentDecimals = 1)
    {
        if (update != null) ShowIndexingProgressPanel(IndexingProgressSnapshot.FromUpdate(update, percentDecimals));
    }

    private void ShowIndexingProgressPanel(ProjectIndexingState state, int percentDecimals = 1)
    {
        if (state != null) ShowIndexingProgressPanel(IndexingProgressSnapshot.FromState(state, percentDecimals));
    }

    private void ShowIndexingProgressPanel(
        string status,
        int processedFiles,
        int totalFiles,
        int pendingFiles,
        double percentComplete,
        string currentFile,
        string lastReadFile,
        DateTime? updatedAt,
        int percentDecimals = 1)
        => ShowIndexingProgressPanel(new IndexingProgressSnapshot(
            status: IndexingProgressViewModel.ParseStatus(status),
            processedFiles: processedFiles,
            totalFiles: totalFiles,
            currentFile: currentFile,
            lastReadFile: lastReadFile,
            pendingFiles: pendingFiles,
            percentComplete: percentComplete,
            updatedAt: updatedAt,
            rawStatus: status,
            percentDecimals: percentDecimals));

    private void ShowIndexingProgressPanel(IndexingProgressSnapshot snapshot)
        => GetSessionLifecycleCoordinator().PostIndexingProgressSnapshot(snapshot, ViewModel.IndexingProgress.ApplySnapshot);

    private void HideIndexingProgressPanel()
        => GetSessionLifecycleCoordinator().PostHideIndexingProgressPanel(ViewModel.IndexingProgress.HidePanel);

    private void PrioritizeUserInteraction(int milliseconds = UserInteractionPriorityMilliseconds)
        => GetSessionLifecycleCoordinator().PrioritizeUserInteraction(milliseconds);

    private bool ShouldPauseBackgroundWork()
        => GetSessionLifecycleCoordinator().ShouldPauseBackgroundWork(Volatile.Read(ref foregroundLazyLoadCount));

    private bool IsProgressiveIndexingActive()
        => ViewModel.LoadingService.IsIndexingActive;

    private Task WaitForUserInteractionPriorityToClearAsync(CancellationToken token)
        => GetSessionLifecycleCoordinator().WaitForUserInteractionPriorityToClearAsync(
            assetsManager.LazyLoading,
            () => Volatile.Read(ref foregroundLazyLoadCount),
            token);

    private void YieldBackgroundWorkForUserInteraction()
        => GetSessionLifecycleCoordinator().YieldBackgroundWorkForUserInteraction(
            assetsManager.LazyLoading,
            () => Volatile.Read(ref foregroundLazyLoadCount));
}
