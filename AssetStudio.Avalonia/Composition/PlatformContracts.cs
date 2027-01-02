#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;

namespace AssetStudio.Avalonia.Composition;

public enum UiDispatchPriority
{
    Normal = 0,
    Background = 1,
    Render = 2
}

public interface IUiDispatcher
{
    bool CheckAccess();

    void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal);

    Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal);

    Task<T> InvokeAsync<T>(Func<T> func, UiDispatchPriority priority = UiDispatchPriority.Normal);

    Task InvokeAsync(Func<Task> asyncAction, UiDispatchPriority priority = UiDispatchPriority.Normal);

    Task<T> InvokeAsync<T>(Func<Task<T>> asyncFunc, UiDispatchPriority priority = UiDispatchPriority.Normal);
}

public interface IClipboardService
{
    Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default);
}

public interface IProcessLauncher
{
    bool OpenUrl(string url);

    bool OpenPathInExplorer(string path);

    bool RevealFileInExplorer(string filePath);

    bool OpenFileWithDefaultApp(string filePath);

    bool LaunchExecutable(string filePath, IReadOnlyList<string>? arguments = null, string? workingDirectory = null);
}

public interface IClock
{
    DateTime UtcNow { get; }

    DateTime Now { get; }

    long Timestamp { get; }

    double GetElapsedMilliseconds(long startingTimestamp);
}

public interface IFileSystemService
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    void CreateDirectory(string path);

    string GetFullPath(string path);

    Stream OpenRead(string path);

    Stream OpenWrite(string path, bool overwrite = true);

    Task WriteAllTextAsync(string path, string contents, Encoding? encoding = null, CancellationToken cancellationToken = default);

    Task<string> ReadAllTextAsync(string path, Encoding? encoding = null, CancellationToken cancellationToken = default);

    void DeleteFileIfExists(string path);

    void DeleteDirectoryIfExists(string path, bool recursive = true);

    string CreateTempFilePath(string prefix, string extension);
}

public enum NotificationSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public interface INotificationService
{
    void Show(string title, string message, NotificationSeverity severity = NotificationSeverity.Info);

    Task ShowAsync(string title, string message, NotificationSeverity severity = NotificationSeverity.Info, CancellationToken cancellationToken = default);

    void PublishStatus(string statusText);
}

public interface IPlatformCapabilitiesService
{
    string OperatingSystemDescription { get; }

    string ProcessArchitecture { get; }

    string RuntimeDescription { get; }

    int ProcessorCount { get; }

    bool IsWindows { get; }

    bool IsLinux { get; }

    bool IsMacOS { get; }

    bool IsCaseSensitiveFileSystem { get; }

    bool IsShaderPreviewAvailable { get; }

    ShaderPreviewBackendKind? PreferredShaderBackend { get; }

    string? PreferredShaderBackendName { get; }

    AudioPlatformKind AudioPlatform { get; }

    string PreferredPcmAudioBackendName { get; }
}

public interface IWindowInteractionHost
{
    bool HasActiveWindow { get; }

    bool IsActiveWindowVisible { get; }

    void Activate();

    void RequestClose();

    void RequestApplicationShutdown(int exitCode = 0);

    IDialogService CreateDialogService();

    IClipboardService CreateClipboardService();
}

public interface ITaskCenterService : IDisposable
{
    event Action<TaskCenterChangeEvent>? TaskChanged;

    int MaxConcurrency { get; }

    TaskCenterTaskHandle BeginTrackedTask(
        TaskCenterCategory category,
        string title,
        string? detail = null,
        bool canCancel = true,
        Action? onCancelRequested = null,
        bool startImmediately = true);

    Task<T> EnqueueAsync<T>(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default);

    Task EnqueueAsync(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default);

    Task<T> RunTaskAsync<T>(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default);

    Task RunTaskAsync(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default);

    bool CancelTask(string taskId);

    int CancelAllActive();

    int ClearCompletedHistory();

    TaskCenterEntry? GetTask(string taskId);

    IReadOnlyList<TaskCenterEntry> GetSnapshot();

