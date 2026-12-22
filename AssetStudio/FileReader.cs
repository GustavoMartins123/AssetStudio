using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace AssetStudio
{
    public class FileReader : EndianBinaryReader
    {
        public string FullPath;
        public string FileName;
        public FileType FileType;
        public string? AppliedDecryptionProvider { get; }
        public StreamEncryptionBarrier? EncryptionBarrier { get; }
        public string? DecryptionFingerprint { get; }
        private byte[]? cachedMemoryBuffer;
        private readonly object cachedMemoryBufferLock = new object();

        private static readonly byte[] gzipMagic = { 0x1f, 0x8b };
        private static readonly byte[] brotliMagic = { 0x62, 0x72, 0x6F, 0x74, 0x6C, 0x69 };
        private static readonly byte[] zipMagic = { 0x50, 0x4B, 0x03, 0x04 };
        private static readonly byte[] zipSpannedMagic = { 0x50, 0x4B, 0x07, 0x08 };
        private const int FileTypeHeaderBytes = 64;

        public FileReader(string path) : this(path, File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { }

        public FileReader(string path, Stream stream)
            : this(path, PrepareStream(stream, path), EndianType.BigEndian, isInitialOpen: true)
        {
        }

        internal static FileReader OpenPlain(string path, Stream stream) =>
            new FileReader(path, (stream, stream, null, null), EndianType.BigEndian, isInitialOpen: true);

        private FileReader(string path, (Stream Stream, Stream Source, string? ProviderId, StreamEncryptionBarrier? Barrier) prepared, EndianType endian, bool isInitialOpen)
            : base(prepared.Stream, endian)
        {
            FullPath = ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(path);
            FileName = ArchiveContainerReader.GetVirtualFileName(FullPath);
            AppliedDecryptionProvider = prepared.ProviderId;
            EncryptionBarrier = prepared.Barrier;
            DecryptionFingerprint = DecryptionFingerprints.Compute(prepared.Stream, prepared.Source, prepared.ProviderId);
            FileType = CheckFileType();
        }

        private FileReader(string path, Stream stream, EndianType endian, FileType fileType, byte[]? cachedMemoryBuffer, string? appliedDecryptionProvider = null, StreamEncryptionBarrier? encryptionBarrier = null, string? decryptionFingerprint = null) : base(stream, endian)
        {
            FullPath = path;
            FileName = ArchiveContainerReader.GetVirtualFileName(path);
            FileType = fileType;
            AppliedDecryptionProvider = appliedDecryptionProvider;
            EncryptionBarrier = encryptionBarrier;
            DecryptionFingerprint = decryptionFingerprint;
            this.cachedMemoryBuffer = cachedMemoryBuffer;
            Position = 0;
        }

        private static (Stream Stream, Stream Source, string? ProviderId, StreamEncryptionBarrier? Barrier) PrepareStream(Stream stream, string path)
        {
            var resolved = DecryptionHelper.CheckAndDecryptStream(stream, path, out var providerId, out var barrier) ?? stream;
            return (resolved, stream, providerId, barrier);
        }

        private FileType CheckFileType()
        {
            Position = 0;
            var headerLength = (int)System.Math.Min(FileTypeHeaderBytes, BaseStream.Length);
            Span<byte> headerBuffer = stackalloc byte[FileTypeHeaderBytes];
            var header = headerBuffer.Slice(0, headerLength);
            int read = BaseStream.ReadAtLeast(header, headerLength, throwOnEndOfStream: false);
            header = header.Slice(0, read);
            Position = 0;

            var signature = UnityHeaderProbe.ReadNullTerminatedAscii(header, 0, 20, out _);
            switch (signature)
            {
                case "UnityWeb":
                case "UnityRaw":
                case "UnityArchive":
                case "UnityFS":
                    return FileType.BundleFile;
                case "UnityWebData1.0":
                    return FileType.WebFile;
                default:
                    {
                        if (UnityHeaderProbe.MatchesAt(header, 0, gzipMagic))
                        {
                            return FileType.GZipFile;
                        }
                        if (UnityHeaderProbe.MatchesAt(header, 0x20, brotliMagic))
                        {
                            return FileType.BrotliFile;
                        }
                        if (UnityHeaderProbe.IsSerializedFileHeader(header, BaseStream.Length))
                        {
                            return FileType.AssetsFile;
                        }
                        if (UnityHeaderProbe.MatchesAt(header, 0, zipMagic) || UnityHeaderProbe.MatchesAt(header, 0, zipSpannedMagic))
                            return FileType.ZipFile;
                        if (ObfuscatedBundleRegistry.HasProfiles
                            && ObfuscatedBundleRegistry.TryMatchHeader(header, BaseStream.Length, out _))
                        {
                            return FileType.BundleFile;
                        }
                        return FileType.ResourceFile;
                    }
            }
        }

        public FileReader Clone()
        {
            if (BaseStream is MemoryStream memStream)
            {
                if (memStream.TryGetBuffer(out var segment) && segment.Array != null)
                {
                    var segmentStream = PooledReadOnlyMemoryStream.Rent(segment.Array, segment.Offset, segment.Count);
                    return new FileReader(FullPath, segmentStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
                }

                if (cachedMemoryBuffer == null)
                {
                    lock (cachedMemoryBufferLock)
                    {
                        if (cachedMemoryBuffer == null)
                        {
                            cachedMemoryBuffer = memStream.ToArray();
                        }
                    }
                }

                var newStream = PooledReadOnlyMemoryStream.Rent(cachedMemoryBuffer, 0, cachedMemoryBuffer.Length);
                return new FileReader(FullPath, newStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
            }
            else if (BaseStream is ReadOnlyMemoryStream romStream)
            {
                if (TryGetReadOnlyMemory(romStream, out var memory))
                {
                    var sharedStream = new ReadOnlyMemoryStream(memory);
                    return new FileReader(FullPath, sharedStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
                }

                if (cachedMemoryBuffer == null)
                {
                    lock (cachedMemoryBufferLock)
                    {
                        if (cachedMemoryBuffer == null)
                        {
                            var buffer = new byte[checked((int)romStream.Length)];
                            long savedPos = romStream.Position;
                            romStream.Position = 0;
                            romStream.ReadExactly(buffer);
                            romStream.Position = savedPos;
                            cachedMemoryBuffer = buffer;
                        }
                    }
                }

                var fallbackStream = new ReadOnlyMemoryStream(cachedMemoryBuffer);
                return new FileReader(FullPath, fallbackStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
            }
            else if (BaseStream is DecryptedStream decStream)
            {
                var clonedUnderlying = CloneStream(decStream.BaseStream);
                var newDecStream = new DecryptedStream(clonedUnderlying, decStream.Token);
                return new FileReader(FullPath, newDecStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
            }
            else if (BaseStream is XorTransformStream xorStream)
            {
                var clonedUnderlying = CloneStream(xorStream.BaseStream);
                var newXorStream = xorStream.Clone(clonedUnderlying);
                return new FileReader(FullPath, newXorStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
            }
            else if (BaseStream is CipherTransformStream cipherStream)
            {
                var clonedUnderlying = CloneStream(cipherStream.BaseStream);
                var newCipherStream = cipherStream.Clone(clonedUnderlying);
                return new FileReader(FullPath, newCipherStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
            }
            else if (BaseStream is RijndaelCbcTransformStream rijndaelStream)
            {
                var clonedUnderlying = CloneStream(rijndaelStream.BaseStream);
                var newRijndaelStream = rijndaelStream.Clone(clonedUnderlying);
                return new FileReader(FullPath, newRijndaelStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
            }
            else if (BaseStream is HeaderMaskStream maskStream)
            {
                Stream inner = maskStream.InnerStream;
                Stream clonedInner = inner is CipherTransformStream innerCipher
                    ? innerCipher.Clone(CloneStream(innerCipher.BaseStream))
                    : CloneStream(inner);
                var newMaskStream = maskStream.Clone(clonedInner);
                return new FileReader(FullPath, newMaskStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
            }
            else if (BaseStream is SubStream subStream)
            {
                Stream newStream = subStream.BaseStream is UnityFsBlockStream or RegisteredCodecBlockStream
                    ? new SubStream(subStream.BaseStream, subStream.Offset, subStream.Length, subStream.SyncRoot, leaveOpen: true)
                    : subStream.SharedHandle != null
                        ? new SubStream(subStream.SharedHandle, subStream.Offset, subStream.Length)
                        : !string.IsNullOrEmpty(subStream.FilePath)
                            ? new SubStream(subStream.FilePath, subStream.Offset, subStream.Length)
                            : subStream.BaseStream != null
                                ? new SubStream(CloneStream(subStream.BaseStream), subStream.Offset, subStream.Length, leaveOpen: false)
                                : throw new NotSupportedException("Cannot clone detached SubStream.");
                return new FileReader(FullPath, newStream, Endian, FileType, cachedMemoryBuffer, AppliedDecryptionProvider, EncryptionBarrier, DecryptionFingerprint);
            }
            else if (BaseStream is FileStream fileStream)
            {
                var streamPath = fileStream.Name;
                var newStream = File.Open(streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return new FileReader(FullPath, newStream, Endian, FileType, cachedMemoryBuffer);
            }
            else
            {
                try
                {
                    var tempMemStream = new MemoryStream();
                    var originalPosition = BaseStream.Position;
                    BaseStream.Position = 0;
                    BaseStream.CopyTo(tempMemStream);
                    BaseStream.Position = originalPosition;
                    tempMemStream.Position = originalPosition;
                    return new FileReader(FullPath, tempMemStream, Endian, FileType, cachedMemoryBuffer, null, null, DecryptionFingerprint);
                }
                catch (System.Exception ex)
                {
                    throw new System.NotSupportedException($"Cloning stream type {BaseStream.GetType().Name} failed.", ex);
                }
            }
        }

        private Stream CloneStream(Stream src)
        {
            if (src is MemoryStream memStream)
            {
                if (memStream.TryGetBuffer(out var segment) && segment.Array != null)
                {
                    return PooledReadOnlyMemoryStream.Rent(segment.Array, segment.Offset, segment.Count);
                }
                var buffer = memStream.ToArray();
                return PooledReadOnlyMemoryStream.Rent(buffer, 0, buffer.Length);
            }
            if (src is ReadOnlyMemoryStream romStream)
            {
                if (TryGetReadOnlyMemory(romStream, out var memory))
                {
                    return new ReadOnlyMemoryStream(memory);
                }
                var buffer = new byte[checked((int)romStream.Length)];
                long savedPos = romStream.Position;
                romStream.Position = 0;
                romStream.ReadExactly(buffer);
                romStream.Position = savedPos;
                return new ReadOnlyMemoryStream(buffer);
            }
            if (src is SubStream subStream)
            {
                if (subStream.BaseStream is UnityFsBlockStream or RegisteredCodecBlockStream)
                {
                    return new SubStream(subStream.BaseStream, subStream.Offset, subStream.Length, subStream.SyncRoot, leaveOpen: true);
                }
                if (subStream.SharedHandle != null)
                {
                    return new SubStream(subStream.SharedHandle, subStream.Offset, subStream.Length);
                }
                return new SubStream(subStream.FilePath, subStream.Offset, subStream.Length);
            }
            if (src is FileStream fileStream)
            {
                return File.Open(fileStream.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            
            var temp = new MemoryStream();
            var pos = src.Position;
            src.Position = 0;
            src.CopyTo(temp);
            src.Position = pos;
            temp.Position = pos;
            return temp;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                cachedMemoryBuffer = null;
            }
            base.Dispose(disposing);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_memory")]
        private static extern ref ReadOnlyMemory<byte> GetReadOnlyMemoryField(ReadOnlyMemoryStream stream);

        internal static bool TryGetReadOnlyMemory(ReadOnlyMemoryStream stream, out ReadOnlyMemory<byte> memory)
        {
            if (!stream.CanRead)
            {
                throw new ObjectDisposedException(nameof(ReadOnlyMemoryStream));
            }

            try
            {
                memory = GetReadOnlyMemoryField(stream);
                return true;
            }
            catch (MissingFieldException)
            {
                memory = default;
                return false;
            }
        }

        internal static bool TryGetPooledMemoryBuffer(Stream stream, out byte[] buffer, out int offset, out int count)
        {
            if (stream is PooledReadOnlyMemoryStream pooled && pooled.TryGetBuffer(out buffer, out offset, out count))
            {
                return true;
            }
            if (stream is ReadOnlyMemoryStream rom
                && TryGetReadOnlyMemory(rom, out var memory)
                && MemoryMarshal.TryGetArray(memory, out var segment)
                && segment.Array != null)
            {
                buffer = segment.Array;
                offset = segment.Offset;
                count = segment.Count;
                return true;
            }
            buffer = Array.Empty<byte>();
            offset = 0;
            count = 0;
            return false;
        }

        internal static void TrimPooledStreams()
        {
            PooledReadOnlyMemoryStream.TrimPool();
        }

        private sealed class PooledReadOnlyMemoryStream : Stream
        {
            private static readonly ConcurrentBag<PooledReadOnlyMemoryStream> Pool = new ConcurrentBag<PooledReadOnlyMemoryStream>();
            private byte[] buffer = Array.Empty<byte>();
            private int origin;
            private int length;
            private int position;
            private bool isOpen;

            public static void TrimPool()
            {
                while (Pool.TryTake(out _))
                {
                }
            }

            public bool TryGetBuffer(out byte[] buf, out int offset, out int count)
            {
                if (!isOpen)
                {
                    buf = Array.Empty<byte>();
                    offset = 0;
                    count = 0;
                    return false;
                }
                buf = buffer;
                offset = origin;
                count = length;
                return true;
            }

            public static PooledReadOnlyMemoryStream Rent(byte[] buffer, int offset, int count)
            {
                if (!Pool.TryTake(out var stream))
                {
                    stream = new PooledReadOnlyMemoryStream();
                }

                stream.buffer = buffer;
                stream.origin = offset;
                stream.length = count;
                stream.position = 0;
                stream.isOpen = true;
                return stream;
            }

            public override bool CanRead => isOpen;
            public override bool CanSeek => isOpen;
            public override bool CanWrite => false;
            public override long Length
            {
                get
                {
                    ThrowIfClosed();
                    return length;
                }
            }

            public override long Position
            {
                get
                {
                    ThrowIfClosed();
                    return position;
                }
                set
                {
                    ThrowIfClosed();
                    if (value < 0 || value > length)
                    {
                        throw new ArgumentOutOfRangeException(nameof(value));
                    }
                    position = (int)value;
                }
            }

            public override int Read(byte[] destination, int offset, int count)
            {
                ThrowIfClosed();
                if (destination == null)
                {
                    throw new ArgumentNullException(nameof(destination));
                }
                if (offset < 0 || count < 0 || destination.Length - offset < count)
                {
                    throw new ArgumentOutOfRangeException();
                }

                var remaining = length - position;
                if (remaining <= 0)
                {
                    return 0;
                }

                var bytesToRead = Math.Min(count, remaining);
                Buffer.BlockCopy(buffer, origin + position, destination, offset, bytesToRead);
                position += bytesToRead;
                return bytesToRead;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                ThrowIfClosed();
                long newPosition;
                switch (origin)
                {
                    case SeekOrigin.Begin:
                        newPosition = offset;
                        break;
                    case SeekOrigin.Current:
                        newPosition = position + offset;
                        break;
                    case SeekOrigin.End:
                        newPosition = length + offset;
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(origin));
                }

                if (newPosition < 0 || newPosition > length)
                {
                    throw new IOException("Attempted to seek outside the memory stream bounds.");
                }

                position = (int)newPosition;
                return position;
            }

            public override void Flush()
            {
                ThrowIfClosed();
            }

            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing && isOpen)
                {
                    buffer = Array.Empty<byte>();
                    origin = 0;
                    length = 0;
                    position = 0;
                    isOpen = false;
                    Pool.Add(this);
                }
                base.Dispose(disposing);
            }

            private void ThrowIfClosed()
            {
                if (!isOpen)
                {
                    throw new ObjectDisposedException(nameof(PooledReadOnlyMemoryStream));
                }
            }
        }
    }
}
