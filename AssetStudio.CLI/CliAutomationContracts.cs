using System;
using System.Buffers;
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

        public static void WriteJsonLine<T>(TextWriter writer, T value, JsonSerializerOptions options)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(options);

            if (writer is StreamWriter streamWriter
                && streamWriter.Encoding.CodePage == Encoding.UTF8.CodePage
                && streamWriter.BaseStream.CanWrite)
            {
                streamWriter.Flush();
                JsonSerializer.Serialize(streamWriter.BaseStream, value, options);
                streamWriter.BaseStream.WriteByte((byte)'\n');
                streamWriter.BaseStream.Flush();
                return;
            }

            using var buffer = new PooledJsonBufferStream();
            JsonSerializer.Serialize(buffer, value, options);
            buffer.WriteTo(writer);
            writer.WriteLine();
        }

        private sealed class PooledJsonBufferStream : Stream
        {
            private readonly List<byte[]> _chunks = new();
            private byte[]? _current;
            private int _currentPos;
            private long _length;
            private bool _disposed;
            private const int ChunkSize = 64 * 1024;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _length;
            public override long Position { get => _length; set => throw new NotSupportedException(); }

            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                ValidateBufferArguments(buffer, offset, count);
                Write(buffer.AsSpan(offset, count));
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                while (!buffer.IsEmpty)
                {
                    if (_current == null || _currentPos == _current.Length)
                    {
                        _current = ArrayPool<byte>.Shared.Rent(Math.Max(ChunkSize, Math.Min(buffer.Length, 1024 * 1024)));
                        _chunks.Add(_current);
                        _currentPos = 0;
                    }

                    int copy = Math.Min(buffer.Length, _current.Length - _currentPos);
                    buffer[..copy].CopyTo(_current.AsSpan(_currentPos, copy));
                    _currentPos += copy;
                    _length += copy;
                    buffer = buffer[copy..];
                }
            }

            public void WriteTo(TextWriter writer)
            {
                if (_chunks.Count == 0)
                {
                    return;
                }

                Decoder decoder = Encoding.UTF8.GetDecoder();
                char[] charBuf = ArrayPool<char>.Shared.Rent(ChunkSize);
                try
                {
                    for (int i = 0; i < _chunks.Count; i++)
                    {
                        byte[] chunk = _chunks[i];
                        int byteCount = i == _chunks.Count - 1 ? _currentPos : chunk.Length;
                        bool flush = i == _chunks.Count - 1;
                        int offset = 0;
                        while (offset < byteCount || flush)
                        {
                            decoder.Convert(
                                chunk,
                                offset,
                                byteCount - offset,
                                charBuf,
                                0,
                                charBuf.Length,
                                flush,
                                out int bytesUsed,
                                out int charsUsed,
                                out bool completed);
                            if (charsUsed > 0)
                            {
                                writer.Write(charBuf, 0, charsUsed);
                            }
                            offset += bytesUsed;
                            if (completed)
                            {
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(charBuf);
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    if (disposing)
                    {
                        for (int i = 0; i < _chunks.Count; i++)
                        {
                            ArrayPool<byte>.Shared.Return(_chunks[i]);
                        }
                        _chunks.Clear();
                        _current = null;
                    }
                }
                base.Dispose(disposing);
            }
        }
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

        public static CliManifestOutputFile WriteStreamingFile(
            string path,
            Action<Stream> writeAction,
            string role,
            string format)
        {
            ArgumentNullException.ThrowIfNull(writeAction);

            string fullPath = Path.GetFullPath(path);
            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            string tempPath = Path.Combine(
                string.IsNullOrEmpty(parent) ? "." : parent,
                $".assetstudio-tmp-{Guid.NewGuid():N}.tmp");

            string sha256;
            long sizeBytes;
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 64 * 1024))
                using (var hashing = new HashingWriteStream(fs))
                {
                    writeAction(hashing);
                    hashing.Flush();
                    sha256 = hashing.GetSha256HexLower();
                    sizeBytes = hashing.BytesWritten;
                }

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

            return new CliManifestOutputFile
            {
                Role = role,
                Path = fullPath.Replace('\\', '/'),
                Format = format,
                SizeBytes = sizeBytes,
                Sha256 = sha256
            };
        }

        private sealed class HashingWriteStream : Stream
        {
            private readonly Stream _inner;
            private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            private long _bytesWritten;

            public HashingWriteStream(Stream inner)
            {
                _inner = inner;
            }

            public long BytesWritten => _bytesWritten;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _bytesWritten;
            public override long Position
            {
                get => _bytesWritten;
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                _inner.Write(buffer, offset, count);
                if (count > 0)
                {
                    _hash.AppendData(buffer, offset, count);
                    _bytesWritten += count;
                }
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _inner.Write(buffer);
                if (!buffer.IsEmpty)
                {
                    _hash.AppendData(buffer);
                    _bytesWritten += buffer.Length;
                }
            }

            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public string GetSha256HexLower() => Convert.ToHexStringLower(_hash.GetHashAndReset());

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _hash.Dispose();
                }
                base.Dispose(disposing);
            }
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
            byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                }

                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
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
                WriteStreamingFile(
                    manifestPath,
                    stream => JsonSerializer.Serialize(stream, manifest, CliStructuredJson.Indented),
                    role: "manifest",
                    format: "json");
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
            bool followFileDependencies = false,
            bool lazyLoading = true)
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
                lazyLoading: lazyLoading);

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
                            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                            var failedFilePaths = new HashSet<string>(pathComparer);
                            var failedRawPaths = new HashSet<string>(pathComparer);

                            foreach (var diag in newErrorDiags)
                            {
                                failedCount++;
                                string diagTarget = string.IsNullOrWhiteSpace(diag.FilePath) ? rawInput : diag.FilePath!;
                                if (!string.IsNullOrWhiteSpace(diag.FilePath))
                                {
                                    string normalizedRaw = TrimLeadingCurrentDir(diag.FilePath.Replace('\\', '/'));
                                    try
                                    {
                                        failedFilePaths.Add(Path.GetFullPath(diag.FilePath));
                                    }
                                    catch (Exception ex) when (ex is not OperationCanceledException)
                                    {
                                        failedRawPaths.Add(normalizedRaw);
                                        stderr.WriteLine(CliDiagnosticFormatting.FormatError(
                                            ex,
                                            AssetOperationStage.Read,
                                            $"Warning: failed to normalize diagnostic path '{diag.FilePath}'"));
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
                                bool fileFailed = failedFilePaths.Contains(kvp.Key)
                                    || MatchesFailedRawPath(failedRawPaths, kvp.Key, kvp.Value.RelativePath);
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

                            static string TrimLeadingCurrentDir(string path)
                            {
                                while (path.StartsWith("./", StringComparison.Ordinal))
                                {
                                    path = path[2..];
                                }

                                return path;
                            }

                            static string TrimLeadingCurrentDirAndSlashes(string path)
                            {
                                while (true)
                                {
                                    if (path.StartsWith("./", StringComparison.Ordinal))
                                    {
                                        path = path[2..];
                                    }
                                    else if (path.StartsWith('/'))
                                    {
                                        path = path[1..];
                                    }
                                    else
                                    {
                                        return path;
                                    }
                                }
                            }

                            static bool MatchesFailedRawPath(
                                HashSet<string> rawPaths,
                                string fullPathKey,
                                string relativePath)
                            {
                                if (rawPaths.Count == 0)
                                {
                                    return false;
                                }

                                var pathComparison = OperatingSystem.IsWindows()
                                    ? StringComparison.OrdinalIgnoreCase
                                    : StringComparison.Ordinal;
                                string normalizedFull = fullPathKey.Replace('\\', '/');
                                string normalizedRel = TrimLeadingCurrentDir(relativePath.Replace('\\', '/'));
                                if (rawPaths.Contains(normalizedFull) || rawPaths.Contains(normalizedRel))
                                {
                                    return true;
                                }

                                foreach (string raw in rawPaths)
                                {
                                    string trimmedRaw = TrimLeadingCurrentDirAndSlashes(raw.Replace('\\', '/'));
                                    if (trimmedRaw.Length == 0)
                                    {
                                        continue;
                                    }

                                    if (!trimmedRaw.Contains('/', StringComparison.Ordinal))
                                    {
                                        if (!normalizedRel.Contains('/', StringComparison.Ordinal)
                                            && string.Equals(normalizedRel, trimmedRaw, pathComparison))
                                        {
                                            return true;
                                        }

                                        continue;
                                    }

                                    if (normalizedFull.EndsWith("/" + trimmedRaw, pathComparison))
                                    {
                                        return true;
                                    }
                                }

                                return false;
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

    /// <summary>
    /// Shared CLI export automation contract ensuring every export command emits a schema-versioned
    /// <see cref="ExportReport"/> to <c>--report</c> and/or pure structured JSON to <c>stdout</c>
    /// (<c>--json</c> / <c>--format json</c>), routes all human logs/warnings/errors strictly to
    /// <c>stderr</c>, never downgrades partial runs to completed, and returns deterministic exit codes.
    /// </summary>
    internal static class CliExportAutomation
    {
        public const int CurrentExportReportSchemaVersion = 1;

        public static int MapExportOutcomeToExitCode(ExportOutcomeStatus status) => status switch
        {
            ExportOutcomeStatus.Completed => CliRunner.ExitSuccess,
            ExportOutcomeStatus.Partial => CliRunner.ExitPartialFailure,
            ExportOutcomeStatus.Cancelled => CliRunner.ExitCancelled,
            _ => CliRunner.ExitRuntimeError
        };

        public static ExportReport NormalizeReport(
            ExportReport report,
            string? fallbackOperation = null,
            string? fallbackInputPath = null,
            string? fallbackOutputDir = null,
            IReadOnlyDictionary<string, string>? extraOptions = null)
        {
            ArgumentNullException.ThrowIfNull(report);

            var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
            var options = new SortedDictionary<string, string>(report.Options ?? new SortedDictionary<string, string>(StringComparer.Ordinal), StringComparer.Ordinal);
            if (extraOptions != null)
            {
                foreach (var kvp in extraOptions)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !options.ContainsKey(kvp.Key))
                    {
                        options[kvp.Key] = kvp.Value ?? string.Empty;
                    }
                }
            }

            var missingDependencies = (report.MissingDependencies ?? new List<string>())
                .Where(static d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static d => d, StringComparer.Ordinal)
                .ToList();

            var diagnostics = report.Diagnostics != null
                ? new List<ExportDiagnostic>(report.Diagnostics)
                : new List<ExportDiagnostic>();

            int partialCount = report.PartialCount;
            int failedCount = report.FailedCount;
            int cancelledCount = report.CancelledCount;
            int exportedCount = report.ExportedCount;
            int skippedCount = report.SkippedCount;

            if (missingDependencies.Count > 0 && partialCount == 0 && report.Status != ExportOutcomeStatus.Failed && report.Status != ExportOutcomeStatus.Cancelled)
            {
                partialCount = missingDependencies.Count;
            }

            ExportOutcomeStatus status = report.Status;
            if (status == ExportOutcomeStatus.Completed)
            {
                if (cancelledCount > 0)
                {
                    status = ExportOutcomeStatus.Cancelled;
                }
                else if (failedCount > 0 && exportedCount == 0 && partialCount == 0)
                {
                    status = ExportOutcomeStatus.Failed;
                }
                else if (failedCount > 0 || partialCount > 0 || missingDependencies.Count > 0)
                {
                    status = ExportOutcomeStatus.Partial;
                }
            }

            string inputPath = !string.IsNullOrWhiteSpace(report.InputPath)
                ? report.InputPath
                : (fallbackInputPath ?? string.Empty);
            string outputDirectory = !string.IsNullOrWhiteSpace(report.OutputDirectory)
                ? report.OutputDirectory
                : (fallbackOutputDir ?? string.Empty);

            return new ExportReport
            {
                SchemaVersion = report.SchemaVersion >= 1 ? report.SchemaVersion : CurrentExportReportSchemaVersion,
                Operation = !string.IsNullOrWhiteSpace(report.Operation) ? report.Operation : (fallbackOperation ?? "CliExport"),
                Status = status,
                ExporterVersion = !string.IsNullOrWhiteSpace(report.ExporterVersion) ? report.ExporterVersion : identity.DisplayVersion,
                CommitHash = !string.IsNullOrWhiteSpace(report.CommitHash) ? report.CommitHash : identity.CommitHash,
                BuildChannel = !string.IsNullOrWhiteSpace(report.BuildChannel) ? report.BuildChannel : identity.BuildChannel,
                TimestampUtc = !string.IsNullOrWhiteSpace(report.TimestampUtc)
                    ? report.TimestampUtc
                    : DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ElapsedMs = report.ElapsedMs,
                InputPath = inputPath,
                OutputDirectory = outputDirectory,
                DryRun = report.DryRun,
                Options = options,
                ExportedCount = exportedCount,
                SkippedCount = skippedCount,
                PartialCount = partialCount,
                FailedCount = failedCount,
                CancelledCount = cancelledCount,
                MissingDependencies = missingDependencies,
                Diagnostics = diagnostics
            };
        }

        public static ExportReport BuildFailureReport(
            string operation,
            string inputPath,
            string outputDirectory,
            string code,
            string message,
            long elapsedMs = 0,
            IReadOnlyDictionary<string, string>? options = null,
            bool dryRun = false,
            int exportedCount = 0,
            int skippedCount = 0,
            int partialCount = 0,
            IReadOnlyList<ExportDiagnostic>? existingDiagnostics = null,
            IReadOnlyList<string>? missingDependencies = null)
        {
            var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
            var diagnostics = existingDiagnostics != null
                ? new List<ExportDiagnostic>(existingDiagnostics)
                : new List<ExportDiagnostic>();

            bool hasFailureDiag = diagnostics.Any(static d => d.Outcome == ExportItemOutcome.Failed);
            if (!hasFailureDiag)
            {
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Error,
                    Outcome = ExportItemOutcome.Failed,
                    Code = string.IsNullOrWhiteSpace(code) ? "ExportError" : code,
                    AssetType = "Command",
                    SourceFile = inputPath ?? string.Empty,
                    Message = message ?? "Export failed."
                });
            }

            int failedCount = Math.Max(1, diagnostics.Count(static d => d.Outcome == ExportItemOutcome.Failed));
            var sortedOptions = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (options != null)
            {
                foreach (var kvp in options)
                {
                    sortedOptions[kvp.Key] = kvp.Value ?? string.Empty;
                }
            }

            return new ExportReport
            {
                SchemaVersion = CurrentExportReportSchemaVersion,
                Operation = operation,
                Status = ExportOutcomeStatus.Failed,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                ElapsedMs = elapsedMs,
                InputPath = SafeFullPath(inputPath),
                OutputDirectory = SafeFullPath(outputDirectory),
                DryRun = dryRun,
                Options = sortedOptions,
                ExportedCount = exportedCount,
                SkippedCount = skippedCount,
                PartialCount = partialCount,
                FailedCount = failedCount,
                CancelledCount = 0,
                MissingDependencies = missingDependencies != null
                    ? missingDependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(static d => d, StringComparer.Ordinal).ToList()
                    : new List<string>(),
                Diagnostics = diagnostics
            };
        }

        public static ExportReport BuildCancelledReport(
            string operation,
            string inputPath,
            string outputDirectory,
            string message,
            long elapsedMs = 0,
            int exportedCount = 0,
            int skippedCount = 0,
            int partialCount = 0,
            int failedCount = 0,
            int cancelledCount = 1,
            IReadOnlyDictionary<string, string>? options = null,
            bool dryRun = false,
            IReadOnlyList<ExportDiagnostic>? existingDiagnostics = null,
            IReadOnlyList<string>? missingDependencies = null)
        {
            var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
            var diagnostics = existingDiagnostics != null
                ? new List<ExportDiagnostic>(existingDiagnostics)
                : new List<ExportDiagnostic>();

            if (!diagnostics.Any(static d => d.Outcome == ExportItemOutcome.Cancelled))
            {
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Cancelled,
                    Code = "ExportCancelled",
                    AssetType = "Command",
                    SourceFile = inputPath ?? string.Empty,
                    Message = string.IsNullOrWhiteSpace(message) ? "Export cancelled." : message
                });
            }

            var sortedOptions = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (options != null)
            {
                foreach (var kvp in options)
                {
                    sortedOptions[kvp.Key] = kvp.Value ?? string.Empty;
                }
            }

            return new ExportReport
            {
                SchemaVersion = CurrentExportReportSchemaVersion,
                Operation = operation,
                Status = ExportOutcomeStatus.Cancelled,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                ElapsedMs = elapsedMs,
                InputPath = SafeFullPath(inputPath),
                OutputDirectory = SafeFullPath(outputDirectory),
                DryRun = dryRun,
                Options = sortedOptions,
                ExportedCount = exportedCount,
                SkippedCount = skippedCount,
                PartialCount = partialCount,
                FailedCount = failedCount,
                CancelledCount = Math.Max(1, cancelledCount),
                MissingDependencies = missingDependencies != null
                    ? missingDependencies.Where(static d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(static d => d, StringComparer.Ordinal).ToList()
                    : new List<string>(),
                Diagnostics = diagnostics
            };
        }

        public static int EmitExportReportAndExit(
            ExportReport report,
            string? reportPath,
            bool jsonStdout,
            TextWriter stdout,
            TextWriter stderr,
            string? textSuccessLine = null,
            bool emitDiagnosticSummaryToStderr = true)
        {
            var normalized = NormalizeReport(report);

            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                try
                {
                    normalized.WriteJson(reportPath);
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"Error: failed to write export report '{reportPath}': {ex.Message}");
                }
            }

            if (emitDiagnosticSummaryToStderr)
            {
                EmitDiagnosticMessagesToStderr(normalized, stderr);
            }

            if (jsonStdout)
            {
                CliStructuredJson.WriteJsonLine(stdout, normalized, ExportReport.JsonOptions);
            }
            else
            {
                switch (normalized.Status)
                {
                    case ExportOutcomeStatus.Completed:
                        stdout.WriteLine(string.IsNullOrWhiteSpace(textSuccessLine) ? normalized.FormatSummaryLine() : textSuccessLine);
                        break;
                    case ExportOutcomeStatus.Partial:
                        stdout.WriteLine(normalized.FormatSummaryLine());
                        break;
                    case ExportOutcomeStatus.Cancelled:
                        stderr.WriteLine(normalized.FormatSummaryLine());
                        break;
                    default:
                        if (!emitDiagnosticSummaryToStderr)
                        {
                            var firstError = normalized.Diagnostics.FirstOrDefault(static d => d.Severity == ExportDiagnosticSeverity.Error || d.Outcome == ExportItemOutcome.Failed);
                            stderr.WriteLine(firstError != null ? $"Export failed: {firstError.Message}" : normalized.FormatSummaryLine());
                        }
                        break;
                }
            }

            return MapExportOutcomeToExitCode(normalized.Status);
        }

        public static void EmitDiagnosticMessagesToStderr(ExportReport report, TextWriter stderr)
        {
            if (report.MissingDependencies.Count > 0)
            {
                stderr.WriteLine($"Warning: {report.MissingDependencies.Count} missing dependency(ies): {string.Join(", ", report.MissingDependencies)}");
            }

            bool wroteError = false;
            foreach (var diag in report.Diagnostics)
            {
                if (diag.Severity == ExportDiagnosticSeverity.Error || diag.Outcome == ExportItemOutcome.Failed)
                {
                    wroteError = true;
                    string label = string.IsNullOrWhiteSpace(diag.AssetName) ? diag.AssetType : $"{diag.AssetType} '{diag.AssetName}'";
                    stderr.WriteLine($"Error [{diag.Code}] {label}: {diag.Message}");
                }
                else if (diag.Outcome == ExportItemOutcome.Partial)
                {
                    string label = string.IsNullOrWhiteSpace(diag.AssetName) ? diag.AssetType : $"{diag.AssetType} '{diag.AssetName}'";
                    stderr.WriteLine($"Warning [{diag.Code}] {label}: {diag.Message}");
                }
            }

            if (report.Status == ExportOutcomeStatus.Failed && !wroteError)
            {
                stderr.WriteLine($"Export failed: {report.FormatSummaryLine()}");
            }
        }

        internal static string SafeFullPath(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(rawPath);
            }
            catch
            {
                return rawPath;
            }
        }
    }
}