    string BuildDiagnosticsReport(LocalizationService? localization = null);
}

public interface ITaskCenterOperationService : ITaskCenterService
{
    TaskCenterTaskHandle BeginOperation(OperationDescriptor descriptor);

    Task<T> EnqueueOperationAsync<T>(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work);

    Task EnqueueOperationAsync(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work);

    Task<T> RunOperationAsync<T>(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work);

    Task RunOperationAsync(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work);

    int CancelSessionTasks(string sessionId);

    int CancelProjectTasks(string projectKey);

    int ClearCompletedHistoryForSession(string sessionId);

    IReadOnlyList<TaskCenterEntry> GetSessionSnapshot(string sessionId);

    void MarkSuperseded(string taskId, string? detail = null);

    void MarkPaused(string taskId, string? detail = null);

    void SetResult(
        string taskId,
        OperationOutcomeKind outcome,
        string? summary = null,
        IReadOnlyList<OperationDiagnosticRecord>? diagnostics = null);
}

public interface ISessionLogStore
{
    string[] GetMessages(params LoggerEvent[] loggerEvents);

    void ClearErrors();
}

public interface IUnexpectedErrorPresenter
{
    UnexpectedErrorViewModel Errors { get; }

    void Report(string source, Exception? exception, string? logPath);

    void ShowReport();
}

public sealed class TaskCenterServiceAdapter : ITaskCenterOperationService
{
    private readonly bool _ownsInner;
    private int _disposed;

    public TaskCenterServiceAdapter(TaskCenterService inner, bool ownsInner = true)
    {
        Inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _ownsInner = ownsInner;
    }

    public TaskCenterService Inner { get; }

    public event Action<TaskCenterChangeEvent>? TaskChanged
    {
        add => Inner.TaskChanged += value;
        remove => Inner.TaskChanged -= value;
    }

    public int MaxConcurrency => Inner.MaxConcurrency;

    public TaskCenterTaskHandle BeginTrackedTask(
        TaskCenterCategory category,
        string title,
        string? detail = null,
        bool canCancel = true,
        Action? onCancelRequested = null,
        bool startImmediately = true)
        => Inner.BeginTrackedTask(category, title, detail, canCancel, onCancelRequested, startImmediately);

    public TaskCenterTaskHandle BeginOperation(OperationDescriptor descriptor)
        => Inner.BeginOperation(descriptor);

    public Task<T> EnqueueAsync<T>(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
        => Inner.EnqueueAsync(category, title, work, initialDetail, canCancel, externalCancellationToken);

    public Task EnqueueAsync(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
        => Inner.EnqueueAsync(category, title, work, initialDetail, canCancel, externalCancellationToken);

    public Task<T> EnqueueOperationAsync<T>(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work)
        => Inner.EnqueueOperationAsync(descriptor, work);

    public Task EnqueueOperationAsync(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work)
        => Inner.EnqueueOperationAsync(descriptor, work);

    public Task<T> RunTaskAsync<T>(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
        => Inner.RunTaskAsync(category, title, work, initialDetail, canCancel, externalCancellationToken);

    public Task RunTaskAsync(
        TaskCenterCategory category,
        string title,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work,
        string? initialDetail = null,
        bool canCancel = true,
        CancellationToken externalCancellationToken = default)
        => Inner.RunTaskAsync(category, title, work, initialDetail, canCancel, externalCancellationToken);

    public Task<T> RunOperationAsync<T>(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task<T>> work)
        => Inner.RunOperationAsync(descriptor, work);

    public Task RunOperationAsync(
        OperationDescriptor descriptor,
        Func<TaskCenterTaskHandle, CancellationToken, Task> work)
        => Inner.RunOperationAsync(descriptor, work);

    public bool CancelTask(string taskId) => Inner.CancelTask(taskId);

    public int CancelAllActive() => Inner.CancelAllActive();

    public int CancelSessionTasks(string sessionId) => Inner.CancelSessionTasks(sessionId);

    public int CancelProjectTasks(string projectKey) => Inner.CancelProjectTasks(projectKey);

    public int ClearCompletedHistory() => Inner.ClearCompletedHistory();

    public int ClearCompletedHistoryForSession(string sessionId) => Inner.ClearCompletedHistoryForSession(sessionId);

    public TaskCenterEntry? GetTask(string taskId) => Inner.GetTask(taskId);

    public IReadOnlyList<TaskCenterEntry> GetSnapshot() => Inner.GetSnapshot();

    public IReadOnlyList<TaskCenterEntry> GetSessionSnapshot(string sessionId) => Inner.GetSessionSnapshot(sessionId);

    public void MarkSuperseded(string taskId, string? detail = null) => Inner.MarkSuperseded(taskId, detail);

    public void MarkPaused(string taskId, string? detail = null) => Inner.MarkPaused(taskId, detail);

    public void SetResult(
        string taskId,
        OperationOutcomeKind outcome,
        string? summary = null,
        IReadOnlyList<OperationDiagnosticRecord>? diagnostics = null)
        => Inner.SetResult(taskId, outcome, summary, diagnostics);

    public string BuildDiagnosticsReport(LocalizationService? localization = null) => Inner.BuildDiagnosticsReport(localization);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsInner)
        {
            Inner.Dispose();
        }
    }
}

public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public static AvaloniaUiDispatcher Instance { get; } = new();

