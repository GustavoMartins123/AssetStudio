using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Analysis;

namespace AssetStudio.CLI
{
    public enum CliExitCode
    {
        Success = 0,
        RuntimeError = 1,
        InvalidArguments = 2,
        InputNotFound = 3,
        PartialFailure = 4,
        OverwriteOrPolicyBlocked = 5,
        Cancelled = 130
    }

    internal static class CliStructuredJson
    {
        public const int CurrentSchemaVersion = 1;

        public static readonly JsonSerializerOptions Indented = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters =
            {
                new JsonStringEnumConverter(),
                new ScopedAssetKeyJsonConverter()
            }
        };

        public static readonly JsonSerializerOptions Compact = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters =
            {
                new JsonStringEnumConverter(),
                new ScopedAssetKeyJsonConverter()
            }
        };

        public static string SerializeIndented<T>(T value) => JsonSerializer.Serialize(value, Indented);

        public static string SerializeCompact<T>(T value) => JsonSerializer.Serialize(value, Compact);
    }

    public sealed class CliToolMetadata
    {
        public string Name { get; init; } = "AssetStudio.CLI";
        public string Version { get; init; } = string.Empty;
        public string CommitHash { get; init; } = string.Empty;
        public string BuildChannel { get; init; } = string.Empty;
        public string RuntimeFramework { get; init; } = string.Empty;
        public string OperatingSystem { get; init; } = string.Empty;
        public string Architecture { get; init; } = string.Empty;

        public static CliToolMetadata Capture()
        {
            var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
            return new CliToolMetadata
            {
                Name = "AssetStudio.CLI",
                Version = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                RuntimeFramework = RuntimeInformation.FrameworkDescription,
                OperatingSystem = RuntimeInformation.OSDescription,
                Architecture = RuntimeInformation.ProcessArchitecture.ToString()
            };
        }
    }

    public sealed class CliManifestInputFile
    {
        public string InputArgument { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public long SizeBytes { get; init; }
        public string Sha256 { get; init; } = string.Empty;
        public bool Exists { get; init; }
        public string Status { get; init; } = string.Empty;
        public string? Error { get; init; }
    }

    public sealed class CliManifestOutputFile
    {
        public string Role { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public string Format { get; init; } = string.Empty;
        public long SizeBytes { get; init; }
        public string Sha256 { get; init; } = string.Empty;
    }

    public sealed class CliDiagnosticEntry
    {
        public string Severity { get; init; } = "Warning";
        public string Code { get; init; } = string.Empty;
        public string? Input { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    public sealed class CliRunManifest
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public string Command { get; init; } = string.Empty;
        public CliToolMetadata Tool { get; init; } = CliToolMetadata.Capture();
        public DateTimeOffset StartedUtc { get; init; }
        public DateTimeOffset CompletedUtc { get; init; }
        public long ElapsedMs { get; init; }
        public int ExitCode { get; init; }
        public string ExitCodeName { get; init; } = string.Empty;
        public SortedDictionary<string, string> Options { get; init; } = new(StringComparer.Ordinal);
        public List<CliManifestInputFile> Inputs { get; init; } = new();
        public List<CliManifestOutputFile> Outputs { get; init; } = new();
        public SortedDictionary<string, long> Counts { get; init; } = new(StringComparer.Ordinal);
        public List<CliDiagnosticEntry> Diagnostics { get; init; } = new();

        public string ToJson() => CliStructuredJson.SerializeIndented(this);
    }

    internal static class CliWritePolicy
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static bool TryValidateOutputTargets(
            IReadOnlyList<(string OptionName, string? Path)> targets,
            bool allowOverwrite,
            TextWriter stderr,
            out CliExitCode exitCode)
        {
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var seen = new Dictionary<string, string>(pathComparer);

            for (int i = 0; i < targets.Count; i++)
            {
                var (optionName, rawPath) = targets[i];
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(rawPath);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    stderr.WriteLine($"Error: invalid path for {optionName}: '{rawPath}' ({ex.Message}).");
                    exitCode = CliExitCode.InvalidArguments;
                    return false;
                }

                if (seen.TryGetValue(fullPath, out var existingOption))
                {
                    stderr.WriteLine($"Error: {optionName} and {existingOption} resolve to the same output file: '{rawPath}'.");
                    exitCode = CliExitCode.InvalidArguments;
                    return false;
                }
                seen[fullPath] = optionName;

                if (Directory.Exists(fullPath))
                {
                    stderr.WriteLine($"Error: {optionName} target is an existing directory: '{rawPath}'.");
                    exitCode = CliExitCode.OverwriteOrPolicyBlocked;
                    return false;
                }

                if (File.Exists(fullPath) && !allowOverwrite)
                {
                    stderr.WriteLine($"Error: output file already exists for {optionName}: '{rawPath}'. Pass --allow-overwrite (or --force) to replace it.");
                    exitCode = CliExitCode.OverwriteOrPolicyBlocked;
                    return false;
                }
            }

            exitCode = CliExitCode.Success;
            return true;
        }

        public static CliManifestOutputFile WriteTextFile(string path, string content, string role, string format)
        {
            string fullPath = Path.GetFullPath(path);
            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            string tempPath = Path.Combine(
                string.IsNullOrEmpty(parent) ? "." : parent,
                $".assetstudio-tmp-{Guid.NewGuid():N}.tmp");

            try
            {
                File.WriteAllText(tempPath, content, Utf8NoBom);
                File.Move(tempPath, fullPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }
                throw;
            }

            var info = new FileInfo(fullPath);
            return new CliManifestOutputFile
            {
                Role = role,
                Path = fullPath.Replace('\\', '/'),
                Format = format,
                SizeBytes = info.Length,
                Sha256 = ComputeFileSha256(fullPath)
            };
        }

        public static string ComputeFileSha256(string filePath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 128 * 1024,
                FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[128 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        public static List<CliManifestInputFile> CollectInputHashes(
            IReadOnlyList<string> inputPaths,
            CancellationToken cancellationToken)
        {
            var results = new List<CliManifestInputFile>();
            for (int i = 0; i < inputPaths.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string raw = inputPaths[i];
                if (File.Exists(raw))
                {
                    string full = Path.GetFullPath(raw);
                    var fi = new FileInfo(full);
                    results.Add(new CliManifestInputFile
                    {
                        InputArgument = raw,
                        RelativePath = Path.GetFileName(full),
                        SizeBytes = fi.Length,
                        Sha256 = ComputeFileSha256(full, cancellationToken),
                        Exists = true,
                        Status = "Present"
                    });
                }
                else if (Directory.Exists(raw))
                {
                    string root = Path.GetFullPath(raw);
                    var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                        .OrderBy(static p => p, StringComparer.Ordinal)
                        .ToList();
                    foreach (var file in files)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var fi = new FileInfo(file);
                        string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                        results.Add(new CliManifestInputFile
                        {
                            InputArgument = raw,
                            RelativePath = rel,
                            SizeBytes = fi.Length,
                            Sha256 = ComputeFileSha256(file, cancellationToken),
                            Exists = true,
                            Status = "Present"
                        });
                    }
                }
                else
                {
                    results.Add(new CliManifestInputFile
                    {
                        InputArgument = raw,
                        RelativePath = raw.Replace('\\', '/'),
                        SizeBytes = 0,
                        Sha256 = string.Empty,
                        Exists = false,
                        Status = "Missing",
                        Error = $"Path does not exist: '{raw}'."
                    });
                }
            }

            return results;
        }

        public static void TryWriteRunManifest(
            string? manifestPath,
            CliRunManifest manifest,
            TextWriter stderr)
        {
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                return;
            }

            try
            {
                WriteTextFile(manifestPath, manifest.ToJson(), role: "manifest", format: "json");
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error: failed to write run manifest '{manifestPath}': {ex.Message}");
            }
        }
    }

    internal sealed class CliLoadedInputBatch : IDisposable
    {
        public AssetsManager AssetsManager { get; }
        public string? BaseDirectory { get; }
        public List<CliManifestInputFile> ManifestInputs { get; }
        public List<CliDiagnosticEntry> Diagnostics { get; }
        public int SucceededInputCount { get; }
        public int FailedInputCount { get; }
        public int MissingInputCount { get; }
        public bool HasPartialFailure => SucceededInputCount > 0 && FailedInputCount > 0;

        public CliLoadedInputBatch(
            AssetsManager assetsManager,
            string? baseDirectory,
            List<CliManifestInputFile> manifestInputs,
            List<CliDiagnosticEntry> diagnostics,
            int succeededInputCount,
            int failedInputCount,
            int missingInputCount)
        {
            AssetsManager = assetsManager;
            BaseDirectory = baseDirectory;
            ManifestInputs = manifestInputs;
            Diagnostics = diagnostics;
            SucceededInputCount = succeededInputCount;
            FailedInputCount = failedInputCount;
            MissingInputCount = missingInputCount;
        }

        public void Dispose()
        {
            AssetsManager.Dispose();
        }
    }

    internal static class CliBatchInputLoader
    {
        public static bool TryLoadForAnalysis(
            IReadOnlyList<string> inputPaths,
            bool useDecompressionCache,
            bool continueOnError,
            TextWriter stderr,
            CancellationToken cancellationToken,
            [NotNullWhen(true)] out CliLoadedInputBatch? batch,
            out CliExitCode failureExitCode,
            out List<CliManifestInputFile> failedManifestInputs,
            out List<CliDiagnosticEntry> failedDiagnostics,
            bool followFileDependencies = false)
        {
            batch = null;
            failureExitCode = CliExitCode.Success;
            failedManifestInputs = new List<CliManifestInputFile>();
            failedDiagnostics = new List<CliDiagnosticEntry>();

            string cacheAnchor = inputPaths.FirstOrDefault(p => Directory.Exists(p) || File.Exists(p)) ?? inputPaths[0];
            var assetsManager = CliRunner.CreateHeadlessAssetsManager(
                useDecompressionCache,
                cacheAnchor,
                stderr,
                lazyLoading: false);

            var existingInputs = new List<string>();
            int succeededCount = 0;
            int failedCount = 0;
            int missingCount = 0;

            try
            {
                for (int i = 0; i < inputPaths.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string rawInput = inputPaths[i];
                    bool isDir = Directory.Exists(rawInput);
                    bool isFile = !isDir && File.Exists(rawInput);

                    if (!isDir && !isFile)
                    {
                        missingCount++;
                        failedCount++;
                        string msg = $"Input path does not exist: '{rawInput}'.";
                        stderr.WriteLine($"Error: {msg}");
                        failedDiagnostics.Add(new CliDiagnosticEntry
                        {
                            Severity = "Error",
                            Code = "InputNotFound",
                            Input = rawInput,
                            Message = msg
                        });
                        failedManifestInputs.Add(new CliManifestInputFile
                        {
                            InputArgument = rawInput,
                            RelativePath = rawInput.Replace('\\', '/'),
                            SizeBytes = 0,
                            Sha256 = string.Empty,
                            Exists = false,
                            Status = "Missing",
                            Error = msg
                        });

                        if (!continueOnError)
                        {
                            assetsManager.Dispose();
                            failureExitCode = CliExitCode.InputNotFound;
                            return false;
                        }

                        continue;
                    }

                    string fullInput = Path.GetFullPath(rawInput);
                    existingInputs.Add(fullInput);
                    int beforeFilesCount = assetsManager.assetsFileList.Count;
                    int beforeDiagCount = assetsManager.Diagnostics.Count;

                    if (isFile)
                    {
                        var fi = new FileInfo(fullInput);
                        string sha256 = CliWritePolicy.ComputeFileSha256(fullInput, cancellationToken);
                        try
                        {
                            assetsManager.ReportInputFailures = true;
                            if (followFileDependencies)
                            {
                                CliRunner.LoadPath(assetsManager, fullInput, cancellationToken);
                            }
                            else
                            {
                                assetsManager.LoadFiles(new string?[] { fullInput }, cancellationToken);
                            }

                            bool loadedAnything = assetsManager.assetsFileList.Count > beforeFilesCount;
                            var newErrorDiags = CollectNewErrorDiagnostics(assetsManager, beforeDiagCount);
                            if (!loadedAnything && newErrorDiags.Count > 0)
                            {
                                throw new InvalidDataException(newErrorDiags[0].Message);
                            }

                            if (!loadedAnything)
                            {
                                throw new InvalidDataException($"No readable Unity serialized assets were found in '{rawInput}'.");
                            }

                            var dependencies = new List<CliManifestInputFile>();
                            if (followFileDependencies)
                            {
                                var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                                var inputDirectory = Path.GetDirectoryName(fullInput)!;
                                var dependencyPaths = assetsManager.assetsFileList.Select(file => file.originalPath)
                                    .Where(path => !comparer.Equals(path, fullInput) && File.Exists(path))
                                    .Distinct(comparer)
                                    .OrderBy(path => path, comparer);
                                foreach (var dependencyPath in dependencyPaths)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    dependencies.Add(new CliManifestInputFile
                                    {
                                        InputArgument = dependencyPath,
                                        RelativePath = Path.GetRelativePath(inputDirectory, dependencyPath).Replace('\\', '/'),
                                        SizeBytes = new FileInfo(dependencyPath).Length,
                                        Sha256 = CliWritePolicy.ComputeFileSha256(dependencyPath, cancellationToken),
                                        Exists = true,
                                        Status = "Loaded"
                                    });
                                }
                            }

                            succeededCount++;
                            failedManifestInputs.Add(new CliManifestInputFile
                            {
                                InputArgument = rawInput,
                                RelativePath = Path.GetFileName(fullInput),
                                SizeBytes = fi.Length,
                                Sha256 = sha256,
                                Exists = true,
                                Status = "Loaded"
                            });
                            failedManifestInputs.AddRange(dependencies);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            failedCount++;
                            string msg = $"Failed to load input '{rawInput}': {ex.Message}";
                            stderr.WriteLine($"Error: {msg}");
                            failedDiagnostics.Add(new CliDiagnosticEntry
                            {
                                Severity = "Error",
                                Code = "InputLoadFailed",
                                Input = rawInput,
                                Message = ex.Message
                            });
                            failedManifestInputs.Add(new CliManifestInputFile
                            {
                                InputArgument = rawInput,
                                RelativePath = Path.GetFileName(fullInput),
                                SizeBytes = fi.Length,
                                Sha256 = sha256,
                                Exists = true,
                                Status = "Failed",
                                Error = ex.Message
                            });

                            if (!continueOnError)
                            {
                                assetsManager.Dispose();
                                failureExitCode = CliExitCode.RuntimeError;
                                return false;
                            }
                        }
                    }
                    else
                    {
                        // Directory input
                        var dirFiles = Directory.EnumerateFiles(fullInput, "*", SearchOption.AllDirectories)
                            .OrderBy(static p => p, StringComparer.Ordinal)
                            .ToList();
                        var dirHashes = new Dictionary<string, (long Size, string Sha256, string RelativePath)>(
                            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                        foreach (var file in dirFiles)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var fi = new FileInfo(file);
                            string rel = Path.GetRelativePath(fullInput, file).Replace('\\', '/');
                            dirHashes[Path.GetFullPath(file)] = (fi.Length, CliWritePolicy.ComputeFileSha256(file, cancellationToken), rel);
                        }

                        try
                        {
                            assetsManager.ReportInputFailures = !continueOnError;
                            assetsManager.LoadFolder(fullInput, cancellationToken);

                            var newErrorDiags = CollectNewErrorDiagnostics(assetsManager, beforeDiagCount);
                            var failedFilePaths = new HashSet<string>(
                                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

                            foreach (var diag in newErrorDiags)
                            {
                                failedCount++;
                                string diagTarget = string.IsNullOrWhiteSpace(diag.FilePath) ? rawInput : diag.FilePath!;
                                if (!string.IsNullOrWhiteSpace(diag.FilePath))
                                {
                                    try
                                    {
                                        failedFilePaths.Add(Path.GetFullPath(diag.FilePath));
                                    }
                                    catch
                                    {
                                    }
                                }
                                stderr.WriteLine($"Warning: [{diag.Code}] {diagTarget}: {diag.Message}");
                                failedDiagnostics.Add(new CliDiagnosticEntry
                                {
                                    Severity = "Error",
                                    Code = diag.Code,
                                    Input = diagTarget,
                                    Message = diag.Message
                                });
                            }

                            int loadedDelta = assetsManager.assetsFileList.Count - beforeFilesCount;
                            if (loadedDelta > 0)
                            {
                                succeededCount++;
                            }
                            else if (newErrorDiags.Count == 0 && !continueOnError)
                            {
                                // Empty directory with no errors is still a valid empty graph.
                                succeededCount++;
                            }
                            else if (loadedDelta == 0 && newErrorDiags.Count == 0)
                            {
                                succeededCount++;
                            }

                            foreach (var kvp in dirHashes.OrderBy(static e => e.Value.RelativePath, StringComparer.Ordinal))
                            {
                                bool fileFailed = failedFilePaths.Contains(kvp.Key);
                                failedManifestInputs.Add(new CliManifestInputFile
                                {
                                    InputArgument = rawInput,
                                    RelativePath = kvp.Value.RelativePath,
                                    SizeBytes = kvp.Value.Size,
                                    Sha256 = kvp.Value.Sha256,
                                    Exists = true,
                                    Status = fileFailed ? "Failed" : "Loaded",
                                    Error = fileFailed ? "Failed while loading directory input." : null
                                });
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            failedCount++;
                            string msg = $"Failed to load directory '{rawInput}': {ex.Message}";
                            stderr.WriteLine($"Error: {msg}");
                            failedDiagnostics.Add(new CliDiagnosticEntry
                            {
                                Severity = "Error",
                                Code = "InputLoadFailed",
                                Input = rawInput,
                                Message = ex.Message
                            });
                            foreach (var kvp in dirHashes.OrderBy(static e => e.Value.RelativePath, StringComparer.Ordinal))
                            {
                                failedManifestInputs.Add(new CliManifestInputFile
                                {
                                    InputArgument = rawInput,
                                    RelativePath = kvp.Value.RelativePath,
                                    SizeBytes = kvp.Value.Size,
                                    Sha256 = kvp.Value.Sha256,
                                    Exists = true,
                                    Status = "Failed",
                                    Error = ex.Message
                                });
                            }

                            if (!continueOnError)
                            {
                                assetsManager.Dispose();
                                failureExitCode = CliExitCode.RuntimeError;
                                return false;
                            }
                        }
                    }
                }

                if (succeededCount == 0 && failedCount > 0)
                {
                    assetsManager.Dispose();
                    failureExitCode = missingCount == failedCount
                        ? CliExitCode.InputNotFound
                        : CliExitCode.RuntimeError;
                    return false;
                }

                string? baseDirectory = ComputeCommonBaseDirectory(existingInputs);
                batch = new CliLoadedInputBatch(
                    assetsManager,
                    baseDirectory,
                    failedManifestInputs,
                    failedDiagnostics,
                    succeededCount,
                    failedCount,
                    missingCount);
                return true;
            }
            catch
            {
                assetsManager.Dispose();
                throw;
            }
        }

        private static List<AssetDiagnostic> CollectNewErrorDiagnostics(AssetsManager assetsManager, int startIndex)
        {
            var all = assetsManager.Diagnostics;
            var errors = new List<AssetDiagnostic>();
            for (int i = startIndex; i < all.Count; i++)
            {
                if (all[i].Severity == AssetDiagnosticSeverity.Error)
                {
                    errors.Add(all[i]);
                }
            }
            return errors;
        }

        internal static string? ComputeCommonBaseDirectory(IReadOnlyList<string> fullPaths)
        {
            if (fullPaths.Count == 0)
            {
                return null;
            }

            var directories = new List<string>(fullPaths.Count);
            for (int i = 0; i < fullPaths.Count; i++)
            {
                string full = Path.GetFullPath(fullPaths[i]);
                string? dir = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir))
                {
                    directories.Add(TrimSeparators(dir));
                }
            }

            if (directories.Count == 0)
            {
                return null;
            }

            if (directories.Count == 1)
            {
                return directories[0];
            }

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string[] commonSegments = SplitPathSegments(directories[0]);
            int commonLength = commonSegments.Length;

            for (int i = 1; i < directories.Count && commonLength > 0; i++)
            {
                string[] other = SplitPathSegments(directories[i]);
                int max = Math.Min(commonLength, other.Length);
                int matched = 0;
                while (matched < max && string.Equals(commonSegments[matched], other[matched], comparison))
                {
                    matched++;
                }
                commonLength = matched;
            }

            if (commonLength == 0)
            {
                return null;
            }

            string? root = Path.GetPathRoot(directories[0]);
            if (string.IsNullOrEmpty(root))
            {
                return Path.Combine(commonSegments.Take(commonLength).ToArray());
            }

            if (commonLength == 1 && string.Equals(commonSegments[0], TrimSeparators(root), comparison))
            {
                return root;
            }

            string combined = root;
            int startIdx = string.Equals(commonSegments[0], TrimSeparators(root), comparison) ? 1 : 0;
            for (int i = startIdx; i < commonLength; i++)
            {
                combined = Path.Combine(combined, commonSegments[i]);
            }
            return combined;
        }

        private static string TrimSeparators(string path)
        {
            string? root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.Ordinal))
            {
                return path;
            }
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string[] SplitPathSegments(string fullPath)
        {
            string? root = Path.GetPathRoot(fullPath);
            var segments = new List<string>();
            string remainder = fullPath;
            if (!string.IsNullOrEmpty(root))
            {
                segments.Add(TrimSeparators(root));
                remainder = fullPath.Substring(root.Length);
            }

            foreach (var part in remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                segments.Add(part);
            }

            return segments.ToArray();
        }
    }
}
