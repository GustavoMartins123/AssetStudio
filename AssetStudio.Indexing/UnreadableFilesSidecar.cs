using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace AssetStudio.Indexing
{
    public sealed record UnreadableFileRecord(
        string Path,
        string Code,
        string Message,
        string SourcePath,
        long SourceSize,
        long SourceLastWriteUtcTicks);

    public static class UnreadableFilesSidecar
    {
        private const int InitialValidationBufferBytes = 16 * 1024;
        private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = false };
        private static readonly object Sync = new();

        public static string GetPath(string dbPath) => dbPath + ".unreadable.json";

        public static IReadOnlyList<UnreadableFileRecord> Load(string dbPath)
        {
            var path = GetPath(dbPath);
            // Windows can reject replacement while the destination has a reader open.
            lock (Sync)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    return JsonSerializer.Deserialize<List<UnreadableFileRecord>>(stream, SerializerOptions)
                        ?? throw new JsonException("Unreadable file history must contain a JSON array.");
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return Array.Empty<UnreadableFileRecord>();
                }
            }
        }

        public static void Save(string dbPath, IReadOnlyList<UnreadableFileRecord> records)
        {
            ArgumentNullException.ThrowIfNull(records);
            if (records.Count == 0)
            {
                Delete(dbPath);
                return;
            }

            var path = GetPath(dbPath);
            var tempPath = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            lock (Sync)
            {
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(stream, records, SerializerOptions);
                        stream.Flush(flushToDisk: true);
                    }

                    File.Move(tempPath, path, overwrite: true);
                }
                catch
                {
                    TryDeleteTemporaryFile(tempPath);
                    throw;
                }
            }
        }

        public static void Delete(string dbPath)
        {
            lock (Sync)
            {
                try
                {
                    File.Delete(GetPath(dbPath));
                }
                catch (DirectoryNotFoundException)
                {
                }
            }
        }

        internal static bool IsPathValidOrCorrupt(string dbPath, out string? diagnosticMessage)
        {
            diagnosticMessage = null;
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return true;
            }

            var path = GetPath(dbPath);
            lock (Sync)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    return ValidateJsonStream(stream, out diagnosticMessage);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return true;
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    diagnosticMessage = $"Unreadable file history sidecar is corrupt or unreadable: {ex.Message}";
                    return false;
                }
            }
        }

        internal static void CleanupOrphanedTempFiles(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var path = GetPath(dbPath);
            lock (Sync)
            {
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    var baseName = Path.GetFileName(path);
                    if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(baseName) || !Directory.Exists(dir))
                    {
                        return;
                    }

                    foreach (var orphan in Directory.EnumerateFiles(dir, baseName + ".*.tmp", SearchOption.TopDirectoryOnly))
                    {
                        var orphanName = Path.GetFileName(orphan);
                        if (TryExtractTempPid(orphanName, baseName, out var pid) && IsOtherProcessAlive(pid))
                        {
                            continue;
                        }

                        TryDeleteTemporaryFile(orphan);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        private enum RecordProperty
        {
            None,
            Path,
            Code,
            Message,
            SourcePath,
            SourceSize,
            SourceLastWriteUtcTicks,
            Unknown
        }

        private struct StreamValidationState
        {
            public bool SawRootStart;
            public bool SawRootEnd;
            public bool InRecord;
            public bool ExpectingPropertyValue;
            public int SkipDepth;
            public int RecordIndex;
            public RecordProperty CurrentProperty;
            public bool HasPath;
            public bool HasCode;
            public bool HasMessage;
            public bool HasSourcePath;
        }

        private static bool ValidateJsonStream(Stream stream, out string? diagnosticMessage)
        {
            diagnosticMessage = null;
            var buffer = ArrayPool<byte>.Shared.Rent(InitialValidationBufferBytes);
            try
            {
                var readerState = new JsonReaderState();
                var validation = new StreamValidationState();
                var bytesInBuffer = 0;

                while (true)
                {
                    if (bytesInBuffer == buffer.Length)
                    {
                        if (buffer.Length >= Array.MaxLength)
                        {
                            diagnosticMessage = "Unreadable file history contains a JSON token exceeding maximum supported buffer length.";
                            return false;
                        }

                        var nextLength = buffer.Length > Array.MaxLength / 2 ? Array.MaxLength : buffer.Length * 2;
                        var larger = ArrayPool<byte>.Shared.Rent(nextLength);
                        buffer.AsSpan(0, bytesInBuffer).CopyTo(larger);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = larger;
                    }

                    var read = stream.Read(buffer, bytesInBuffer, buffer.Length - bytesInBuffer);
                    var total = bytesInBuffer + read;
                    var isFinalBlock = read == 0;

                    if (total == 0 && isFinalBlock)
                    {
                        break;
                    }

                    if (!ProcessJsonChunk(
                        buffer.AsSpan(0, total),
                        isFinalBlock,
                        ref readerState,
                        ref validation,
                        out var bytesConsumed,
                        out diagnosticMessage))
                    {
                        return false;
                    }

                    var leftover = total - (int)bytesConsumed;
                    if (leftover > 0)
                    {
                        buffer.AsSpan((int)bytesConsumed, leftover).CopyTo(buffer);
                    }

                    bytesInBuffer = leftover;
                    if (isFinalBlock)
                    {
                        break;
                    }
                }

                if (!validation.SawRootStart || !validation.SawRootEnd || validation.InRecord)
                {
                    diagnosticMessage = "Unreadable file history JSON stream ended unexpectedly.";
                    return false;
                }

                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static bool ProcessJsonChunk(
            ReadOnlySpan<byte> data,
            bool isFinalBlock,
            ref JsonReaderState readerState,
            ref StreamValidationState state,
            out long bytesConsumed,
            out string? diagnosticMessage)
        {
            diagnosticMessage = null;
            var reader = new Utf8JsonReader(data, isFinalBlock, readerState);

            while (reader.Read())
            {
                var token = reader.TokenType;
                if (!state.SawRootStart)
                {
                    if (token != JsonTokenType.StartArray)
                    {
                        diagnosticMessage = "Unreadable file history JSON root must be an array.";
                        bytesConsumed = reader.BytesConsumed;
                        readerState = reader.CurrentState;
                        return false;
                    }

                    state.SawRootStart = true;
                    continue;
                }

                if (state.SawRootEnd)
                {
                    diagnosticMessage = "Unreadable file history contains trailing data after root array.";
                    bytesConsumed = reader.BytesConsumed;
                    readerState = reader.CurrentState;
                    return false;
                }

                if (!state.InRecord)
                {
                    if (token == JsonTokenType.EndArray)
                    {
                        state.SawRootEnd = true;
                        continue;
                    }

                    if (token != JsonTokenType.StartObject)
                    {
                        diagnosticMessage = $"Unreadable file history entry {state.RecordIndex} is not a JSON object.";
                        bytesConsumed = reader.BytesConsumed;
                        readerState = reader.CurrentState;
                        return false;
                    }

                    state.InRecord = true;
                    state.ExpectingPropertyValue = false;
                    state.SkipDepth = 0;
                    state.CurrentProperty = RecordProperty.None;
                    state.HasPath = false;
                    state.HasCode = false;
                    state.HasMessage = false;
                    state.HasSourcePath = false;
                    continue;
                }

                if (state.SkipDepth > 0)
                {
                    if (token is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        state.SkipDepth++;
                    }
                    else if (token is JsonTokenType.EndObject or JsonTokenType.EndArray)
                    {
                        state.SkipDepth--;
                        if (state.SkipDepth == 0)
                        {
                            state.ExpectingPropertyValue = false;
                            state.CurrentProperty = RecordProperty.None;
                        }
                    }

                    continue;
                }

                if (!state.ExpectingPropertyValue)
                {
                    if (token == JsonTokenType.EndObject)
                    {
                        if (!state.HasPath || !state.HasCode || !state.HasMessage || !state.HasSourcePath)
                        {
                            diagnosticMessage = $"Unreadable file history entry {state.RecordIndex} is missing required string metadata.";
                            bytesConsumed = reader.BytesConsumed;
                            readerState = reader.CurrentState;
                            return false;
                        }

                        state.InRecord = false;
                        state.RecordIndex++;
                        continue;
                    }

                    if (token != JsonTokenType.PropertyName)
                    {
                        diagnosticMessage = $"Unreadable file history entry {state.RecordIndex} contains an unexpected token.";
                        bytesConsumed = reader.BytesConsumed;
                        readerState = reader.CurrentState;
                        return false;
                    }

                    state.CurrentProperty = ClassifyProperty(ref reader);
                    state.ExpectingPropertyValue = true;
                    continue;
                }

                switch (state.CurrentProperty)
                {
                    case RecordProperty.Path:
                    case RecordProperty.Code:
                    case RecordProperty.Message:
                    case RecordProperty.SourcePath:
                        if (token != JsonTokenType.String)
                        {
                            diagnosticMessage = $"Unreadable file history entry {state.RecordIndex} has a null or non-string required field.";
                            bytesConsumed = reader.BytesConsumed;
                            readerState = reader.CurrentState;
                            return false;
                        }

                        if (state.CurrentProperty == RecordProperty.Path) state.HasPath = true;
                        else if (state.CurrentProperty == RecordProperty.Code) state.HasCode = true;
                        else if (state.CurrentProperty == RecordProperty.Message) state.HasMessage = true;
                        else state.HasSourcePath = true;
                        state.ExpectingPropertyValue = false;
                        state.CurrentProperty = RecordProperty.None;
                        break;

                    case RecordProperty.SourceSize:
                    case RecordProperty.SourceLastWriteUtcTicks:
                        if (token != JsonTokenType.Number || !reader.TryGetInt64(out var numericValue) || numericValue < 0)
                        {
                            diagnosticMessage = $"Unreadable file history entry {state.RecordIndex} contains invalid or negative source size or timestamp metadata.";
                            bytesConsumed = reader.BytesConsumed;
                            readerState = reader.CurrentState;
                            return false;
                        }

                        state.ExpectingPropertyValue = false;
                        state.CurrentProperty = RecordProperty.None;
                        break;

                    default:
                        if (token is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        {
                            state.SkipDepth = 1;
                        }
                        else
                        {
                            state.ExpectingPropertyValue = false;
                            state.CurrentProperty = RecordProperty.None;
                        }
                        break;
                }
            }

            bytesConsumed = reader.BytesConsumed;
            readerState = reader.CurrentState;
            return true;
        }

        private static RecordProperty ClassifyProperty(ref Utf8JsonReader reader)
        {
            if (reader.ValueTextEquals("Path"u8)) return RecordProperty.Path;
            if (reader.ValueTextEquals("Code"u8)) return RecordProperty.Code;
            if (reader.ValueTextEquals("Message"u8)) return RecordProperty.Message;
            if (reader.ValueTextEquals("SourcePath"u8)) return RecordProperty.SourcePath;
            if (reader.ValueTextEquals("SourceSize"u8)) return RecordProperty.SourceSize;
            if (reader.ValueTextEquals("SourceLastWriteUtcTicks"u8)) return RecordProperty.SourceLastWriteUtcTicks;
            return RecordProperty.Unknown;
        }

        private static bool TryExtractTempPid(string fileName, string baseName, out int pid)
        {
            pid = 0;
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (fileName.Length <= baseName.Length + 2
                || !fileName.StartsWith(baseName, comparison)
                || fileName[baseName.Length] != '.')
            {
                return false;
            }

            var remainder = fileName.AsSpan(baseName.Length + 1);
            var dotIndex = remainder.IndexOf('.');
            if (dotIndex <= 0)
            {
                return false;
            }

            return int.TryParse(remainder.Slice(0, dotIndex), NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0;
        }

        private static bool IsOtherProcessAlive(int pid)
        {
            if (pid <= 0 || pid == Environment.ProcessId)
            {
                return false;
            }

            try
            {
                using var proc = Process.GetProcessById(pid);
                return !proc.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static void TryDeleteTemporaryFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the original persistence exception.
            }
        }
    }
}