    public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

    public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(action);
        Dispatcher.UIThread.Post(action, ToAvaloniaPriority(priority));
    }

    public async Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(action, ToAvaloniaPriority(priority)).GetTask().ConfigureAwait(false);
    }

    public async Task<T> InvokeAsync<T>(Func<T> func, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (Dispatcher.UIThread.CheckAccess())
        {
            return func();
        }

        return await Dispatcher.UIThread.InvokeAsync(func, ToAvaloniaPriority(priority)).GetTask().ConfigureAwait(false);
    }

    public async Task InvokeAsync(Func<Task> asyncAction, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(asyncAction);
        if (Dispatcher.UIThread.CheckAccess())
        {
            await asyncAction().ConfigureAwait(false);
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(asyncAction, ToAvaloniaPriority(priority)).ConfigureAwait(false);
    }

    public async Task<T> InvokeAsync<T>(Func<Task<T>> asyncFunc, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(asyncFunc);
        if (Dispatcher.UIThread.CheckAccess())
        {
            return await asyncFunc().ConfigureAwait(false);
        }

        return await Dispatcher.UIThread.InvokeAsync(asyncFunc, ToAvaloniaPriority(priority)).ConfigureAwait(false);
    }

    private static DispatcherPriority ToAvaloniaPriority(UiDispatchPriority priority) => priority switch
    {
        UiDispatchPriority.Background => DispatcherPriority.Background,
        UiDispatchPriority.Render => DispatcherPriority.Render,
        _ => DispatcherPriority.Normal
    };
}

public sealed class ImmediateUiDispatcher : IUiDispatcher
{
    public static ImmediateUiDispatcher Instance { get; } = new();

    public bool CheckAccess() => true;

    public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }

    public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
        return Task.CompletedTask;
    }

    public Task<T> InvokeAsync<T>(Func<T> func, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(func);
        return Task.FromResult(func());
    }

    public Task InvokeAsync(Func<Task> asyncAction, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(asyncAction);
        return asyncAction();
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> asyncFunc, UiDispatchPriority priority = UiDispatchPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(asyncFunc);
        return asyncFunc();
    }
}

public sealed class SystemClock : IClock
{
    public static SystemClock Instance { get; } = new();

    public DateTime UtcNow => DateTime.UtcNow;

    public DateTime Now => DateTime.Now;

    public long Timestamp => Stopwatch.GetTimestamp();

    public double GetElapsedMilliseconds(long startingTimestamp)
    {
        var elapsed = Stopwatch.GetTimestamp() - startingTimestamp;
        return elapsed <= 0 ? 0.0 : elapsed * 1000.0 / Stopwatch.Frequency;
    }
}

public sealed class SystemFileSystemService : IFileSystemService
{
    public static SystemFileSystemService Instance { get; } = new();

