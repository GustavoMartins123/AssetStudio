#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using Avalonia.Controls;

namespace AssetStudio.Avalonia
{
    class GUILogger : ILogger, ISessionLogStore, ISceneEffectDiagnosticLog, IDisposable
    {
        private const int RecentRingCapacity = 256;
        private const int SpillFlushBatchSize = 64;

        public bool ShowErrorMessage;
        private static readonly AsyncLocal<int> InteractiveSuppressionDepth = new();
        private readonly Action<string> action;
        private readonly Action<string, string>? showErrorDialog;
        private readonly TimeSpan errorBatchDelay;
        private readonly object messagesLock = new();
        private readonly object _disposeLock = new();
        private readonly (LoggerEvent Event, string Message)[] _recentRing = new (LoggerEvent, string)[RecentRingCapacity];
        private readonly List<(LoggerEvent Event, string Message)> _unflushedSpillTail = new(SpillFlushBatchSize);
        private List<(LoggerEvent Event, string Message)>? _fallbackOverflow;
        private FileStream? _spillStream;
        private string? _spillFilePath;
        private long _flushedSpillBytes;
        private bool _spillFailed;
        private int _recentWriteIndex;
        private int _recentCount;
        private int _errorCount;
        private int _warningCount;
        private Timer? _flushTimer;
        private int _disposed;

        private int _pendingErrorCount;
        private int _pendingDialogCount;
        private string? _lastDialogMessage;
        private int _errorBatchPending;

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

        internal int ErrorCount => Volatile.Read(ref _errorCount);
        internal int WarningCount => Volatile.Read(ref _warningCount);

        public static IDisposable SuppressInteractivePresentation()
        {
            InteractiveSuppressionDepth.Value++;
            return new InteractiveSuppressionScope();
        }

        public static bool IsInteractivePresentationSuppressed => InteractiveSuppressionDepth.Value > 0;

        void ISceneEffectDiagnosticLog.LogPreviewRestriction(string message) => AddMessage(LoggerEvent.Warning, message);

        public void Log(LoggerEvent loggerEvent, string message)
        {
            switch (loggerEvent)
            {
                case LoggerEvent.Error:
                    AddMessage(loggerEvent, message);
                    if (!IsInteractivePresentationSuppressed)
                    {
                        if (ShowErrorMessage && showErrorDialog != null)
                        {
                            Volatile.Write(ref _lastDialogMessage, message);
                            Interlocked.Increment(ref _pendingDialogCount);
                        }

                        ScheduleErrorBatchFlush();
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

        private void ScheduleErrorBatchFlush()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Interlocked.Increment(ref _pendingErrorCount);
            TryStartErrorBatchFlush();
        }

        private void TryStartErrorBatchFlush()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _errorBatchPending, 1, 0) != 0)
            {
                return;
            }

            if (errorBatchDelay == TimeSpan.Zero)
            {
                FlushErrorBatch();
                return;
            }

            lock (_disposeLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    Interlocked.Exchange(ref _errorBatchPending, 0);
                    return;
                }

                if (_flushTimer == null)
                {
                    _flushTimer = new Timer(OnFlushTimerElapsed, null, errorBatchDelay, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    _flushTimer.Change(errorBatchDelay, Timeout.InfiniteTimeSpan);
                }
            }
        }

