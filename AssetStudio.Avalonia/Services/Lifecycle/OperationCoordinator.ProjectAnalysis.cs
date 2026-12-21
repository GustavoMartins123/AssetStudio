#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed partial class OperationCoordinator
{
    private readonly object _projectAnalysisLock = new();
    private CancellationTokenSource? _projectAnalysisCts;
    private ProjectAnalysisResult? _currentProjectAnalysis;
    private ProjectAnalysisReport? _currentProjectAnalysisReport;

    public ProjectAnalysisReport? CurrentProjectAnalysisReport => _currentProjectAnalysisReport;

    public ProjectAnalysisResult? CurrentProjectAnalysisResult => _currentProjectAnalysis;

    public event Action<ProjectAnalysisReport>? ProjectAnalysisReportUpdated;

    public void StartProjectAnalysis(
        string projectRoot,
        bool forceRefresh,
        ProjectSessionViewModel projectSession,
        bool isLazyMode,
        ProjectLaunchContext? projectContext,
        Func<bool> isProgressiveIndexingActive,
        Action<string> reportStatus)
    {
        ArgumentNullException.ThrowIfNull(projectSession);
        ArgumentNullException.ThrowIfNull(isProgressiveIndexingActive);
        ArgumentNullException.ThrowIfNull(reportStatus);

        if (string.IsNullOrWhiteSpace(projectRoot) || IsDisposed)
        {
            return;
        }

        projectSession.SetLoadedProject(
            projectFolderPath: projectRoot,
            displayName: projectContext?.Project is not null && ProjectSessionViewModel.IsSameProjectRoot(projectContext.Project.ProjectRoot, projectRoot)
                ? projectContext.Project.DisplayName
                : null,
            isLazyMode: isLazyMode);

        CancellationTokenSource cts;
        lock (_projectAnalysisLock)
        {
            CancelProjectAnalysisNoLock();
            cts = new CancellationTokenSource();
            _projectAnalysisCts = cts;
        }

        ProjectAnalysisService service = projectContext?.Store.AnalysisService ?? _projectAnalysisService;
        ProjectAnalysisOptions options = BuildProjectAnalysisOptions(projectContext, projectRoot, forceRefresh);
        string targetHash = ProjectRuntimeDetector.ComputeProjectHash(projectRoot);

        _ = RunProjectAnalysisBackgroundAsync(
            service,
            projectRoot,
            targetHash,
            options,
            cts,
            projectSession,
            projectContext,
            isProgressiveIndexingActive,
            reportStatus);
    }

    public void CancelProjectAnalysis()
    {
        lock (_projectAnalysisLock)
        {
            CancelProjectAnalysisNoLock();
        }
    }

    public static string FormatProjectAnalysisStatusText(ProjectAnalysisReport report)
    {
        return ProjectSessionViewModel.FormatRuntimeBannerText(report);
    }

    public static string FormatProjectAnalysisBannerText(ProjectAnalysisReport? report)
    {
        return ProjectSessionViewModel.FormatRuntimeBannerText(report);
    }

    private static ProjectAnalysisOptions BuildProjectAnalysisOptions(
        ProjectLaunchContext? projectContext,
        string projectRoot,
        bool forceRefresh)
    {
        bool allowExternalDumper = false;
        string? dumperPath = null;

        if (projectContext?.Project is not null
            && ProjectSessionViewModel.IsSameProjectRoot(projectContext.Project.ProjectRoot, projectRoot))
        {
            allowExternalDumper = projectContext.Project.AllowAutoIl2CppDumper;
            dumperPath = projectContext.Project.Il2CppDumperPath;
        }

        return new ProjectAnalysisOptions
        {
            ForceRefresh = forceRefresh,
            AllowExternalIl2CppDumper = allowExternalDumper,
            Il2CppDumperExecutablePath = dumperPath
        };
    }

    private async Task RunProjectAnalysisBackgroundAsync(
        ProjectAnalysisService service,
        string projectRoot,
        string targetHash,
        ProjectAnalysisOptions options,
        CancellationTokenSource cts,
        ProjectSessionViewModel projectSession,
        ProjectLaunchContext? projectContext,
        Func<bool> isProgressiveIndexingActive,
        Action<string> reportStatus)
    {
        CancellationToken localToken = cts.Token;
        OperationScope? operationScope = BeginOperationScope(
            TaskCenterCategory.Analysis,
            "Project Analysis",
            detail: Path.GetFileName(projectRoot),
            canCancel: true,
            externalCancellationToken: localToken);
        CancellationToken effectiveToken = operationScope?.CancellationToken ?? localToken;

        void OnServiceAnalysisUpdated(string updatedRoot, ProjectAnalysisReport updatedReport)
        {
            if (effectiveToken.IsCancellationRequested)
            {
                return;
            }

            if (!string.Equals(updatedReport.ProjectHash, targetHash, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            PublishProjectAnalysisReportToUi(
                updatedReport,
                fullResult: null,
                projectSession,
                isProgressiveIndexingActive,
                reportStatus);
        }

        service.AnalysisUpdated += OnServiceAnalysisUpdated;
        try
        {
            ProjectAnalysisResult result = await service.AnalyzeProjectAsync(projectRoot, options, effectiveToken).ConfigureAwait(false);
            if (effectiveToken.IsCancellationRequested)
            {
                operationScope?.MarkCancelled("Project analysis cancelled.");
                return;
            }

            _currentProjectAnalysis = result;
            PublishProjectAnalysisReportToUi(
                result.Report,
                result,
                projectSession,
                isProgressiveIndexingActive,
                reportStatus);

            PersistProjectAnalysisSummary(projectContext, projectRoot, result.Report);

            if (result.Report.Status == ProjectAnalysisStatus.Ready)
            {
                string cacheLabel = result.FromCache ? "cached" : "fresh";
                string statusText = FormatProjectAnalysisStatusText(result.Report);
                Logger.Info($"Project analysis ({cacheLabel}): {statusText}");
                operationScope?.Complete(statusText);
            }
            else if (result.Report.Status == ProjectAnalysisStatus.Failed)
            {
                string err = result.Report.ErrorMessage ?? "Project analysis failed.";
                Logger.Warning($"Project analysis failed: {result.Report.ErrorMessage}");
                operationScope?.Fail(err);
            }
            else
            {
                operationScope?.Complete();
            }
        }
        catch (OperationCanceledException)
        {
            operationScope?.MarkCancelled("Project analysis cancelled.");
        }
        catch (Exception ex)
        {
            operationScope?.Fail(ex);
            Logger.Warning($"Background project analysis failed: {ex.Message}");
        }
        finally
        {
            service.AnalysisUpdated -= OnServiceAnalysisUpdated;
            lock (_projectAnalysisLock)
            {
                if (ReferenceEquals(_projectAnalysisCts, cts))
                {
                    _projectAnalysisCts = null;
                }
            }

            operationScope?.Dispose();
            cts.Dispose();
        }
    }

    private static void PersistProjectAnalysisSummary(
        ProjectLaunchContext? projectContext,
        string projectRoot,
        ProjectAnalysisReport report)
    {
        if (projectContext is null)
        {
            return;
        }

        try
        {
            if (ProjectSessionViewModel.IsSameProjectRoot(projectContext.Project.ProjectRoot, projectRoot))
            {
                projectContext.Store.SaveProjectAnalysisReport(projectContext.Project.Id, report);
                projectContext.Project.AnalysisSummary = ProjectAnalysisSummary.FromReport(report);
            }
            else
            {
                projectContext.Store.SaveProjectAnalysisReportByRoot(projectRoot, report);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to persist project analysis summary: {ex.Message}");
        }
    }

    private void PublishProjectAnalysisReportToUi(
        ProjectAnalysisReport report,
        ProjectAnalysisResult? fullResult,
        ProjectSessionViewModel projectSession,
        Func<bool> isProgressiveIndexingActive,
        Action<string> reportStatus)
    {
        ProjectAnalysisReport snapshot = report.Clone();
        _currentProjectAnalysisReport = snapshot;

        _uiDispatcher.Post(() =>
        {
            if (fullResult is not null)
            {
                projectSession.ApplyProjectAnalysis(fullResult);
            }
            else
            {
                projectSession.ApplyProjectAnalysis(snapshot);
            }

            ProjectAnalysisReportUpdated?.Invoke(snapshot);
            if (!isProgressiveIndexingActive()
                && (snapshot.Status == ProjectAnalysisStatus.Ready || snapshot.Status == ProjectAnalysisStatus.Failed))
            {
                reportStatus(projectSession.RuntimeBannerText);
            }
        }, UiDispatchPriority.Background);
    }

    private void CancelProjectAnalysisNoLock()
    {
        if (_projectAnalysisCts is null)
        {
            return;
        }

        try
        {
            _projectAnalysisCts.Cancel();
        }
        catch
        {
        }

        _projectAnalysisCts = null;
    }
}
