#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace AssetStudio.BatchExport
{
    /// <summary>
    /// Append-only NDJSON manifest journal that persists checkpoint deltas in O(interval) time,
    /// compacts atomically to the canonical schema v1 manifest, and replays complete lines after crashes.
    /// </summary>
    public sealed class BatchExportManifestJournal : IDisposable
    {
        private const string HeaderRecordType = "header";
        private const string EntryRecordType = "entry";
        private const int BufferSize = 64 * 1024;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private static readonly JsonSerializerOptions NdjsonOptions = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        private sealed class JournalRecord
        {
            public string RecordType { get; init; } = string.Empty;
            public int? SchemaVersion { get; init; }
            public string? OptionsFingerprint { get; init; }
            public string? CreatedUtc { get; init; }
            public BatchExportManifestEntry? Entry { get; init; }
        }

        private readonly object _gate = new();
        private readonly string _optionsFingerprint;
        private readonly int _schemaVersion;
        private readonly List<BatchExportManifestEntry> _pending = new();
        private FileStream? _stream;
        private StreamWriter? _writer;
        private bool _headerWritten;
        private long _flushedEntryCount;
        private bool _disposed;

        public BatchExportManifestJournal(
            string manifestPath,
            string optionsFingerprint,
            int schemaVersion = BatchExportManifest.CurrentSchemaVersion,
            bool resetExistingJournal = false)
        {
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                throw new ArgumentException("Manifest path must not be empty.", nameof(manifestPath));
            }

            if (schemaVersion < 1 || schemaVersion > BatchExportManifest.CurrentSchemaVersion)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(schemaVersion),
                    schemaVersion,
                    $"Unsupported manifest schemaVersion '{schemaVersion}'.");
            }

            ManifestPath = Path.GetFullPath(manifestPath);
            JournalPath = GetJournalPath(ManifestPath);
            _optionsFingerprint = optionsFingerprint ?? string.Empty;
            _schemaVersion = schemaVersion;

            if (resetExistingJournal)
            {
                TryDeleteFile(JournalPath);
            }
        }

        public string ManifestPath { get; }
        public string JournalPath { get; }

        public int PendingCount
        {
            get
            {
                lock (_gate)
                {
                    return _pending.Count;
                }
            }
        }

        public long FlushedEntryCount => Interlocked.Read(ref _flushedEntryCount);

        public static string GetJournalPath(string manifestPath)
        {
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                throw new ArgumentException("Manifest path must not be empty.", nameof(manifestPath));
            }

            return Path.GetFullPath(manifestPath) + ".journal.ndjson";
        }

        public void Append(BatchExportManifestEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _pending.Add(entry);
            }
        }

        public int FlushDelta()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return FlushDeltaLocked();
            }
        }

        private int FlushDeltaLocked()
        {
            if (_pending.Count == 0)
            {
                return 0;
            }

            try
            {
                EnsureOpenLocked();
                StreamWriter writer = _writer!;
                FileStream stream = _stream!;

                int count = _pending.Count;
                for (int i = 0; i < count; i++)
                {
                    var record = new JournalRecord
                    {
                        RecordType = EntryRecordType,
                        Entry = _pending[i]
                    };
                    writer.WriteLine(JsonSerializer.Serialize(record, NdjsonOptions));
                }

                writer.Flush();
                stream.Flush(flushToDisk: true);
                _pending.Clear();
                Interlocked.Add(ref _flushedEntryCount, count);
                return count;
            }
            catch
            {
                CloseWriterLocked();
                throw;
            }
        }

        public void CompactToManifest(BatchExportManifest manifest)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                CloseWriterLocked();

                string? directory = Path.GetDirectoryName(ManifestPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                string tempPath = ManifestPath + ".tmp." + Guid.NewGuid().ToString("N");
                try
                {
                    using (var fs = new FileStream(
                        tempPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        BufferSize,
                        FileOptions.SequentialScan))
                    {
                        JsonSerializer.Serialize(fs, manifest, BatchExportManifest.JsonOptions);
                        fs.Flush(flushToDisk: true);
                    }

                    File.Move(tempPath, ManifestPath, overwrite: true);
                }
                catch
                {
                    TryDeleteFile(tempPath);
                    throw;
                }

                TryDeleteFile(JournalPath);
                _pending.Clear();
                _headerWritten = false;
            }
        }

        public static bool TryReadHeader(
            string manifestPath,
            out int schemaVersion,
            out string optionsFingerprint)
        {
            schemaVersion = 0;
            optionsFingerprint = string.Empty;
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                return false;
            }

            string journalPath = GetJournalPath(manifestPath);
            if (!File.Exists(journalPath))
            {
                return false;
            }

            try
            {
                using var fs = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSize);
                using var reader = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: true, BufferSize);

                JournalRecord? header = ReadNextValidHeader(reader);
                if (header == null
                    || !header.SchemaVersion.HasValue
                    || header.SchemaVersion.Value < 1
                    || header.SchemaVersion.Value > BatchExportManifest.CurrentSchemaVersion)
                {
                    return false;
                }

                schemaVersion = header.SchemaVersion.Value;
                optionsFingerprint = header.OptionsFingerprint ?? string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }

        public static int TryReplayInto(string manifestPath, BatchExportManifest manifest)
        {
            if (string.IsNullOrWhiteSpace(manifestPath) || manifest == null)
            {
                return 0;
            }

            string journalPath = GetJournalPath(manifestPath);
            if (!File.Exists(journalPath))
            {
                return 0;
            }

            try
            {
                using var fs = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSize);
                using var reader = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: true, BufferSize);

                JournalRecord? header = ReadNextValidHeader(reader);
                if (header == null
                    || !header.SchemaVersion.HasValue
                    || header.SchemaVersion.Value != manifest.SchemaVersion
                    || manifest.SchemaVersion < 1
                    || manifest.SchemaVersion > BatchExportManifest.CurrentSchemaVersion
                    || !string.Equals(header.OptionsFingerprint, manifest.OptionsFingerprint, StringComparison.Ordinal))
                {
                    return 0;
                }

                var indexByKey = new Dictionary<EntryIdentityKey, int>(manifest.Entries.Count);
                for (int i = 0; i < manifest.Entries.Count; i++)
                {
                    indexByKey[EntryIdentityKey.From(manifest.Entries[i])] = i;
                }

                int recovered = 0;
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    JournalRecord? record;
                    try
                    {
                        record = JsonSerializer.Deserialize<JournalRecord>(line, NdjsonOptions);
                    }
                    catch (JsonException)
                    {
                        continue;
                    }

                    if (record == null
                        || !string.Equals(record.RecordType, EntryRecordType, StringComparison.Ordinal)
                        || record.Entry == null)
                    {
                        continue;
                    }

                    EntryIdentityKey key = EntryIdentityKey.From(record.Entry);
                    if (indexByKey.TryGetValue(key, out int existingIndex))
                    {
                        manifest.Entries[existingIndex] = record.Entry;
                    }
                    else
                    {
                        indexByKey[key] = manifest.Entries.Count;
                        manifest.Entries.Add(record.Entry);
                    }

                    recovered++;
                }

                return recovered;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return 0;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    FlushDeltaLocked();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"Failed to flush pending batch export manifest journal entries during dispose: {ex.Message}");
                }
                finally
                {
                    _disposed = true;
                    _pending.Clear();
                    CloseWriterLocked();
                }
            }
        }

        private readonly record struct EntryIdentityKey(
            string SourceKey,
            string SerializedFileName,
            long PathId,
            int? SliceIndex,
            string OutputRelativePath)
        {
            public static EntryIdentityKey From(BatchExportManifestEntry entry) =>
                new(
                    entry.SourceKey ?? string.Empty,
                    entry.SerializedFileName ?? string.Empty,
                    entry.PathId,
                    entry.SliceIndex,
                    entry.OutputRelativePath ?? string.Empty);
        }

        private void EnsureOpenLocked()
        {
            if (_stream != null && _writer != null && _headerWritten)
            {
                return;
            }

            string? directory = Path.GetDirectoryName(JournalPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            try
            {
                _stream = new FileStream(JournalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, BufferSize);
                bool matchesExisting = false;

                if (_stream.Length > 0)
                {
                    matchesExisting = HasMatchingHeader(_stream, _schemaVersion, _optionsFingerprint);
                    if (matchesExisting)
                    {
                        _stream.Seek(-1, SeekOrigin.End);
                        int lastByte = _stream.ReadByte();
                        _stream.Seek(0, SeekOrigin.End);
                        _writer = new StreamWriter(_stream, Utf8NoBom, BufferSize, leaveOpen: true)
                        {
                            NewLine = "\n"
                        };
                        if (lastByte != '\n')
                        {
                            _writer.Write('\n');
                        }
                    }
                    else
                    {
                        _stream.SetLength(0);
                        _stream.Seek(0, SeekOrigin.Begin);
                    }
                }

                if (!matchesExisting)
                {
                    _writer = new StreamWriter(_stream, Utf8NoBom, BufferSize, leaveOpen: true)
                    {
                        NewLine = "\n"
                    };
                    WriteHeaderLocked(_writer);
                }

                _headerWritten = true;
            }
            catch
            {
                CloseWriterLocked();
                throw;
            }
        }

        private void WriteHeaderLocked(StreamWriter writer)
        {
            var header = new JournalRecord
            {
                RecordType = HeaderRecordType,
                SchemaVersion = _schemaVersion,
                OptionsFingerprint = _optionsFingerprint,
                CreatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };
            writer.WriteLine(JsonSerializer.Serialize(header, NdjsonOptions));
        }

        private void CloseWriterLocked()
        {
            var writer = _writer;
            var stream = _stream;
            _writer = null;
            _stream = null;
            _headerWritten = false;

            if (writer != null)
            {
                try { writer.Dispose(); } catch { }
            }

            if (stream != null)
            {
                try { stream.Dispose(); } catch { }
            }
        }

        private static bool HasMatchingHeader(FileStream stream, int expectedSchemaVersion, string expectedFingerprint)
        {
            stream.Seek(0, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true, BufferSize, leaveOpen: true);
            JournalRecord? header = ReadNextValidHeader(reader);
            return header != null
                && header.SchemaVersion == expectedSchemaVersion
                && string.Equals(header.OptionsFingerprint, expectedFingerprint, StringComparison.Ordinal);
        }

        private static JournalRecord? ReadNextValidHeader(StreamReader reader)
        {
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    JournalRecord? record = JsonSerializer.Deserialize<JournalRecord>(line, NdjsonOptions);
                    if (record != null && string.Equals(record.RecordType, HeaderRecordType, StringComparison.Ordinal))
                    {
                        return record;
                    }
                }
                catch (JsonException)
                {
                }

                return null;
            }

            return null;
        }

        private static void TryDeleteFile(string path)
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
}
