using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using AssetStudio.Security;

namespace AssetStudio.BatchExport
{
    public readonly record struct ResolvedExportPath(
        string RelativePosixPath,
        string FullPath,
        bool HadCollision,
        string? CollisionOriginalRelativePath,
        bool SkippedDueToCollision,
        bool FailedDueToCollision);

    /// <summary>
    /// Deterministic, OS-aware output path and collision resolver built on top of SafePathValidator.
    /// Given identical inputs, canonical handle ordering, and layout options, always produces identical paths.
    /// </summary>
    public sealed class ExportPathResolver
    {
        private readonly string _outputRoot;
        private readonly ExportPathLayoutOptions _options;
        private readonly bool _caseSensitive;
        private readonly HashSet<string> _reservedRelativePaths;

        public ExportPathResolver(string outputRoot, ExportPathLayoutOptions? options = null)
        {
            if (string.IsNullOrWhiteSpace(outputRoot))
            {
                throw new ArgumentException("Output root must not be empty.", nameof(outputRoot));
            }

            _outputRoot = Path.GetFullPath(outputRoot);
            _options = options ?? new ExportPathLayoutOptions();
            _caseSensitive = _options.CaseSensitivePaths ?? SafePathValidator.IsCaseSensitiveHost;
            _reservedRelativePaths = new HashSet<string>(_caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        }

        public string OutputRoot => _outputRoot;
        public bool IsCaseSensitive => _caseSensitive;

        public ResolvedExportPath Resolve(
            AssetHandle handle,
            string rawBaseName,
            string extension,
            string? sliceSuffix = null)
        {
            ArgumentNullException.ThrowIfNull(handle);

            string safeExtension = NormalizeExtension(extension);
            string baseName = string.IsNullOrWhiteSpace(rawBaseName)
                ? $"{handle.TypeString}_{handle.PathID.ToString(CultureInfo.InvariantCulture)}"
                : rawBaseName;

            if (!string.IsNullOrWhiteSpace(sliceSuffix))
            {
                baseName = $"{baseName}_{sliceSuffix}";
            }

            if (_options.IncludePathIdInName)
            {
                baseName = $"{baseName}_{handle.PathID.ToString(CultureInfo.InvariantCulture)}";
            }

            string candidateRelative = BuildCandidateRelativePosixPath(handle, baseName, safeExtension);
            candidateRelative = SafePathGuard.NormalizeRelativeEntryPath(candidateRelative, allowMixedSeparators: false);

            // Validate symlink/reparse-point and root containment through SafePathGuard.
            string candidateFull = SafePathGuard.ResolveSafePath(
                _outputRoot,
                candidateRelative,
                allowMixedSeparators: false,
                validateNoReparsePointEscape: true,
                caseSensitive: _caseSensitive);

            if (_reservedRelativePaths.Add(candidateRelative))
            {
                return new ResolvedExportPath(
                    candidateRelative,
                    candidateFull,
                    HadCollision: false,
                    CollisionOriginalRelativePath: null,
                    SkippedDueToCollision: false,
                    FailedDueToCollision: false);
            }

            // Collision detected against an already-reserved path in this batch.
            switch (_options.CollisionPolicy)
            {
                case ExportCollisionPolicy.Skip:
                    return new ResolvedExportPath(
                        candidateRelative,
                        candidateFull,
                        HadCollision: true,
                        CollisionOriginalRelativePath: candidateRelative,
                        SkippedDueToCollision: true,
                        FailedDueToCollision: false);

                case ExportCollisionPolicy.Fail:
                    return new ResolvedExportPath(
                        candidateRelative,
                        candidateFull,
                        HadCollision: true,
                        CollisionOriginalRelativePath: candidateRelative,
                        SkippedDueToCollision: false,
                        FailedDueToCollision: true);

                case ExportCollisionPolicy.Overwrite:
                    return new ResolvedExportPath(
                        candidateRelative,
                        candidateFull,
                        HadCollision: true,
                        CollisionOriginalRelativePath: candidateRelative,
                        SkippedDueToCollision: false,
                        FailedDueToCollision: false);

                case ExportCollisionPolicy.PathIdSuffix:
                    return ResolveWithPathIdSuffix(handle, candidateRelative, safeExtension);

                case ExportCollisionPolicy.Suffix:
                default:
                    return ResolveWithNumericSuffix(candidateRelative, safeExtension);
            }
        }

        private ResolvedExportPath ResolveWithPathIdSuffix(AssetHandle handle, string originalRelative, string safeExtension)
        {
            SplitRelativePath(originalRelative, safeExtension, out string dirPart, out string stem);
            string pathIdTag = handle.PathID.ToString(CultureInfo.InvariantCulture);

            string firstCandidate = CombineDirAndFile(dirPart, SanitizeSegment($"{stem}_{pathIdTag}", "unnamed") + safeExtension);
            firstCandidate = SafePathValidator.NormalizeRelativePath(firstCandidate);
            if (_reservedRelativePaths.Add(firstCandidate))
            {
                string full = SafePathValidator.ResolveSafeOutputPath(_outputRoot, firstCandidate, validateNoSymlinkEscape: true, caseSensitive: _caseSensitive);
                return new ResolvedExportPath(firstCandidate, full, HadCollision: true, CollisionOriginalRelativePath: originalRelative, SkippedDueToCollision: false, FailedDueToCollision: false);
            }

            for (int suffix = 2; suffix < int.MaxValue; suffix++)
            {
                string candidate = CombineDirAndFile(dirPart, SanitizeSegment($"{stem}_{pathIdTag}_{suffix.ToString(CultureInfo.InvariantCulture)}", "unnamed") + safeExtension);
                candidate = SafePathValidator.NormalizeRelativePath(candidate);
                if (_reservedRelativePaths.Add(candidate))
                {
                    string full = SafePathValidator.ResolveSafeOutputPath(_outputRoot, candidate, validateNoSymlinkEscape: true, caseSensitive: _caseSensitive);
                    return new ResolvedExportPath(candidate, full, HadCollision: true, CollisionOriginalRelativePath: originalRelative, SkippedDueToCollision: false, FailedDueToCollision: false);
                }
            }

            throw new IOException($"Could not allocate a unique output path for '{originalRelative}'.");
        }

        private ResolvedExportPath ResolveWithNumericSuffix(string originalRelative, string safeExtension)
        {
            SplitRelativePath(originalRelative, safeExtension, out string dirPart, out string stem);
            for (int suffix = 2; suffix < int.MaxValue; suffix++)
            {
                string candidate = CombineDirAndFile(dirPart, SanitizeSegment($"{stem}_{suffix.ToString(CultureInfo.InvariantCulture)}", "unnamed") + safeExtension);
                candidate = SafePathValidator.NormalizeRelativePath(candidate);
                if (_reservedRelativePaths.Add(candidate))
                {
                    string full = SafePathValidator.ResolveSafeOutputPath(_outputRoot, candidate, validateNoSymlinkEscape: true, caseSensitive: _caseSensitive);
                    return new ResolvedExportPath(candidate, full, HadCollision: true, CollisionOriginalRelativePath: originalRelative, SkippedDueToCollision: false, FailedDueToCollision: false);
                }
            }

            throw new IOException($"Could not allocate a unique output path for '{originalRelative}'.");
        }

        private string BuildCandidateRelativePosixPath(AssetHandle handle, string baseName, string safeExtension)
        {
            string safeType = SanitizeSegment(handle.Type.ToString(), "Asset");
            string safeName = SanitizeSegment(baseName, "unnamed");
            string safeSourceFile = SanitizeSegment(handle.SerializedFileName, "source");

            switch (_options.Layout)
            {
                case ExportDirectoryLayout.Flat:
                    return safeName + safeExtension;

                case ExportDirectoryLayout.ByType:
                    return $"{safeType}/{safeName}{safeExtension}";

                case ExportDirectoryLayout.BySourceFile:
                    return $"{safeSourceFile}/{safeType}/{safeName}{safeExtension}";

                case ExportDirectoryLayout.ByContainer:
                {
                    string containerDir = ExtractSanitizedContainerDirectory(handle.Container);
                    if (string.IsNullOrEmpty(containerDir))
                    {
                        return $"{safeType}/{safeName}{safeExtension}";
                    }
                    return $"{containerDir}/{safeName}{safeExtension}";
                }

                case ExportDirectoryLayout.Template:
                    return ExpandTemplate(_options.Template ?? "{type}/{name}", handle, safeType, safeName, safeSourceFile, safeExtension);

                default:
                    return $"{safeType}/{safeName}{safeExtension}";
            }
        }

        private string ExpandTemplate(
            string template,
            AssetHandle handle,
            string safeType,
            string safeName,
            string safeSourceFile,
            string safeExtension)
        {
            string containerPath = SanitizeRelativeDirectory(StripFileExtension(handle.Container));
            string containerDir = ExtractSanitizedContainerDirectory(handle.Container);
            string unityVersion = SanitizeSegment(handle.UnityVersion, "unknown");
            string pathId = handle.PathID.ToString(CultureInfo.InvariantCulture);

            string expanded = template
                .Replace("{type}", safeType, StringComparison.OrdinalIgnoreCase)
                .Replace("{name}", safeName, StringComparison.OrdinalIgnoreCase)
                .Replace("{sourceFile}", safeSourceFile, StringComparison.OrdinalIgnoreCase)
                .Replace("{pathId}", pathId, StringComparison.OrdinalIgnoreCase)
                .Replace("{unityVersion}", unityVersion, StringComparison.OrdinalIgnoreCase)
                .Replace("{containerDir}", string.IsNullOrEmpty(containerDir) ? safeType : containerDir, StringComparison.OrdinalIgnoreCase)
                .Replace("{container}", string.IsNullOrEmpty(containerPath) ? $"{safeType}/{safeName}" : containerPath, StringComparison.OrdinalIgnoreCase);

            string normalized = expanded.Replace('\\', '/');
            string[] rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (rawSegments.Length == 0)
            {
                return $"{safeType}/{safeName}{safeExtension}";
            }

            var safeSegments = new List<string>(rawSegments.Length);
            for (int i = 0; i < rawSegments.Length; i++)
            {
                string seg = SanitizeSegment(rawSegments[i], i == rawSegments.Length - 1 ? safeName : "dir");
                safeSegments.Add(seg);
            }

            string last = safeSegments[safeSegments.Count - 1];
            if (!string.IsNullOrEmpty(safeExtension) && !last.EndsWith(safeExtension, StringComparison.OrdinalIgnoreCase))
            {
                safeSegments[safeSegments.Count - 1] = last + safeExtension;
            }

            return string.Join('/', safeSegments);
        }

        private string ExtractSanitizedContainerDirectory(string? container)
        {
            if (string.IsNullOrWhiteSpace(container))
            {
                return string.Empty;
            }

            string normalized = container.Replace('\\', '/').Trim('/');
            int lastSlash = normalized.LastIndexOf('/');
            if (lastSlash <= 0)
            {
                return string.Empty;
            }

            return SanitizeRelativeDirectory(normalized.Substring(0, lastSlash));
        }

        private string SanitizeRelativeDirectory(string? rawRelativeDir)
        {
            if (string.IsNullOrWhiteSpace(rawRelativeDir))
            {
                return string.Empty;
            }

            string[] parts = rawRelativeDir.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var safeParts = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.Length == 0 || part == "." || part == "..")
                {
                    continue;
                }

                safeParts.Add(SanitizeSegment(part, "dir"));
            }

