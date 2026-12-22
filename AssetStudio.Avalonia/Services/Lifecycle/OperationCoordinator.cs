#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.ExternalMiddleware;
using AssetStudio.Scripting;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed partial class OperationCoordinator : IDisposable
{
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IClock _clock;
    private readonly IFileSystemService _fileSystem;
    private readonly ITaskCenterService? _taskCenter;
    private readonly Func<TaskCenterCategory, string, string?, bool, CancellationToken, OperationScope?>? _operationScopeFactory;
    private readonly ProjectAnalysisService _projectAnalysisService;
    private readonly Il2CppMetadataAuditService _il2CppMetadataAuditService;
    private readonly object _activeScopesLock = new();
    private readonly HashSet<OperationScope> _activeScopes = new();
    private long _standaloneOperationGeneration;
    private int _disposed;

    public OperationCoordinator(
        IUiDispatcher? uiDispatcher = null,
        IClock? clock = null,
        IFileSystemService? fileSystem = null,
        ITaskCenterService? taskCenter = null,
        Func<TaskCenterCategory, string, string?, bool, CancellationToken, OperationScope?>? operationScopeFactory = null,
        ProjectAnalysisService? projectAnalysisService = null,
        ExternalMiddlewareRegistry? externalMiddlewareRegistry = null,
        Il2CppMetadataAuditService? il2CppMetadataAuditService = null)
    {
        _uiDispatcher = uiDispatcher ?? ImmediateUiDispatcher.Instance;
        _clock = clock ?? SystemClock.Instance;
        _fileSystem = fileSystem ?? SystemFileSystemService.Instance;
        _taskCenter = taskCenter;
        _operationScopeFactory = operationScopeFactory;
        _projectAnalysisService = projectAnalysisService ?? ProjectAnalysisService.Shared;
        _externalMiddlewareRegistry = externalMiddlewareRegistry;
        _il2CppMetadataAuditService = il2CppMetadataAuditService ?? new Il2CppMetadataAuditService();
    }

    public IUiDispatcher UiDispatcher => _uiDispatcher;

    public IClock Clock => _clock;

    public IFileSystemService FileSystem => _fileSystem;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal Func<OperationDescriptor, CancellationToken, OperationScope?>? DescriptorOperationScopeFactory { get; set; }

    public int ActiveScopedOperationCount
    {
        get
        {
            lock (_activeScopesLock)
            {
                return _activeScopes.Count;
            }
        }
    }

    public OperationScope? BeginOperationScope(
        TaskCenterCategory category,
        string title,
        string? detail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        return BeginOperationScope(
            new OperationDescriptor
            {
                Category = category,
                Title = title,
                Detail = detail,
                CanCancel = canCancel,
                ExternalCancellationToken = externalCancellationToken
            },
            externalCancellationToken);
    }

    public OperationScope? BeginOperationScope(
        OperationDescriptor descriptor,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (IsDisposed)
        {
            return null;
        }

        var descriptorExternalToken = descriptor.ExternalCancellationToken;
        var hasCallerExternal = externalCancellationToken.CanBeCanceled;
        var hasDescriptorExternal = descriptorExternalToken.CanBeCanceled;
        var usesDescriptorPath = DescriptorOperationScopeFactory is not null
            || (_operationScopeFactory is null && _taskCenter is not null);
        CancellationTokenSource? linkedExternalCts = null;
        CancellationToken effectiveToken;
        if (usesDescriptorPath)
        {
            effectiveToken = descriptorExternalToken;
        }
        else if (hasCallerExternal && hasDescriptorExternal && externalCancellationToken != descriptorExternalToken)
        {
            linkedExternalCts = CancellationTokenSource.CreateLinkedTokenSource(descriptorExternalToken, externalCancellationToken);
            effectiveToken = linkedExternalCts.Token;
        }
        else
        {
            effectiveToken = hasCallerExternal ? externalCancellationToken : descriptorExternalToken;
        }

        var sessionScope = ProjectSessionScope;
        var capturedExecutionToken = ExecutionContextProvider?.Invoke() ?? ExecutionContextToken.Empty;
        var mergedDescriptor = descriptor with
        {
            ProjectKey = !string.IsNullOrWhiteSpace(descriptor.ProjectKey)
                ? descriptor.ProjectKey
                : (sessionScope?.ProjectKey ?? string.Empty),
            ProjectRootPath = !string.IsNullOrWhiteSpace(descriptor.ProjectRootPath)
                ? descriptor.ProjectRootPath
                : (sessionScope?.ProjectRootPath ?? string.Empty),
            SessionId = !string.IsNullOrWhiteSpace(descriptor.SessionId)
                ? descriptor.SessionId
                : (!string.IsNullOrEmpty(capturedExecutionToken.SessionId)
                    ? capturedExecutionToken.SessionId
                    : (sessionScope?.SessionId ?? string.Empty)),
            SessionGeneration = descriptor.SessionGeneration > 0
                ? descriptor.SessionGeneration
                : (capturedExecutionToken.SessionGeneration > 0
                    ? capturedExecutionToken.SessionGeneration
                    : (sessionScope?.SessionGeneration ?? 0L)),
            TabId = !string.IsNullOrWhiteSpace(descriptor.TabId)
                ? descriptor.TabId
                : capturedExecutionToken.TabId,
            TabGeneration = descriptor.TabGeneration > 0
                ? descriptor.TabGeneration
                : capturedExecutionToken.TabGeneration,
            RequestGeneration = descriptor.RequestGeneration > 0
                ? descriptor.RequestGeneration
                : capturedExecutionToken.RequestGeneration,
            ExternalCancellationToken = effectiveToken
        };

        OperationScope? scope = null;
        if (DescriptorOperationScopeFactory is not null)
        {
            try
            {
                scope = DescriptorOperationScopeFactory(mergedDescriptor, externalCancellationToken);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }
        else if (_operationScopeFactory is not null)
        {
            try
            {
                scope = _operationScopeFactory(
                    mergedDescriptor.Category,
                    mergedDescriptor.Title,
                    mergedDescriptor.Detail,
                    mergedDescriptor.CanCancel,
                    effectiveToken);
            }
            catch (ObjectDisposedException)
            {
                linkedExternalCts?.Dispose();
                return null;
            }
            catch
            {
                linkedExternalCts?.Dispose();
                throw;
            }

            if (linkedExternalCts is not null)
            {
                if (scope is not null)
                {
                    scope.TrackResource(linkedExternalCts);
                }
                else
                {
                    linkedExternalCts.Dispose();
                }
            }
        }
        else if (_taskCenter is not null)
        {
            long generation = Interlocked.Increment(ref _standaloneOperationGeneration);
            scope = new OperationScope(
                taskCenter: _taskCenter,
                fileSystem: _fileSystem,
                category: mergedDescriptor.Category,
                title: mergedDescriptor.Title,
                generationId: generation,
                projectSessionId: mergedDescriptor.SessionId,
                detail: mergedDescriptor.Detail,
                canCancel: mergedDescriptor.CanCancel,
                parentCancellationToken: sessionScope?.CancellationToken ?? CancellationToken.None,
                externalCancellationToken: externalCancellationToken,
                onDisposed: null,
                onDisposalError: null,
                descriptor: mergedDescriptor,
                executionContext: capturedExecutionToken.IsEmpty ? null : capturedExecutionToken,
                projectKey: mergedDescriptor.ProjectKey,
                resourceAccess: ResourceAccessCoordinator.Shared);
        }

        if (scope is not null)
        {
            TrackActiveScope(scope);
        }

        return scope;
    }

    public async Task<T> RunScopedOperationAsync<T>(
        TaskCenterCategory category,
        string title,
        Func<OperationScope?, CancellationToken, Task<T>> work,
        string? detail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        return await RunScopedOperationAsync(
            new OperationDescriptor
            {
                Category = category,
                Title = title,
                Detail = detail,
                CanCancel = canCancel,
                ExternalCancellationToken = externalCancellationToken
            },
            work,
            externalCancellationToken).ConfigureAwait(false);
    }

    public async Task<T> RunScopedOperationAsync<T>(
        OperationDescriptor descriptor,
        Func<OperationScope?, CancellationToken, Task<T>> work,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(work);

        using OperationScope? scope = BeginOperationScope(descriptor, externalCancellationToken);
        CancellationToken effectiveToken = scope?.CancellationToken ?? externalCancellationToken;
        try
        {
            T result = await work(scope, effectiveToken).ConfigureAwait(false);
            scope?.Complete();
            return result;
        }
        catch (OperationCanceledException)
        {
            scope?.MarkCancelled();
            throw;
        }
        catch (Exception ex)
        {
            scope?.Fail(ex);
            throw;
        }
    }

    public async Task RunScopedOperationAsync(
        TaskCenterCategory category,
        string title,
        Func<OperationScope?, CancellationToken, Task> work,
        string? detail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
    {
        await RunScopedOperationAsync(
            new OperationDescriptor
            {
                Category = category,
                Title = title,
                Detail = detail,
                CanCancel = canCancel,
                ExternalCancellationToken = externalCancellationToken
            },
            work,
            externalCancellationToken).ConfigureAwait(false);
    }

    public async Task RunScopedOperationAsync(
        OperationDescriptor descriptor,
        Func<OperationScope?, CancellationToken, Task> work,
        CancellationToken externalCancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(work);

        using OperationScope? scope = BeginOperationScope(descriptor, externalCancellationToken);
        CancellationToken effectiveToken = scope?.CancellationToken ?? externalCancellationToken;
        try
        {
            await work(scope, effectiveToken).ConfigureAwait(false);
            scope?.Complete();
        }
        catch (OperationCanceledException)
        {
            scope?.MarkCancelled();
            throw;
        }
        catch (Exception ex)
        {
            scope?.Fail(ex);
            throw;
        }
    }

    public int CancelActiveOperations()
    {
        OperationScope[] snapshot;
        lock (_activeScopesLock)
        {
            snapshot = _activeScopes.ToArray();
        }

        int cancelled = 0;
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                snapshot[i].Cancel();
                cancelled++;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to cancel active operation scope: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        return cancelled;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelProjectAnalysis();
        CancelActiveOperations();
        DisposePluginRuntime();
        ClearRetainedReferences();
    }

    private void ClearRetainedReferences()
    {
        ClearProjectAnalysisState();
        ClearGlobalSearchContext();
        ExecutionContextProvider = null;
        DescriptorOperationScopeFactory = null;
        ProjectAnalysisReportUpdated = null;
        ProjectSessionScope = null;
        _lastLoadedPaths = null;
        _lastDetectedBarriers.Clear();
    }

    private void TrackActiveScope(OperationScope scope)
    {
        var shouldCancel = false;
        lock (_activeScopesLock)
        {
            if (IsDisposed)
            {
                shouldCancel = true;
            }
            else
            {
                _activeScopes.Add(scope);
            }
        }

        if (shouldCancel)
        {
            try
            {
                scope.Cancel();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to cancel operation scope created during shutdown: {ex.Message}");
            }

            return;
        }

        try
        {
            scope.TrackCleanup(() => UnregisterActiveScope(scope));
        }
        catch (ObjectDisposedException)
        {
            UnregisterActiveScope(scope);
        }
    }

    private void UnregisterActiveScope(OperationScope scope)
    {
        lock (_activeScopesLock)
        {
            _activeScopes.Remove(scope);
        }
    }
}
