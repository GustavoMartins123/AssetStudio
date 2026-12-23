#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace AssetStudio
{
    public enum SessionStringCategory
    {
        General = 0,
        ClassName = 1,
        PropertyName = 2,
        AssetName = 3,
        Path = 4,
        Container = 5,
        Extension = 6,
        FileIdentifier = 7,
        ShaderName = 8,
        Keyword = 9,
        BoneName = 10,
        MaterialName = 11,
        DiagnosticMessage = 12
    }

    public readonly record struct SessionStringPoolSnapshot(
        int UniqueStringCount,
        long HitCount,
        long MissCount,
        long EstimatedMemoryBytes,
        long SavedMemoryBytes,
        IReadOnlyDictionary<SessionStringCategory, long> CategoryHits);

    /// <summary>
    /// Project/session-scoped string deduplication table owned by <see cref="AssetsManager"/>.
    /// Avoids global <c>string.Intern</c> retention across closed projects while providing lock-free
    /// zero-allocation UTF-8 and span lookups on cache hits.
    /// </summary>
    public sealed class SessionStringPool : IDisposable
    {
        private const int StackCharBufferLength = 256;
        private const int CategoryCount = (int)SessionStringCategory.DiagnosticMessage + 1;
        private static readonly int DefaultPoolConcurrency = Math.Min(4, Math.Max(1, Environment.ProcessorCount));

        private readonly object _mutationGate = new();
        private ConcurrentDictionary<string, string> _strings = new(DefaultPoolConcurrency, 63, StringComparer.Ordinal);
        private readonly long[] _categoryHits = new long[CategoryCount];

        private long _hitCount;
        private long _missCount;
        private long _estimatedMemoryBytes;
        private long _savedMemoryBytes;
        private int _disposed;

        public int UniqueStringCount => Volatile.Read(ref _strings).Count;
        public long HitCount => Volatile.Read(ref _hitCount);
        public long MissCount => Volatile.Read(ref _missCount);
        public long EstimatedMemoryBytes => Volatile.Read(ref _estimatedMemoryBytes);
        public long SavedMemoryBytes => Volatile.Read(ref _savedMemoryBytes);

        public string Intern(string? value, SessionStringCategory category = SessionStringCategory.General)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var table = Volatile.Read(ref _strings);
            if (table.TryGetValue(value, out var existing))
            {
                RecordHit(existing, category);
                return existing;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return value;
            }

            lock (_mutationGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return value;
                }

                table = _strings;
                if (table.TryGetValue(value, out var raceExisting))
                {
                    RecordHit(raceExisting, category);
                    return raceExisting;
                }

                table[value] = value;
                Interlocked.Increment(ref _missCount);
                Interlocked.Add(ref _estimatedMemoryBytes, EstimateStringBytes(value));
                return value;
            }
        }

        public string Intern(ReadOnlySpan<char> value, SessionStringCategory category = SessionStringCategory.General)
        {
            if (value.IsEmpty)
            {
                return string.Empty;
            }

            var table = Volatile.Read(ref _strings);
            var lookup = table.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(value, out var existing))
            {
                RecordHit(existing, category);
                return existing;
            }

            string created = new string(value);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return created;
            }

            lock (_mutationGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return created;
                }

                table = _strings;
                if (table.TryGetValue(created, out var raceExisting))
                {
                    RecordHit(raceExisting, category);
                    return raceExisting;
                }

                table[created] = created;
                Interlocked.Increment(ref _missCount);
                Interlocked.Add(ref _estimatedMemoryBytes, EstimateStringBytes(created));
                return created;
            }
        }

        public string InternUtf8(ReadOnlySpan<byte> utf8, SessionStringCategory category = SessionStringCategory.General)
        {
            if (utf8.IsEmpty)
            {
                return string.Empty;
            }

            if (utf8.Length <= StackCharBufferLength)
            {
                Span<char> stackChars = stackalloc char[StackCharBufferLength];
                int charCount = Encoding.UTF8.GetChars(utf8, stackChars);
                return Intern(stackChars.Slice(0, charCount), category);
            }

            int maxChars = Encoding.UTF8.GetMaxCharCount(utf8.Length);
            char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
            try
            {
                int charCount = Encoding.UTF8.GetChars(utf8, rented);
                return Intern(rented.AsSpan(0, charCount), category);
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }

        public string InternExtension(string? pathOrExtension)
        {
            if (string.IsNullOrEmpty(pathOrExtension))
            {
                return string.Empty;
            }

            ReadOnlySpan<char> span = pathOrExtension.AsSpan();
            ReadOnlySpan<char> ext = System.IO.Path.GetExtension(span);
            if (ext.IsEmpty)
            {
                return string.Empty;
            }

            return Intern(ext, SessionStringCategory.Extension);
        }

        public string[] InternArray(string[]? values, SessionStringCategory category)
        {
            if (values == null || values.Length == 0)
            {
                return Array.Empty<string>();
            }

            for (int i = 0; i < values.Length; i++)
            {
                values[i] = Intern(values[i], category);
            }

            return values;
        }

        public SessionStringPoolSnapshot GetSnapshot()
        {
            var categoryMap = new Dictionary<SessionStringCategory, long>(CategoryCount);
            for (int i = 0; i < CategoryCount; i++)
            {
                long count = Interlocked.Read(ref _categoryHits[i]);
                if (count > 0)
                {
                    categoryMap[(SessionStringCategory)i] = count;
                }
            }

            return new SessionStringPoolSnapshot(
                UniqueStringCount: UniqueStringCount,
                HitCount: HitCount,
                MissCount: MissCount,
                EstimatedMemoryBytes: EstimatedMemoryBytes,
                SavedMemoryBytes: SavedMemoryBytes,
                CategoryHits: categoryMap);
        }

        public int Clear()
        {
            lock (_mutationGate)
            {
                int cleared = _strings.Count;
                _strings = new ConcurrentDictionary<string, string>(DefaultPoolConcurrency, 63, StringComparer.Ordinal);
                Interlocked.Exchange(ref _hitCount, 0);
                Interlocked.Exchange(ref _missCount, 0);
                Interlocked.Exchange(ref _estimatedMemoryBytes, 0);
                Interlocked.Exchange(ref _savedMemoryBytes, 0);
                for (int i = 0; i < CategoryCount; i++)
                {
                    Interlocked.Exchange(ref _categoryHits[i], 0);
                }

                return cleared;
            }
        }

        public void Compact()
        {
            lock (_mutationGate)
            {
                if (_strings.IsEmpty)
                {
                    _strings = new ConcurrentDictionary<string, string>(DefaultPoolConcurrency, 63, StringComparer.Ordinal);
                    return;
                }

                var compacted = new ConcurrentDictionary<string, string>(
                    concurrencyLevel: DefaultPoolConcurrency,
                    capacity: _strings.Count,
                    comparer: StringComparer.Ordinal);
                long estimated = 0;
                foreach (var kvp in _strings)
                {
                    compacted[kvp.Key] = kvp.Value;
                    estimated += EstimateStringBytes(kvp.Value);
                }

                Volatile.Write(ref _strings, compacted);
                Interlocked.Exchange(ref _estimatedMemoryBytes, estimated);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Clear();
        }

        private void RecordHit(string existing, SessionStringCategory category)
        {
            Interlocked.Increment(ref _hitCount);
            Interlocked.Add(ref _savedMemoryBytes, EstimateStringBytes(existing));
            int catIdx = (int)category;
            if ((uint)catIdx < (uint)CategoryCount)
            {
                Interlocked.Increment(ref _categoryHits[catIdx]);
            }
        }

        internal static long EstimateStringBytes(string value) => 24L + (long)value.Length * sizeof(char);
    }
}
