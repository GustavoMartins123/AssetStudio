#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.BatchExport
{
    /// <summary>
    /// Write-only pass-through stream that computes a SHA-256 digest and byte count inline
    /// while forwarding bytes to an inner writable stream.
    /// </summary>
    public sealed class HashingWriteStream : Stream
    {
        private const int DefaultAtomicBufferSize = 64 * 1024;

        private readonly Stream _inner;
        private readonly bool _leaveOpen;
        private readonly IncrementalHash _hash;
        private long _bytesWritten;
        private string? _completedHashHex;
        private bool _disposed;

        public HashingWriteStream(Stream inner, bool leaveOpen = false)
        {
            ArgumentNullException.ThrowIfNull(inner);
            if (!inner.CanWrite)
            {
                throw new ArgumentException("Inner stream must be writable.", nameof(inner));
            }

            _inner = inner;
            _leaveOpen = leaveOpen;
            _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }

        public long BytesWritten => _bytesWritten;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_disposed && _completedHashHex == null && _inner.CanWrite;
        public override long Length => _bytesWritten;

        public override long Position
        {
            get => _bytesWritten;
            set => throw new NotSupportedException();
        }

        public string CompleteHashHex()
        {
            if (_completedHashHex != null)
            {
                return _completedHashHex;
            }

            ObjectDisposedException.ThrowIf(_disposed, this);
            _completedHashHex = Convert.ToHexStringLower(_hash.GetHashAndReset());
            return _completedHashHex;
        }

        public override void Flush()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _inner.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _inner.FlushAsync(cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            EnsureWritable();
            if (count == 0)
            {
                return;
            }

            _inner.Write(buffer, offset, count);
            _hash.AppendData(buffer, offset, count);
            _bytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureWritable();
            if (buffer.IsEmpty)
            {
                return;
            }

            _inner.Write(buffer);
            _hash.AppendData(buffer);
            _bytesWritten += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            EnsureWritable();
            _inner.WriteByte(value);
            Span<byte> single = stackalloc byte[1];
            single[0] = value;
            _hash.AppendData(single);
            _bytesWritten++;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            EnsureWritable();
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty)
            {
                return;
            }

            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            _hash.AppendData(buffer.Span);
            _bytesWritten += buffer.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    _hash.Dispose();
                    if (!_leaveOpen)
                    {
                        _inner.Dispose();
                    }
                }
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                _hash.Dispose();
                if (!_leaveOpen)
                {
                    await _inner.DisposeAsync().ConfigureAwait(false);
                }
            }

            GC.SuppressFinalize(this);
        }

        public static (long ByteSize, string Sha256Hex) WriteAtomicWithHash(
            string finalPath,
            Action<Stream> writeAction,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(finalPath))
            {
                throw new ArgumentException("Final path must not be empty.", nameof(finalPath));
            }

            ArgumentNullException.ThrowIfNull(writeAction);
            ct.ThrowIfCancellationRequested();

            string fullPath = Path.GetFullPath(finalPath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = CreateTempSiblingPath(fullPath);
            try
            {
                long byteSize;
                string sha256Hex;
                using (var fs = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    DefaultAtomicBufferSize,
                    FileOptions.SequentialScan))
                {
                    using var hashingStream = new HashingWriteStream(fs, leaveOpen: true);
                    writeAction(hashingStream);
                    ct.ThrowIfCancellationRequested();
                    hashingStream.Flush();
                    fs.Flush(flushToDisk: true);
                    byteSize = hashingStream.BytesWritten;
                    sha256Hex = hashingStream.CompleteHashHex();
                }

                ct.ThrowIfCancellationRequested();
                File.Move(tempPath, fullPath, overwrite: true);
                return (byteSize, sha256Hex);
            }
            catch
            {
                TryDeleteTempFile(tempPath);
                throw;
            }
        }

        public static async Task<(long ByteSize, string Sha256Hex)> WriteAtomicWithHashAsync(
            string finalPath,
            Func<Stream, CancellationToken, Task> writeAction,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(finalPath))
            {
                throw new ArgumentException("Final path must not be empty.", nameof(finalPath));
            }

            ArgumentNullException.ThrowIfNull(writeAction);
            ct.ThrowIfCancellationRequested();

            string fullPath = Path.GetFullPath(finalPath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = CreateTempSiblingPath(fullPath);
            try
            {
                long byteSize;
                string sha256Hex;
                await using (var fs = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    DefaultAtomicBufferSize,
                    FileOptions.SequentialScan | FileOptions.Asynchronous))
                {
                    await using var hashingStream = new HashingWriteStream(fs, leaveOpen: true);
                    await writeAction(hashingStream, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    await hashingStream.FlushAsync(ct).ConfigureAwait(false);
                    fs.Flush(flushToDisk: true);
                    byteSize = hashingStream.BytesWritten;
                    sha256Hex = hashingStream.CompleteHashHex();
                }

                ct.ThrowIfCancellationRequested();
                File.Move(tempPath, fullPath, overwrite: true);
                return (byteSize, sha256Hex);
            }
            catch
            {
                TryDeleteTempFile(tempPath);
                throw;
            }
        }

        private void EnsureWritable()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completedHashHex != null)
            {
                throw new InvalidOperationException("Cannot write to HashingWriteStream after hashing has been completed.");
            }
        }

        private static string CreateTempSiblingPath(string fullPath) =>
            fullPath + ".tmp." + Guid.NewGuid().ToString("N");

        private static void TryDeleteTempFile(string tempPath)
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
        }
    }
}
