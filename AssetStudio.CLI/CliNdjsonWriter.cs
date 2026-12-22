#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AssetStudio.CLI
{
    public sealed class CliNdjsonWriter : IDisposable
    {
        private const int DefaultInitialCapacity = 4096;
        private const int MaxRetainedByteBufferLength = 256 * 1024;
        private const int MaxRetainedCharBufferLength = 64 * 1024;

        private readonly Stream? _stream;
        private readonly TextWriter? _textWriter;
        private readonly JsonSerializerOptions _serializerOptions;
        private readonly bool _leaveOpen;
        private readonly bool _autoFlush;
        private readonly PooledByteBufferWriter _bufferWriter;
        private readonly Utf8JsonWriter _jsonWriter;
        private char[]? _charBuffer;
        private long _sequence;
        private long _bytesWritten;
        private bool _disposed;

        public CliNdjsonWriter(
            Stream stream,
            JsonSerializerOptions? serializerOptions = null,
            bool leaveOpen = true,
            int initialBufferCapacity = DefaultInitialCapacity,
            bool autoFlush = true)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _serializerOptions = serializerOptions ?? CliStructuredJson.Compact;
            _leaveOpen = leaveOpen;
            _autoFlush = autoFlush;
            _bufferWriter = new PooledByteBufferWriter(Math.Max(256, initialBufferCapacity));
            _jsonWriter = new Utf8JsonWriter(_bufferWriter, new JsonWriterOptions { Indented = false });
        }

        public CliNdjsonWriter(
            TextWriter writer,
            JsonSerializerOptions? serializerOptions = null,
            bool leaveOpen = true,
            int initialBufferCapacity = DefaultInitialCapacity,
            bool autoFlush = true)
        {
            _textWriter = writer ?? throw new ArgumentNullException(nameof(writer));
            _serializerOptions = serializerOptions ?? CliStructuredJson.Compact;
            _leaveOpen = leaveOpen;
            _autoFlush = autoFlush;
            _bufferWriter = new PooledByteBufferWriter(Math.Max(256, initialBufferCapacity));
            _jsonWriter = new Utf8JsonWriter(_bufferWriter, new JsonWriterOptions { Indented = false });
        }

        public long Sequence => _sequence;
        public long RecordsWritten => _sequence;
        public long BytesWritten => _bytesWritten;

        public long WriteRecord<TPayload>(
            string recordType,
            TPayload payload,
            int schemaVersion = CliStructuredJson.CurrentSchemaVersion)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(recordType))
            {
                throw new ArgumentException("Record type is required.", nameof(recordType));
            }

            long seq = ++_sequence;
            _bufferWriter.Clear();
            _jsonWriter.Reset(_bufferWriter);

            _jsonWriter.WriteStartObject();
            _jsonWriter.WriteNumber("schemaVersion", schemaVersion);
            _jsonWriter.WriteString("recordType", recordType);
            _jsonWriter.WriteNumber("seq", seq);
            _jsonWriter.WritePropertyName("payload");
            JsonSerializer.Serialize(_jsonWriter, payload, _serializerOptions);
            _jsonWriter.WriteEndObject();
            _jsonWriter.Flush();

            EmitBufferedLine();
            return seq;
        }

        public long WriteSummary<TSummary>(
            TSummary summary,
            string? command = null,
            string? status = null,
            int? exitCode = null,
            int schemaVersion = CliStructuredJson.CurrentSchemaVersion)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            long seq = ++_sequence;
            _bufferWriter.Clear();
            _jsonWriter.Reset(_bufferWriter);

            _jsonWriter.WriteStartObject();
            _jsonWriter.WriteNumber("schemaVersion", schemaVersion);
            _jsonWriter.WriteString("recordType", "summary");
            _jsonWriter.WriteNumber("seq", seq);
            if (!string.IsNullOrWhiteSpace(command))
            {
                _jsonWriter.WriteString("command", command);
            }
            if (!string.IsNullOrWhiteSpace(status))
            {
                _jsonWriter.WriteString("status", status);
            }
            if (exitCode.HasValue)
            {
                _jsonWriter.WriteNumber("exitCode", exitCode.Value);
            }
            _jsonWriter.WritePropertyName("payload");
            JsonSerializer.Serialize(_jsonWriter, summary, _serializerOptions);
            _jsonWriter.WriteEndObject();
            _jsonWriter.Flush();

            EmitBufferedLine();
            return seq;
        }

        public long WriteRawLine<T>(T value)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            long seq = ++_sequence;
            _bufferWriter.Clear();
            _jsonWriter.Reset(_bufferWriter);

            JsonSerializer.Serialize(_jsonWriter, value, _serializerOptions);
            _jsonWriter.Flush();

            EmitBufferedLine();
            return seq;
        }

        public void Flush()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stream is not null)
            {
                _stream.Flush();
            }
            else
            {
                _textWriter?.Flush();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (_stream is not null)
                {
                    _stream.Flush();
                    if (!_leaveOpen)
                    {
                        _stream.Dispose();
                    }
                }
                else if (_textWriter is not null)
                {
                    _textWriter.Flush();
                    if (!_leaveOpen)
                    {
                        _textWriter.Dispose();
                    }
                }
            }
            finally
            {
                _jsonWriter.Dispose();
                _bufferWriter.Dispose();
                if (_charBuffer is not null)
                {
                    ArrayPool<char>.Shared.Return(_charBuffer);
                    _charBuffer = null;
                }
            }
        }

        private void EmitBufferedLine()
        {
            Span<byte> newline = _bufferWriter.GetSpan(1);
            newline[0] = (byte)'\n';
            _bufferWriter.Advance(1);

            ReadOnlySpan<byte> utf8Line = _bufferWriter.WrittenSpan;
            _bytesWritten += utf8Line.Length;

            if (_stream is not null)
            {
                _stream.Write(utf8Line);
                if (_autoFlush)
                {
                    _stream.Flush();
                }
            }
            else if (_textWriter is not null)
            {
                int maxCharCount = Encoding.UTF8.GetMaxCharCount(utf8Line.Length);
                if (_charBuffer is null || _charBuffer.Length < maxCharCount)
                {
                    if (_charBuffer is not null)
                    {
                        ArrayPool<char>.Shared.Return(_charBuffer);
                    }
                    _charBuffer = ArrayPool<char>.Shared.Rent(maxCharCount);
                }

                int charCount = Encoding.UTF8.GetChars(utf8Line, _charBuffer);
                _textWriter.Write(_charBuffer, 0, charCount);
                if (_autoFlush)
                {
                    _textWriter.Flush();
                }

                if (_charBuffer.Length > MaxRetainedCharBufferLength)
                {
                    ArrayPool<char>.Shared.Return(_charBuffer);
                    _charBuffer = null;
                }
            }

            _bufferWriter.ClearAndTrim(MaxRetainedByteBufferLength);
        }

        private sealed class PooledByteBufferWriter : IBufferWriter<byte>, IDisposable
        {
            private readonly int _initialCapacity;
            private byte[] _buffer;
            private int _written;

            public PooledByteBufferWriter(int initialCapacity)
            {
                _initialCapacity = initialCapacity;
                _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
                _written = 0;
            }

            public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

            public void Clear() => _written = 0;

            public void ClearAndTrim(int maxRetainedLength)
            {
                _written = 0;
                if (_buffer.Length > maxRetainedLength && _buffer.Length > _initialCapacity)
                {
                    var replacement = ArrayPool<byte>.Shared.Rent(_initialCapacity);
                    var previous = _buffer;
                    _buffer = replacement;
                    ArrayPool<byte>.Shared.Return(previous);
                }
            }

            public void Advance(int count)
            {
                if (count < 0 || _written > _buffer.Length - count)
                {
                    throw new ArgumentOutOfRangeException(nameof(count));
                }

                _written += count;
            }

            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                EnsureCapacity(sizeHint);
                return _buffer.AsMemory(_written);
            }

            public Span<byte> GetSpan(int sizeHint = 0)
            {
                EnsureCapacity(sizeHint);
                return _buffer.AsSpan(_written);
            }

            public void Dispose()
            {
                if (_buffer.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(_buffer);
                    _buffer = Array.Empty<byte>();
                }
                _written = 0;
            }

            private void EnsureCapacity(int sizeHint)
            {
                int needed = Math.Max(1, sizeHint);
                int available = _buffer.Length - _written;
                if (available >= needed)
                {
                    return;
                }

                int newSize = Math.Max(_buffer.Length * 2, _written + needed);
                byte[] next = ArrayPool<byte>.Shared.Rent(newSize);
                Buffer.BlockCopy(_buffer, 0, next, 0, _written);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = next;
            }
        }
    }
}