    public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public bool DirectoryExists(string path) => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);

    public void CreateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Directory.CreateDirectory(path);
    }

    public string GetFullPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetFullPath(path);
    }

    public Stream OpenRead(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public Stream OpenWrite(string path, bool overwrite = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        return new FileStream(path, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    public async Task WriteAllTextAsync(
        string path,
        string contents,
        Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await File.WriteAllTextAsync(path, contents ?? string.Empty, encoding ?? Encoding.UTF8, cancellationToken).ConfigureAwait(false);
    }

    public Task<string> ReadAllTextAsync(
        string path,
        Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return File.ReadAllTextAsync(path, encoding ?? Encoding.UTF8, cancellationToken);
    }

    public void DeleteFileIfExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        File.Delete(path);
    }

    public void DeleteDirectoryIfExists(string path, bool recursive = true)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        Directory.Delete(path, recursive);
    }

    public string CreateTempFilePath(string prefix, string extension)
    {
        var safePrefix = string.IsNullOrWhiteSpace(prefix) ? "assetstudio" : prefix.Trim();
        var safeExt = string.IsNullOrWhiteSpace(extension)
            ? ".tmp"
            : (extension.StartsWith('.') ? extension : "." + extension);
        return Path.Combine(Path.GetTempPath(), $"{safePrefix}-{Guid.NewGuid():N}{safeExt}");
    }
}

public sealed class SystemProcessLauncher : IProcessLauncher
{
    public static SystemProcessLauncher Instance { get; } = new();

    public bool OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool OpenPathInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (Directory.Exists(path))
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                else if (OperatingSystem.IsMacOS())
                {
                    var startInfo = new ProcessStartInfo("open") { UseShellExecute = false };
                    startInfo.ArgumentList.Add(path);
                    Process.Start(startInfo);
                }
                else
                {
                    var startInfo = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                    startInfo.ArgumentList.Add(path);
                    Process.Start(startInfo);
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        if (File.Exists(path))
        {
            return RevealFileInExplorer(path);
        }

        return false;
    }

    public bool RevealFileInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || (!File.Exists(filePath) && !Directory.Exists(filePath)))
        {
            return false;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                var cleanPath = filePath.Replace("\"", string.Empty, StringComparison.Ordinal);
                if (cleanPath.EndsWith("\\", StringComparison.Ordinal))
                {
                    cleanPath += ".";
                }

                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{cleanPath}\"") { UseShellExecute = true });
                return true;
            }

            if (OperatingSystem.IsMacOS())
            {
                var startInfo = new ProcessStartInfo("open") { UseShellExecute = false };
                startInfo.ArgumentList.Add("-R");
                startInfo.ArgumentList.Add(filePath);
                Process.Start(startInfo);
                return true;
            }

            var folder = Directory.Exists(filePath) ? filePath : Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(folder))
            {
                return false;
            }

            var linuxStartInfo = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            linuxStartInfo.ArgumentList.Add(folder);
            Process.Start(linuxStartInfo);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool OpenFileWithDefaultApp(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                var startInfo = new ProcessStartInfo("open") { UseShellExecute = false };
                startInfo.ArgumentList.Add(filePath);
                Process.Start(startInfo);
            }
            else
            {
                var startInfo = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                startInfo.ArgumentList.Add(filePath);
                Process.Start(startInfo);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool LaunchExecutable(string filePath, IReadOnlyList<string>? arguments = null, string? workingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo(filePath)
            {
                UseShellExecute = false
            };

            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            if (arguments != null)
            {
                for (var i = 0; i < arguments.Count; i++)
                {
                    if (arguments[i] != null)
                    {
                        startInfo.ArgumentList.Add(arguments[i]);
                    }
                }
            }

            Process.Start(startInfo);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

public sealed class AvaloniaClipboardService : IClipboardService
{
    private readonly Func<Window?> _ownerProvider;
    private readonly IUiDispatcher _uiDispatcher;

    public AvaloniaClipboardService(Func<Window?> ownerProvider, IUiDispatcher? uiDispatcher = null)
    {
        _ownerProvider = ownerProvider ?? throw new ArgumentNullException(nameof(ownerProvider));
        _uiDispatcher = uiDispatcher ?? AvaloniaUiDispatcher.Instance;
    }

    public Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }

        return _uiDispatcher.InvokeAsync(async () =>
        {
            var owner = _ownerProvider();
            var clipboard = owner != null ? TopLevel.GetTopLevel(owner)?.Clipboard : null;
            if (clipboard == null)
            {
                return false;
            }

            await clipboard.SetTextAsync(text ?? string.Empty).ConfigureAwait(false);
            return true;
        });
    }
}

