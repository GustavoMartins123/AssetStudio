using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Text;
using UkooLabs.FbxSharpie;
using UkooLabs.FbxSharpie.Tokens;
using UkooLabs.FbxSharpie.Tokens.Value;
using UkooLabs.FbxSharpie.Tokens.ValueArray;

namespace AssetStudio
{
    public static class AutodeskBinaryWriter
    {
        public const int DefaultWriteBufferSize = 256 * 1024; // 256 KiB
        public const long MaxInMemoryBufferBytes = 64L * 1024 * 1024; // 64 MiB
        public const long Max32BitSafePayloadBytes = 1_800_000_000L; // ~1.8 GiB safe threshold for 32-bit offsets
        private const int ZlibOutputChunkSize = 8192;

        private static readonly byte[] HeadMagic = Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0\u001a\0");
        private static readonly byte[] FootId = new byte[] { 0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66, 0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e };
        private static readonly byte[] ExtMagic = new byte[] { 0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e, 0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b };
        private static readonly byte[] NullSentinel = new byte[13];
        private static readonly byte[] NullSentinel64 = new byte[25];
        private static readonly byte[] FooterZeros120 = new byte[120];

        private sealed class ArrayScratchBuffers : IDisposable
        {
            public readonly MemoryStream RawStream = new MemoryStream(4096);
            public readonly BinaryWriter RawWriter;
            public readonly MemoryStream CompressedStream = new MemoryStream(4096);
            private ZLibEncoder? _zlibEncoder;
            private byte[]? _zlibOutputBuffer;

            public ArrayScratchBuffers()
            {
                RawWriter = new BinaryWriter(RawStream, Encoding.UTF8, leaveOpen: true);
            }

            public ZLibEncoder GetResetZLibEncoder()
            {
                if (_zlibEncoder == null)
                {
                    _zlibEncoder = new ZLibEncoder(quality: 1);
                }
                else
                {
                    _zlibEncoder.Reset();
                }

                return _zlibEncoder;
            }

            public byte[] GetZLibOutputBuffer()
            {
                return _zlibOutputBuffer ??= ArrayPool<byte>.Shared.Rent(ZlibOutputChunkSize);
            }

            public void Dispose()
            {
                RawWriter.Dispose();
                RawStream.Dispose();
                CompressedStream.Dispose();
                _zlibEncoder?.Dispose();
                _zlibEncoder = null;
                if (_zlibOutputBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(_zlibOutputBuffer);
                    _zlibOutputBuffer = null;
                }
            }
        }

        public static void Write(FbxDocument document, string path)
        {
            ArgumentNullException.ThrowIfNull(document);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fs = new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.Read,
                DefaultWriteBufferSize,
                FileOptions.SequentialScan);
            Write(document, fs);
        }

        /// <summary>
        /// Writes an <see cref="FbxDocument"/> in FBX 7400 binary format using an in-memory seek buffer
        /// so per-node header backpatching (<c>EndOffset</c> and <c>PropLength</c>) completes entirely in RAM
        /// with zero intermediate OS seek/flush syscalls on <paramref name="outputStream"/>.
        /// </summary>
        public static void Write(FbxDocument document, Stream outputStream)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(outputStream);

            long estimatedBytes = EstimateDocumentBytes(document);
            if (outputStream.CanSeek && (estimatedBytes > MaxInMemoryBufferBytes || (int)document.Version >= 7500))
            {
                WriteDirectToSeekableStream(document, outputStream);
                return;
            }

