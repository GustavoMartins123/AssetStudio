using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Diagnostics;
using AssetStudio.UseCases;

namespace AssetStudio.Avalonia.Services;

public sealed record UnexpectedErrorEnvironment(string AppVersion, string OperatingSystem, string Architecture, string Runtime)
{
    public static UnexpectedErrorEnvironment Current()
    {
        return new UnexpectedErrorEnvironment(
            AppVersionInfo.FullBuildVersion,
            RuntimeInformation.OSDescription,
            RuntimeInformation.OSArchitecture.ToString(),
            RuntimeInformation.FrameworkDescription);
    }
}

public sealed record UnexpectedErrorEntry(DateTime OccurredAt, string Source, string Details);

public static class UnexpectedErrorReport
{
    public const string UserNamePlaceholder = "<user>";
    public const int MinimumPersonalNameLength = 3;

    public static string Build(
        UnexpectedErrorEnvironment environment,
        IReadOnlyList<UnexpectedErrorEntry> entries,
        int omittedCount,
        bool removePersonalPaths,
        IReadOnlyList<string>? personalNames)
    {
        return WithOmittedErrorsNote(
            BuildListedErrors(environment, entries, removePersonalPaths, personalNames),
            omittedCount);
    }

    public static string BuildListedErrors(
        UnexpectedErrorEnvironment environment,
        IReadOnlyList<UnexpectedErrorEntry> entries,
        bool removePersonalPaths,
        IReadOnlyList<string>? personalNames)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(entries);

        var sb = new StringBuilder();
        sb.AppendLine("AssetStudio error report");
        sb.Append("Version: ").AppendLine(environment.AppVersion);
        sb.Append("System: ").Append(environment.OperatingSystem).Append(" (").Append(environment.Architecture).AppendLine(")");
        sb.Append("Runtime: ").AppendLine(environment.Runtime);

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            sb.AppendLine();
            sb.Append("Error ").AppendLine((i + 1).ToString(CultureInfo.InvariantCulture));
            sb.Append("Time: ").AppendLine(entry.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.Append("Source: ").AppendLine(entry.Source);
            sb.AppendLine(entry.Details);
        }

