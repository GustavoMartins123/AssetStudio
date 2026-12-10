using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AssetStudio.Avalonia.Services;

public sealed class CrashLogWriter
{
    public const int MaxRememberedErrors = 256;
    public const int MaxRepeatSummaryLength = 300;

    private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss";
    private const string MissingExceptionText = "No managed exception object was available.";

    private readonly IReadOnlyList<string> _candidatePaths;
    private readonly Func<DateTime> _now;
    private readonly Dictionary<string, LoggedError> _loggedErrors = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public CrashLogWriter(IReadOnlyList<string> candidatePaths, Func<DateTime>? now = null)
    {
        ArgumentNullException.ThrowIfNull(candidatePaths);
        _candidatePaths = candidatePaths;
        _now = now ?? (static () => DateTime.Now);
    }

    public string? Write(string title, Exception? exception)
    {
        var details = exception?.ToString() ?? MissingExceptionText;
        var fingerprint = Fingerprint(title, details);

        lock (_sync)
        {
            var now = _now();
            if (_loggedErrors.TryGetValue(fingerprint, out var logged))
            {
                var repeatPath = Append(FormatRepeat(title, exception, now, logged.Occurrences + 1, logged.FirstLoggedAt));
                if (repeatPath != null)
                {
                    logged.Occurrences++;
                }

                return repeatPath;
            }

            var path = Append(FormatFull(title, details, now));
            if (path != null && _loggedErrors.Count < MaxRememberedErrors)
            {
                _loggedErrors[fingerprint] = new LoggedError(now);
            }

            return path;
        }
    }

    private static string FormatFull(string title, string details, DateTime now)
    {
        var sb = new StringBuilder();
        sb.AppendLine("AssetStudio Avalonia crash report");
        sb.Append("Created at: ").AppendLine(now.ToString(TimestampFormat, CultureInfo.InvariantCulture));
        sb.AppendLine(title);
        sb.AppendLine(details);
        sb.AppendLine(new string('=', 80));
        return sb.ToString();
    }

    private static string FormatRepeat(string title, Exception? exception, DateTime now, int occurrence, DateTime firstLoggedAt)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{now.ToString(TimestampFormat, CultureInfo.InvariantCulture)} {title} repeated (occurrence {occurrence}, full details logged at {firstLoggedAt.ToString(TimestampFormat, CultureInfo.InvariantCulture)}): {Summarize(exception)}{Environment.NewLine}");
    }

    private static string Summarize(Exception? exception)
    {
        if (exception == null)
        {
            return MissingExceptionText;
        }

        var message = exception.Message ?? string.Empty;
        var lineBreak = message.IndexOfAny(new[] { '\r', '\n' });
        if (lineBreak >= 0)
        {
            message = message[..lineBreak];
        }

        var summary = exception.GetType().FullName + ": " + message;
        return summary.Length <= MaxRepeatSummaryLength
            ? summary
            : summary[..MaxRepeatSummaryLength] + "...";
    }

    private static string Fingerprint(string title, string details)
    {
        var bytes = Encoding.UTF8.GetBytes(title + "\n" + details);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private string? Append(string content)
    {
        foreach (var path in _candidatePaths)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.AppendAllText(path, content);
                return path;
            }
            catch
            {
            }
        }

        return null;
    }

    private sealed class LoggedError
    {
        public LoggedError(DateTime firstLoggedAt)
        {
            FirstLoggedAt = firstLoggedAt;
            Occurrences = 1;
        }

        public DateTime FirstLoggedAt { get; }

        public int Occurrences { get; set; }
    }
}
