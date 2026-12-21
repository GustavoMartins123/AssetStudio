#nullable enable
using System;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private ProjectAnalysisResult? _currentProjectAnalysis
        => _operationCoordinator?.CurrentProjectAnalysisResult;

    internal ProjectSessionViewModel ProjectSession => ViewModel.ProjectSession;

    internal ProjectAnalysisReport? CurrentProjectAnalysisReport
        => _operationCoordinator?.CurrentProjectAnalysisReport;

    internal ProjectAnalysisResult? CurrentProjectAnalysisResult
        => _operationCoordinator?.CurrentProjectAnalysisResult;

    internal event Action<ProjectAnalysisReport>? ProjectAnalysisReportUpdated
    {
        add => OperationCoordinator.ProjectAnalysisReportUpdated += value;
        remove => OperationCoordinator.ProjectAnalysisReportUpdated -= value;
    }

    internal void StartProjectAnalysisAsync(string projectRoot, bool forceRefresh = false)
        => OperationCoordinator.StartProjectAnalysis(
            projectRoot,
            forceRefresh,
            ProjectSession,
            assetsManager.LazyLoading,
            projectContext,
            IsProgressiveIndexingActive,
            StatusStripUpdate);

    internal void CancelProjectAnalysis()
        => _operationCoordinator?.CancelProjectAnalysis();

    internal string FormatProjectAnalysisStatusText(ProjectAnalysisReport report)
        => OperationCoordinator.FormatProjectAnalysisStatusText(report);

    internal static string FormatProjectAnalysisBannerText(ProjectAnalysisReport? report)
        => OperationCoordinator.FormatProjectAnalysisBannerText(report);
}