            return string.Join('/', safeParts);
        }

        public string SanitizeSegment(string? rawSegment, string fallback)
        {
            int maxLen = Math.Clamp(_options.MaxSegmentLength, 16, 240);
            if (string.IsNullOrWhiteSpace(rawSegment))
            {
                return fallback;
            }

            var invalidChars = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(rawSegment.Length);
            for (int i = 0; i < rawSegment.Length; i++)
            {
                char ch = rawSegment[i];
                if (ch < 0x20 || ch == 0x7F
                    || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'
                    || Array.IndexOf(invalidChars, ch) >= 0)
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(ch);
                }
            }

            string result = sb.ToString();
            while (result.Contains("..", StringComparison.Ordinal))
            {
                result = result.Replace("..", "_", StringComparison.Ordinal);
            }

            result = result.Trim().TrimEnd(' ', '.');
            if (string.IsNullOrWhiteSpace(result) || result == "." || result == "..")
            {
                return fallback;
            }

            if (SafePathValidator.IsWindowsReservedDeviceName(result))
            {
                result = "_" + result;
            }

            if (result.Length > maxLen)
            {
                result = result.Substring(0, maxLen).TrimEnd(' ', '.');
                if (string.IsNullOrWhiteSpace(result))
                {
                    return fallback;
                }

                if (SafePathValidator.IsWindowsReservedDeviceName(result))
                {
                    result = "_" + result;
                }
            }

