using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AssetStudio
{
    [Flags]
    public enum SerializedPropertyFlag : uint
    {
        None = 0,
        HideInInspector = 1 << 0,
        PerRendererData = 1 << 1,
        NoScaleOffset = 1 << 2,
        Normal = 1 << 3,
        HDR = 1 << 4,
        Gamma = 1 << 5,
        NonModifiableTextureData = 1 << 6,
        MainTexture = 1 << 7,
        MainColor = 1 << 8,
        Vector2 = 1 << 9,
        Vector3 = 1 << 10,
    }

    public static class ShaderConverter
    {
        private static readonly (SerializedPropertyFlag Flag, string Attribute)[] PropertyFlagAttributes =
        {
            (SerializedPropertyFlag.HideInInspector, "HideInInspector"),
            (SerializedPropertyFlag.PerRendererData, "PerRendererData"),
            (SerializedPropertyFlag.NoScaleOffset, "NoScaleOffset"),
            (SerializedPropertyFlag.Normal, "Normal"),
            (SerializedPropertyFlag.HDR, "HDR"),
            (SerializedPropertyFlag.Gamma, "Gamma"),
            (SerializedPropertyFlag.NonModifiableTextureData, "NonModifiableTextureData"),
            (SerializedPropertyFlag.MainTexture, "MainTexture"),
            (SerializedPropertyFlag.MainColor, "MainColor"),
            (SerializedPropertyFlag.Vector2, "Vector2"),
            (SerializedPropertyFlag.Vector3, "Vector3"),
        };
        internal static int[] ResolveEffectiveShaderVersion(Shader shader)
        {
            var version = shader.version;
            if (shader.assetsFile?.IsTuanjie == true && version is [1, ..])
            {
                return TuanjieDetector.MapToUnityBaseVersion(shader.assetsFile.unityVersion, version);
            }
            return version;
        }

        public static string Convert(this Shader shader)
        {
            ArgumentNullException.ThrowIfNull(shader);
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            Convert(shader, writer, CancellationToken.None);
            return writer.ToString();
        }

        public static void Convert(this Shader shader, TextWriter writer, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(shader);
            ArgumentNullException.ThrowIfNull(writer);
            ConvertCore(shader, writer, cancellationToken, shouldStop: null, onSegmentDecompressed: null);
        }

        public static string ConvertPreview(this Shader shader, int maxChars, CancellationToken cancellationToken = default) =>
            ConvertPreviewCore(shader, maxChars, cancellationToken, onSegmentDecompressed: null);

        internal static string ConvertPreviewCore(
            Shader shader,
            int maxChars,
            CancellationToken cancellationToken,
            Action<int, int>? onSegmentDecompressed)
        {
            ArgumentNullException.ThrowIfNull(shader);
            if (maxChars < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxChars), "Maximum preview character count cannot be negative.");
            }
            if (maxChars == 0)
            {
                return string.Empty;
            }

            using var previewWriter = new BoundedPreviewTextWriter(maxChars);
            ConvertCore(shader, previewWriter, cancellationToken, () => previewWriter.IsTruncated, onSegmentDecompressed);
            if (previewWriter.IsTruncated)
            {
                previewWriter.AppendUnbounded(
                    $"\n\n... [Shader preview truncated at {maxChars.ToString("N0", CultureInfo.InvariantCulture)} characters — export this shader to view the complete disassembly.]");
            }

            return previewWriter.ToString();
        }

        internal static void ConvertCore(
            Shader shader,
            TextWriter writer,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop,
            Action<int, int>? onSegmentDecompressed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            writer.Write(header);
            if (shouldStop != null && shouldStop())
            {
                return;
            }

            if (shader.m_SubProgramBlob != null) //5.3 - 5.4
            {
                ConvertLegacySubProgramBlob(shader, writer, cancellationToken, shouldStop);
                return;
            }

            if (shader.compressedBlob != null) //5.5 and up
            {
                ConvertSerializedShader(shader, writer, cancellationToken, shouldStop, onSegmentDecompressed);
                return;
            }

            WriteUtf8BytesChunked(writer, shader.m_Script ?? Array.Empty<byte>(), cancellationToken, shouldStop);
        }

        private static void ConvertLegacySubProgramBlob(
            Shader shader,
            TextWriter writer,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            var script = Encoding.UTF8.GetString(shader.m_Script ?? Array.Empty<byte>());
            if (shader.decompressedSize == 0 || shader.m_SubProgramBlob == null)
            {
                WriteStringChunked(writer, script, cancellationToken, shouldStop);
                return;
            }

            if (!Lz4BlockDecoder.TryDecodeExact(
                    shader.m_SubProgramBlob,
                    0,
                    shader.m_SubProgramBlob.Length,
                    shader.decompressedSize,
                    out var decompressedBytes))
            {
                throw new InvalidDataException("Legacy shader sub-program blob is not valid LZ4 data.");
            }
            using var blobStream = new ReadOnlyMemoryStream(decompressedBytes);
            using var blobReader = new BinaryReader(blobStream);
            var program = new ShaderProgram(blobReader, ResolveEffectiveShaderVersion(shader));

            var matches = Regex.Matches(script, "GpuProgramIndex (.+)");
            int cursor = 0;
            foreach (Match match in matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop != null && shouldStop())
                {
                    return;
                }

                if (match.Index > cursor)
                {
                    WriteStringChunked(writer, script.AsSpan(cursor, match.Index - cursor), cancellationToken, shouldStop);
                    if (shouldStop != null && shouldStop())
                    {
                        return;
                    }
                }

                var subProgram = int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
                    ? program.TryReadSingleSubProgram(blobReader, segment: 0, index)
                    : null;
                if (subProgram == null)
                {
                    writer.Write("\"// subprogram blob unavailable\"");
                }
                else
                {
                    subProgram.WriteTo(writer, cancellationToken, shouldStop);
                }

                cursor = match.Index + match.Length;
            }

            if (cursor < script.Length && (shouldStop == null || !shouldStop()))
            {
                WriteStringChunked(writer, script.AsSpan(cursor), cancellationToken, shouldStop);
            }
        }

        private static void ConvertSerializedShader(
            Shader shader,
            TextWriter writer,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop,
            Action<int, int>? onSegmentDecompressed)
        {
            if (shader.m_ParsedForm == null || shader.compressedBlob == null)
            {
                return;
            }

            CollectProgramBlobIndices(
                shader.m_ParsedForm,
                shader.platforms,
                out var executableIndicesByPlatform,
                out var parameterIndicesByPlatform,
                out var hasAnyProgramRefs);

            var effectiveVersion = ResolveEffectiveShaderVersion(shader);
            using var programReader = new StreamingShaderProgramReader(
                shader,
                effectiveVersion,
                executableIndicesByPlatform,
                parameterIndicesByPlatform,
                hasAnyProgramRefs,
                onSegmentDecompressed);

            WriteSerializedShader(writer, shader.m_ParsedForm, shader.platforms, programReader, cancellationToken, shouldStop);
        }

        private sealed class BoundedPreviewTextWriter : TextWriter
        {
            private readonly StringBuilder _builder;
            private int _remaining;

            public BoundedPreviewTextWriter(int maxChars)
                : base(CultureInfo.InvariantCulture)
            {
                _remaining = maxChars;
                _builder = new StringBuilder(Math.Min(maxChars, 16 * 1024));
            }

            public bool IsTruncated { get; private set; }

            public override Encoding Encoding => Encoding.UTF8;

            public void AppendUnbounded(string value)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    _builder.Append(value);
                }
            }

            public override void Write(char value)
            {
                if (_remaining <= 0)
                {
                    IsTruncated = true;
                    return;
                }

                _builder.Append(value);
                _remaining--;
            }

            public override void Write(string? value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return;
                }

                if (_remaining <= 0)
                {
                    IsTruncated = true;
                    return;
                }

                if (value.Length <= _remaining)
                {
                    _builder.Append(value);
                    _remaining -= value.Length;
                }
                else
                {
                    _builder.Append(value, 0, _remaining);
                    _remaining = 0;
                    IsTruncated = true;
                }
            }

            public override void Write(char[] buffer, int index, int count)
            {
                if (buffer == null || count <= 0)
                {
                    return;
                }

                Write(buffer.AsSpan(index, count));
            }

            public override void Write(ReadOnlySpan<char> buffer)
            {
                if (buffer.IsEmpty)
                {
                    return;
                }

                if (_remaining <= 0)
                {
                    IsTruncated = true;
                    return;
                }

                if (buffer.Length <= _remaining)
                {
                    _builder.Append(buffer);
                    _remaining -= buffer.Length;
                }
                else
                {
                    _builder.Append(buffer.Slice(0, _remaining));
                    _remaining = 0;
                    IsTruncated = true;
                }
            }

            public override string ToString() => _builder.ToString();
        }

        private sealed class StreamingShaderProgramReader : IDisposable
        {
            private static int s_memoryInfoInitialized;
            private static long s_lastMemoryInfoTimestamp;
            private static long s_cachedTotalAvailableBytes;
            private static int s_cachedHighMemoryLoad;

            private static long ComputeMaxCachedSegmentBytes()
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long last = Volatile.Read(ref s_lastMemoryInfoTimestamp);
                long total;
                bool highLoad;
                if (Volatile.Read(ref s_memoryInfoInitialized) == 0 || unchecked(now - last) >= System.Diagnostics.Stopwatch.Frequency)
                {
                    var info = GC.GetGCMemoryInfo();
                    total = info.TotalAvailableMemoryBytes;
                    int highFlag = (info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes) ? 1 : 0;
                    Volatile.Write(ref s_cachedTotalAvailableBytes, total);
                    Volatile.Write(ref s_cachedHighMemoryLoad, highFlag);
                    Volatile.Write(ref s_lastMemoryInfoTimestamp, now);
                    Volatile.Write(ref s_memoryInfoInitialized, 1);
                    highLoad = highFlag != 0;
                }
                else
                {
                    total = Volatile.Read(ref s_cachedTotalAvailableBytes);
                    highLoad = Volatile.Read(ref s_cachedHighMemoryLoad) != 0;
                }

                if (total <= 0)
                {
                    return Math.Max(1L, Environment.WorkingSet / 64);
                }
                long budget = Math.Max(1L, total / 64);
                if (highLoad)
                {
                    budget = Math.Max(1L, budget / 4);
                }
                return budget;
            }

            private sealed class CachedSegment
            {
                public readonly (int PlatformIndex, int SegmentIndex) Key;
                public readonly byte[] Bytes;

                public CachedSegment((int PlatformIndex, int SegmentIndex) key, byte[] bytes)
                {
                    Key = key;
                    Bytes = bytes;
                }
            }

            private readonly Shader _shader;
            private readonly int[] _effectiveVersion;
            private readonly HashSet<uint>[] _executableIndicesByPlatform;
            private readonly HashSet<uint>[] _parameterIndicesByPlatform;
            private readonly bool _hasAnyProgramRefs;
            private readonly Action<int, int>? _onSegmentDecompressed;

            private readonly ShaderSubProgramEntry[]?[] _platformEntries;
            private readonly bool[] _platformEntriesLoaded;
            private readonly Dictionary<(int PlatformIndex, int SegmentIndex), LinkedListNode<CachedSegment>> _segmentMap = new();
            private readonly LinkedList<CachedSegment> _segmentLru = new();
            private long _cachedSegmentBytes;

            public StreamingShaderProgramReader(
                Shader shader,
                int[] effectiveVersion,
                HashSet<uint>[] executableIndicesByPlatform,
                HashSet<uint>[] parameterIndicesByPlatform,
                bool hasAnyProgramRefs,
                Action<int, int>? onSegmentDecompressed)
            {
                _shader = shader;
                _effectiveVersion = effectiveVersion;
                _executableIndicesByPlatform = executableIndicesByPlatform;
                _parameterIndicesByPlatform = parameterIndicesByPlatform;
                _hasAnyProgramRefs = hasAnyProgramRefs;
                _onSegmentDecompressed = onSegmentDecompressed;

                int platformCount = shader.platforms?.Length ?? 0;
                _platformEntries = new ShaderSubProgramEntry[]?[platformCount];
                _platformEntriesLoaded = new bool[platformCount];
            }

            public ShaderSubProgram? TryReadSubProgram(
                int platformIndex,
                uint blobIndex,
                CancellationToken cancellationToken,
                Func<bool>? shouldStop)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop != null && shouldStop())
                {
                    return null;
                }

                if (platformIndex < 0 || platformIndex >= _platformEntries.Length)
                {
                    return null;
                }

                // Match original filtering rules for executable vs parameter reflection blobs.
                HashSet<uint>? excludedIndices = _parameterIndicesByPlatform[platformIndex].Count > 0
                    ? _parameterIndicesByPlatform[platformIndex]
                    : null;
                HashSet<uint>? allowedIndices = null;
                if (_executableIndicesByPlatform[platformIndex].Count > 0)
                {
                    allowedIndices = _executableIndicesByPlatform[platformIndex];
                }
                else if (_hasAnyProgramRefs || excludedIndices != null)
                {
                    allowedIndices = _executableIndicesByPlatform[platformIndex];
                }

                if (allowedIndices != null && !allowedIndices.Contains(blobIndex))
                {
                    return null;
                }
                if (excludedIndices != null && excludedIndices.Contains(blobIndex))
                {
                    return null;
                }

                var entries = GetOrLoadPlatformEntries(platformIndex, cancellationToken, shouldStop);
                if (entries == null || blobIndex >= (uint)entries.Length)
                {
                    return null;
                }

                var entry = entries[blobIndex];
                if (entry == null || entry.Offset < 0 || entry.Length < 0 || entry.Segment < 0)
                {
                    return null;
                }

                var segmentBytes = GetOrDecompressSegment(platformIndex, entry.Segment, cancellationToken, shouldStop);
                if (segmentBytes == null || (long)entry.Offset + entry.Length > segmentBytes.Length)
                {
                    return null;
                }

                using var ms = new ReadOnlyMemoryStream(segmentBytes);
                using var reader = new BinaryReader(ms);
                ms.Position = entry.Offset;
                try
                {
                    return new ShaderSubProgram(reader, (long)entry.Offset + entry.Length);
                }
                catch (Exception ex) when (ex is EndOfStreamException || ex is OverflowException || ex is InvalidDataException)
                {
                    // Skip non-subprogram / unsupported future blob entries rather than failing the whole shader.
                    return null;
                }
            }

            private ShaderSubProgramEntry[]? GetOrLoadPlatformEntries(
                int platformIndex,
                CancellationToken cancellationToken,
                Func<bool>? shouldStop)
            {
                if (_platformEntriesLoaded[platformIndex])
                {
                    return _platformEntries[platformIndex];
                }

                _platformEntriesLoaded[platformIndex] = true;
                var seg0Bytes = GetOrDecompressSegment(platformIndex, segmentIndex: 0, cancellationToken, shouldStop);
                if (seg0Bytes == null)
                {
                    return null;
                }

                using var ms = new ReadOnlyMemoryStream(seg0Bytes);
                using var reader = new BinaryReader(ms);
                var headerProgram = new ShaderProgram(reader, _effectiveVersion);
                _platformEntries[platformIndex] = headerProgram.entries;
                return headerProgram.entries;
            }

            private byte[]? GetOrDecompressSegment(
                int platformIndex,
                int segmentIndex,
                CancellationToken cancellationToken,
                Func<bool>? shouldStop)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop != null && shouldStop())
                {
                    return null;
                }

                var key = (platformIndex, segmentIndex);
                if (_segmentMap.TryGetValue(key, out var existingNode))
                {
                    _segmentLru.Remove(existingNode);
                    _segmentLru.AddFirst(existingNode);
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Shader);
                    return existingNode.Value.Bytes;
                }

                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Shader);

                if (_shader.compressedBlob == null
                    || platformIndex < 0
                    || platformIndex >= _shader.offsets.Length
                    || platformIndex >= _shader.compressedLengths.Length
                    || platformIndex >= _shader.decompressedLengths.Length)
                {
                    return null;
                }

                var platformOffsets = _shader.offsets[platformIndex];
                var platformCompressed = _shader.compressedLengths[platformIndex];
                var platformDecompressed = _shader.decompressedLengths[platformIndex];
                int segmentCount = Math.Min(platformOffsets.Length, Math.Min(platformCompressed.Length, platformDecompressed.Length));
                if (segmentIndex < 0 || segmentIndex >= segmentCount)
                {
                    return null;
                }

                var offset = platformOffsets[segmentIndex];
                var compressedLength = platformCompressed[segmentIndex];
                var decompressedLength = platformDecompressed[segmentIndex];
                if (decompressedLength == 0 || (long)offset + compressedLength > _shader.compressedBlob.Length)
                {
                    return null;
                }

                if (!Lz4BlockDecoder.TryDecodeExact(
                        _shader.compressedBlob,
                        (int)offset,
                        (int)compressedLength,
                        decompressedLength,
                        out var decompressedBytes))
                {
                    return null;
                }
                _onSegmentDecompressed?.Invoke(platformIndex, segmentIndex);

                long maxSegmentCacheBytes = ComputeMaxCachedSegmentBytes();
                while (_segmentLru.Last != null && _cachedSegmentBytes + decompressedBytes.LongLength > maxSegmentCacheBytes)
                {
                    var last = _segmentLru.Last;
                    _segmentLru.RemoveLast();
                    _segmentMap.Remove(last.Value.Key);
                    long evictedBytes = last.Value.Bytes.LongLength;
                    _cachedSegmentBytes -= evictedBytes;
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordEviction(AssetStudio.Caching.CacheCategory.Shader, null, evictedBytes);
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.Shader, null, -evictedBytes);
                }

                var node = new LinkedListNode<CachedSegment>(new CachedSegment(key, decompressedBytes));
                _segmentLru.AddFirst(node);
                _segmentMap[key] = node;
                _cachedSegmentBytes += decompressedBytes.LongLength;
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.Shader, null, decompressedBytes.LongLength);
                return decompressedBytes;
            }

            public void Dispose()
            {
                long freed = _cachedSegmentBytes;
                _segmentLru.Clear();
                _segmentMap.Clear();
                _cachedSegmentBytes = 0;
                if (freed > 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(AssetStudio.Caching.CacheCategory.Shader, null, -freed);
                }
            }
        }

        internal static void WriteUtf8BytesChunked(
            TextWriter writer,
            byte[] bytes,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            WriteUtf8BytesChunked(writer, bytes, 0, bytes.Length, cancellationToken, shouldStop);
        }

        internal static void WriteUtf8BytesChunked(
            TextWriter writer,
            byte[] bytes,
            int offset,
            int count,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            if (count <= 0)
            {
                return;
            }

            const int ByteChunkSize = 8192;
            var decoder = Encoding.UTF8.GetDecoder();
            char[] charBuffer = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(ByteChunkSize));
            try
            {
                int pos = offset;
                int end = offset + count;
                while (pos < end)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (shouldStop != null && shouldStop())
                    {
                        return;
                    }

                    int chunk = Math.Min(ByteChunkSize, end - pos);
                    bool flush = pos + chunk >= end;
                    int charsDecoded = decoder.GetChars(bytes, pos, chunk, charBuffer, 0, flush);
                    if (charsDecoded > 0)
                    {
                        writer.Write(charBuffer, 0, charsDecoded);
                    }
                    pos += chunk;
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(charBuffer);
            }
        }

        private static void WriteStringChunked(
            TextWriter writer,
            ReadOnlySpan<char> span,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            const int CharChunkSize = 8192;
            int offset = 0;
            while (offset < span.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop != null && shouldStop())
                {
                    return;
                }

                int chunk = Math.Min(CharChunkSize, span.Length - offset);
                writer.Write(span.Slice(offset, chunk));
                offset += chunk;
            }
        }

        internal static void WriteEscapedShaderString(
            TextWriter writer,
            string value,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            ReadOnlySpan<char> span = value.AsSpan();
            int start = 0;
            for (int i = 0; i < span.Length; i++)
            {
                if ((i & 4095) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (shouldStop != null && shouldStop())
                    {
                        return;
                    }
                }

                char c = span[i];
                if (c == '\\' || c == '"')
                {
                    if (i > start)
                    {
                        writer.Write(span.Slice(start, i - start));
                    }
                    writer.Write(c == '\\' ? "\\\\" : "\\\"");
                    start = i + 1;
                }
            }

            if (start < span.Length && (shouldStop == null || !shouldStop()))
            {
                writer.Write(span.Slice(start));
            }
        }

        private static void CollectProgramBlobIndices(
            SerializedShader parsedForm,
            ShaderCompilerPlatform[] platforms,
            out HashSet<uint>[] executableIndicesByPlatform,
            out HashSet<uint>[] parameterIndicesByPlatform,
            out bool hasAnyProgramRefs)
        {
            var platformCount = platforms.Length;
            executableIndicesByPlatform = new HashSet<uint>[platformCount];
            parameterIndicesByPlatform = new HashSet<uint>[platformCount];
            for (var i = 0; i < platformCount; i++)
            {
                executableIndicesByPlatform[i] = new HashSet<uint>();
                parameterIndicesByPlatform[i] = new HashSet<uint>();
            }

            hasAnyProgramRefs = false;
            if (parsedForm.m_SubShaders == null || platformCount == 0)
            {
                return;
            }

            var unmatchedParameterIndices = new HashSet<uint>();

            foreach (var subShader in parsedForm.m_SubShaders)
            {
                if (subShader?.m_Passes == null)
                {
                    continue;
                }

                foreach (var pass in subShader.m_Passes)
                {
                    if (pass == null)
                    {
                        continue;
                    }

                    CollectStageBlobIndices(pass.progVertex, platforms, executableIndicesByPlatform, parameterIndicesByPlatform, unmatchedParameterIndices, ref hasAnyProgramRefs);
                    CollectStageBlobIndices(pass.progFragment, platforms, executableIndicesByPlatform, parameterIndicesByPlatform, unmatchedParameterIndices, ref hasAnyProgramRefs);
                    CollectStageBlobIndices(pass.progGeometry, platforms, executableIndicesByPlatform, parameterIndicesByPlatform, unmatchedParameterIndices, ref hasAnyProgramRefs);
                    CollectStageBlobIndices(pass.progHull, platforms, executableIndicesByPlatform, parameterIndicesByPlatform, unmatchedParameterIndices, ref hasAnyProgramRefs);
                    CollectStageBlobIndices(pass.progDomain, platforms, executableIndicesByPlatform, parameterIndicesByPlatform, unmatchedParameterIndices, ref hasAnyProgramRefs);
                    CollectStageBlobIndices(pass.progRayTracing, platforms, executableIndicesByPlatform, parameterIndicesByPlatform, unmatchedParameterIndices, ref hasAnyProgramRefs);
                }
            }

            if (unmatchedParameterIndices.Count > 0)
            {
                for (var i = 0; i < platformCount; i++)
                {
                    foreach (var paramIdx in unmatchedParameterIndices)
                    {
                        if (!executableIndicesByPlatform[i].Contains(paramIdx))
                        {
                            parameterIndicesByPlatform[i].Add(paramIdx);
                        }
                    }
                }
            }
        }

        private static void CollectStageBlobIndices(
            SerializedProgram? program,
            ShaderCompilerPlatform[] platforms,
            HashSet<uint>[] executableIndicesByPlatform,
            HashSet<uint>[] parameterIndicesByPlatform,
            HashSet<uint> unmatchedParameterIndices,
            ref bool hasAnyProgramRefs)
        {
            if (program == null)
            {
                return;
            }

            if (program.m_SubPrograms != null)
            {
                foreach (var subProgram in program.m_SubPrograms)
                {
                    if (subProgram == null)
                    {
                        continue;
                    }

                    hasAnyProgramRefs = true;
                    var platformIndex = FindPlatformIndex(platforms, subProgram.m_GpuProgramType);
                    if (platformIndex >= 0)
                    {
                        executableIndicesByPlatform[platformIndex].Add(subProgram.m_BlobIndex);
                    }
                    else if (platforms.Length == 1)
                    {
                        executableIndicesByPlatform[0].Add(subProgram.m_BlobIndex);
                    }
                }
            }

            var playerTiers = program.m_PlayerSubPrograms;
            var paramTiers = program.m_ParameterBlobIndices;
            if (playerTiers != null)
            {
                for (var tier = 0; tier < playerTiers.Length; tier++)
                {
                    var tierSubPrograms = playerTiers[tier];
                    var tierParamIndices = paramTiers != null && tier < paramTiers.Length ? paramTiers[tier] : null;
                    if (tierSubPrograms == null)
                    {
                        continue;
                    }

                    for (var k = 0; k < tierSubPrograms.Length; k++)
                    {
                        var playerSub = tierSubPrograms[k];
                        if (playerSub == null)
                        {
                            continue;
                        }

                        hasAnyProgramRefs = true;
                        var platformIndex = FindPlatformIndex(platforms, playerSub.m_GpuProgramType);
                        if (platformIndex < 0 && platforms.Length == 1)
                        {
                            platformIndex = 0;
                        }

                        if (platformIndex >= 0)
                        {
                            executableIndicesByPlatform[platformIndex].Add(playerSub.m_BlobIndex);
                            if (tierParamIndices != null && k < tierParamIndices.Length)
                            {
                                parameterIndicesByPlatform[platformIndex].Add(tierParamIndices[k]);
                            }
                        }
                        else if (tierParamIndices != null && k < tierParamIndices.Length)
                        {
                            unmatchedParameterIndices.Add(tierParamIndices[k]);
                        }
                    }
                }
            }

            if (paramTiers != null)
            {
                for (var tier = 0; tier < paramTiers.Length; tier++)
                {
                    var tierParams = paramTiers[tier];
                    if (tierParams == null || tierParams.Length == 0)
                    {
                        continue;
                    }

                    var matchedCount = playerTiers != null && tier < playerTiers.Length && playerTiers[tier] != null
                        ? playerTiers[tier].Length
                        : 0;
                    for (var k = matchedCount; k < tierParams.Length; k++)
                    {
                        unmatchedParameterIndices.Add(tierParams[k]);
                    }
                }
            }
        }

        private static int FindPlatformIndex(ShaderCompilerPlatform[] platforms, ShaderGpuProgramType programType)
        {
            for (var i = 0; i < platforms.Length; i++)
            {
                if (CheckGpuProgramUsable(platforms[i], programType))
                {
                    return i;
                }
            }

            return -1;
        }

        private static void WriteSerializedShader(
            TextWriter writer,
            SerializedShader m_ParsedForm,
            ShaderCompilerPlatform[] platforms,
            StreamingShaderProgramReader programReader,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            writer.Write("Shader \"");
            writer.Write(m_ParsedForm.m_Name);
            writer.Write("\" {\n");
            if (shouldStop != null && shouldStop()) return;

            WriteSerializedProperties(writer, m_ParsedForm.m_PropInfo, cancellationToken, shouldStop);
            if (shouldStop != null && shouldStop()) return;

            var keywordNames = m_ParsedForm.m_KeywordNames ?? Array.Empty<string>();
            foreach (var m_SubShader in m_ParsedForm.m_SubShaders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop != null && shouldStop()) return;
                WriteSerializedSubShader(writer, m_SubShader, keywordNames, platforms, programReader, cancellationToken, shouldStop);
            }

            if (shouldStop != null && shouldStop()) return;

            if (!string.IsNullOrEmpty(m_ParsedForm.m_FallbackName))
            {
                writer.Write("Fallback \"");
                writer.Write(m_ParsedForm.m_FallbackName);
                writer.Write("\"\n");
            }

            if (!string.IsNullOrEmpty(m_ParsedForm.m_CustomEditorName))
            {
                writer.Write("CustomEditor \"");
                writer.Write(m_ParsedForm.m_CustomEditorName);
                writer.Write("\"\n");
            }

            if (m_ParsedForm.m_CustomEditorForRenderPipelines != null)
            {
                foreach (var entry in m_ParsedForm.m_CustomEditorForRenderPipelines)
                {
                    if (shouldStop != null && shouldStop()) return;
                    if (entry != null && (!string.IsNullOrEmpty(entry.customEditorName) || !string.IsNullOrEmpty(entry.renderPipelineType)))
                    {
                        writer.Write("CustomEditorForRenderPipeline \"");
                        writer.Write(entry.customEditorName);
                        writer.Write("\" \"");
                        writer.Write(entry.renderPipelineType);
                        writer.Write("\"\n");
                    }
                }
            }

            if (m_ParsedForm.m_Dependencies != null)
            {
                foreach (var dep in m_ParsedForm.m_Dependencies)
                {
                    if (shouldStop != null && shouldStop()) return;
                    if (dep != null && (!string.IsNullOrEmpty(dep.from) || !string.IsNullOrEmpty(dep.to)))
                    {
                        writer.Write("Dependency \"");
                        writer.Write(dep.from);
                        writer.Write("\" = \"");
                        writer.Write(dep.to);
                        writer.Write("\"\n");
                    }
                }
            }

            writer.Write('}');
        }

        private static void WriteSerializedSubShader(
            TextWriter writer,
            SerializedSubShader m_SubShader,
            string[] keywordNames,
            ShaderCompilerPlatform[] platforms,
            StreamingShaderProgramReader programReader,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            writer.Write("SubShader {\n");
            if (m_SubShader.m_LOD != 0)
            {
                writer.Write(" LOD ");
                writer.Write(m_SubShader.m_LOD.ToString(CultureInfo.InvariantCulture));
                writer.Write('\n');
            }

            WriteSerializedTagMap(writer, m_SubShader.m_Tags, 1);

            foreach (var m_Passe in m_SubShader.m_Passes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop != null && shouldStop()) return;
                WriteSerializedPass(writer, m_Passe, keywordNames, platforms, programReader, cancellationToken, shouldStop);
            }

            if (shouldStop != null && shouldStop()) return;
            writer.Write("}\n");
        }

        private static void WriteSerializedPass(
            TextWriter writer,
            SerializedPass m_Passe,
            string[] keywordNames,
            ShaderCompilerPlatform[] platforms,
            StreamingShaderProgramReader programReader,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            switch (m_Passe.m_Type)
            {
                case PassType.Normal:
                    writer.Write(" Pass ");
                    break;
                case PassType.Use:
                    writer.Write(" UsePass ");
                    break;
                case PassType.Grab:
                    writer.Write(" GrabPass ");
                    break;
            }
            if (m_Passe.m_Type == PassType.Use)
            {
                writer.Write('"');
                writer.Write(m_Passe.m_UseName);
                writer.Write("\"\n");
            }
            else
            {
                writer.Write("{\n");

                if (m_Passe.m_Type == PassType.Grab)
                {
                    if (!string.IsNullOrEmpty(m_Passe.m_TextureName))
                    {
                        writer.Write("  \"");
                        writer.Write(m_Passe.m_TextureName);
                        writer.Write("\"\n");
                    }
                }
                else
                {
                    if (m_Passe.m_State.m_Tags.tags.Length == 0 && m_Passe.m_Tags?.tags.Length > 0)
                    {
                        WriteSerializedTagMap(writer, m_Passe.m_Tags, 2);
                    }

                    WriteSerializedShaderState(writer, m_Passe.m_State);
                    if (shouldStop != null && shouldStop()) return;

                    WriteSerializedProgram(writer, m_Passe.progVertex, "vp", keywordNames, platforms, programReader, cancellationToken, shouldStop);
                    if (shouldStop != null && shouldStop()) return;
                    WriteSerializedProgram(writer, m_Passe.progFragment, "fp", keywordNames, platforms, programReader, cancellationToken, shouldStop);
                    if (shouldStop != null && shouldStop()) return;
                    WriteSerializedProgram(writer, m_Passe.progGeometry, "gp", keywordNames, platforms, programReader, cancellationToken, shouldStop);
                    if (shouldStop != null && shouldStop()) return;
                    WriteSerializedProgram(writer, m_Passe.progHull, "hp", keywordNames, platforms, programReader, cancellationToken, shouldStop);
                    if (shouldStop != null && shouldStop()) return;
                    WriteSerializedProgram(writer, m_Passe.progDomain, "dp", keywordNames, platforms, programReader, cancellationToken, shouldStop);
                    if (shouldStop != null && shouldStop()) return;
                    WriteSerializedProgram(writer, m_Passe.progRayTracing, "rtp", keywordNames, platforms, programReader, cancellationToken, shouldStop);
                }

                if (shouldStop != null && shouldStop()) return;
                writer.Write("}\n");
            }
        }

        private static void WriteSerializedProgram(
            TextWriter writer,
            SerializedProgram? program,
            string programStage,
            string[] keywordNames,
            ShaderCompilerPlatform[] platforms,
            StreamingShaderProgramReader programReader,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            if (program == null)
            {
                return;
            }

            var hasSubPrograms = program.m_SubPrograms != null && program.m_SubPrograms.Length > 0;
            var hasPlayerSubPrograms = program.m_PlayerSubPrograms != null
                && program.m_PlayerSubPrograms.Any(static tier => tier != null && tier.Length > 0);
            if (!hasSubPrograms && !hasPlayerSubPrograms)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (shouldStop != null && shouldStop()) return;

            writer.Write("Program \"");
            writer.Write(programStage);
            writer.Write("\" {\n");

            HashSet<(int PlatformIndex, uint BlobIndex)>? exported = null;
            if (hasSubPrograms)
            {
                if (hasPlayerSubPrograms)
                {
                    exported = new HashSet<(int, uint)>();
                }
                WriteSerializedSubPrograms(writer, program.m_SubPrograms!, platforms, programReader, exported, cancellationToken, shouldStop);
            }
            if (hasPlayerSubPrograms && (shouldStop == null || !shouldStop()))
            {
                WriteSerializedPlayerSubPrograms(writer, program.m_PlayerSubPrograms!, keywordNames, platforms, programReader, exported, cancellationToken, shouldStop);
            }

            if (shouldStop != null && shouldStop()) return;
            writer.Write("}\n");
        }

        private static void WriteSerializedSubPrograms(
            TextWriter writer,
            SerializedSubProgram[] m_SubPrograms,
            ShaderCompilerPlatform[] platforms,
            StreamingShaderProgramReader programReader,
            HashSet<(int PlatformIndex, uint BlobIndex)>? exported,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            var groups = m_SubPrograms.GroupBy(x => x.m_BlobIndex);
            foreach (var group in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop != null && shouldStop()) return;

                var programs = group.GroupBy(x => x.m_GpuProgramType);
                foreach (var program in programs)
                {
                    if (shouldStop != null && shouldStop()) return;

                    for (int i = 0; i < platforms.Length; i++)
                    {
                        var platform = platforms[i];
                        if (CheckGpuProgramUsable(platform, program.Key))
                        {
                            var subPrograms = program.ToList();
                            var isTier = subPrograms.Count > 1;
                            foreach (var subProgram in subPrograms)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                if (shouldStop != null && shouldStop()) return;

                                exported?.Add((i, subProgram.m_BlobIndex));
                                writer.Write("SubProgram \"");
                                writer.Write(GetPlatformString(platform));
                                writer.Write(' ');
                                if (isTier)
                                {
                                    writer.Write("hw_tier");
                                    writer.Write(subProgram.m_ShaderHardwareTier.ToString("00", CultureInfo.InvariantCulture));
                                    writer.Write(' ');
                                }
                                writer.Write("\" {\n");
                                if (shouldStop != null && shouldStop()) return;

                                WriteSubProgramOrFallback(
                                    writer,
                                    programReader,
                                    i,
                                    subProgram.m_BlobIndex,
                                    fallbackKeywordIndices: null,
                                    Array.Empty<string>(),
                                    cancellationToken,
                                    shouldStop);
                                if (shouldStop != null && shouldStop()) return;

                                writer.Write("\n}\n");
                            }
                            break;
                        }
                    }
                }
            }
        }

        private static void WriteSerializedPlayerSubPrograms(
            TextWriter writer,
            SerializedPlayerSubProgram[][] playerSubPrograms,
            string[] keywordNames,
            ShaderCompilerPlatform[] platforms,
            StreamingShaderProgramReader programReader,
            HashSet<(int PlatformIndex, uint BlobIndex)>? alreadyExported,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            var nonEmptyTierCount = 0;
            for (int t = 0; t < playerSubPrograms.Length; t++)
            {
                if (playerSubPrograms[t] != null && playerSubPrograms[t].Length > 0)
                {
                    nonEmptyTierCount++;
                }
            }

            var isTier = nonEmptyTierCount > 1;
            for (int tier = 0; tier < playerSubPrograms.Length; tier++)
            {
                var tierSubPrograms = playerSubPrograms[tier];
                if (tierSubPrograms == null || tierSubPrograms.Length == 0)
                {
                    continue;
                }

                foreach (var playerSub in tierSubPrograms)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (shouldStop != null && shouldStop()) return;

                    if (playerSub == null)
                    {
                        continue;
                    }

                    var platformIndex = FindPlatformIndex(platforms, playerSub.m_GpuProgramType);
                    if (platformIndex < 0 && platforms.Length == 1)
                    {
                        platformIndex = 0;
                    }

                    if (platformIndex < 0)
                    {
                        continue;
                    }

                    if (alreadyExported != null && alreadyExported.Contains((platformIndex, playerSub.m_BlobIndex)))
                    {
                        continue;
                    }

                    writer.Write("SubProgram \"");
                    writer.Write(GetPlatformString(platforms[platformIndex]));
                    writer.Write(' ');
                    if (isTier)
                    {
                        writer.Write("hw_tier");
                        writer.Write(tier.ToString("00", CultureInfo.InvariantCulture));
                        writer.Write(' ');
                    }
                    writer.Write("\" {\n");
                    if (shouldStop != null && shouldStop()) return;

                    WriteSubProgramOrFallback(
                        writer,
                        programReader,
                        platformIndex,
                        playerSub.m_BlobIndex,
                        playerSub.m_KeywordIndices,
                        keywordNames,
                        cancellationToken,
                        shouldStop);
                    if (shouldStop != null && shouldStop()) return;

                    writer.Write("\n}\n");
                }
            }
        }

        private static void WriteSubProgramOrFallback(
            TextWriter writer,
            StreamingShaderProgramReader programReader,
            int platformIndex,
            uint blobIndex,
            ushort[]? fallbackKeywordIndices,
            string[] keywordNames,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            var subProgram = programReader.TryReadSubProgram(platformIndex, blobIndex, cancellationToken, shouldStop);
            if (shouldStop != null && shouldStop())
            {
                return;
            }

            if (subProgram == null)
            {
                writer.Write("\"// subprogram blob unavailable\"");
                return;
            }

            if (subProgram.m_Keywords.Length == 0
                && fallbackKeywordIndices != null
                && fallbackKeywordIndices.Length > 0
                && keywordNames.Length > 0)
            {
                var anyKeyword = false;
                foreach (var kwIndex in fallbackKeywordIndices)
                {
                    if (kwIndex < keywordNames.Length && !string.IsNullOrEmpty(keywordNames[kwIndex]))
                    {
                        if (!anyKeyword)
                        {
                            writer.Write("Keywords { ");
                            anyKeyword = true;
                        }
                        writer.Write('"');
                        writer.Write(keywordNames[kwIndex]);
                        writer.Write("\" ");
                    }
                }
                if (anyKeyword)
                {
                    writer.Write("}\n");
                    if (shouldStop != null && shouldStop()) return;
                }
            }

            subProgram.WriteTo(writer, cancellationToken, shouldStop);
        }

        private static void WriteSerializedShaderState(TextWriter writer, SerializedShaderState m_State)
        {
            if (!string.IsNullOrEmpty(m_State.m_Name))
            {
                writer.Write("  Name \"");
                writer.Write(m_State.m_Name);
                writer.Write("\"\n");
            }
            if (m_State.m_LOD != 0)
            {
                writer.Write("  LOD ");
                writer.Write(m_State.m_LOD.ToString(CultureInfo.InvariantCulture));
                writer.Write('\n');
            }

            WriteSerializedTagMap(writer, m_State.m_Tags, 2);
            WriteSerializedShaderRTBlendState(writer, m_State.rtBlend, m_State.rtSeparateBlend);

            if (HasValidPropertyName(m_State.alphaToMask?.name))
            {
                writer.Write("  AlphaToMask [");
                writer.Write(m_State.alphaToMask!.name);
                writer.Write("]\n");
            }
            else if (m_State.alphaToMask?.val > 0f)
            {
                writer.Write("  AlphaToMask On\n");
            }

            if (HasValidPropertyName(m_State.zClip?.name))
            {
                writer.Write("  ZClip [");
                writer.Write(m_State.zClip!.name);
                writer.Write("]\n");
            }
            else if (m_State.zClip != null && m_State.zClip.val != 1f) //ZClip On
            {
                writer.Write("  ZClip Off\n");
            }

            if (HasValidPropertyName(m_State.zTest?.name))
            {
                writer.Write("  ZTest [");
                writer.Write(m_State.zTest!.name);
                writer.Write("]\n");
            }
            else if (m_State.zTest != null && m_State.zTest.val != 4f) //ZTest LEqual
            {
                writer.Write("  ZTest ");
                switch (m_State.zTest.val) //enum CompareFunction
                {
                    case 0f: //kFuncDisabled
                        writer.Write("Off");
                        break;
                    case 1f: //kFuncNever
                        writer.Write("Never");
                        break;
                    case 2f: //kFuncLess
                        writer.Write("Less");
                        break;
                    case 3f: //kFuncEqual
                        writer.Write("Equal");
                        break;
                    case 5f: //kFuncGreater
                        writer.Write("Greater");
                        break;
                    case 6f: //kFuncNotEqual
                        writer.Write("NotEqual");
                        break;
                    case 7f: //kFuncGEqual
                        writer.Write("GEqual");
                        break;
                    case 8f: //kFuncAlways
                        writer.Write("Always");
                        break;
                }

                writer.Write('\n');
            }

            if (HasValidPropertyName(m_State.zWrite?.name))
            {
                writer.Write("  ZWrite [");
                writer.Write(m_State.zWrite!.name);
                writer.Write("]\n");
            }
            else if (m_State.zWrite != null && m_State.zWrite.val != 1f) //ZWrite On
            {
                writer.Write("  ZWrite Off\n");
            }

            if (HasValidPropertyName(m_State.culling?.name))
            {
                writer.Write("  Cull [");
                writer.Write(m_State.culling!.name);
                writer.Write("]\n");
            }
            else if (m_State.culling != null && m_State.culling.val != 2f) //Cull Back
            {
                writer.Write("  Cull ");
                switch (m_State.culling.val) //enum CullMode
                {
                    case 0f: //kCullOff
                        writer.Write("Off");
                        break;
                    case 1f: //kCullFront
                        writer.Write("Front");
                        break;
                }
                writer.Write('\n');
            }

            if (HasValidPropertyName(m_State.conservative?.name))
            {
                writer.Write("  Conservative [");
                writer.Write(m_State.conservative!.name);
                writer.Write("]\n");
            }
            else if (m_State.conservative != null && m_State.conservative.val > 0f)
            {
                writer.Write("  Conservative True\n");
            }

            if (HasShaderFloatValue(m_State.offsetFactor, 0f) || HasShaderFloatValue(m_State.offsetUnits, 0f))
            {
                writer.Write("  Offset ");
                writer.Write(FormatShaderFloatValue(m_State.offsetFactor));
                writer.Write(", ");
                writer.Write(FormatShaderFloatValue(m_State.offsetUnits));
                writer.Write('\n');
            }

            if (HasShaderFloatValue(m_State.stencilRef, 0f) ||
                HasShaderFloatValue(m_State.stencilReadMask, 255f) ||
                HasShaderFloatValue(m_State.stencilWriteMask, 255f) ||
                HasStencilOpValues(m_State.stencilOp) ||
                HasStencilOpValues(m_State.stencilOpFront) ||
                HasStencilOpValues(m_State.stencilOpBack))
            {
                writer.Write("  Stencil {\n");
                if (HasShaderFloatValue(m_State.stencilRef, 0f))
                {
                    writer.Write("   Ref ");
                    writer.Write(FormatShaderFloatValue(m_State.stencilRef));
                    writer.Write('\n');
                }
                if (HasShaderFloatValue(m_State.stencilReadMask, 255f))
                {
                    writer.Write("   ReadMask ");
                    writer.Write(FormatShaderFloatValue(m_State.stencilReadMask));
                    writer.Write('\n');
                }
                if (HasShaderFloatValue(m_State.stencilWriteMask, 255f))
                {
                    writer.Write("   WriteMask ");
                    writer.Write(FormatShaderFloatValue(m_State.stencilWriteMask));
                    writer.Write('\n');
                }
                if (HasStencilOpValues(m_State.stencilOp))
                {
                    WriteSerializedStencilOp(writer, m_State.stencilOp, "");
                }
                if (HasStencilOpValues(m_State.stencilOpFront))
                {
                    WriteSerializedStencilOp(writer, m_State.stencilOpFront, "Front");
                }
                if (HasStencilOpValues(m_State.stencilOpBack))
                {
                    WriteSerializedStencilOp(writer, m_State.stencilOpBack, "Back");
                }
                writer.Write("  }\n");
            }

            if (m_State.fogMode != FogMode.Unknown ||
                m_State.fogColor.x.val != 0f ||
                m_State.fogColor.y.val != 0f ||
                m_State.fogColor.z.val != 0f ||
                m_State.fogColor.w.val != 0f ||
                m_State.fogDensity.val != 0f ||
                m_State.fogStart.val != 0f ||
                m_State.fogEnd.val != 0f)
            {
                writer.Write("  Fog {\n");
                if (m_State.fogMode != FogMode.Unknown)
                {
                    writer.Write("   Mode ");
                    switch (m_State.fogMode)
                    {
                        case FogMode.Disabled:
                            writer.Write("Off");
                            break;
                        case FogMode.Linear:
                            writer.Write("Linear");
                            break;
                        case FogMode.Exp:
                            writer.Write("Exp");
                            break;
                        case FogMode.Exp2:
                            writer.Write("Exp2");
                            break;
                    }
                    writer.Write('\n');
                }
                if (m_State.fogColor.x.val != 0f ||
                    m_State.fogColor.y.val != 0f ||
                    m_State.fogColor.z.val != 0f ||
                    m_State.fogColor.w.val != 0f)
                {
                    writer.Write("   Color (");
                    writer.Write(m_State.fogColor.x.val.ToString(CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write(m_State.fogColor.y.val.ToString(CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write(m_State.fogColor.z.val.ToString(CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write(m_State.fogColor.w.val.ToString(CultureInfo.InvariantCulture));
                    writer.Write(")\n");
                }
                if (m_State.fogDensity.val != 0f)
                {
                    writer.Write("   Density ");
                    writer.Write(m_State.fogDensity.val.ToString(CultureInfo.InvariantCulture));
                    writer.Write('\n');
                }
                if (m_State.fogStart.val != 0f ||
                    m_State.fogEnd.val != 0f)
                {
                    writer.Write("   Range ");
                    writer.Write(m_State.fogStart.val.ToString(CultureInfo.InvariantCulture));
                    writer.Write(", ");
                    writer.Write(m_State.fogEnd.val.ToString(CultureInfo.InvariantCulture));
                    writer.Write('\n');
                }
                writer.Write("  }\n");
            }

            if (m_State.lighting)
            {
                writer.Write("  Lighting On\n");
            }

            writer.Write("  GpuProgramID ");
            writer.Write(m_State.gpuProgramID.ToString(CultureInfo.InvariantCulture));
            writer.Write('\n');
        }

        private static bool HasValidPropertyName(string? name)
        {
            return !string.IsNullOrWhiteSpace(name)
                && !string.Equals(name, "<noninit>", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasShaderFloatValue(SerializedShaderFloatValue value, float defaultVal)
        {
            return value != null && (HasValidPropertyName(value.name) || value.val != defaultVal);
        }

        private static string FormatShaderFloatValue(SerializedShaderFloatValue value)
        {
            return HasValidPropertyName(value.name)
                ? $"[{value.name}]"
                : value.val.ToString(CultureInfo.InvariantCulture);
        }

        private static bool HasStencilOpValues(SerializedStencilOp stencilOp)
        {
            return HasShaderFloatValue(stencilOp.pass, 0f) ||
                   HasShaderFloatValue(stencilOp.fail, 0f) ||
                   HasShaderFloatValue(stencilOp.zFail, 0f) ||
                   HasShaderFloatValue(stencilOp.comp, 8f);
        }

        private static void WriteSerializedStencilOp(TextWriter writer, SerializedStencilOp stencilOp, string suffix)
        {
            writer.Write("   Comp");
            writer.Write(suffix);
            writer.Write(' ');
            writer.Write(ConvertStencilComp(stencilOp.comp));
            writer.Write('\n');
            writer.Write("   Pass");
            writer.Write(suffix);
            writer.Write(' ');
            writer.Write(ConvertStencilOp(stencilOp.pass));
            writer.Write('\n');
            writer.Write("   Fail");
            writer.Write(suffix);
            writer.Write(' ');
            writer.Write(ConvertStencilOp(stencilOp.fail));
            writer.Write('\n');
            writer.Write("   ZFail");
            writer.Write(suffix);
            writer.Write(' ');
            writer.Write(ConvertStencilOp(stencilOp.zFail));
            writer.Write('\n');
        }

        private static string ConvertStencilOp(SerializedShaderFloatValue op)
        {
            if (HasValidPropertyName(op.name))
            {
                return $"[{op.name}]";
            }

            switch (op.val)
            {
                case 0f:
                default:
                    return "Keep";
                case 1f:
                    return "Zero";
                case 2f:
                    return "Replace";
                case 3f:
                    return "IncrSat";
                case 4f:
                    return "DecrSat";
                case 5f:
                    return "Invert";
                case 6f:
                    return "IncrWrap";
                case 7f:
                    return "DecrWrap";
            }
        }

        private static string ConvertStencilComp(SerializedShaderFloatValue comp)
        {
            if (HasValidPropertyName(comp.name))
            {
                return $"[{comp.name}]";
            }

            switch (comp.val)
            {
                case 0f:
                    return "Disabled";
                case 1f:
                    return "Never";
                case 2f:
                    return "Less";
                case 3f:
                    return "Equal";
                case 4f:
                    return "LEqual";
                case 5f:
                    return "Greater";
                case 6f:
                    return "NotEqual";
                case 7f:
                    return "GEqual";
                case 8f:
                default:
                    return "Always";
            }
        }

        private static void WriteSerializedShaderRTBlendState(TextWriter writer, SerializedShaderRTBlendState[] rtBlend, bool rtSeparateBlend)
        {
            for (var i = 0; i < rtBlend.Length; i++)
            {
                var blend = rtBlend[i];
                if (HasShaderFloatValue(blend.srcBlend, 1f) ||
                    HasShaderFloatValue(blend.destBlend, 0f) ||
                    HasShaderFloatValue(blend.srcBlendAlpha, 1f) ||
                    HasShaderFloatValue(blend.destBlendAlpha, 0f))
                {
                    writer.Write("  Blend ");
                    if (i != 0 || rtSeparateBlend)
                    {
                        writer.Write(i.ToString(CultureInfo.InvariantCulture));
                        writer.Write(' ');
                    }
                    writer.Write(ConvertBlendFactor(blend.srcBlend));
                    writer.Write(' ');
                    writer.Write(ConvertBlendFactor(blend.destBlend));
                    if (HasShaderFloatValue(blend.srcBlendAlpha, 1f) ||
                        HasShaderFloatValue(blend.destBlendAlpha, 0f))
                    {
                        writer.Write(", ");
                        writer.Write(ConvertBlendFactor(blend.srcBlendAlpha));
                        writer.Write(' ');
                        writer.Write(ConvertBlendFactor(blend.destBlendAlpha));
                    }
                    writer.Write('\n');
                }

                if (HasShaderFloatValue(blend.blendOp, 0f) ||
                    HasShaderFloatValue(blend.blendOpAlpha, 0f))
                {
                    writer.Write("  BlendOp ");
                    if (i != 0 || rtSeparateBlend)
                    {
                        writer.Write(i.ToString(CultureInfo.InvariantCulture));
                        writer.Write(' ');
                    }
                    writer.Write(ConvertBlendOp(blend.blendOp));
                    if (HasShaderFloatValue(blend.blendOpAlpha, 0f))
                    {
                        writer.Write(", ");
                        writer.Write(ConvertBlendOp(blend.blendOpAlpha));
                    }
                    writer.Write('\n');
                }

                if (HasValidPropertyName(blend.colMask?.name))
                {
                    writer.Write("  ColorMask [");
                    writer.Write(blend.colMask!.name);
                    writer.Write("] ");
                    writer.Write(i.ToString(CultureInfo.InvariantCulture));
                    writer.Write('\n');
                }
                else if (blend.colMask != null)
                {
                    var val = (int)blend.colMask.val;
                    if (val != 0xf)
                    {
                        writer.Write("  ColorMask ");
                        if (val == 0)
                        {
                            writer.Write('0');
                        }
                        else
                        {
                            if ((val & 0x2) != 0)
                            {
                                writer.Write('R');
                            }
                            if ((val & 0x4) != 0)
                            {
                                writer.Write('G');
                            }
                            if ((val & 0x8) != 0)
                            {
                                writer.Write('B');
                            }
                            if ((val & 0x1) != 0)
                            {
                                writer.Write('A');
                            }
                        }
                        writer.Write(' ');
                        writer.Write(i.ToString(CultureInfo.InvariantCulture));
                        writer.Write('\n');
                    }
                }
            }
        }

        private static string ConvertBlendOp(SerializedShaderFloatValue op)
        {
            if (HasValidPropertyName(op.name))
            {
                return $"[{op.name}]";
            }

            switch (op.val)
            {
                case 0f:
                default:
                    return "Add";
                case 1f:
                    return "Sub";
                case 2f:
                    return "RevSub";
                case 3f:
                    return "Min";
                case 4f:
                    return "Max";
                case 5f:
                    return "LogicalClear";
                case 6f:
                    return "LogicalSet";
                case 7f:
                    return "LogicalCopy";
                case 8f:
                    return "LogicalCopyInverted";
                case 9f:
                    return "LogicalNoop";
                case 10f:
                    return "LogicalInvert";
                case 11f:
                    return "LogicalAnd";
                case 12f:
                    return "LogicalNand";
                case 13f:
                    return "LogicalOr";
                case 14f:
                    return "LogicalNor";
                case 15f:
                    return "LogicalXor";
                case 16f:
                    return "LogicalEquiv";
                case 17f:
                    return "LogicalAndReverse";
                case 18f:
                    return "LogicalAndInverted";
                case 19f:
                    return "LogicalOrReverse";
                case 20f:
                    return "LogicalOrInverted";
            }
        }

        private static string ConvertBlendFactor(SerializedShaderFloatValue factor)
        {
            if (HasValidPropertyName(factor.name))
            {
                return $"[{factor.name}]";
            }

            switch (factor.val)
            {
                case 0f:
                    return "Zero";
                case 1f:
                default:
                    return "One";
                case 2f:
                    return "DstColor";
                case 3f:
                    return "SrcColor";
                case 4f:
                    return "OneMinusDstColor";
                case 5f:
                    return "SrcAlpha";
                case 6f:
                    return "OneMinusSrcColor";
                case 7f:
                    return "DstAlpha";
                case 8f:
                    return "OneMinusDstAlpha";
                case 9f:
                    return "SrcAlphaSaturate";
                case 10f:
                    return "OneMinusSrcAlpha";
            }
        }

        private static void WriteSerializedTagMap(TextWriter writer, SerializedTagMap m_Tags, int intent)
        {
            if (m_Tags.tags.Length > 0)
            {
                for (int s = 0; s < intent; s++)
                {
                    writer.Write(' ');
                }
                writer.Write("Tags { ");
                foreach (var pair in m_Tags.tags)
                {
                    writer.Write('"');
                    writer.Write(pair.Key);
                    writer.Write("\" = \"");
                    writer.Write(pair.Value);
                    writer.Write("\" ");
                }
                writer.Write("}\n");
            }
        }

        private static void WriteSerializedProperties(
            TextWriter writer,
            SerializedProperties m_PropInfo,
            CancellationToken cancellationToken,
            Func<bool>? shouldStop)
        {
            writer.Write("Properties {\n");
            foreach (var m_Prop in m_PropInfo.m_Props)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (shouldStop != null && shouldStop()) return;
                WriteSerializedProperty(writer, m_Prop);
            }
            if (shouldStop != null && shouldStop()) return;
            writer.Write("}\n");
        }

        public static string FormatPropertyFlags(uint rawFlags, string[]? existingAttributes = null)
        {
            var flags = (SerializedPropertyFlag)rawFlags;
            if (flags == SerializedPropertyFlag.None)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            foreach (var (flag, attributeName) in PropertyFlagAttributes)
            {
                if ((flags & flag) != 0 && (existingAttributes == null || Array.IndexOf(existingAttributes, attributeName) < 0))
                {
                    sb.Append($"[{attributeName}] ");
                }
            }
            return sb.ToString();
        }

        private static void WriteSerializedProperty(TextWriter writer, SerializedProperty m_Prop)
        {
            var attributes = m_Prop.m_Attributes;
            if (attributes != null)
            {
                foreach (var m_Attribute in attributes)
                {
                    if (!string.IsNullOrEmpty(m_Attribute))
                    {
                        writer.Write('[');
                        writer.Write(m_Attribute);
                        writer.Write("] ");
                    }
                }
            }
            var flagAttributes = FormatPropertyFlags(m_Prop.m_Flags, attributes);
            if (flagAttributes.Length > 0)
            {
                writer.Write(flagAttributes);
            }
            writer.Write(m_Prop.m_Name);
            writer.Write(" (\"");
            writer.Write(m_Prop.m_Description);
            writer.Write("\", ");
            switch (m_Prop.m_Type)
            {
                case SerializedPropertyType.Color:
                    writer.Write("Color");
                    break;
                case SerializedPropertyType.Vector:
                    writer.Write("Vector");
                    break;
                case SerializedPropertyType.Float:
                    writer.Write("Float");
                    break;
                case SerializedPropertyType.Range:
                    writer.Write("Range(");
                    writer.Write(m_Prop.m_DefValue[1].ToString(CultureInfo.InvariantCulture));
                    writer.Write(", ");
                    writer.Write(m_Prop.m_DefValue[2].ToString(CultureInfo.InvariantCulture));
                    writer.Write(')');
                    break;
                case SerializedPropertyType.Texture:
                    switch (m_Prop.m_DefTexture.m_TexDim)
                    {
                        case TextureDimension.Any:
                            writer.Write("any");
                            break;
                        case TextureDimension.Tex2D:
                            writer.Write("2D");
                            break;
                        case TextureDimension.Tex3D:
                            writer.Write("3D");
                            break;
                        case TextureDimension.Cube:
                            writer.Write("Cube");
                            break;
                        case TextureDimension.Tex2DArray:
                            writer.Write("2DArray");
                            break;
                        case TextureDimension.CubeArray:
                            writer.Write("CubeArray");
                            break;
                    }
                    break;
                case SerializedPropertyType.Int:
                    writer.Write("Int");
                    break;
            }
            writer.Write(") = ");
            switch (m_Prop.m_Type)
            {
                case SerializedPropertyType.Color:
                case SerializedPropertyType.Vector:
                    writer.Write('(');
                    writer.Write(m_Prop.m_DefValue[0].ToString(CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write(m_Prop.m_DefValue[1].ToString(CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write(m_Prop.m_DefValue[2].ToString(CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write(m_Prop.m_DefValue[3].ToString(CultureInfo.InvariantCulture));
                    writer.Write(')');
                    break;
                case SerializedPropertyType.Float:
                case SerializedPropertyType.Range:
                    writer.Write(m_Prop.m_DefValue[0].ToString(CultureInfo.InvariantCulture));
                    break;
                case SerializedPropertyType.Texture:
                    writer.Write('"');
                    writer.Write(m_Prop.m_DefTexture.m_DefaultName);
                    writer.Write("\" { }");
                    break;
                case SerializedPropertyType.Int:
                    writer.Write(((int)m_Prop.m_DefValue[0]).ToString(CultureInfo.InvariantCulture));
                    break;
                default:
                    // Corrupt or future property type: keep the rest of the shader readable instead of aborting the
                    // whole conversion with ArgumentOutOfRangeException.
                    writer.Write("0 // unknown property type ");
                    writer.Write(((int)m_Prop.m_Type).ToString(CultureInfo.InvariantCulture));
                    break;
            }
            writer.Write('\n');
        }

        internal static bool CheckGpuProgramUsable(ShaderCompilerPlatform platform, ShaderGpuProgramType programType)
        {
            switch (platform)
            {
                case ShaderCompilerPlatform.GL:
                    return programType == ShaderGpuProgramType.GLLegacy;
                case ShaderCompilerPlatform.D3D9:
                    return programType == ShaderGpuProgramType.DX9VertexSM20
                        || programType == ShaderGpuProgramType.DX9VertexSM30
                        || programType == ShaderGpuProgramType.DX9PixelSM20
                        || programType == ShaderGpuProgramType.DX9PixelSM30;
                case ShaderCompilerPlatform.Xbox360:
                case ShaderCompilerPlatform.PS3:
                case ShaderCompilerPlatform.PSP2:
                case ShaderCompilerPlatform.PS4:
                case ShaderCompilerPlatform.XboxOne:
                case ShaderCompilerPlatform.N3DS:
                case ShaderCompilerPlatform.WiiU:
                case ShaderCompilerPlatform.Switch:
                case ShaderCompilerPlatform.XboxOneD3D12:
                case ShaderCompilerPlatform.GameCoreXboxOne:
                case ShaderCompilerPlatform.GameCoreScarlett:
                case ShaderCompilerPlatform.PS5:
                    return programType == ShaderGpuProgramType.ConsoleVS
                        || programType == ShaderGpuProgramType.ConsoleFS
                        || programType == ShaderGpuProgramType.ConsoleHS
                        || programType == ShaderGpuProgramType.ConsoleDS
                        || programType == ShaderGpuProgramType.ConsoleGS
                        || programType == ShaderGpuProgramType.RayTracing;
                case ShaderCompilerPlatform.PS5NGGC:
                    return programType == ShaderGpuProgramType.PS5NGGC;
                case ShaderCompilerPlatform.D3D11:
                    return programType == ShaderGpuProgramType.DX11VertexSM40
                        || programType == ShaderGpuProgramType.DX11VertexSM50
                        || programType == ShaderGpuProgramType.DX11PixelSM40
                        || programType == ShaderGpuProgramType.DX11PixelSM50
                        || programType == ShaderGpuProgramType.DX11GeometrySM40
                        || programType == ShaderGpuProgramType.DX11GeometrySM50
                        || programType == ShaderGpuProgramType.DX11HullSM50
                        || programType == ShaderGpuProgramType.DX11DomainSM50
                        || programType == ShaderGpuProgramType.RayTracing;
                case ShaderCompilerPlatform.D3D12:
                    return programType is ShaderGpuProgramType.DX12VertexSM40
                        or ShaderGpuProgramType.DX12VertexSM50
                        or ShaderGpuProgramType.DX12VertexSM60
                        or ShaderGpuProgramType.DX12PixelSM40
                        or ShaderGpuProgramType.DX12PixelSM50
                        or ShaderGpuProgramType.DX12PixelSM60
                        or ShaderGpuProgramType.DX12GeometrySM40
                        or ShaderGpuProgramType.DX12GeometrySM50
                        or ShaderGpuProgramType.DX12GeometrySM60
                        or ShaderGpuProgramType.DX12HullSM50
                        or ShaderGpuProgramType.DX12HullSM60
                        or ShaderGpuProgramType.DX12DomainSM50
                        or ShaderGpuProgramType.DX12DomainSM60
                        or ShaderGpuProgramType.RayTracing;
                case ShaderCompilerPlatform.GLES20:
                    return programType == ShaderGpuProgramType.GLES;
                case ShaderCompilerPlatform.NaCl: //Obsolete
                    return false;
                case ShaderCompilerPlatform.Flash: //Obsolete
                    return false;
                case ShaderCompilerPlatform.D3D11_9x:
                    return programType == ShaderGpuProgramType.DX10Level9Vertex
                        || programType == ShaderGpuProgramType.DX10Level9Pixel;
                case ShaderCompilerPlatform.GLES3Plus:
                    return programType == ShaderGpuProgramType.GLES31AEP
                        || programType == ShaderGpuProgramType.GLES31
                        || programType == ShaderGpuProgramType.GLES3;
                case ShaderCompilerPlatform.PSM: //Unknown
                    return false;
                case ShaderCompilerPlatform.Metal:
                    return programType == ShaderGpuProgramType.MetalVS
                        || programType == ShaderGpuProgramType.MetalFS;
                case ShaderCompilerPlatform.OpenGLCore:
                    return programType == ShaderGpuProgramType.GLCore32
                        || programType == ShaderGpuProgramType.GLCore41
                        || programType == ShaderGpuProgramType.GLCore43;
                case ShaderCompilerPlatform.Vulkan:
                    return programType == ShaderGpuProgramType.SPIRV
                        || programType == ShaderGpuProgramType.RayTracing;
                case ShaderCompilerPlatform.WebGPU:
                    return programType == ShaderGpuProgramType.WebGPU
                        || programType == ShaderGpuProgramType.RayTracing;
                default:
                    return false;
            }
        }

        public static string GetPlatformString(ShaderCompilerPlatform platform)
        {
            switch (platform)
            {
                case ShaderCompilerPlatform.GL:
                    return "openGL";
                case ShaderCompilerPlatform.D3D9:
                    return "d3d9";
                case ShaderCompilerPlatform.Xbox360:
                    return "xbox360";
                case ShaderCompilerPlatform.PS3:
                    return "ps3";
                case ShaderCompilerPlatform.D3D11:
                    return "d3d11";
                case ShaderCompilerPlatform.GLES20:
                    return "gles";
                case ShaderCompilerPlatform.NaCl:
                    return "glesdesktop";
                case ShaderCompilerPlatform.Flash:
                    return "flash";
                case ShaderCompilerPlatform.D3D11_9x:
                    return "d3d11_9x";
                case ShaderCompilerPlatform.GLES3Plus:
                    return "gles3";
                case ShaderCompilerPlatform.PSP2:
                    return "psp2";
                case ShaderCompilerPlatform.PS4:
                    return "ps4";
                case ShaderCompilerPlatform.XboxOne:
                    return "xboxone";
                case ShaderCompilerPlatform.PSM:
                    return "psm";
                case ShaderCompilerPlatform.Metal:
                    return "metal";
                case ShaderCompilerPlatform.OpenGLCore:
                    return "glcore";
                case ShaderCompilerPlatform.N3DS:
                    return "n3ds";
                case ShaderCompilerPlatform.WiiU:
                    return "wiiu";
                case ShaderCompilerPlatform.Vulkan:
                    return "vulkan";
                case ShaderCompilerPlatform.Switch:
                    return "switch";
                case ShaderCompilerPlatform.XboxOneD3D12:
                    return "xboxone_d3d12";
                case ShaderCompilerPlatform.GameCoreXboxOne:
                    return "xboxone";
                case ShaderCompilerPlatform.GameCoreScarlett:
                    return "xbox_scarlett";
                case ShaderCompilerPlatform.PS5:
                    return "ps5";
                case ShaderCompilerPlatform.PS5NGGC:
                    return "ps5_nggc";
                case ShaderCompilerPlatform.D3D12:
                    return "d3d12";
                case ShaderCompilerPlatform.WebGPU:
                    return "webgpu";
                default:
                    return "unknown";
            }
        }

        private static string header = "//////////////////////////////////////////\n" +
                                      "//\n" +
                                      "// NOTE: This is *not* a valid shader file\n" +
                                      "//\n" +
                                      "///////////////////////////////////////////\n";
    }

    public class ShaderSubProgramEntry
    {
        public int Offset;
        public int Length;
        public int Segment;

        private static bool HasSegmentIndex(int[] version) =>
            version != null && version.Length > 0 && (version[0] > 2019 || (version[0] == 2019 && version.Length > 1 && version[1] >= 3));

        internal static int SerializedSize(int[] version) => (HasSegmentIndex(version) ? 3 : 2) * sizeof(int);

        public ShaderSubProgramEntry(BinaryReader reader, int[] version)
        {
            Offset = reader.ReadInt32();
            Length = reader.ReadInt32();
            if (HasSegmentIndex(version)) //2019.3 and up
            {
                Segment = reader.ReadInt32();
            }
        }
    }

    public class ShaderProgram
    {
        public ShaderSubProgramEntry[] entries;
        public ShaderSubProgram?[] m_SubPrograms;

        public ShaderProgram(BinaryReader reader, int[] version)
        {
            var subProgramsCapacity = reader.ReadInt32();
            if (subProgramsCapacity < 0)
            {
                throw new InvalidDataException($"Invalid shader subprogram entry count: {subProgramsCapacity}");
            }
            // Each entry occupies 8 or 12 bytes: a count the blob cannot hold is corrupt. Validate before allocating two
            // arrays of that length (a 4-byte count otherwise requests up to 2^31 elements → OutOfMemoryException).
            long remaining = reader.BaseStream.CanSeek ? reader.BaseStream.Length - reader.BaseStream.Position : long.MaxValue;
            if ((long)subProgramsCapacity * ShaderSubProgramEntry.SerializedSize(version) > remaining)
            {
                throw new EndOfStreamException($"Shader subprogram entry count {subProgramsCapacity} exceeds the remaining {remaining} blob bytes.");
            }
            entries = new ShaderSubProgramEntry[subProgramsCapacity];
            for (int i = 0; i < subProgramsCapacity; i++)
            {
                entries[i] = new ShaderSubProgramEntry(reader, version);
            }
            m_SubPrograms = new ShaderSubProgram?[subProgramsCapacity];
        }

        public void Read(BinaryReader reader, int segment)
        {
            Read(reader, segment, null, null);
        }

        public void Read(BinaryReader reader, int segment, HashSet<uint>? allowedIndices, HashSet<uint>? excludedIndices = null)
        {
            for (int i = 0; i < entries.Length; i++)
            {
                if (allowedIndices != null && !allowedIndices.Contains((uint)i))
                {
                    continue;
                }
                if (excludedIndices != null && excludedIndices.Contains((uint)i))
                {
                    continue;
                }

                var entry = entries[i];
                if (entry.Segment == segment)
                {
                    if (entry.Offset < 0 || entry.Length < 0 || (long)entry.Offset + entry.Length > reader.BaseStream.Length)
                    {
                        continue;
                    }

                    reader.BaseStream.Position = entry.Offset;
                    try
                    {
                        m_SubPrograms[i] = new ShaderSubProgram(reader, (long)entry.Offset + entry.Length);
                    }
                    catch (Exception ex) when (ex is EndOfStreamException || ex is OverflowException || ex is InvalidDataException)
                    {
                        // Skip non-subprogram / unsupported future blob entries rather than failing the whole shader.
                        m_SubPrograms[i] = null;
                    }
                }
            }
        }

        internal ShaderSubProgram? TryReadSingleSubProgram(BinaryReader reader, int segment, int index)
        {
            if (index < 0 || index >= entries.Length)
            {
                return null;
            }

            var entry = entries[index];
            if (entry == null || entry.Segment != segment)
            {
                return null;
            }

            if (entry.Offset < 0 || entry.Length < 0 || (long)entry.Offset + entry.Length > reader.BaseStream.Length)
            {
                return null;
            }

            reader.BaseStream.Position = entry.Offset;
            try
            {
                return new ShaderSubProgram(reader, (long)entry.Offset + entry.Length);
            }
            catch (Exception ex) when (ex is EndOfStreamException || ex is OverflowException || ex is InvalidDataException)
            {
                return null;
            }
        }

        public string Export(string shader)
        {
            var evaluator = new MatchEvaluator(match =>
            {
                var index = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                if (index < 0 || index >= m_SubPrograms.Length || m_SubPrograms[index] == null)
                {
                    return "\"// subprogram blob unavailable\"";
                }
                return m_SubPrograms[index]!.Export();
            });
            shader = Regex.Replace(shader, "GpuProgramIndex (.+)", evaluator);
            return shader;
        }
    }

    public class ShaderSubProgram
    {
        private int m_Version;
        internal int Version => m_Version;
        public ShaderGpuProgramType m_ProgramType;
        public string[] m_Keywords;
        public string[]? m_LocalKeywords;
        public byte[] m_ProgramCode;

        public ShaderSubProgram(BinaryReader reader)
            : this(reader, reader.BaseStream.Length)
        {
        }

        internal ShaderSubProgram(BinaryReader reader, long entryEnd)
        {
            //LoadGpuProgramFromData
            //201509030 - Unity 5.3
            //201510240 - Unity 5.4
            //201608170 - Unity 5.5
            //201609010 - Unity 5.6, 2017.1 & 2017.2
            //201708220 - Unity 2017.3, Unity 2017.4 & Unity 2018.1
            //201802150 - Unity 2018.2 & Unity 2018.3
            //201806140 - Unity 2019.1~2021.1
            //202012090 - Unity 2021.2+
            //202310270 - Tuanjie 1.x (2022.3.*t*)
            //202609280 - Unity 7000.0 alpha
            var limit = Math.Min(entryEnd, reader.BaseStream.Length);
            if (limit - reader.BaseStream.Position < 24)
            {
                throw new EndOfStreamException("ShaderSubProgram header truncated.");
            }

            m_Version = reader.ReadInt32();
            m_ProgramType = (ShaderGpuProgramType)reader.ReadInt32();
            reader.BaseStream.Position += 12;
            if (m_Version >= 201608170)
            {
                if (limit - reader.BaseStream.Position < 8)
                {
                    throw new EndOfStreamException("ShaderSubProgram extended header truncated.");
                }
                reader.BaseStream.Position += 4;
            }
            var m_KeywordsSize = reader.ReadInt32();
            if (m_KeywordsSize < 0 || (long)m_KeywordsSize * 4 > limit - reader.BaseStream.Position)
            {
                throw new InvalidDataException($"Invalid ShaderSubProgram keyword count: {m_KeywordsSize}");
            }
            m_Keywords = new string[m_KeywordsSize];
            for (int i = 0; i < m_KeywordsSize; i++)
            {
                if (limit - reader.BaseStream.Position < 4)
                {
                    throw new EndOfStreamException("ShaderSubProgram keyword entry truncated.");
                }
                m_Keywords[i] = reader.ReadAlignedString();
                if (reader.BaseStream.Position > limit)
                {
                    throw new EndOfStreamException("ShaderSubProgram keyword exceeds entry boundary.");
                }
            }
            if (m_Version >= 201806140 && m_Version < 202012090)
            {
                if (limit - reader.BaseStream.Position < 4)
                {
                    throw new EndOfStreamException("ShaderSubProgram local keyword header truncated.");
                }
                var m_LocalKeywordsSize = reader.ReadInt32();
                if (m_LocalKeywordsSize < 0 || (long)m_LocalKeywordsSize * 4 > limit - reader.BaseStream.Position)
                {
                    throw new InvalidDataException($"Invalid ShaderSubProgram local keyword count: {m_LocalKeywordsSize}");
                }
                m_LocalKeywords = new string[m_LocalKeywordsSize];
                for (int i = 0; i < m_LocalKeywordsSize; i++)
                {
                    if (limit - reader.BaseStream.Position < 4)
                    {
                        throw new EndOfStreamException("ShaderSubProgram local keyword entry truncated.");
                    }
                    m_LocalKeywords[i] = reader.ReadAlignedString();
                    if (reader.BaseStream.Position > limit)
                    {
                        throw new EndOfStreamException("ShaderSubProgram local keyword exceeds entry boundary.");
                    }
                }
            }
            if (limit - reader.BaseStream.Position < 4)
            {
                throw new EndOfStreamException("ShaderSubProgram program code length truncated.");
            }
            var programCodeLength = reader.ReadInt32();
            if (programCodeLength < 0 || programCodeLength > limit - reader.BaseStream.Position)
            {
                throw new InvalidDataException($"Invalid ShaderSubProgram code length {programCodeLength} for entry boundary.");
            }
            m_ProgramCode = reader.ReadUInt8Array(programCodeLength);
            if (reader.BaseStream.Position < limit)
            {
                reader.AlignStream();
            }

            // Unity 5.5+ stores source map, bind channels, and parameters on SerializedSubProgram;
            // Unity 5.3-5.4 trailing channel/parameter blocks are skipped by ShaderProgram.Read via entry.Offset.
        }

        public string Export()
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            WriteTo(writer, CancellationToken.None, shouldStop: null);
            return writer.ToString();
        }

        public void WriteTo(TextWriter writer, CancellationToken cancellationToken = default) =>
            WriteTo(writer, cancellationToken, shouldStop: null);

        internal void WriteTo(TextWriter writer, CancellationToken cancellationToken, Func<bool>? shouldStop)
        {
            ArgumentNullException.ThrowIfNull(writer);
            cancellationToken.ThrowIfCancellationRequested();
            if (shouldStop != null && shouldStop()) return;

            if (m_Keywords.Length > 0)
            {
                writer.Write("Keywords { ");
                foreach (string keyword in m_Keywords)
                {
                    writer.Write('"');
                    writer.Write(keyword);
                    writer.Write("\" ");
                }
                writer.Write("}\n");
            }
            if (m_LocalKeywords != null && m_LocalKeywords.Length > 0)
            {
                writer.Write("Local Keywords { ");
                foreach (string keyword in m_LocalKeywords)
                {
                    writer.Write('"');
                    writer.Write(keyword);
                    writer.Write("\" ");
                }
                writer.Write("}\n");
            }

            if (shouldStop != null && shouldStop()) return;
            writer.Write('"');
            if (m_ProgramCode.Length > 0)
            {
                switch (m_ProgramType)
                {
                    case ShaderGpuProgramType.GLLegacy:
                    case ShaderGpuProgramType.GLES31AEP:
                    case ShaderGpuProgramType.GLES31:
                    case ShaderGpuProgramType.GLES3:
                    case ShaderGpuProgramType.GLES:
                    case ShaderGpuProgramType.GLCore32:
                    case ShaderGpuProgramType.GLCore41:
                    case ShaderGpuProgramType.GLCore43:
                        ShaderConverter.WriteUtf8BytesChunked(writer, m_ProgramCode, cancellationToken, shouldStop);
                        break;
                    case ShaderGpuProgramType.DX9VertexSM20:
                    case ShaderGpuProgramType.DX9VertexSM30:
                    case ShaderGpuProgramType.DX9PixelSM20:
                    case ShaderGpuProgramType.DX9PixelSM30:
                        {
                            if (OperatingSystem.IsWindows())
                            {
                                try
                                {
                                    var assembly = DxbcDisassembler.Disassemble(m_ProgramCode);
                                    ShaderConverter.WriteEscapedShaderString(writer, assembly, cancellationToken, shouldStop);
                                    break;
                                }
                                catch (InvalidDataException)
                                {
                                    // Fall through to standard comment if D3DDisassemble rejects malformed bytecode.
                                }
                            }
                            writer.Write("// shader disassembly not supported on DXBC");
                            break;
                        }
                    case ShaderGpuProgramType.DX10Level9Vertex:
                    case ShaderGpuProgramType.DX10Level9Pixel:
                    case ShaderGpuProgramType.DX11VertexSM40:
                    case ShaderGpuProgramType.DX11VertexSM50:
                    case ShaderGpuProgramType.DX11PixelSM40:
                    case ShaderGpuProgramType.DX11PixelSM50:
                    case ShaderGpuProgramType.DX11GeometrySM40:
                    case ShaderGpuProgramType.DX11GeometrySM50:
                    case ShaderGpuProgramType.DX11HullSM50:
                    case ShaderGpuProgramType.DX11DomainSM50:
                    case ShaderGpuProgramType.DX12VertexSM40:
                    case ShaderGpuProgramType.DX12VertexSM50:
                    case ShaderGpuProgramType.DX12VertexSM60:
                    case ShaderGpuProgramType.DX12PixelSM40:
                    case ShaderGpuProgramType.DX12PixelSM50:
                    case ShaderGpuProgramType.DX12PixelSM60:
                    case ShaderGpuProgramType.DX12GeometrySM40:
                    case ShaderGpuProgramType.DX12GeometrySM50:
                    case ShaderGpuProgramType.DX12GeometrySM60:
                    case ShaderGpuProgramType.DX12HullSM50:
                    case ShaderGpuProgramType.DX12HullSM60:
                    case ShaderGpuProgramType.DX12DomainSM50:
                    case ShaderGpuProgramType.DX12DomainSM60:
                        {
                            // Unity 7000.0 alpha player program serialization.
                            if (m_Version == 202609280)
                            {
                                if (MultiIrShaderExtractor.TryExtractDxContainer(m_ProgramCode, out var unity7Container, out var unity7Format, m_Version))
                                {
                                    if (unity7Format == ShaderIrFormat.Dxil)
                                    {
                                        writer.Write("// shader disassembly not supported on DXIL");
                                        break;
                                    }
                                    try
                                    {
                                        var assembly = DxbcDisassembler.Disassemble(unity7Container);
                                        ShaderConverter.WriteEscapedShaderString(writer, assembly, cancellationToken, shouldStop);
                                        break;
                                    }
                                    catch (InvalidDataException)
                                    {
                                        // Fall through to standard DXBC comment if D3DDisassemble rejects malformed bytecode.
                                    }
                                }
                                writer.Write("// shader disassembly not supported on DXBC");
                                break;
                            }
                            if (MultiIrShaderExtractor.TryExtractDxContainer(m_ProgramCode, out var dxContainer, out var dxFormat, m_Version))
                            {
                                if (dxFormat == ShaderIrFormat.Dxil)
                                {
                                    writer.Write("// shader disassembly not supported on DXIL");
                                    break;
                                }
                                if (dxFormat == ShaderIrFormat.Dxbc && OperatingSystem.IsWindows())
                                {
                                    try
                                    {
                                        var assembly = DxbcDisassembler.Disassemble(dxContainer);
                                        ShaderConverter.WriteEscapedShaderString(writer, assembly, cancellationToken, shouldStop);
                                        break;
                                    }
                                    catch (InvalidDataException)
                                    {
                                        // Fall through to standard DXBC comment if D3DDisassemble rejects malformed bytecode.
                                    }
                                }
                            }
                            writer.Write("// shader disassembly not supported on DXBC");
                            break;
                        }
                    case ShaderGpuProgramType.MetalVS:
                    case ShaderGpuProgramType.MetalFS:
                        using (var reader = new BinaryReader(new ReadOnlyMemoryStream(m_ProgramCode)))
                        {
                            var fourCC = reader.ReadUInt32();
                            if (fourCC == 0xf00dcafe)
                            {
                                int offset = reader.ReadInt32();
                                reader.BaseStream.Position = offset;
                            }
                            _ = reader.ReadStringToNull();
                            int bodyOffset = (int)reader.BaseStream.Position;
                            int bodyLength = Math.Max(0, m_ProgramCode.Length - bodyOffset);
                            ShaderConverter.WriteUtf8BytesChunked(writer, m_ProgramCode, bodyOffset, bodyLength, cancellationToken, shouldStop);
                        }
                        break;
                    case ShaderGpuProgramType.SPIRV:
                        try
                        {
                            writer.Write(SpirVShaderConverter.Convert(m_ProgramCode));
                        }
                        catch (Exception e)
                        {
                            writer.Write("// disassembly error ");
                            writer.Write(e.Message);
                            writer.Write('\n');
                        }
                        break;
                    case ShaderGpuProgramType.ConsoleVS:
                    case ShaderGpuProgramType.ConsoleFS:
                    case ShaderGpuProgramType.ConsoleHS:
                    case ShaderGpuProgramType.ConsoleDS:
                    case ShaderGpuProgramType.ConsoleGS:
                        ShaderConverter.WriteUtf8BytesChunked(writer, m_ProgramCode, cancellationToken, shouldStop);
                        break;
                    default:
                        writer.Write("//shader disassembly not supported on ");
                        writer.Write(m_ProgramType.ToString());
                        break;
                }
            }
            if (shouldStop != null && shouldStop()) return;
            writer.Write('"');
        }
    }
}
