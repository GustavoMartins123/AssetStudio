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
        if (IsDisposed)
        {
            return null;
        }

        OperationScope? scope = null;
        if (_operationScopeFactory is not null)
        {
            try
            {
                scope = _operationScopeFactory(category, title, detail, canCancel, externalCancellationToken);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }
        else if (_taskCenter is not null)
        {
            long generation = Interlocked.Increment(ref _standaloneOperationGeneration);
            scope = new OperationScope(
                taskCenter: _taskCenter,
                fileSystem: _fileSystem,
                category: category,
                title: title,
                generationId: generation,
                projectSessionId: null,
                detail: detail,
                canCancel: canCancel,
                parentCancellationToken: CancellationToken.None,
                externalCancellationToken: externalCancellationToken);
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
        ArgumentNullException.ThrowIfNull(work);

        using OperationScope? scope = BeginOperationScope(category, title, detail, canCancel, externalCancellationToken);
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
        ArgumentNullException.ThrowIfNull(work);

        using OperationScope? scope = BeginOperationScope(category, title, detail, canCancel, externalCancellationToken);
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
            catch
            {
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
    }

    private void TrackActiveScope(OperationScope scope)
    {
        lock (_activeScopesLock)
        {
            if (IsDisposed)
            {
                try
                {
                    scope.Cancel();
                }
                catch
                {
                }
                return;
            }

            _activeScopes.Add(scope);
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