            return result;
        }

        private static string NormalizeExtension(string? extension)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return string.Empty;
            }

            string sanitized = AssetExportHelper.SanitizeExtension(extension, string.Empty);
            return sanitized;
        }

        private static string StripFileExtension(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string normalized = path.Replace('\\', '/');
            int lastSlash = normalized.LastIndexOf('/');
            int lastDot = normalized.LastIndexOf('.');
            if (lastDot > lastSlash && lastDot > 0)
            {
                return normalized.Substring(0, lastDot);
            }

            return normalized;
        }

        private static void SplitRelativePath(string relativePosix, string safeExtension, out string dirPart, out string stem)
        {
            int lastSlash = relativePosix.LastIndexOf('/');
            dirPart = lastSlash >= 0 ? relativePosix.Substring(0, lastSlash) : string.Empty;
            string fileName = lastSlash >= 0 ? relativePosix.Substring(lastSlash + 1) : relativePosix;

            if (!string.IsNullOrEmpty(safeExtension)
                && fileName.Length > safeExtension.Length
                && fileName.EndsWith(safeExtension, StringComparison.OrdinalIgnoreCase))
            {
                stem = fileName.Substring(0, fileName.Length - safeExtension.Length);
            }
            else
            {
                stem = fileName;
            }
        }

        private static string CombineDirAndFile(string dirPart, string fileName) =>
            string.IsNullOrEmpty(dirPart) ? fileName : $"{dirPart}/{fileName}";
    }
}
