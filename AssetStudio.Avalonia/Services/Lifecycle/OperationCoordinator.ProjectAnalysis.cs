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
    private long _projectAnalysisGeneration;
    private ProjectAnalysisResult? _currentProjectAnalysis;
    private ProjectAnalysisReport? _currentProjectAnalysisReport;

    public Func<ExecutionContextToken>? ExecutionContextProvider { get; set; }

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
        var readCurrent = ExecutionContextProvider;
        var capturedToken = readCurrent?.Invoke() ?? ExecutionContextToken.Empty;
        StartProjectAnalysis(
            projectRoot,
            forceRefresh,
            projectSession,
            isLazyMode,
            projectContext,
            isProgressiveIndexingActive,
            reportStatus,
            capturedToken,
            readCurrent);
    }

    public void StartProjectAnalysis(
        string projectRoot,
        bool forceRefresh,
        ProjectSessionViewModel projectSession,
        bool isLazyMode,
        ProjectLaunchContext? projectContext,
        Func<bool> isProgressiveIndexingActive,
        Action<string> reportStatus,
        ExecutionContextToken capturedExecutionToken,
        Func<ExecutionContextToken>? readCurrentExecutionToken)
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

        CancellationTokenSource? previousCts;
        CancellationTokenSource cts;
        long analysisGeneration;
        lock (_projectAnalysisLock)
        {
            previousCts = DetachProjectAnalysisCtsNoLock();
            analysisGeneration = Interlocked.Increment(ref _projectAnalysisGeneration);
            cts = new CancellationTokenSource();
            _projectAnalysisCts = cts;
        }

        CancelCtsSafely(previousCts);

        ProjectAnalysisService service = projectContext?.Store.AnalysisService ?? _projectAnalysisService;
        ProjectAnalysisOptions options = BuildProjectAnalysisOptions(projectContext, projectRoot, forceRefresh);
        string targetHash = ProjectRuntimeDetector.ComputeProjectHash(projectRoot);

        AsyncTaskObserver.Observe(
            RunProjectAnalysisBackgroundAsync(
                service,
                projectRoot,
                targetHash,
                options,
                cts,
                analysisGeneration,
                capturedExecutionToken,
                readCurrentExecutionToken,
                projectSession,
                projectContext,
                isProgressiveIndexingActive,
                reportStatus),
            "OperationCoordinator.ProjectAnalysis");
    }

    public void CancelProjectAnalysis()
    {
        CancellationTokenSource? previousCts;
        lock (_projectAnalysisLock)
        {
            previousCts = DetachProjectAnalysisCtsNoLock();
        }

        CancelCtsSafely(previousCts);
    }

    private void ClearProjectAnalysisState()
    {
        lock (_projectAnalysisLock)
        {
            _currentProjectAnalysis = null;
            _currentProjectAnalysisReport = null;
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

    private bool IsProjectAnalysisCurrent(
        long analysisGeneration,
        ExecutionContextToken capturedToken,
        Func<ExecutionContextToken>? readCurrentToken,
        CancellationToken cancellationToken)
    {
        if (IsDisposed
            || cancellationToken.IsCancellationRequested
            || Volatile.Read(ref _projectAnalysisGeneration) != analysisGeneration)
        {
            return false;
        }

        if (capturedToken.HasSession && readCurrentToken != null)
        {
            return ExecutionContextValidator.IsSessionCurrent(capturedToken, readCurrentToken, cancellationToken);
        }

        return true;
    }

    private async Task RunProjectAnalysisBackgroundAsync(
        ProjectAnalysisService service,
        string projectRoot,
        string targetHash,
        ProjectAnalysisOptions options,
        CancellationTokenSource cts,
        long analysisGeneration,
        ExecutionContextToken capturedToken,
        Func<ExecutionContextToken>? readCurrentToken,
        ProjectSessionViewModel projectSession,
        ProjectLaunchContext? projectContext,
        Func<bool> isProgressiveIndexingActive,
        Action<string> reportStatus)
    {
        CancellationToken localToken = cts.Token;
        int operationCancelled = 0;
        OperationScope? operationScope = BeginOperationScope(
            new OperationDescriptor
            {
                Category = TaskCenterCategory.Analysis,
                Title = "Project Analysis",
                Detail = Path.GetFileName(projectRoot),
                OperationKind = "analysis.project",
                ProjectRootPath = projectRoot,
                SessionId = capturedToken.SessionId,
                SessionGeneration = capturedToken.SessionGeneration,
                TabId = capturedToken.TabId,
                TabGeneration = capturedToken.TabGeneration,
                RequestGeneration = analysisGeneration,
                CompletionStrategy = OperationCompletionStrategy.LatestWinsSupersede,
                CanCancel = true,
                Lane = ConcurrencyLane.Io,
                Priority = WorkPriority.Batch,
                ExternalCancellationToken = localToken
            },
            localToken);
        CancellationToken effectiveToken = operationScope?.CancellationToken ?? localToken;

        void OnServiceAnalysisUpdated(string updatedRoot, ProjectAnalysisReport updatedReport)
        {
            if (Volatile.Read(ref operationCancelled) != 0
                || !IsProjectAnalysisCurrent(analysisGeneration, capturedToken, readCurrentToken, effectiveToken))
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
                analysisGeneration,
                capturedToken,
                readCurrentToken,
                localToken,
                () => Volatile.Read(ref operationCancelled) != 0,
                projectSession,
                isProgressiveIndexingActive,
                reportStatus);
        }

        service.AnalysisUpdated += OnServiceAnalysisUpdated;
        try
        {
            ProjectAnalysisResult result = await service.AnalyzeProjectAsync(projectRoot, options, effectiveToken).ConfigureAwait(false);
            if (!IsProjectAnalysisCurrent(analysisGeneration, capturedToken, readCurrentToken, effectiveToken))
            {
                Interlocked.Exchange(ref operationCancelled, 1);
                operationScope?.MarkSuperseded("Project analysis superseded.");
                return;
            }

            PublishProjectAnalysisReportToUi(
                result.Report,
                result,
                analysisGeneration,
                capturedToken,
                readCurrentToken,
                localToken,
                () => Volatile.Read(ref operationCancelled) != 0,
                projectSession,
                isProgressiveIndexingActive,
                reportStatus);

            if (!IsProjectAnalysisCurrent(analysisGeneration, capturedToken, readCurrentToken, effectiveToken))
            {
                Interlocked.Exchange(ref operationCancelled, 1);
                operationScope?.MarkSuperseded("Project analysis superseded by session change.");
                return;
            }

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
                Logger.Warning($"Project analysis failed: {err}");
                operationScope?.Fail(err);
            }
            else
            {
                operationScope?.Complete();
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Exchange(ref operationCancelled, 1);
            operationScope?.MarkCancelled("Project analysis cancelled.");
        }
        catch (Exception ex)
        {
            bool alreadyRecorded = DiagnosticExceptionClassifier.IsRecorded(ex);
            operationScope?.Fail(ex);
            if (!alreadyRecorded)
            {
                Logger.Warning($"Background project analysis failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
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
            Logger.Warning($"Failed to persist project analysis summary: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    private void PublishProjectAnalysisReportToUi(
        ProjectAnalysisReport report,
        ProjectAnalysisResult? fullResult,
        long analysisGeneration,
        ExecutionContextToken capturedToken,
        Func<ExecutionContextToken>? readCurrentToken,
        CancellationToken uiCancellationToken,
        Func<bool> isOperationCancelled,
        ProjectSessionViewModel projectSession,
        Func<bool> isProgressiveIndexingActive,
        Action<string> reportStatus)
    {
        if (isOperationCancelled()
            || !IsProjectAnalysisCurrent(analysisGeneration, capturedToken, readCurrentToken, uiCancellationToken))
        {
            return;
        }

        ProjectAnalysisReport snapshot = report.Clone();

        _uiDispatcher.Post(() =>
        {
            if (isOperationCancelled()
                || !IsProjectAnalysisCurrent(analysisGeneration, capturedToken, readCurrentToken, uiCancellationToken))
            {
                return;
            }

            _currentProjectAnalysisReport = snapshot;
            if (fullResult is not null)
            {
                _currentProjectAnalysis = fullResult;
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

    private CancellationTokenSource? DetachProjectAnalysisCtsNoLock()
    {
        Interlocked.Increment(ref _projectAnalysisGeneration);
        var previous = _projectAnalysisCts;
        _projectAnalysisCts = null;
        return previous;
    }

    private static void CancelCtsSafely(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException ex)
        {
            Logger.Warning($"Project analysis cancellation raised an error: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }
}