        private void OnFlushTimerElapsed(object? state)
        {
            try
            {
                FlushErrorBatch();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _errorBatchPending, 0);
                System.Diagnostics.Debug.WriteLine($"GUILogger batch flush failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        private void FlushErrorBatch()
        {
            Interlocked.Exchange(ref _errorBatchPending, 0);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var dialogCount = Interlocked.Exchange(ref _pendingDialogCount, 0);
            var lastMessage = Interlocked.Exchange(ref _lastDialogMessage, null);
            if (dialogCount > 0 && showErrorDialog != null && Volatile.Read(ref _disposed) == 0)
            {
                var dialogBody = dialogCount == 1
                    ? (lastMessage ?? string.Empty)
                    : $"{dialogCount} errors occurred. Last error: {lastMessage ?? string.Empty}{Environment.NewLine}{Environment.NewLine}Export errors.txt to inspect all details.";
                try
                {
                    showErrorDialog("Error", dialogBody);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"GUILogger error dialog callback failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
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

            if ((Volatile.Read(ref _pendingErrorCount) > 0 || Volatile.Read(ref _pendingDialogCount) > 0)
                && Volatile.Read(ref _disposed) == 0)
            {
                TryStartErrorBatchFlush();
            }
        }

        private void InvokeActionSafely(string message)
        {
            Action<string> callback;
            lock (_disposeLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                callback = action;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            callback(message);
        }

        private void AddMessage(LoggerEvent loggerEvent, string message)
        {
            var text = message ?? string.Empty;
            lock (messagesLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (loggerEvent == LoggerEvent.Error)
                {
                    Interlocked.Increment(ref _errorCount);
                }
                else if (loggerEvent == LoggerEvent.Warning)
                {
                    Interlocked.Increment(ref _warningCount);
                }

                _recentRing[_recentWriteIndex] = (loggerEvent, text);
                _recentWriteIndex = (_recentWriteIndex + 1) % RecentRingCapacity;
                if (_recentCount < RecentRingCapacity)
                {
                    _recentCount++;
                }

                TryAppendSpillLocked(loggerEvent, text);
            }
        }

        private void TryAppendSpillLocked(LoggerEvent loggerEvent, string message)
        {
            if (_spillFailed)
            {
                _fallbackOverflow ??= new List<(LoggerEvent, string)>();
                _fallbackOverflow.Add((loggerEvent, message));
                return;
            }

            var addedToUnflushedTail = false;
            try
            {
                if (_spillStream == null)
                {
                    var path = Path.Combine(Path.GetTempPath(), $"assetstudio-session-log-{Guid.NewGuid():N}.bin");
                    _spillStream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, bufferSize: 4096);
                    _spillFilePath = path;
                    _flushedSpillBytes = 0;
                    _unflushedSpillTail.Clear();
                }

                var byteCount = Encoding.UTF8.GetByteCount(message);
                var header = new byte[5];
                header[0] = (byte)loggerEvent;
                BitConverter.TryWriteBytes(header.AsSpan(1, 4), byteCount);
                _spillStream.Write(header, 0, header.Length);
                if (byteCount > 0)
                {
                    var utf8 = Encoding.UTF8.GetBytes(message);
                    _spillStream.Write(utf8, 0, utf8.Length);
                }

                _unflushedSpillTail.Add((loggerEvent, message));
                addedToUnflushedTail = true;

                if (_unflushedSpillTail.Count >= SpillFlushBatchSize)
                {
                    _spillStream.Flush();
                    _flushedSpillBytes = _spillStream.Position;
                    _unflushedSpillTail.Clear();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"GUILogger spill file failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                RecoverSpillToFallbackLocked(addedToUnflushedTail ? null : (loggerEvent, message));
            }
        }

        private void RecoverSpillToFallbackLocked((LoggerEvent Event, string Message)? extraEntry)
        {
            _spillFailed = true;
            var stream = _spillStream;
            var path = _spillFilePath;
            var committedBytes = _flushedSpillBytes;
            _spillStream = null;
            _spillFilePath = null;
            _flushedSpillBytes = 0;

            if (stream != null)
            {
                try { stream.Dispose(); } catch { }
            }

            _fallbackOverflow ??= new List<(LoggerEvent, string)>();

            if (committedBytes > 0 && !string.IsNullOrEmpty(path))
            {
                try
                {
                    using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var maxBytes = Math.Min(committedBytes, reader.Length);
                    _fallbackOverflow.AddRange(ReadEntriesFromStreamLocked(reader, maxBytes));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"GUILogger spill recovery read failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }

            if (_unflushedSpillTail.Count > 0)
            {
                _fallbackOverflow.AddRange(_unflushedSpillTail);
                _unflushedSpillTail.Clear();
            }

            if (extraEntry.HasValue)
            {
                _fallbackOverflow.Add(extraEntry.Value);
            }

            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch
                {
                }
            }
        }

        private static List<(LoggerEvent Event, string Message)> ReadEntriesFromStreamLocked(Stream stream, long maxBytes)
        {
            var entries = new List<(LoggerEvent Event, string Message)>();
            stream.Position = 0;

            var header = new byte[5];
            var payloadBuffer = Array.Empty<byte>();
            while (stream.Position <= maxBytes - 5 && ReadExact(stream, header, 5))
            {
                var entryEvent = (LoggerEvent)header[0];
                var byteLen = BitConverter.ToInt32(header, 1);
                if (byteLen < 0 || byteLen > maxBytes - stream.Position)
                {
                    break;
                }

                if (byteLen == 0)
                {
                    entries.Add((entryEvent, string.Empty));
                    continue;
                }

                if (payloadBuffer.Length < byteLen)
                {
                    payloadBuffer = new byte[byteLen];
                }

                if (!ReadExact(stream, payloadBuffer, byteLen))
                {
                    break;
                }

                entries.Add((entryEvent, Encoding.UTF8.GetString(payloadBuffer, 0, byteLen)));
            }

            return entries;
        }

        public string[] GetMessages(params LoggerEvent[] loggerEvents)
        {
            if (loggerEvents == null || loggerEvents.Length == 0)
            {
                return Array.Empty<string>();
            }

            lock (messagesLock)
            {
                if (_spillStream != null && !_spillFailed)
                {
                    var fromSpill = TryReadMessagesFromSpillLocked(loggerEvents);
                    if (fromSpill != null)
                    {
                        return fromSpill;
                    }
                }

                if (_fallbackOverflow != null)
                {
                    var overflowMatches = new List<string>();
                    for (var i = 0; i < _fallbackOverflow.Count; i++)
                    {
                        var entry = _fallbackOverflow[i];
                        if (MatchesEvent(entry.Event, loggerEvents))
                        {
                            overflowMatches.Add(entry.Message);
                        }
                    }

                    return overflowMatches.ToArray();
                }

                if (_recentCount == 0)
                {
                    return Array.Empty<string>();
                }

                var matches = new List<string>(_recentCount);
                var start = (_recentWriteIndex - _recentCount + RecentRingCapacity) % RecentRingCapacity;
                for (var i = 0; i < _recentCount; i++)
                {
                    var entry = _recentRing[(start + i) % RecentRingCapacity];
                    if (MatchesEvent(entry.Event, loggerEvents))
                    {
                        matches.Add(entry.Message);
                    }
                }

                return matches.ToArray();
            }
        }

        private string[]? TryReadMessagesFromSpillLocked(LoggerEvent[] loggerEvents)
        {
            var stream = _spillStream!;
            if (_unflushedSpillTail.Count > 0)
            {
                try
                {
                    stream.Flush();
                    _flushedSpillBytes = stream.Position;
                    _unflushedSpillTail.Clear();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"GUILogger spill flush failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    RecoverSpillToFallbackLocked(extraEntry: null);
                    return null;
                }
            }

            var committedBytes = _flushedSpillBytes;
            var originalPosition = stream.Position;
            stream.Position = 0;

            var results = new List<string>();
            var header = new byte[5];
            var payloadBuffer = Array.Empty<byte>();
            try
            {
                while (stream.Position <= committedBytes - 5 && ReadExact(stream, header, 5))
                {
                    var entryEvent = (LoggerEvent)header[0];
                    var byteLen = BitConverter.ToInt32(header, 1);
                    if (byteLen < 0 || byteLen > committedBytes - stream.Position)
                    {
                        break;
                    }

                    if (MatchesEvent(entryEvent, loggerEvents))
                    {
                        if (byteLen == 0)
                        {
                            results.Add(string.Empty);
                        }
                        else
                        {
                            if (payloadBuffer.Length < byteLen)
                            {
                                payloadBuffer = new byte[byteLen];
                            }

                            if (!ReadExact(stream, payloadBuffer, byteLen))
                            {
                                break;
                            }

                            results.Add(Encoding.UTF8.GetString(payloadBuffer, 0, byteLen));
                        }
                    }
                    else if (byteLen > 0)
                    {
                        stream.Seek(byteLen, SeekOrigin.Current);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"GUILogger spill read failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                RecoverSpillToFallbackLocked(extraEntry: null);
                return null;
            }
            finally
            {
                if (ReferenceEquals(_spillStream, stream))
                {
                    stream.Position = originalPosition;
                }
            }

            return results.ToArray();
        }

        private static bool ReadExact(Stream stream, byte[] buffer, int count)
        {
            var offset = 0;
            while (offset < count)
            {
                var read = stream.Read(buffer, offset, count - offset);
                if (read <= 0)
                {
                    return false;
                }

                offset += read;
            }

            return true;
        }

        private static bool MatchesEvent(LoggerEvent candidate, LoggerEvent[] filter)
        {
            for (var i = 0; i < filter.Length; i++)
            {
                if (filter[i] == candidate)
                {
                    return true;
                }
            }

            return false;
        }

        public void ClearErrors()
        {
            lock (messagesLock)
            {
                Array.Clear(_recentRing, 0, _recentRing.Length);
                _recentWriteIndex = 0;
                _recentCount = 0;
                _unflushedSpillTail.Clear();
                _flushedSpillBytes = 0;
                _fallbackOverflow?.Clear();
                if (_spillStream != null)
                {
                    try
                    {
                        _spillStream.SetLength(0);
                        _spillStream.Position = 0;
                    }
                    catch
                    {
                        DisposeAndDeleteSpillLocked();
                        _spillFailed = false;
                    }
                }
                else
                {
                    _spillFailed = false;
                }

                Interlocked.Exchange(ref _errorCount, 0);
                Interlocked.Exchange(ref _warningCount, 0);
            }

            Interlocked.Exchange(ref _pendingErrorCount, 0);
            Interlocked.Exchange(ref _pendingDialogCount, 0);
            Interlocked.Exchange(ref _lastDialogMessage, null);
        }

        private void DisposeAndDeleteSpillLocked()
        {
            var stream = _spillStream;
            var path = _spillFilePath;
            _spillStream = null;
            _spillFilePath = null;

            if (stream != null)
            {
                try { stream.Dispose(); } catch { }
            }

            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            Timer? timerToDispose;
            lock (_disposeLock)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                timerToDispose = _flushTimer;
                _flushTimer = null;
            }

            timerToDispose?.Dispose();

            lock (messagesLock)
            {
                DisposeAndDeleteSpillLocked();
                _unflushedSpillTail.Clear();
                _flushedSpillBytes = 0;
                _fallbackOverflow = null;
                Array.Clear(_recentRing, 0, _recentRing.Length);
                _recentWriteIndex = 0;
                _recentCount = 0;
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
