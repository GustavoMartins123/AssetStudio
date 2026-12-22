#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.BatchExport
{
    public sealed class ExportPresetLibraryEntry
    {
        public string Name { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public bool IsBuiltIn { get; init; }
        public int SchemaVersion { get; init; }
        public string OptionsFingerprint { get; init; } = string.Empty;
        public string? FilePath { get; init; }
        public ExportPreset Preset { get; init; } = ExportPreset.CreateDefault();
    }

    /// <summary>
    /// Shared, atomic preset library backing both GUI and CLI workflows.
    /// Exposes built-in read-only templates alongside user presets stored as individual versioned JSON files.
    /// </summary>
    public sealed class ExportPresetLibrary
    {
        private static readonly (string Name, Func<ExportPreset> Factory)[] BuiltInDefinitions =
        {
            ("default", ExportPreset.CreateDefault),
            ("by-container", ExportPreset.CreateByContainer),
            ("flat", ExportPreset.CreateFlat),
            ("interchange-glb-validated", ExportPreset.CreateInterchangeGlbValidated),
            ("interchange-fbx-validated", ExportPreset.CreateInterchangeFbxValidated),
            ("sprite-atlas-structured", ExportPreset.CreateSpriteAtlasStructured),
            ("interchange-usdz-evaluation", ExportPreset.CreateInterchangeUsdzEvaluation)
        };

        private static readonly Dictionary<string, Func<ExportPreset>> BuiltInMap =
            BuiltInDefinitions.ToDictionary(static d => d.Name, static d => d.Factory, StringComparer.OrdinalIgnoreCase);

        public string LibraryDirectory { get; }

        public ExportPresetLibrary(string? libraryDirectory = null)
        {
            LibraryDirectory = string.IsNullOrWhiteSpace(libraryDirectory)
                ? GetDefaultDirectory()
                : Path.GetFullPath(libraryDirectory);
        }

        public static string GetDefaultDirectory()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData))
            {
                appData = Path.GetTempPath();
            }

            return Path.Combine(appData, "AssetStudio", "presets");
        }

        public static IReadOnlyList<string> GetBuiltInPresetNames() =>
            BuiltInDefinitions.Select(static d => d.Name).ToArray();

        public static bool IsBuiltInName(string? name) =>
            !string.IsNullOrWhiteSpace(name) && BuiltInMap.ContainsKey(name.Trim());

        public IReadOnlyList<ExportPresetLibraryEntry> ListPresets()
        {
            var result = new List<ExportPresetLibraryEntry>(BuiltInDefinitions.Length + 8);

            for (int i = 0; i < BuiltInDefinitions.Length; i++)
            {
                var preset = BuiltInDefinitions[i].Factory();
                result.Add(new ExportPresetLibraryEntry
                {
                    Name = preset.Name,
                    Description = preset.Description,
                    IsBuiltIn = true,
                    SchemaVersion = preset.SchemaVersion,
                    OptionsFingerprint = preset.ComputeOptionsFingerprint(),
                    FilePath = null,
                    Preset = preset
                });
            }

            if (Directory.Exists(LibraryDirectory))
            {
                var userEntries = new List<ExportPresetLibraryEntry>();
                foreach (var filePath in Directory.EnumerateFiles(LibraryDirectory, "*.json", SearchOption.TopDirectoryOnly)
                    .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var preset = ExportPreset.LoadFromFile(filePath);
                        if (IsBuiltInName(preset.Name))
                        {
                            continue;
                        }

                        userEntries.Add(new ExportPresetLibraryEntry
                        {
                            Name = preset.Name,
                            Description = preset.Description,
                            IsBuiltIn = false,
                            SchemaVersion = preset.SchemaVersion,
                            OptionsFingerprint = preset.ComputeOptionsFingerprint(),
                            FilePath = Path.GetFullPath(filePath),
                            Preset = preset
                        });
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.Warning(
                            $"Skipped unreadable or corrupt export preset '{filePath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    }
                }

                userEntries.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                result.AddRange(userEntries);
            }

            return result;
        }

        public bool TryResolvePreset(
            string nameOrPath,
            out ExportPreset? preset,
            out bool isBuiltIn,
            out string? resolvedPath) =>
            TryResolvePresetCore(nameOrPath, out preset, out isBuiltIn, out resolvedPath, out _);

        private bool TryResolvePresetCore(
            string nameOrPath,
            out ExportPreset? preset,
            out bool isBuiltIn,
            out string? resolvedPath,
            out (string FilePath, Exception Error)? matchingLoadError)
        {
            preset = null;
            isBuiltIn = false;
            resolvedPath = null;
            matchingLoadError = null;

            if (string.IsNullOrWhiteSpace(nameOrPath))
            {
                return false;
            }

            string trimmed = nameOrPath.Trim();

            if (File.Exists(trimmed))
            {
                resolvedPath = Path.GetFullPath(trimmed);
                preset = ExportPreset.LoadFromFile(resolvedPath);
                isBuiltIn = false;
                return true;
            }

            if (BuiltInMap.TryGetValue(trimmed, out var factory))
            {
                preset = factory();
                isBuiltIn = true;
                resolvedPath = null;
                return true;
            }

            if (Directory.Exists(LibraryDirectory))
            {
                string expectedPath = ResolveUserPresetFilePath(trimmed);
                string? failedExpectedPath = null;
                if (File.Exists(expectedPath))
                {
                    try
                    {
                        resolvedPath = expectedPath;
                        preset = ExportPreset.LoadFromFile(expectedPath);
                        isBuiltIn = false;
                        return true;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        resolvedPath = null;
                        preset = null;
                        failedExpectedPath = Path.GetFullPath(expectedPath);
                        matchingLoadError = (failedExpectedPath, ex);
                        Logger.Warning(
                            $"Skipped unreadable or corrupt export preset '{expectedPath}' while resolving '{trimmed}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    }
                }

                string expectedSlug = SanitizePresetFileSlug(trimmed);
                foreach (var filePath in Directory.EnumerateFiles(LibraryDirectory, "*.json", SearchOption.TopDirectoryOnly))
                {
                    if (failedExpectedPath != null
                        && string.Equals(
                            Path.GetFullPath(filePath),
                            failedExpectedPath,
                            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    {
                        continue;
                    }

                    try
                    {
                        var candidate = ExportPreset.LoadFromFile(filePath);
                        if (string.Equals(candidate.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                        {
                            resolvedPath = Path.GetFullPath(filePath);
                            preset = candidate;
                            isBuiltIn = false;
                            return true;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.Warning(
                            $"Skipped unreadable or corrupt export preset '{filePath}' while resolving '{trimmed}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                        var stem = Path.GetFileNameWithoutExtension(filePath);
                        if (matchingLoadError == null && string.Equals(stem, expectedSlug, StringComparison.OrdinalIgnoreCase))
                        {
                            matchingLoadError = (Path.GetFullPath(filePath), ex);
                        }
                    }
                }
            }

            return false;
        }

        public ExportPreset LoadPreset(string nameOrPath)
        {
            if (string.IsNullOrWhiteSpace(nameOrPath))
            {
                throw new ArgumentException("Preset name or file path must not be empty.", nameof(nameOrPath));
            }

            if (TryResolvePresetCore(nameOrPath, out var preset, out _, out _, out var matchingLoadError) && preset != null)
            {
                return preset;
            }

            if (matchingLoadError.HasValue)
            {
                throw new InvalidDataException(
                    $"Export preset '{nameOrPath}' at '{matchingLoadError.Value.FilePath}' is unreadable or corrupt: {DiagnosticExceptionClassifier.FormatCompactSummary(matchingLoadError.Value.Error)}",
                    matchingLoadError.Value.Error);
            }

            throw new FileNotFoundException(
                $"Export preset '{nameOrPath}' was not found as a file, built-in template, or user preset in '{LibraryDirectory}'.",
                nameOrPath);
        }

        public string SaveUserPreset(ExportPreset preset, bool overwrite = true)
        {
            ArgumentNullException.ThrowIfNull(preset);
            var clone = preset.Clone();
            clone.SchemaVersion = ExportPreset.CurrentSchemaVersion;
            clone.Name = clone.Name?.Trim() ?? string.Empty;
            clone.EnsureValid();

            if (IsBuiltInName(clone.Name))
            {
                throw new InvalidOperationException(
                    $"Preset '{clone.Name}' is a built-in read-only template. Save it under a new custom name instead.");
            }

            Directory.CreateDirectory(LibraryDirectory);
            string targetPath = ResolveUserPresetFilePath(clone.Name);
            if (!overwrite && File.Exists(targetPath))
            {
                throw new IOException($"A user preset named '{clone.Name}' already exists at '{targetPath}'.");
            }

            clone.SaveToFile(targetPath);
            return targetPath;
        }

        public bool DeleteUserPreset(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Preset name must not be empty.", nameof(name));
            }

            string trimmed = name.Trim();
            if (IsBuiltInName(trimmed))
            {
                throw new InvalidOperationException($"Built-in preset '{trimmed}' is read-only and cannot be deleted.");
            }

            if (!Directory.Exists(LibraryDirectory))
            {
                return false;
            }

            string expectedPath = ResolveUserPresetFilePath(trimmed);
            if (File.Exists(expectedPath))
            {
                File.Delete(expectedPath);
                return true;
            }

            foreach (var filePath in Directory.EnumerateFiles(LibraryDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var candidate = ExportPreset.LoadFromFile(filePath);
                    if (string.Equals(candidate.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(filePath);
                        return true;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning(
                        $"Skipped unreadable or corrupt export preset '{filePath}' while deleting '{trimmed}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }

            return false;
        }

        public ExportPreset ImportPresetFromFile(string sourceFilePath, string? overrideName = null, bool saveToLibrary = false)
        {
            var preset = ExportPreset.LoadFromFile(sourceFilePath);
            if (!string.IsNullOrWhiteSpace(overrideName))
            {
                preset.Name = overrideName.Trim();
            }

            if (saveToLibrary)
            {
                if (IsBuiltInName(preset.Name))
                {
                    preset.Name = $"{preset.Name}-imported";
                }
                SaveUserPreset(preset, overwrite: true);
            }

            return preset;
        }

        public static string ExportPresetToFile(ExportPreset preset, string destinationFilePath)
        {
            ArgumentNullException.ThrowIfNull(preset);
            string fullPath = Path.GetFullPath(destinationFilePath);
            preset.SaveToFile(fullPath);
            return fullPath;
        }

        public static bool LooksLikeFilePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            return value.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || value.Contains(Path.DirectorySeparatorChar)
                || value.Contains(Path.AltDirectorySeparatorChar)
                || Path.IsPathRooted(value);
        }

        private string ResolveUserPresetFilePath(string presetName)
        {
            string safeSlug = SanitizePresetFileSlug(presetName);
            return SafePathValidator.ResolveSafeOutputPath(
                LibraryDirectory,
                safeSlug + ".json",
                validateNoSymlinkEscape: true);
        }

        internal static string SanitizePresetFileSlug(string presetName)
        {
            var sb = new StringBuilder(presetName.Length);
            var invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < presetName.Length; i++)
            {
                char c = presetName[i];
                if (c < 0x20 || c == 0x7F
                    || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'
                    || Array.IndexOf(invalid, c) >= 0)
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(c);
                }
            }

            string slug = sb.ToString().Trim().TrimEnd('.', ' ');
            while (slug.Contains("..", StringComparison.Ordinal))
            {
                slug = slug.Replace("..", "_", StringComparison.Ordinal);
            }

            if (string.IsNullOrWhiteSpace(slug))
            {
                slug = "custom-preset";
            }

            if (SafePathValidator.IsWindowsReservedDeviceName(slug))
            {
                slug = "_" + slug;
            }

            if (slug.Length > 100)
            {
                slug = slug.Substring(0, 100).TrimEnd('.', ' ');
            }

            return slug;
        }
    }
}