            if (!outputStream.CanSeek && estimatedBytes > MaxInMemoryBufferBytes)
            {
                string tempPath = AssetStudio.Storage.TempStorageRouter.Default.ResolveTempFilePath("assetstudio_fbx", ".tmp", estimatedBytes);
                using var tempStream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    DefaultWriteBufferSize,
                    FileOptions.DeleteOnClose | FileOptions.SequentialScan);
                WriteDirectToSeekableStream(document, tempStream);
                tempStream.Position = 0;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultWriteBufferSize);
                try
                {
                    int read;
                    while ((read = tempStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        outputStream.Write(buffer, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                return;
            }

            int initialCapacity = (int)Math.Clamp(estimatedBytes, DefaultWriteBufferSize, MaxInMemoryBufferBytes);
            using var bufferStream = new MemoryStream(initialCapacity);
            WriteDirectToSeekableStream(document, bufferStream);

            if (bufferStream.TryGetBuffer(out var segment) && segment.Array != null)
            {
                outputStream.Write(segment.Array, segment.Offset, segment.Count);
            }
            else
            {
                bufferStream.Position = 0;
                bufferStream.CopyTo(outputStream, DefaultWriteBufferSize);
            }
        }

        /// <summary>
        /// Writes the FBX binary document directly to a seekable stream without an outer buffer.
        /// Automatically selects FBX 7500 64-bit node header offsets when <paramref name="document"/> specifies
        /// version 7500+ or when the estimated payload exceeds the 32-bit safe offset threshold.
        /// </summary>
        public static void WriteDirectToSeekableStream(FbxDocument document, Stream seekableStream)
        {
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(seekableStream);

            long estimatedBytes = EstimateDocumentBytes(document);
            bool use64Bit = (int)document.Version >= 7500 || estimatedBytes > Max32BitSafePayloadBytes;
            int versionNumber = use64Bit ? 7500 : 7400;

            using var scratch = new ArrayScratchBuffers();
            using var bw = new BinaryWriter(seekableStream, Encoding.UTF8, leaveOpen: true);

            bw.Write(HeadMagic);
            bw.Write(versionNumber);

            foreach (var node in document.Nodes)
            {
                if (node != null)
                {
                    WriteNode(bw, node, scratch, use64Bit);
                }
            }

            // Top-level null sentinel
            bw.Write(use64Bit ? NullSentinel64 : NullSentinel);

            // Autodesk standard footer
            bw.Write(FootId);
            bw.Write(0); // 4 zero bytes

            long pos = seekableStream.Position;
            int pad = (int)(((pos + 15) & ~15) - pos);
            if (pad == 0) pad = 16;
            Span<byte> padBytes = stackalloc byte[16];
            padBytes.Clear();
            bw.Write(padBytes.Slice(0, pad)); // padding ensuring version is at 16-byte boundary

            bw.Write(versionNumber);
            bw.Write(FooterZeros120);
            bw.Write(ExtMagic);
            bw.Flush();
        }

        private static long EstimateDocumentBytes(FbxDocument document)
        {
            long total = 512;
            if (document.Nodes != null)
            {
                for (int i = 0; i < document.Nodes.Length; i++)
                {
                    var node = document.Nodes[i];
                    if (node != null)
                    {
                        total += EstimateNodeBytes(node);
                    }
                }
            }
            return total;
        }

        private static long EstimateNodeBytes(FbxNode node)
        {
            long total = 32 + (node.Identifier?.Value?.Length ?? 0);
            if (node.Properties != null)
            {
                for (int i = 0; i < node.Properties.Length; i++)
                {
                    total += node.Properties[i] switch
                    {
                        DoubleArrayToken dat => 16L + dat.Values.LongLength * 8L,
                        FloatArrayToken fat => 16L + fat.Values.LongLength * 4L,
                        IntegerArrayToken iat => 16L + iat.Values.LongLength * 4L,
                        LongArrayToken lat => 16L + lat.Values.LongLength * 8L,
                        BooleanArrayToken blat => 16L + blat.Values.LongLength,
                        ByteArrayToken bat => 8L + bat.Values.LongLength,
                        StringToken st => 8L + (st.Value?.Length ?? 0),
                        _ => 12L
                    };
                }
            }
            if (node.Nodes != null)
            {
                for (int i = 0; i < node.Nodes.Length; i++)
                {
                    var child = node.Nodes[i];
                    if (child != null)
                    {
                        total += EstimateNodeBytes(child);
                    }
                }
            }
            return total;
        }

        private static void WriteNode(BinaryWriter bw, FbxNode node, ArrayScratchBuffers scratch, bool use64Bit = false)
        {
            var stream = bw.BaseStream;
            long startPos = stream.Position;

            if (use64Bit)
            {
                // Placeholders: EndOffset (8 bytes), PropCount (8 bytes), PropLength (8 bytes)
                bw.Write(0UL);
                bw.Write((ulong)node.Properties.Length);
                bw.Write(0UL);
            }
            else
            {
                // Placeholders: EndOffset (4 bytes), PropCount (4 bytes), PropLength (4 bytes)
                bw.Write(0u);
                bw.Write((uint)node.Properties.Length);
                bw.Write(0u);
            }

            var name = node.Identifier?.Value ?? string.Empty;
            if (name.Length == 0)
            {
                bw.Write((byte)0);
            }
            else
            {
                int maxByteCount = Encoding.UTF8.GetMaxByteCount(name.Length);
                if (maxByteCount <= 512)
                {
                    Span<byte> nameBuffer = stackalloc byte[512];
                    int encodedLen = Encoding.UTF8.GetBytes(name.AsSpan(), nameBuffer);
                    int nameLen = Math.Min(encodedLen, 255);
                    bw.Write((byte)nameLen);
                    bw.Write(nameBuffer.Slice(0, nameLen));
                }
                else
                {
                    byte[] rented = ArrayPool<byte>.Shared.Rent(maxByteCount);
                    try
                    {
                        int encodedLen = Encoding.UTF8.GetBytes(name.AsSpan(), rented);
                        int nameLen = Math.Min(encodedLen, 255);
                        bw.Write((byte)nameLen);
                        bw.Write(rented, 0, nameLen);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
            }

            long propStart = stream.Position;
            foreach (var prop in node.Properties)
            {
                WriteProperty(bw, prop, scratch);
            }
            long propEnd = stream.Position;
            long propLen = propEnd - propStart;

            bool alwaysSentinel = name == "AnimationStack" || name == "AnimationLayer";
            if (node.Nodes.Length > 0 || alwaysSentinel)
            {
                foreach (var child in node.Nodes)
                {
                    if (child != null)
                    {
                        WriteNode(bw, child, scratch, use64Bit);
                    }
                }
                bw.Write(use64Bit ? NullSentinel64 : NullSentinel);
            }

            long endOffset = stream.Position;

            // Backpatch
            stream.Position = startPos;
            if (use64Bit)
            {
                bw.Write((ulong)endOffset);
                stream.Position = startPos + 16;
                bw.Write((ulong)propLen);
            }
            else
            {
                bw.Write((uint)endOffset);
                stream.Position = startPos + 8;
                bw.Write((uint)propLen);
            }

            stream.Position = endOffset;
        }

        private static void WriteProperty(BinaryWriter bw, Token token, ArrayScratchBuffers scratch)
        {
            switch (token)
            {
                case BooleanToken bt:
                    bw.Write((byte)'C');
                    bw.Write(bt.Value ? (byte)1 : (byte)0);
                    break;
                case ShortToken st:
                    bw.Write((byte)'Y');
                    bw.Write(st.Value);
                    break;
                case IntegerToken it:
                    bw.Write((byte)'I');
                    bw.Write(it.Value);
                    break;
                case LongToken lt:
                    bw.Write((byte)'L');
                    bw.Write(lt.Value);
                    break;
                case FloatToken ft:
                    bw.Write((byte)'F');
                    bw.Write(ft.Value);
                    break;
                case DoubleToken dt:
                    bw.Write((byte)'D');
                    bw.Write(dt.Value);
                    break;
                case StringToken str:
                    var strValue = NormalizeBinaryObjectName(str.Value ?? string.Empty);
                    int strByteLen = Encoding.UTF8.GetByteCount(strValue);
                    bw.Write((byte)'S');
                    bw.Write(strByteLen);
                    if (strByteLen > 0)
                    {
                        if (strByteLen <= 512)
                        {
                            Span<byte> strBuf = stackalloc byte[strByteLen];
                            Encoding.UTF8.GetBytes(strValue.AsSpan(), strBuf);
                            bw.Write(strBuf);
                        }
                        else
                        {
                            byte[] rented = ArrayPool<byte>.Shared.Rent(strByteLen);
                            try
                            {
                                Encoding.UTF8.GetBytes(strValue.AsSpan(), rented);
                                bw.Write(rented, 0, strByteLen);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(rented);
                            }
                        }
                    }
                    break;
                case ByteArrayToken bat:
                    bw.Write((byte)'R');
                    bw.Write(bat.Values.Length);
                    bw.Write(bat.Values);
                    break;
                case DoubleArrayToken dat:
                    WriteArray(bw, 'd', 8, dat.Values.Length, scratch, w => { foreach (var v in dat.Values) w.Write(v); });
                    break;
                case FloatArrayToken fat:
                    WriteArray(bw, 'f', 4, fat.Values.Length, scratch, w => { foreach (var v in fat.Values) w.Write(v); });
                    break;
                case IntegerArrayToken iat:
                    WriteArray(bw, 'i', 4, iat.Values.Length, scratch, w => { foreach (var v in iat.Values) w.Write(v); });
                    break;
                case LongArrayToken lat:
                    WriteArray(bw, 'l', 8, lat.Values.Length, scratch, w => { foreach (var v in lat.Values) w.Write(v); });
                    break;
                case BooleanArrayToken blat:
                    WriteArray(bw, 'b', 1, blat.Values.Length, scratch, w => { foreach (var v in blat.Values) w.Write(v ? (byte)1 : (byte)0); });
                    break;
                default:
                    throw new NotSupportedException($"Unsupported token type: {token?.GetType().Name}");
            }
        }

        private static void WriteArray(BinaryWriter bw, char typeChar, int elemSize, int length, ArrayScratchBuffers scratch, Action<BinaryWriter> itemWriter)
        {
            bw.Write((byte)typeChar);
            bw.Write(length);

            int uncompressedSize = length * elemSize;
            if (uncompressedSize < 1024)
            {
                bw.Write(0); // encoding = 0 (uncompressed)
                bw.Write(uncompressedSize);
                itemWriter(bw);
            }
            else
            {
                var rawMs = scratch.RawStream;
                rawMs.SetLength(0);
                rawMs.Position = 0;
                if (rawMs.Capacity < uncompressedSize)
                {
                    rawMs.Capacity = uncompressedSize;
                }

                itemWriter(scratch.RawWriter);
                scratch.RawWriter.Flush();

                ReadOnlySpan<byte> rawSpan = rawMs.TryGetBuffer(out var rawSeg)
                    ? rawSeg.AsSpan(0, (int)rawMs.Length)
                    : rawMs.ToArray();

                var compMs = scratch.CompressedStream;
                compMs.SetLength(0);
                compMs.Position = 0;
                CompressZlib(rawSpan, scratch);

                ReadOnlySpan<byte> compSpan = compMs.TryGetBuffer(out var compSeg)
                    ? compSeg.AsSpan(0, (int)compMs.Length)
                    : compMs.ToArray();

                bw.Write(1); // encoding = 1 (compressed)
                bw.Write(compSpan.Length);
                bw.Write(compSpan);
            }
        }

        private static void CompressZlib(ReadOnlySpan<byte> rawData, ArrayScratchBuffers scratch)
        {
            var compMs = scratch.CompressedStream;
            var encoder = scratch.GetResetZLibEncoder();
            Span<byte> outSpan = scratch.GetZLibOutputBuffer().AsSpan(0, ZlibOutputChunkSize);

            ReadOnlySpan<byte> remaining = rawData;
            OperationStatus status;
            do
            {
                status = encoder.Compress(remaining, outSpan, out int consumed, out int written, isFinalBlock: false);
                if (written > 0)
                {
                    compMs.Write(outSpan.Slice(0, written));
                }
                remaining = remaining.Slice(consumed);
                if (status == OperationStatus.InvalidData)
                {
                    throw new InvalidDataException("ZLibEncoder returned InvalidData while compressing FBX array.");
                }
            }
            while (!remaining.IsEmpty || status == OperationStatus.DestinationTooSmall);

            while (true)
            {
                status = encoder.Compress(ReadOnlySpan<byte>.Empty, outSpan, out _, out int written, isFinalBlock: true);
                if (written > 0)
                {
                    compMs.Write(outSpan.Slice(0, written));
                }
                if (status == OperationStatus.Done)
                {
                    break;
                }
                if (status != OperationStatus.DestinationTooSmall)
                {
                    throw new InvalidDataException($"Unexpected ZLibEncoder finalization status: {status}.");
                }
            }
        }

        private static string NormalizeBinaryObjectName(string strValue)
        {
            if (string.IsNullOrEmpty(strValue) || strValue.IndexOf('\0') >= 0)
            {
                return strValue;
            }

            int sep = strValue.IndexOf("::", StringComparison.Ordinal);
            if (sep > 0)
            {
                var prefix = strValue.AsSpan(0, sep);
                if (IsFbxObjectClassPrefix(prefix))
                {
                    return string.Concat(strValue.AsSpan(sep + 2), "\0\u0001", prefix);
                }
            }

            return strValue;
        }

        private static bool IsFbxObjectClassPrefix(ReadOnlySpan<char> prefix)
        {
            return prefix.SequenceEqual("Model")
                || prefix.SequenceEqual("Geometry")
                || prefix.SequenceEqual("Material")
                || prefix.SequenceEqual("Texture")
                || prefix.SequenceEqual("Video")
                || prefix.SequenceEqual("Deformer")
                || prefix.SequenceEqual("SubDeformer")
                || prefix.SequenceEqual("Pose")
                || prefix.SequenceEqual("AnimStack")
                || prefix.SequenceEqual("AnimationStack")
                || prefix.SequenceEqual("AnimLayer")
                || prefix.SequenceEqual("AnimationLayer")
                || prefix.SequenceEqual("AnimCurveNode")
                || prefix.SequenceEqual("AnimationCurveNode")
                || prefix.SequenceEqual("AnimCurve")
                || prefix.SequenceEqual("AnimationCurve")
                || prefix.SequenceEqual("NodeAttribute")
                || prefix.SequenceEqual("SceneInfo")
                || prefix.SequenceEqual("Document");
        }
    }
}
