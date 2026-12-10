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

    private readonly string _path;
    private readonly Func<DateTime> _now;
    private readonly Dictionary<string, LoggedError> _loggedErrors = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public CrashLogWriter(IReadOnlyList<string> candidatePaths, Func<DateTime>? now = null)
    {
        ArgumentNullException.ThrowIfNull(candidatePaths);
        if (candidatePaths.Count != 1)
        {
            throw new ArgumentException("Specify exactly one crash log path.", nameof(candidatePaths));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(candidatePaths[0], nameof(candidatePaths));
        _path = candidatePaths[0];
        _now = now ?? (static () => DateTime.Now);
    }

    public string Write(string title, Exception? exception)
    {
        var details = exception?.ToString() ?? MissingExceptionText;
        var fingerprint = Fingerprint(title, details);

        lock (_sync)
        {
            var now = _now();
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            var offset = stream.Length;
            if (_loggedErrors.TryGetValue(fingerprint, out var logged) && ContainsFullReport(stream, offset, logged))
            {
                var repeat = FormatRepeat(title, exception, now, logged.Occurrences + 1, logged.FirstLoggedAt);
                Append(stream, offset, Encoding.UTF8.GetBytes(repeat));
                logged.Occurrences++;
            }
            else
            {
                var report = Encoding.UTF8.GetBytes(FormatFull(title, details, now));
                Append(stream, offset, report);
                if (logged != null || _loggedErrors.Count < MaxRememberedErrors)
                {
                    _loggedErrors[fingerprint] = new LoggedError(now, offset, report.Length, SHA256.HashData(report));
                }
            }

            return _path;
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

    private static bool ContainsFullReport(FileStream stream, long length, LoggedError logged)
    {
        if (logged.ReportOffset > length - logged.ReportLength)
        {
            return false;
        }

        // Check the original report in the file opened for append. A replacement
        // can have the same length and timestamps as the former file.
        stream.Position = logged.ReportOffset;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[4096];
        var remaining = logged.ReportLength;
        while (remaining > 0)
        {
            var bytesRead = stream.Read(buffer[..Math.Min(remaining, buffer.Length)]);
            if (bytesRead == 0)
            {
                return false;
            }

            hash.AppendData(buffer[..bytesRead]);
            remaining -= bytesRead;
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(digest);
        return digest.SequenceEqual(logged.ReportHash);
    }

    private static void Append(FileStream stream, long offset, byte[] contents)
    {
        stream.Position = offset;
        stream.Write(contents);
        stream.Flush();
    }

    private sealed class LoggedError
    {
        public LoggedError(DateTime firstLoggedAt, long reportOffset, int reportLength, byte[] reportHash)
        {
            FirstLoggedAt = firstLoggedAt;
            ReportOffset = reportOffset;
            ReportLength = reportLength;
            ReportHash = reportHash;
            Occurrences = 1;
        }

        public DateTime FirstLoggedAt { get; }

        public long ReportOffset { get; }

        public int ReportLength { get; }

        public byte[] ReportHash { get; }

        public int Occurrences { get; set; }
    }
}
