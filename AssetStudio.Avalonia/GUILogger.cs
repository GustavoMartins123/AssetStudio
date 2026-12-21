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
    class GUILogger : ILogger, ISessionLogStore
    {
        public bool ShowErrorMessage;
        private readonly Action<string> action;
        private readonly Action<string, string>? showErrorDialog;
        private readonly TimeSpan errorBatchDelay;
        private readonly List<(LoggerEvent Event, string Message)> messages = new();
        private readonly object messagesLock = new();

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

        public void Log(LoggerEvent loggerEvent, string message)
        {
            switch (loggerEvent)
            {
                case LoggerEvent.Error:
                    AddMessage(loggerEvent, message);
                    if (ShowErrorMessage)
                    {
                        showErrorDialog?.Invoke("Error", message);
                    }
                    ScheduleErrorStatusUpdate();
                    break;
                case LoggerEvent.Warning:
                    AddMessage(loggerEvent, message);
                    action(message);
                    break;
                default:
                    action(message);
                    break;
            }
        }

        private void ScheduleErrorStatusUpdate()
        {
            Interlocked.Increment(ref _pendingErrorCount);
            if (Interlocked.CompareExchange(ref _errorStatusPending, 1, 0) == 0)
            {
                if (errorBatchDelay == TimeSpan.Zero)
                {
                    FlushErrorStatusUpdate();
                    return;
                }

                Task.Delay(errorBatchDelay).ContinueWith(_ => FlushErrorStatusUpdate(), TaskScheduler.Default);
            }
        }

        private void FlushErrorStatusUpdate()
        {
            var count = Interlocked.Exchange(ref _pendingErrorCount, 0);
            Interlocked.Exchange(ref _errorStatusPending, 0);
            action($"Error logged ({count} new). Export errors.txt to inspect details.");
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
    }
}