public sealed class AvaloniaNotificationService : INotificationService
{
    private readonly Func<Window?> _ownerProvider;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Action<string>? _statusSink;

    public AvaloniaNotificationService(
        Func<Window?> ownerProvider,
        IUiDispatcher? uiDispatcher = null,
        Action<string>? statusSink = null)
    {
        _ownerProvider = ownerProvider ?? throw new ArgumentNullException(nameof(ownerProvider));
        _uiDispatcher = uiDispatcher ?? AvaloniaUiDispatcher.Instance;
        _statusSink = statusSink;
    }

    public void Show(string title, string message, NotificationSeverity severity = NotificationSeverity.Info)
    {
        var effectiveTitle = ResolveTitle(title, severity);
        var effectiveMessage = message ?? string.Empty;
        _uiDispatcher.Post(() => MessageBox.Show(_ownerProvider(), effectiveMessage, effectiveTitle));
    }

    public Task ShowAsync(
        string title,
        string message,
        NotificationSeverity severity = NotificationSeverity.Info,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var effectiveTitle = ResolveTitle(title, severity);
        var effectiveMessage = message ?? string.Empty;
        return _uiDispatcher.InvokeAsync(() => MessageBox.Show(_ownerProvider(), effectiveMessage, effectiveTitle));
    }

    public void PublishStatus(string statusText)
    {
        _statusSink?.Invoke(statusText ?? string.Empty);
    }

    private static string ResolveTitle(string title, NotificationSeverity severity)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            return title;
        }

        return severity switch
        {
            NotificationSeverity.Error => "Error",
            NotificationSeverity.Warning => "Warning",
            _ => "Message"
        };
    }
}

public sealed class DefaultPlatformCapabilitiesService : IPlatformCapabilitiesService
{
    private readonly IShaderPreviewRendererFactory _shaderFactory;
    private readonly IAudioBackendFactory _audioFactory;

    public DefaultPlatformCapabilitiesService()
        : this(ShaderPreviewRendererFactory.Default, PlatformAudioBackendFactory.Default)
    {
    }

    internal DefaultPlatformCapabilitiesService(
        IShaderPreviewRendererFactory? shaderFactory,
        IAudioBackendFactory? audioFactory = null)
    {
        _shaderFactory = shaderFactory ?? ShaderPreviewRendererFactory.Default;
        _audioFactory = audioFactory ?? PlatformAudioBackendFactory.Default;
    }

    public string OperatingSystemDescription => RuntimeInformation.OSDescription;

    public string ProcessArchitecture => RuntimeInformation.OSArchitecture.ToString();

    public string RuntimeDescription => RuntimeInformation.FrameworkDescription;

    public int ProcessorCount => Environment.ProcessorCount;

    public bool IsWindows => OperatingSystem.IsWindows();

    public bool IsLinux => OperatingSystem.IsLinux();

    public bool IsMacOS => OperatingSystem.IsMacOS();

    public bool IsCaseSensitiveFileSystem => OperatingSystem.IsLinux();

    public bool IsShaderPreviewAvailable => _shaderFactory.IsAvailable;

    public ShaderPreviewBackendKind? PreferredShaderBackend => _shaderFactory.PreferredBackend;

    public string? PreferredShaderBackendName => _shaderFactory.PreferredBackendName;

    public AudioPlatformKind AudioPlatform => _audioFactory.Platform;