        var text = sb.ToString();
        return removePersonalPaths ? RemovePersonalPaths(text, personalNames) : text;
    }

    public static string OmittedErrorsNote(int omittedCount)
    {
        if (omittedCount <= 0)
        {
            return string.Empty;
        }

        return omittedCount.ToString(CultureInfo.InvariantCulture) + (omittedCount == 1
            ? " more error was written to the crash log and is not included here."
            : " more errors were written to the crash log and are not included here.");
    }

    public static string WithOmittedErrorsNote(string listedErrors, int omittedCount)
    {
        var note = OmittedErrorsNote(omittedCount);
        return note.Length == 0
            ? listedErrors
            : listedErrors + Environment.NewLine + note + Environment.NewLine;
    }

    public static IReadOnlyList<string> CurrentPersonalNames()
    {
        var names = new List<string>(2);
        AddPersonalName(names, Environment.UserName);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            AddPersonalName(names, Path.GetFileName(profile.TrimEnd('\\', '/')));
        }

        return names;
    }

    public static string RemovePersonalPaths(string text, IReadOnlyList<string>? personalNames)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var withoutPaths = ReplaceAbsolutePathsWithLastSegment(text);
        return ReplacePersonalNames(withoutPaths, personalNames);
    }

    public static SanitizedDiagnosticReport BuildDiagnosticReport(
        UnexpectedErrorEnvironment environment,
        IReadOnlyList<UnexpectedErrorEntry> entries,
        int omittedCount,
        bool removePersonalPaths,
        IReadOnlyList<string>? personalNames,
        string? logPath = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(entries);

        var mappedEntries = new List<SanitizedDiagnosticErrorEntry>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry is null)
            {
                continue;
            }

            var utcTime = entry.OccurredAt.Kind == DateTimeKind.Local
                ? entry.OccurredAt.ToUniversalTime()
                : DateTime.SpecifyKind(entry.OccurredAt, DateTimeKind.Utc);
            string firstLine = ExtractFirstLine(entry.Details);
            mappedEntries.Add(new SanitizedDiagnosticErrorEntry(
                TimestampUtc: new DateTimeOffset(utcTime),
                Source: entry.Source,
                Severity: "Error",
                Message: firstLine,
                Details: entry.Details));
        }

        var sanitization = removePersonalPaths
            ? new DiagnosticSanitizationOptions
            {
                RedactAbsolutePaths = true,
                RedactPersonalNames = true,
                RedactMachineName = true,
                RedactSecrets = true,
                PersonalNames = personalNames ?? CurrentPersonalNames(),
                MachineName = Environment.MachineName
            }
            : DiagnosticSanitizationOptions.CreateWithLocalPaths(redactSecrets: true);

        var input = new DiagnosticReportInput
        {
            AppVersion = environment.AppVersion,
            OperatingSystem = environment.OperatingSystem,
            Architecture = environment.Architecture,
            Runtime = environment.Runtime,
            SourceLogFile = logPath,
            OmittedErrorCount = Math.Max(0, omittedCount),
            ErrorEntries = mappedEntries
        };

        return DiagnosticReportUseCases.BuildReport(input, sanitization);
    }

    private static string ExtractFirstLine(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return "Unexpected error";
        }

        using var reader = new StringReader(details);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return "Unexpected error";
    }

    private static void AddPersonalName(List<string> names, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var trimmed = name.Trim();
        if (trimmed.Length < MinimumPersonalNameLength)
        {
            return;
        }

        foreach (var existing in names)
        {
            if (string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        names.Add(trimmed);
    }

    private static string ReplaceAbsolutePathsWithLastSegment(string text)
    {
        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (TryMatchAbsolutePath(text, i, out var end))
            {
                sb.Append(LastSegment(text.AsSpan(i, end - i)));
                i = end;
                continue;
            }

            sb.Append(text[i]);
            i++;
        }

        return sb.ToString();
    }

    private static bool TryMatchAbsolutePath(string text, int start, out int end)
    {
        end = start;
        int bodyStart;
        bool unixStyle;

        if (IsDriveRoot(text, start))
        {
            bodyStart = start + 3;
            unixStyle = false;
        }
        else if (IsUncRoot(text, start))
        {
            bodyStart = start + 2;
            unixStyle = false;
        }
        else if (IsUnixRoot(text, start))
        {
            bodyStart = start + 1;
            unixStyle = true;
        }
        else
        {
            return false;
        }

        var quote = start > 0 && (text[start - 1] == '\'' || text[start - 1] == '"') ? text[start - 1] : '\0';
        var quotedEnd = quote != '\0' ? FindQuotedEnd(text, bodyStart, quote) : -1;
        end = quotedEnd >= 0
            ? quotedEnd
            : TrimTrailingPunctuation(text, start, FindUnquotedEnd(text, bodyStart, unixStyle));
        return true;
    }

    private static bool IsDriveRoot(string text, int i)
    {
        return i + 2 < text.Length
            && char.IsAsciiLetter(text[i])
            && text[i + 1] == ':'
            && (text[i + 2] == '\\' || text[i + 2] == '/')
            && (i == 0 || !char.IsLetterOrDigit(text[i - 1]));
    }

    private static bool IsUncRoot(string text, int i)
    {
        return i + 2 < text.Length
            && text[i] == '\\'
            && text[i + 1] == '\\'
            && !IsUnquotedTerminator(text[i + 2])
            && text[i + 2] != '\\'
            && (i == 0 || IsPathStartBoundary(text[i - 1]));
    }

    private static bool IsUnixRoot(string text, int i)
    {
        if (i + 1 >= text.Length
            || text[i] != '/'
            || text[i + 1] == '/'
            || IsUnquotedTerminator(text[i + 1])
            || (i > 0 && !IsPathStartBoundary(text[i - 1])))
        {
            return false;
        }

        for (var j = i + 2; j < text.Length - 1 && !IsUnquotedTerminator(text[j]); j++)
        {
            if (text[j] == '/' && !IsUnquotedTerminator(text[j + 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPathStartBoundary(char c)
    {
        return char.IsWhiteSpace(c) || c is '\'' or '"' or '(' or '[' or '{' or '=' or ',' or ';' or '<' or '>';
    }

    private static bool IsUnquotedTerminator(char c)
    {
        return char.IsWhiteSpace(c) || c is '"' or '\'' or '<' or '>' or '|' or '*' or '?' or ':';
    }

    private static int FindQuotedEnd(string text, int from, char quote)
    {
        for (var j = from; j < text.Length; j++)
        {
            var c = text[j];
            if (c == quote)
            {
                return j;
            }

            if (c == '\n' || c == '\r')
            {
                return -1;
            }
        }

        return -1;
    }

    private static int FindUnquotedEnd(string text, int from, bool unixStyle)
    {
        var j = from;
        while (j < text.Length)
        {
            var c = text[j];
            if (c == ' ' && ContinuesAfterSpace(text, j + 1, unixStyle))
            {
                j++;
                continue;
            }

            if (IsUnquotedTerminator(c))
            {
                break;
            }

            j++;
        }

        return j;
    }

    private static bool ContinuesAfterSpace(string text, int k, bool unixStyle)
    {
        var atTokenStart = true;
        for (var j = k; j < text.Length; j++)
        {
            var c = text[j];
            if (c == ' ')
            {
                atTokenStart = true;
                continue;
            }

            if (IsUnquotedTerminator(c))
            {
                return false;
            }

            if (atTokenStart && (c == '/' || IsDriveRoot(text, j) || IsUncRoot(text, j)))
            {
                return false;
            }

            atTokenStart = false;
            if (c == '/' || (!unixStyle && c == '\\'))
            {
                return true;
            }
        }

        return false;
    }

    private static int TrimTrailingPunctuation(string text, int start, int end)
    {
        while (end > start)
        {
            var c = text[end - 1];
            if (c is '.' or ',' or ';')
            {
                end--;
                continue;
            }

            if ((c == ')' && ClosersExceedOpeners(text, start, end, '(', ')'))
                || (c == ']' && ClosersExceedOpeners(text, start, end, '[', ']')))
            {
                end--;
                continue;
            }

            break;
        }

        return end;
    }

    private static bool ClosersExceedOpeners(string text, int start, int end, char opener, char closer)
    {
        var balance = 0;
        for (var j = start; j < end; j++)
        {
            if (text[j] == opener)
            {
                balance++;
            }
            else if (text[j] == closer)
            {
                balance--;
            }
        }

        return balance < 0;
    }

    private static string LastSegment(ReadOnlySpan<char> path)
    {
        var trimmed = path.TrimEnd("\\/");
        var lastSeparator = trimmed.LastIndexOfAny('\\', '/');
        return lastSeparator < 0 ? string.Empty : trimmed[(lastSeparator + 1)..].ToString();
    }

    private static string ReplacePersonalNames(string text, IReadOnlyList<string>? personalNames)
    {
        if (personalNames == null || personalNames.Count == 0)
        {
            return text;
        }

        var result = text;
        foreach (var name in personalNames)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < MinimumPersonalNameLength)
            {
                continue;
            }

            result = ReplaceWholeWord(result, name.Trim());
        }

        return result;
    }

    private static string ReplaceWholeWord(string text, string word)
    {
        var sb = new StringBuilder(text.Length);
        var position = 0;
        while (position < text.Length)
        {
            var index = text.IndexOf(word, position, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                break;
            }

            var after = index + word.Length;
            var startsWord = index == 0 || !IsWordChar(text[index - 1]);
            var endsWord = after >= text.Length || !IsWordChar(text[after]);
            var insidePlaceholder = index > 0 && text[index - 1] == '<' && after < text.Length && text[after] == '>';
            sb.Append(text, position, index - position);
            sb.Append(startsWord && endsWord && !insidePlaceholder ? UserNamePlaceholder : text.Substring(index, word.Length));
            position = after;
        }

        sb.Append(text, position, text.Length - position);
        return sb.ToString();
    }

    private static bool IsWordChar(char c)
    {
        return char.IsLetterOrDigit(c) || c == '_';
    }
}
