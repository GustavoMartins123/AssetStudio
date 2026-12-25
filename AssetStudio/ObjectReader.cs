using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    public class ObjectReader : EndianBinaryReader
    {
        public SerializedFile assetsFile;
        public long m_PathID;
        public long byteStart;
        public uint byteSize;
        public ClassIDType type;
        public SerializedType? serializedType;
        public BuildTarget platform;
        public SerializedFileFormatVersion m_Version;
        private int[]? mappedVersion;

        public int[] version => mappedVersion ?? assetsFile.version;
        public BuildType? buildType => assetsFile.buildType;
        public EngineVariant EngineVariant => assetsFile.EngineVariant;
        public bool IsTuanjie => assetsFile.IsTuanjie;
        public bool IsUnity7 => version is [>= 7000, ..];
        public bool HasSharedTypeTrees => m_Version is SerializedFileFormatVersion.SharedTypeTreesFormat26 or SerializedFileFormatVersion.SharedTypeTrees;
        public long RemainingBytes => byteStart < 0 || Position < byteStart ? 0L : Math.Max(0L, (long)byteSize - (Position - byteStart));

        internal string ReadAlignedStringInterned(SessionStringCategory category)
        {
            var pool = assetsFile?.assetsManager?.SessionStrings;
            if (pool == null)
            {
                return this.ReadAlignedString();
            }

            int length = ReadInt32();
            var stream = BaseStream;
            if (length > 0 && (!stream.CanSeek || length <= stream.Length - stream.Position))
            {
                long remainingObj = RemainingBytes;
                if (length > remainingObj)
                {
                    throw new EndOfStreamException($"Trying to read aligned string of {length} bytes, but only {remainingObj} bytes remain in the object.");
                }

                string result;
                if (stream is MemoryStream memStream && memStream.TryGetBuffer(out var segment))
                {
                    long pos = memStream.Position;
                    result = pool.InternUtf8(segment.AsSpan((int)pos, length), category);
                    memStream.Position = pos + length;
                }
                else if (length <= 512)
                {
                    Span<byte> stackData = stackalloc byte[length];
                    ReadStreamExactly(stream, stackData);
                    result = pool.InternUtf8(stackData, category);
                }
                else
                {
                    byte[] rented = ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        var span = rented.AsSpan(0, length);
                        ReadStreamExactly(stream, span);
                        result = pool.InternUtf8(span, category);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                this.AlignStream(4);
                return result;
            }

            return string.Empty;
        }

        internal string[] ReadInternedStringArray(SessionStringCategory category)
        {
            int count = ReadInt32();
            this.CheckArrayLength(count);
            if (count == 0)
            {
                return Array.Empty<string>();
            }

            var result = new string[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = ReadAlignedStringInterned(category);
            }

            return result;
        }

        internal string InternSessionString(string? value, SessionStringCategory category)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var pool = assetsFile?.assetsManager?.SessionStrings;
            return pool != null ? pool.Intern(value, category) : value;
        }

        public bool TryGetTuanjieVersion(out TuanjieVersionInfo? info)
        {
            if (!assetsFile.IsTuanjie)
            {
                info = null;
                return false;
            }
            return TuanjieDetector.TryParseTuanjieVersion(assetsFile.unityVersion, out info);
        }

        public ObjectReader(EndianBinaryReader reader, SerializedFile assetsFile, ObjectInfo objectInfo) : base(reader.BaseStream, reader.Endian)
        {
            this.assetsFile = assetsFile;
            m_PathID = objectInfo.m_PathID;
            byteStart = objectInfo.byteStart;
            byteSize = objectInfo.byteSize;
            type = ClassIDTypeHelper.FromClassId(objectInfo.classID);
            serializedType = objectInfo.serializedType;
            platform = assetsFile.m_TargetPlatform;
            m_Version = assetsFile.header.m_Version;
            if (assetsFile.IsTuanjie && assetsFile.version is [1, ..])
            {
                mappedVersion = TuanjieDetector.MapToUnityBaseVersion(assetsFile.unityVersion, assetsFile.version);
            }
        }

        /// <summary>
        /// Creates a lightweight metadata-only clone backed by <see cref="Stream.Null"/> so materialized
        /// <see cref="Object"/> instances never retain temporary cloned <see cref="FileStream"/> buffers
        /// (4 KiB <c>BufferedFileStreamStrategy</c> + handles) after deserialization finishes.
        /// </summary>
        internal ObjectReader(ObjectReader metadataSource) : base(Stream.Null, metadataSource.Endian, leaveOpen: true)
        {
            assetsFile = metadataSource.assetsFile;
            m_PathID = metadataSource.m_PathID;
            byteStart = metadataSource.byteStart;
            byteSize = metadataSource.byteSize;
            type = metadataSource.type;
            serializedType = metadataSource.serializedType;
            platform = metadataSource.platform;
            m_Version = metadataSource.m_Version;
            mappedVersion = metadataSource.mappedVersion;
        }

        internal void Reset(EndianBinaryReader reader, SerializedFile assetsFile, ObjectInfo objectInfo)
        {
            if (!ReferenceEquals(BaseStream, reader.BaseStream))
            {
                throw new ArgumentException("ObjectReader.Reset requires a reader backed by the same BaseStream.", nameof(reader));
            }
            bool sameFile = ReferenceEquals(this.assetsFile, assetsFile);
            this.assetsFile = assetsFile;
            Endian = reader.Endian;
            m_PathID = objectInfo.m_PathID;
            byteStart = objectInfo.byteStart;
            byteSize = objectInfo.byteSize;
            type = ClassIDTypeHelper.FromClassId(objectInfo.classID);
            serializedType = objectInfo.serializedType;
            platform = assetsFile.m_TargetPlatform;
            m_Version = assetsFile.header.m_Version;
            if (!sameFile)
            {
                mappedVersion = assetsFile.IsTuanjie && assetsFile.version is [1, ..]
                    ? TuanjieDetector.MapToUnityBaseVersion(assetsFile.unityVersion, assetsFile.version)
                    : null;
            }
        }

        public void Reset()
        {
            if (byteStart < 0 || (BaseStream.CanSeek && byteStart > BaseStream.Length))
            {
                throw new EndOfStreamException($"Object {m_PathID} byteStart {byteStart} is outside stream bounds.");
            }
            Position = byteStart;
        }

        public override byte[] ReadBytes(int count)
        {
            if (byteStart < 0 || Position < byteStart)
            {
                throw new EndOfStreamException($"Object {m_PathID} read position {Position} precedes object byteStart {byteStart}.");
            }
            long remaining = (long)byteSize - (Position - byteStart);
            if (count < 0 || count > remaining)
            {
                throw new EndOfStreamException($"Trying to allocate {count} bytes, but only {remaining} bytes remain in the object.");
            }
            if (BaseStream.CanSeek)
            {
                long streamRemaining = BaseStream.Length - Position;
                if (count > streamRemaining)
                {
                    throw new EndOfStreamException($"Trying to read {count} bytes, but only {Math.Max(0L, streamRemaining)} bytes remain in the stream.");
                }
            }
            var data = base.ReadBytes(count);
            if (data.Length != count)
            {
                throw new EndOfStreamException($"Unexpected end of stream: expected {count} bytes, read {data.Length} bytes.");
            }
            return data;
        }

        public Stream CreateBoundedStream()
        {
            if (byteStart < 0)
            {
                throw new EndOfStreamException($"Object {m_PathID} byteStart {byteStart} is negative.");
            }

            if ((long)byteSize > long.MaxValue - byteStart)
            {
                throw new InvalidDataException($"Object {m_PathID} range ({byteStart} + {byteSize}) overflows 64-bit offset.");
            }
            return new BoundedObjectStream(BaseStream, byteStart, byteSize);
        }

        public int ReadIncremental(Span<byte> destination)
        {
            if (destination.IsEmpty || byteStart < 0)
            {
                return 0;
            }

            if ((long)byteSize > long.MaxValue - byteStart)
            {
                throw new InvalidDataException($"Object {m_PathID} range ({byteStart} + {byteSize}) overflows 64-bit offset.");
            }
            if (Position < byteStart)
            {
                return 0;
            }
            long end = byteStart + (long)byteSize;
            long remaining = end - Position;
            if (remaining <= 0)
            {
                return 0;
            }

            if (BaseStream.CanSeek)
            {
                long streamRemaining = BaseStream.Length - Position;
                if (streamRemaining <= 0)
                {
                    return 0;
                }
                if (streamRemaining < remaining)
                {
                    remaining = streamRemaining;
                }
            }

            int toRead = (int)Math.Min(destination.Length, remaining);
            return BaseStream.Read(destination.Slice(0, toRead));
        }

        public long CopyRemainingTo(Stream destination, int bufferSize = 65536)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (bufferSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bufferSize));
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                long totalCopied = 0;
                while (true)
                {
                    int read = ReadIncremental(buffer.AsSpan(0, bufferSize));
                    if (read <= 0)
                    {
                        break;
                    }
                    destination.Write(buffer, 0, read);
                    totalCopied += read;
                }
                return totalCopied;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private sealed class BoundedObjectStream : Stream
        {
            private Stream? baseStream;
            private readonly long start;
            private readonly long length;
            private long relativePosition;
            private bool disposed;

            public BoundedObjectStream(Stream baseStream, long start, long length)
            {
                this.baseStream = baseStream ?? throw new ArgumentNullException(nameof(baseStream));
                if (start < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(start));
                }
                if (length < 0 || length > long.MaxValue - start)
                {
                    throw new InvalidDataException($"Bounded object range ({start} + {length}) overflows 64-bit offset.");
                }
                this.start = start;
                this.length = length;
            }

            public override bool CanRead => !disposed && baseStream!.CanRead;
            public override bool CanSeek => !disposed && baseStream!.CanSeek;
            public override bool CanWrite => false;

            public override long Length
            {
                get
                {
                    ThrowIfDisposed();
                    return length;
                }
            }

            public override long Position
            {
                get
                {
                    ThrowIfDisposed();
                    return relativePosition;
                }
                set
                {
                    ThrowIfDisposed();
                    if (value < 0 || value > length)
                    {
                        throw new ArgumentOutOfRangeException(nameof(value));
                    }
                    relativePosition = value;
                    var stream = baseStream!;
                    if (stream.CanSeek)
                    {
                        long target = start + value;
                        if (target <= stream.Length && stream.Position != target)
                        {
                            stream.Position = target;
                        }
                    }
                }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                ArgumentNullException.ThrowIfNull(buffer);
                if (offset < 0 || count < 0 || buffer.Length - offset < count)
                {
                    throw new ArgumentOutOfRangeException();
                }
                return Read(buffer.AsSpan(offset, count));
            }

            public override int Read(Span<byte> buffer)
            {
                ThrowIfDisposed();
                long remaining = length - relativePosition;
                if (remaining <= 0 || buffer.IsEmpty)
                {
                    return 0;
                }

                var stream = baseStream!;
                long target = start + relativePosition;
                if (stream.CanSeek)
                {
                    if (target >= stream.Length)
                    {
                        return 0;
                    }
                    if (stream.Position != target)
                    {
                        stream.Position = target;
                    }
                }

                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = stream.Read(buffer.Slice(0, toRead));
                if (read > 0)
                {
                    relativePosition += read;
                }
                return read;
            }

            public override int ReadByte()
            {
                ThrowIfDisposed();
                if (relativePosition >= length)
                {
                    return -1;
                }
                Span<byte> single = stackalloc byte[1];
                return Read(single) == 1 ? single[0] : -1;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(buffer);
                if (offset < 0 || count < 0 || buffer.Length - offset < count)
                {
                    throw new ArgumentOutOfRangeException();
                }
                return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                ThrowIfDisposed();
                if (cancellationToken.IsCancellationRequested)
                {
                    return ValueTask.FromCanceled<int>(cancellationToken);
                }

                long remaining = length - relativePosition;
                if (remaining <= 0 || buffer.IsEmpty)
                {
                    return ValueTask.FromResult(0);
                }

                var stream = baseStream!;
                long target = start + relativePosition;
                if (stream.CanSeek)
                {
                    if (target >= stream.Length)
                    {
                        return ValueTask.FromResult(0);
                    }
                    if (stream.Position != target)
                    {
                        stream.Position = target;
                    }
                }

                int toRead = (int)Math.Min(buffer.Length, remaining);
                return ReadAsyncCore(stream, buffer.Slice(0, toRead), cancellationToken);
            }

            private async ValueTask<int> ReadAsyncCore(Stream stream, Memory<byte> destination, CancellationToken cancellationToken)
            {
                int read = await stream.ReadAsync(destination, cancellationToken).ConfigureAwait(false);
                if (read > 0)
                {
                    relativePosition += read;
                }
                return read;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                ThrowIfDisposed();
                long next = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => AddSeekOffset(relativePosition, offset),
                    SeekOrigin.End => AddSeekOffset(length, offset),
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };
                if (next < 0 || next > length)
                {
                    throw new ArgumentOutOfRangeException(nameof(offset));
                }

                relativePosition = next;
                var stream = baseStream!;
                if (stream.CanSeek)
                {
                    long target = start + next;
                    if (target <= stream.Length && stream.Position != target)
                    {
                        stream.Position = target;
                    }
                }
                return next;
            }

            public override void Flush()
            {
                ThrowIfDisposed();
            }

            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            private static long AddSeekOffset(long basis, long offset)
            {
                if ((offset > 0 && basis > long.MaxValue - offset) || (offset < 0 && basis < long.MinValue - offset))
                {
                    throw new IOException($"Seek offset ({basis} + {offset}) overflows 64-bit stream position.");
                }
                return basis + offset;
            }

            private void ThrowIfDisposed()
            {
                if (disposed)
                {
                    throw new ObjectDisposedException(nameof(BoundedObjectStream));
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && !disposed)
                {
                    disposed = true;
                    baseStream = null;
                }
                base.Dispose(disposing);
            }
        }
    }
}