    public string PreferredPcmAudioBackendName => _audioFactory.PreferredPcmBackendName;
}

public sealed class DesktopWindowInteractionHost : IWindowInteractionHost
{
    private readonly Func<IClassicDesktopStyleApplicationLifetime?> _lifetimeProvider;
    private readonly Func<Window?> _windowProvider;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly Func<Window?, IDialogService> _dialogServiceFactory;

    public DesktopWindowInteractionHost(
        Func<IClassicDesktopStyleApplicationLifetime?> lifetimeProvider,
        Func<Window?>? windowProvider = null,
        IUiDispatcher? uiDispatcher = null,
        Func<Window?, IDialogService>? dialogServiceFactory = null)
    {
        _lifetimeProvider = lifetimeProvider ?? throw new ArgumentNullException(nameof(lifetimeProvider));
        _uiDispatcher = uiDispatcher ?? AvaloniaUiDispatcher.Instance;
        _windowProvider = windowProvider ?? ResolveDefaultActiveWindow;
        _dialogServiceFactory = dialogServiceFactory ?? (static owner => new AvaloniaDialogService(owner));
    }

    public bool HasActiveWindow => _windowProvider() != null;

    public bool IsActiveWindowVisible => _windowProvider()?.IsVisible == true;

    public void Activate()
    {
        _uiDispatcher.Post(() =>
        {
            try
            {
                _windowProvider()?.Activate();
            }
            catch
            {
            }
        });
    }

    public void RequestClose()
    {
        _uiDispatcher.Post(() =>
        {
            try
            {
                _windowProvider()?.Close();
            }
            catch
            {
            }
        });
    }

    public void RequestApplicationShutdown(int exitCode = 0)
    {
        _uiDispatcher.Post(() =>
        {
            var desktop = _lifetimeProvider();
            if (desktop != null)
            {
                desktop.Shutdown(exitCode);
            }
            else
            {
                Environment.Exit(exitCode);
            }
        });
    }

    public IDialogService CreateDialogService() => _dialogServiceFactory(_windowProvider());

    public IClipboardService CreateClipboardService() => new AvaloniaClipboardService(_windowProvider, _uiDispatcher);

    private Window? ResolveDefaultActiveWindow()
    {
        var desktop = _lifetimeProvider();
        if (desktop == null)
        {
            return null;
        }

        foreach (var window in desktop.Windows)
        {
            if (window.IsActive && window.IsVisible)
            {
                return window;
            }
        }

        return desktop.MainWindow is { IsVisible: true } mainWindow ? mainWindow : desktop.MainWindow;
    }
}

public sealed class HeadlessDialogService : IDialogService
{
    public static HeadlessDialogService Instance { get; } = new();

    public Task<IReadOnlyList<string>> PickOpenFilesAsync(FilePickerRequest request)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public Task<string?> PickOpenFolderAsync(FolderPickerRequest request)
        => Task.FromResult<string?>(null);

    public Task<string?> PickSaveFileAsync(SaveFilePickerRequest request)
        => Task.FromResult<string?>(null);

    public Task ShowMessageAsync(string title, string message)
        => Task.CompletedTask;

    public Task ShowErrorAsync(string title, string message)
        => Task.CompletedTask;

    public Task<bool> ConfirmAsync(string title, string message)
        => Task.FromResult(false);

    public Task<RiskyLoadChoice> ShowRiskyLoadDialogAsync(string title, string message)
        => Task.FromResult(RiskyLoadChoice.Cancel);

    public Task<bool> ShowExportOptionsAsync(AppSettings settings)
        => Task.FromResult(false);

    public Task<ProjectManagerDialogResult?> ShowProjectManagerAsync(string? activeProjectPath)
        => Task.FromResult<ProjectManagerDialogResult?>(null);

    public Task<bool> CopyTextToClipboardAsync(string text)
        => Task.FromResult(false);

    public Task<bool> OpenPathInExplorerAsync(string path)
        => Task.FromResult(false);

    public Task<bool> OpenUrlAsync(string url)
        => Task.FromResult(false);
}
