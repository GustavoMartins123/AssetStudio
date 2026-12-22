#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using Avalonia.Controls;

namespace AssetStudio.Avalonia
{
    class GUILogger : ILogger, ISessionLogStore, IDisposable
    {
        public bool ShowErrorMessage;
        private static readonly AsyncLocal<int> InteractiveSuppressionDepth = new();
        private readonly Action<string> action;
        private readonly Action<string, string>? showErrorDialog;
        private readonly TimeSpan errorBatchDelay;
        private readonly List<(LoggerEvent Event, string Message)> messages = new();
        private readonly object messagesLock = new();
        private readonly object _disposeLock = new();
        private readonly CancellationTokenSource _disposeCts = new();
        private int _disposed;

        private int _pendingErrorCount;
        private int _errorStatusPending;

        public GUILogger(Action<string> action, Window? owner = null)
            : this(action, (title, message) => MessageBox.Show(owner, message, title))
        {
        }

        internal GUILogger(Action<string> action, Action<string, string>? showErrorDialog, TimeSpan? errorBatchDelay = null)
        {
            this.action = action ?? throw new ArgumentNullException(nameof(action));
            this.showErrorDialog = showErrorDialog;
            this.errorBatchDelay = errorBatchDelay is { } delay && delay >= TimeSpan.Zero
                ? delay
                : TimeSpan.FromMilliseconds(200);
        }

        internal GUILogger(Action<string> action, INotificationService notificationService, TimeSpan? errorBatchDelay = null)
            : this(
                action,
                notificationService == null
                    ? throw new ArgumentNullException(nameof(notificationService))
                    : (title, message) => notificationService.Show(title, message, NotificationSeverity.Error),
                errorBatchDelay)
        {
        }

        public static IDisposable SuppressInteractivePresentation()
        {
            InteractiveSuppressionDepth.Value++;
            return new InteractiveSuppressionScope();
        }

        public static bool IsInteractivePresentationSuppressed => InteractiveSuppressionDepth.Value > 0;

        public void Log(LoggerEvent loggerEvent, string message)
        {
            switch (loggerEvent)
            {
                case LoggerEvent.Error:
                    AddMessage(loggerEvent, message);
                    if (!IsInteractivePresentationSuppressed)
                    {
                        if (ShowErrorMessage)
                        {
                            showErrorDialog?.Invoke("Error", message);
                        }
                        ScheduleErrorStatusUpdate();
                    }
                    break;
                case LoggerEvent.Warning:
                    AddMessage(loggerEvent, message);
                    InvokeActionSafely(message);
                    break;
                default:
                    InvokeActionSafely(message);
                    break;
            }
        }

        private void ScheduleErrorStatusUpdate()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Interlocked.Increment(ref _pendingErrorCount);
            TryStartErrorStatusFlush();
        }

        private void TryStartErrorStatusFlush()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _errorStatusPending, 1, 0) == 0)
            {
                if (errorBatchDelay == TimeSpan.Zero)
                {
                    FlushErrorStatusUpdate();
                    return;
                }

                CancellationToken token;
                lock (_disposeLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        Interlocked.Exchange(ref _errorStatusPending, 0);
                        return;
                    }

                    token = _disposeCts.Token;
                }

                var flushTask = FlushErrorStatusAfterDelayAsync(token);
                AsyncTaskObserver.Observe(flushTask, "gui-logger-error-batch-flush");
            }
        }

        private async Task FlushErrorStatusAfterDelayAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(errorBatchDelay, token).ConfigureAwait(false);
                FlushErrorStatusUpdate();
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref _errorStatusPending, 0);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _errorStatusPending, 0);
                System.Diagnostics.Debug.WriteLine($"GUILogger batch flush failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        private void FlushErrorStatusUpdate()
        {
            Interlocked.Exchange(ref _errorStatusPending, 0);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var count = Interlocked.Exchange(ref _pendingErrorCount, 0);
            if (count > 0 && Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    InvokeActionSafely($"Error logged ({count} new). Export errors.txt to inspect details.");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"GUILogger status callback failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }

            if (Volatile.Read(ref _pendingErrorCount) > 0 && Volatile.Read(ref _disposed) == 0)
            {
                TryStartErrorStatusFlush();
            }
        }

        private void InvokeActionSafely(string message)
        {
            lock (_disposeLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                action(message);
            }
        }

        private void AddMessage(LoggerEvent loggerEvent, string message)
        {
            lock (messagesLock)
            {
                messages.Add((loggerEvent, message));
            }
        }

        public string[] GetMessages(params LoggerEvent[] loggerEvents)
        {
            lock (messagesLock)
            {
                return messages
                    .Where(x => loggerEvents.Contains(x.Event))
                    .Select(x => x.Message)
                    .ToArray();
            }
        }

        public void ClearErrors()
        {
            lock (messagesLock)
            {
                messages.Clear();
            }
            Interlocked.Exchange(ref _pendingErrorCount, 0);
        }

        public void Dispose()
        {
            lock (_disposeLock)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                try
                {
                    _disposeCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                _disposeCts.Dispose();
            }
        }

        private sealed class InteractiveSuppressionScope : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                var next = InteractiveSuppressionDepth.Value - 1;
                InteractiveSuppressionDepth.Value = next > 0 ? next : 0;
            }
        }
    }
}
