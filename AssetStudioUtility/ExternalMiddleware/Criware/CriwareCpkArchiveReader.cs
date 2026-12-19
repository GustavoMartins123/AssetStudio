#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Criware
{
    public enum CriCpkNestedKind
    {
        None = 0,
        Acb = 1,
        Awb = 2,
        Usm = 3,
        Hca = 4,
        Adx = 5,
        Cpk = 6
    }

    public sealed class CriCpkEntry
    {
        public int Index { get; init; }
        public uint Id { get; init; }
        public string Directory { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public long Offset { get; init; }
        public long FileSize { get; init; }
        public long ExtractSize { get; init; }
        public bool IsCompressed { get; init; }
        public uint CompressedPayloadSize { get; init; }
        public uint CrilaylaUncompressedBodySize { get; init; }
        public CriCpkNestedKind NestedKind { get; init; }
        public string? UserString { get; init; }
        public string? LocalDir { get; init; }
        public ulong UpdateDateTime { get; init; }
    }

    public sealed class CriCpkArchiveInfo
    {
        public long FileSize { get; init; }
        public bool HeaderWasXorEncrypted { get; init; }
        public bool TocWasXorEncrypted { get; init; }
        public bool ItocWasXorEncrypted { get; init; }
        public ulong TocOffset { get; init; }
        public ulong TocSize { get; init; }
        public ulong EtocOffset { get; init; }
        public ulong EtocSize { get; init; }
        public ulong ItocOffset { get; init; }
        public ulong ItocSize { get; init; }
        public ulong GtocOffset { get; init; }
        public ulong GtocSize { get; init; }
        public ulong ContentOffset { get; init; }
        public ulong ContentSize { get; init; }
        public ushort Align { get; init; }
        public uint DeclaredFiles { get; init; }
        public uint CpkMode { get; init; }
        public int GroupCount { get; init; }
        public IReadOnlyList<CriCpkEntry> Entries { get; init; } = Array.Empty<CriCpkEntry>();
        public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Pure-C# streaming CRILAYLA LZSS decompressor (and encoder for roundtrip verification).
    /// Streams both compressed input (backwards in 64 KB pooled chunks) and decompressed output
    /// (in 64 KB pooled chunks with a 16 KB history ring) so peak RAM stays O(1) regardless of entry size.
    /// </summary>
    public static class CriLaylaDecompressor
    {
        public const int HeaderSize = 16;
        public const int RawPrefixSize = 0x100;
        private const int HistoryRingSize = 16384; // > max back-reference distance 8194 (13-bit offset + 3)
        private const int HistoryRingMask = HistoryRingSize - 1;
        private const int IoChunkSize = 65536;

        private static ReadOnlySpan<byte> Magic => "CRILAYLA"u8;

        public static bool IsCrilayla(ReadOnlySpan<byte> header)
        {
            return header.Length >= HeaderSize && header.Slice(0, 8).SequenceEqual(Magic);
        }

        public static bool TryReadHeader(
            ReadOnlySpan<byte> header,
            out uint uncompressedBodySize,
            out uint compressedPayloadSize,
            out long totalUncompressedSize)
        {
            uncompressedBodySize = 0;
            compressedPayloadSize = 0;
            totalUncompressedSize = 0;

            if (!IsCrilayla(header))
            {
                return false;
            }

            uncompressedBodySize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
            compressedPayloadSize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4));
            totalUncompressedSize = (long)RawPrefixSize + uncompressedBodySize;
            return true;
        }

        /// <summary>
        /// Streams a CRILAYLA-compressed slice from <paramref name="source"/> (starting at <paramref name="sourceOffset"/>)
        /// into <paramref name="destination"/> using O(1) constant pooled memory.
        /// </summary>
        public static long DecompressStream(
            Stream source,
            long sourceOffset,
            long sourceLength,
            Stream destination,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(destination);
            if (!source.CanSeek || !source.CanRead)
            {
                throw new ArgumentException("CRILAYLA source stream must be readable and seekable.", nameof(source));
            }

            if (sourceLength < HeaderSize + RawPrefixSize)
            {
                throw new InvalidDataException($"CRILAYLA stream is too short ({sourceLength} bytes).");
            }

            Span<byte> header = stackalloc byte[HeaderSize];
            source.Position = sourceOffset;
            if (!TryReadExact(source, header)
                || !TryReadHeader(header, out uint uncompressedBodySize, out uint compressedPayloadSize, out long totalUncompressedSize))
            {
                throw new InvalidDataException("Input does not start with a valid CRILAYLA header.");
            }

            long prefixFileOffset = sourceOffset + HeaderSize + compressedPayloadSize;
            if (prefixFileOffset + RawPrefixSize > sourceOffset + sourceLength || prefixFileOffset + RawPrefixSize > source.Length)
            {
                throw new InvalidDataException(
                    $"CRILAYLA compressed payload ({compressedPayloadSize} bytes) + 0x100 raw prefix exceeds slice length ({sourceLength} bytes).");
            }

            // If destination is seekable, stream directly in O(1) RAM without allocating totalUncompressedSize.
            if (destination.CanSeek)
            {
                return DecompressToSeekableStream(
                    source,
                    sourceOffset,
                    uncompressedBodySize,
                    compressedPayloadSize,
                    prefixFileOffset,
                    totalUncompressedSize,
                    destination,
                    cancellationToken);
            }

            // Non-seekable destination fallback (e.g., pipe/hash stream): decode via a temporary stream-backed or array buffer.
            if (totalUncompressedSize > int.MaxValue)
            {
                throw new InvalidOperationException("Non-seekable destination cannot buffer CRILAYLA payload exceeding 2 GiB; supply a seekable FileStream.");
            }

            byte[] outBuf = ArrayPool<byte>.Shared.Rent((int)totalUncompressedSize);
            try
            {
                using var ms = new MemoryStream(outBuf, 0, (int)totalUncompressedSize, writable: true, publiclyVisible: true);
                DecompressToSeekableStream(
                    source,
                    sourceOffset,
                    uncompressedBodySize,
                    compressedPayloadSize,
                    prefixFileOffset,
                    totalUncompressedSize,
                    ms,
                    cancellationToken);
                destination.Write(outBuf, 0, (int)totalUncompressedSize);
                return totalUncompressedSize;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(outBuf);
            }
        }

        public static byte[] Decompress(ReadOnlySpan<byte> compressed)
        {
            using var src = new MemoryStream(compressed.ToArray(), writable: false);
            if (!TryReadHeader(compressed, out _, out _, out long totalSize))
            {
                throw new InvalidDataException("Input does not start with a valid CRILAYLA header.");
            }
            var result = new byte[totalSize];
            using var dst = new MemoryStream(result, writable: true);
            DecompressStream(src, 0, compressed.Length, dst);
            return result;
        }

        private static long DecompressToSeekableStream(
            Stream source,
            long sourceOffset,
            uint uncompressedBodySize,
            uint compressedPayloadSize,
            long prefixFileOffset,
            long totalUncompressedSize,
            Stream destination,
            CancellationToken cancellationToken)
        {
            long destStartPos = destination.Position;
            if (destination.Length < destStartPos + totalUncompressedSize)
            {
                destination.SetLength(destStartPos + totalUncompressedSize);
            }

            // 1) Copy 0x100 raw prefix bytes directly to destination[0..0xFF]
            byte[] prefixBuf = ArrayPool<byte>.Shared.Rent(RawPrefixSize);
            try
            {
                source.Position = prefixFileOffset;
                if (!TryReadExact(source, prefixBuf.AsSpan(0, RawPrefixSize)))
                {
                    throw new InvalidDataException("Unexpected EOF while reading CRILAYLA 0x100 raw prefix.");
                }
                destination.Position = destStartPos;
                destination.Write(prefixBuf, 0, RawPrefixSize);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(prefixBuf);
            }

            if (uncompressedBodySize == 0)
            {
                destination.Position = destStartPos + totalUncompressedSize;
                return totalUncompressedSize;
            }

            // 2) Reverse-stream LZSS bitstream using pooled 64 KB input + 64 KB output + 16 KB history ring
            byte[] inBuf = ArrayPool<byte>.Shared.Rent(IoChunkSize);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(IoChunkSize);
            byte[] ring = ArrayPool<byte>.Shared.Rent(HistoryRingSize);

            try
            {
                long compStart = sourceOffset + HeaderSize;
                long compRemaining = compressedPayloadSize;
                int inChunkPos = 0; // next index to read is inChunkPos - 1
                int bitPool = 0;
                int bitsLeft = 0;

                byte ReadPrevCompressedByte()
                {
                    if (inChunkPos == 0)
                    {
                        if (compRemaining <= 0)
                        {
                            throw new InvalidDataException("Unexpected EOF in CRILAYLA compressed bitstream.");
                        }
                        int toRead = (int)Math.Min(IoChunkSize, compRemaining);
                        long readOffset = compStart + compRemaining - toRead;
                        source.Position = readOffset;
                        if (!TryReadExact(source, inBuf.AsSpan(0, toRead)))
                        {
                            throw new InvalidDataException("Unexpected EOF while streaming CRILAYLA compressed payload.");
                        }
                        compRemaining -= toRead;
                        inChunkPos = toRead;
                    }
                    return inBuf[--inChunkPos];
                }

                int GetBits(int count)
                {
                    int value = 0;
                    while (count > 0)
                    {
                        if (bitsLeft == 0)
                        {
                            bitPool = ReadPrevCompressedByte();
                            bitsLeft = 8;
                        }
                        int take = Math.Min(count, bitsLeft);
                        value = (value << take) | ((bitPool >> (bitsLeft - take)) & ((1 << take) - 1));
                        bitsLeft -= take;
                        count -= take;
                    }
                    return value;
                }

                long bytesOutput = 0;
                long bodyTarget = uncompressedBodySize;
                int outChunkCursor = IoChunkSize;

                void FlushOutChunk()
                {
                    int chunkCount = IoChunkSize - outChunkCursor;
                    if (chunkCount <= 0)
                    {
                        return;
                    }
                    long writePos = destStartPos + RawPrefixSize + (bodyTarget - bytesOutput);
                    destination.Position = writePos;
                    destination.Write(outBuf, outChunkCursor, chunkCount);
                    outChunkCursor = IoChunkSize;
                }

                void EmitByte(byte b)
                {
                    ring[(int)(bytesOutput & HistoryRingMask)] = b;
                    outBuf[--outChunkCursor] = b;
                    bytesOutput++;
                    if (outChunkCursor == 0)
                    {
                        FlushOutChunk();
                    }
                }

                while (bytesOutput < bodyTarget)
                {
                    if ((bytesOutput & 0x3FFF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    int isBackRef = GetBits(1);
                    if (isBackRef == 0)
                    {
                        EmitByte((byte)GetBits(8));
                        continue;
                    }

                    int offsetRaw = GetBits(13);
                    int dist = offsetRaw + 3;

                    // Standard CRILAYLA VLC match length: base 3 + 2b + (if 3: 3b + (if 7: 5b + (if 31: repeat 8b while 255)))
                    int matchLen = 3;
                    int v = GetBits(2);
                    matchLen += v;
                    if (v == 3)
                    {
                        v = GetBits(3);
                        matchLen += v;
                        if (v == 7)
                        {
                            v = GetBits(5);
                            matchLen += v;
                            if (v == 31)
                            {
                                while (true)
                                {
                                    v = GetBits(8);
                                    matchLen += v;
                                    if (v != 255)
                                    {
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    if (dist > bytesOutput)
                    {
                        throw new InvalidDataException(
                            $"CRILAYLA back-reference distance ({dist}) exceeds already-decoded bytes ({bytesOutput}).");
                    }

                    long remaining = bodyTarget - bytesOutput;
                    if (matchLen > remaining)
                    {
                        throw new InvalidDataException(
                            $"CRILAYLA back-reference length ({matchLen}) exceeds remaining output bytes ({remaining}).");
                    }

                    for (int i = 0; i < matchLen; i++)
                    {
                        byte copied = ring[(int)((bytesOutput - dist) & HistoryRingMask)];
                        EmitByte(copied);
                    }
                }

                FlushOutChunk();
                destination.Position = destStartPos + totalUncompressedSize;
                return totalUncompressedSize;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(inBuf);
                ArrayPool<byte>.Shared.Return(outBuf);
                ArrayPool<byte>.Shared.Return(ring);
            }
        }

        /// <summary>
        /// Encodes raw bytes into standard CRILAYLA format (0x100 raw prefix + bit-reversed LZSS stream).
        /// Useful for deterministic roundtrip validation and archive packing.
        /// </summary>
        public static byte[] Compress(ReadOnlySpan<byte> input)
        {
            if (input.Length < RawPrefixSize)
            {
                throw new ArgumentException($"CRILAYLA requires at least {RawPrefixSize} bytes of input.", nameof(input));
            }

            int bodyLen = input.Length - RawPrefixSize;
            var bits = new List<byte>(Math.Max(64, bodyLen));
            int curByte = 0;
            int bitsInCur = 0;

            void WriteBits(int value, int count)
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    curByte = (curByte << 1) | ((value >> i) & 1);
                    bitsInCur++;
                    if (bitsInCur == 8)
                    {
                        bits.Add((byte)curByte);
                        curByte = 0;
                        bitsInCur = 0;
                    }
                }
            }

            // Encode backwards from input[input.Length - 1] down to input[0x100]
            int pos = input.Length - 1;
            const int maxOffset = (1 << 13) - 1; // 8191 => max distance 8194

            while (pos >= RawPrefixSize)
            {
                int bestDist = 0;
                int bestLen = 0;
                int maxDist = Math.Min(maxOffset + 3, (input.Length - 1) - pos);
                int maxMatch = pos - RawPrefixSize + 1;

                // Greedy bounded search over recent history (window up to 8194 bytes ahead in reverse stream)
                for (int dist = 3; dist <= maxDist; dist++)
                {
                    int len = 0;
                    while (len < maxMatch && input[pos - len] == input[pos + dist - len])
                    {
                        len++;
                    }
                    if (len > bestLen)
                    {
                        bestLen = len;
                        bestDist = dist;
                        if (bestLen >= 512)
                        {
                            break;
                        }
                    }
                }

                if (bestLen >= 3)
                {
                    WriteBits(1, 1);
                    WriteBits(bestDist - 3, 13);

                    int rem = bestLen - 3;
                    if (rem < 3)
                    {
                        WriteBits(rem, 2);
                    }
                    else
                    {
                        WriteBits(3, 2);
                        rem -= 3;
                        if (rem < 7)
                        {
                            WriteBits(rem, 3);
                        }
                        else
                        {
                            WriteBits(7, 3);
                            rem -= 7;
                            if (rem < 31)
                            {
                                WriteBits(rem, 5);
                            }
                            else
                            {
                                WriteBits(31, 5);
                                rem -= 31;
                                while (rem >= 255)
                                {
                                    WriteBits(255, 8);
                                    rem -= 255;
                                }
                                WriteBits(rem, 8);
                            }
                        }
                    }

                    pos -= bestLen;
                }
                else
                {
                    WriteBits(0, 1);
                    WriteBits(input[pos], 8);
                    pos--;
                }
            }

            if (bitsInCur > 0)
            {
                bits.Add((byte)(curByte << (8 - bitsInCur)));
            }

            int compLen = bits.Count;
            byte[] output = new byte[HeaderSize + compLen + RawPrefixSize];
            Magic.CopyTo(output.AsSpan(0, 8));
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8, 4), (uint)bodyLen);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12, 4), (uint)compLen);

            // Reverse bitstream bytes so reader walking backwards sees exact bit stream
            for (int i = 0; i < compLen; i++)
            {
                output[HeaderSize + compLen - 1 - i] = bits[i];
            }

            // Append raw 0x100 prefix at the end
            input.Slice(0, RawPrefixSize).CopyTo(output.AsSpan(HeaderSize + compLen, RawPrefixSize));
            return output;
        }

        private static bool TryReadExact(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int n = stream.Read(destination.Slice(total));
                if (n <= 0)
                {
                    return false;
                }
                total += n;
            }
            return true;
        }
    }

    /// <summary>
    /// Pure-C# streaming parser and extractor for CRIWARE <c>.cpk</c> archives.
    /// Supports plain and XOR-obfuscated <c>@UTF</c> tables (public CRI LCG <c>0x655f</c> / <c>0x4115</c>),
    /// TOC/ITOC/ETOC/GTOC tables, nested <c>.acb</c>/<c>.awb</c>/<c>.usm</c>/<c>.hca</c> inspection,
    /// and constant-memory streaming extraction including CRILAYLA decompression.
    /// </summary>
    public static class CriwareCpkArchiveReader
    {
        private const int ChunkHeaderSize = 16;
        private const uint UtfXorSeed = 0x0000655Fu;
        private const uint UtfXorStep = 0x00004115u;
        private const int StreamCopyBufferSize = 65536;

        public static bool IsCpkArchive(ReadOnlySpan<byte> header)
        {
            return header.Length >= 4
                && header[0] == (byte)'C'
                && header[1] == (byte)'P'
                && header[2] == (byte)'K'
                && header[3] == (byte)' ';
        }

        /// <summary>
        /// Checks whether a buffer starts with the CRI standard LCG-XOR-obfuscated <c>@UTF</c> signature
        /// (<c>0x1F 0x9E 0xF3 0xF5</c>).
        /// </summary>
        public static bool IsXorEncryptedUtf(ReadOnlySpan<byte> data)
        {
            return data.Length >= 4
                && data[0] == 0x1F
                && data[1] == 0x9E
                && data[2] == 0xF3
                && data[3] == 0xF5;
        }

        /// <summary>
        /// Applies CRI's public LCG XOR mask (<c>m = 0x655f; m *= 0x4115</c>) in-place.
        /// Because XOR is involutive, this both decrypts and encrypts <c>@UTF</c> tables.
        /// </summary>
        public static void TransformUtfXorInPlace(Span<byte> data)
        {
            uint m = UtfXorSeed;
            for (int i = 0; i < data.Length; i++)
            {
                data[i] ^= (byte)(m & 0xFFu);
                m = unchecked(m * UtfXorStep);
            }
        }

        /// <summary>
        /// Validates a CPK entry directory/filename pair against path traversal, rooted/UNC/drive paths,
        /// null bytes, control characters, and reserved Windows device names. Fails closed without stripping segments.
        /// </summary>
        public static bool TryValidateEntryPath(
            string? directory,
            string? fileName,
            out string normalizedPosixPath,
            out string? error)
        {
            normalizedPosixPath = string.Empty;
            error = null;

            string rawDir = directory ?? string.Empty;
            string rawFile = fileName ?? string.Empty;

            if (rawDir.Length > 0 && HasUnsafeRawPathSyntax(rawDir, allowTrailingSlash: true, out string? dirErr))
            {
                error = $"CPK entry directory '{rawDir}' rejected: {dirErr}";
                return false;
            }

            if (rawFile.Length == 0)
            {
                error = "CPK entry file name cannot be empty.";
                return false;
            }

            if (HasUnsafeRawPathSyntax(rawFile, allowTrailingSlash: false, out string? fileErr))
            {
                error = $"CPK entry file name '{rawFile}' rejected: {fileErr}";
                return false;
            }

            string cleanDir = rawDir.Replace('\\', '/').TrimEnd('/');
            string cleanFile = rawFile.Replace('\\', '/');
            if (cleanDir == ".")
            {
                cleanDir = string.Empty;
            }
            else if (cleanDir.StartsWith("./", StringComparison.Ordinal))
            {
                cleanDir = cleanDir.Substring(2);
            }

            string candidate = cleanDir.Length == 0 ? cleanFile : $"{cleanDir}/{cleanFile}";
            if (!SafePathValidator.TryNormalizeRelativePath(candidate, out normalizedPosixPath, out string? normErr))
            {
                error = $"CPK entry path '{candidate}' rejected: {normErr}";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Validates a <see cref="CriCpkEntry"/> path and returns its canonical POSIX relative path,
        /// throwing <see cref="InvalidDataException"/> on any unsafe path component.
        /// </summary>
        public static string ValidateEntryPath(CriCpkEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (!string.IsNullOrEmpty(entry.FullPath))
            {
                if (HasUnsafeRawPathSyntax(entry.FullPath, allowTrailingSlash: false, out string? fullErr))
                {
                    throw new InvalidDataException($"CPK entry path '{entry.FullPath}' rejected: {fullErr}");
                }

                if (!SafePathValidator.TryNormalizeRelativePath(entry.FullPath, out string fullNorm, out string? normErr))
                {
                    throw new InvalidDataException($"CPK entry path '{entry.FullPath}' rejected: {normErr}");
                }

                if (!string.IsNullOrEmpty(entry.Directory) || !string.IsNullOrEmpty(entry.FileName))
                {
                    if (!TryValidateEntryPath(entry.Directory, entry.FileName, out _, out string? partErr))
                    {
                        throw new InvalidDataException(partErr ?? $"CPK entry path '{entry.FullPath}' rejected.");
                    }
                }

                return fullNorm;
            }

            if (!TryValidateEntryPath(entry.Directory, entry.FileName, out string normalized, out string? err))
            {
                throw new InvalidDataException(err ?? "CPK entry path is invalid.");
            }

            return normalized;
        }

        private static bool HasUnsafeRawPathSyntax(string raw, bool allowTrailingSlash, out string? error)
        {
            error = null;
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch == '\0' || ch < 0x20 || ch == 0x7F)
                {
                    error = "contains NUL or control characters.";
                    return true;
                }
            }

            if (raw.StartsWith("\\\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
            {
                error = "uses UNC or extended device prefix.";
                return true;
            }

            if (raw.StartsWith('/') || raw.StartsWith('\\'))
            {
                error = "must not be rooted.";
                return true;
            }

            if (raw.IndexOf(':') >= 0)
            {
                error = "must not contain drive letters or colons.";
                return true;
            }

            if (!allowTrailingSlash && (raw.EndsWith('/') || raw.EndsWith('\\')))
            {
                error = "must not end with a directory separator.";
                return true;
            }

            return false;
        }

        public static CriCpkArchiveInfo Read(
            Stream stream,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            return Read(stream, limits, keyProfiles: null, contentXorKey: null, cancellationToken);
        }

        public static CriCpkArchiveInfo Read(
            Stream stream,
            ExternalResourceLimits? limits,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            ulong? contentXorKey = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("CPK reader requires a readable, seekable stream.", nameof(stream));
            }

            limits ??= ExternalResourceLimits.Default;
            long fileSize = stream.Length;
            limits.EnsureWithinSizeLimit(fileSize, "CPK archive");

            if (fileSize < ChunkHeaderSize + 8)
            {
                throw new InvalidDataException($"CPK archive is too short ({fileSize} bytes).");
            }

            var diagnostics = new List<string>();
            _ = keyProfiles;
            _ = contentXorKey;
            var headerTable = ReadChunkUtfTable(stream, 0, "CPK ", limits, out bool headerXor, cancellationToken);
            if (headerTable.Rows.Count == 0)
            {
                throw new InvalidDataException("CPK header @UTF table contains no rows.");
            }

            var hdr = headerTable.Rows[0];
            ulong tocOffset = ReadUInt64OrDefault(hdr, "TocOffset");
            ulong tocSize = ReadUInt64OrDefault(hdr, "TocSize");
            ulong etocOffset = ReadUInt64OrDefault(hdr, "EtocOffset");
            ulong etocSize = ReadUInt64OrDefault(hdr, "EtocSize");
            ulong itocOffset = ReadUInt64OrDefault(hdr, "ItocOffset");
            ulong itocSize = ReadUInt64OrDefault(hdr, "ItocSize");
            ulong gtocOffset = ReadUInt64OrDefault(hdr, "GtocOffset");
            ulong gtocSize = ReadUInt64OrDefault(hdr, "GtocSize");
            ulong contentOffset = ReadUInt64OrDefault(hdr, "ContentOffset");
            ulong contentSize = ReadUInt64OrDefault(hdr, "ContentSize");
            ushort align = (ushort)Math.Min(ushort.MaxValue, ReadUInt64OrDefault(hdr, "Align", 2048));
            uint declaredFiles = (uint)Math.Min(uint.MaxValue, ReadUInt64OrDefault(hdr, "Files"));
            uint cpkMode = (uint)Math.Min(uint.MaxValue, ReadUInt64OrDefault(hdr, "CpkMode"));

            var entries = new List<CriCpkEntry>();
            var seenById = new HashSet<uint>();
            var seenByOffset = new HashSet<long>();
            bool tocXor = false;
            bool itocXor = false;
            int groupCount = 0;

            // Optional ETOC metadata indexed by row order
            List<(string? LocalDir, ulong UpdateDateTime)>? etocRows = null;
            if (etocOffset > 0 && etocOffset + ChunkHeaderSize < (ulong)fileSize)
            {
                try
                {
                    var etocTable = ReadChunkUtfTable(stream, (long)etocOffset, "ETOC", limits, out _, cancellationToken);
                    etocRows = new List<(string?, ulong)>(etocTable.Rows.Count);
                    for (int i = 0; i < etocTable.Rows.Count; i++)
                    {
                        var r = etocTable.Rows[i];
                        r.TryGetString("LocalDir", out string? localDir);
                        ulong dt = ReadUInt64OrDefault(r, "UpdateDateTime");
                        etocRows.Add((localDir, dt));
                    }
                }
                catch (ExternalResourceLimitException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    diagnostics.Add($"ETOC table at 0x{etocOffset:X} could not be parsed: {ex.Message}");
                }
            }

            // Optional GTOC group table
            if (gtocOffset > 0 && gtocOffset + ChunkHeaderSize < (ulong)fileSize)
            {
                try
                {
                    var gtocTable = ReadChunkUtfTable(stream, (long)gtocOffset, "GTOC", limits, out _, cancellationToken);
                    groupCount = gtocTable.Rows.Count;
                }
                catch (ExternalResourceLimitException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    diagnostics.Add($"GTOC table at 0x{gtocOffset:X} could not be parsed: {ex.Message}");
                }
            }

            // 1) Parse TOC (directory + filename table)
            if (tocOffset > 0 && tocOffset + ChunkHeaderSize < (ulong)fileSize)
            {
                var tocTable = ReadChunkUtfTable(stream, (long)tocOffset, "TOC ", limits, out tocXor, cancellationToken);
                limits.EnsureWithinEntryLimit(tocTable.Rows.Count, "CPK TOC");

                ulong baseOffset = (contentOffset > 0 && tocOffset > 0)
                    ? Math.Min(contentOffset, tocOffset)
                    : (contentOffset > 0 ? contentOffset : tocOffset);

                for (int i = 0; i < tocTable.Rows.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var row = tocTable.Rows[i];

                    row.TryGetString("DirName", out string dirName);
                    row.TryGetString("FileName", out string fileName);
                    row.TryGetString("UserString", out string userString);

                    ulong relOff = ReadUInt64OrDefault(row, "FileOffset");
                    long absOff = checked((long)(baseOffset + relOff));
                    long fSize = (long)ReadUInt64OrDefault(row, "FileSize");
                    long extSize = (long)ReadUInt64OrDefault(row, "ExtractSize", (ulong)Math.Max(0L, fSize));
                    uint id = (uint)ReadUInt64OrDefault(row, "ID", (ulong)i);

                    string rawDir = dirName ?? string.Empty;
                    string rawName = string.IsNullOrEmpty(fileName) ? $"entry_{id:D6}_{i:D4}.bin" : fileName;
                    string normDir = rawDir.Replace('\\', '/');
                    if (normDir.EndsWith('/'))
                    {
                        normDir = normDir.TrimEnd('/');
                    }
                    if (normDir == ".")
                    {
                        normDir = string.Empty;
                    }
                    else if (normDir.StartsWith("./", StringComparison.Ordinal))
                    {
                        normDir = normDir.Substring(2);
                    }
                    string normName = rawName.Replace('\\', '/');
                    string fullPath = string.IsNullOrEmpty(normDir) ? normName : $"{normDir}/{normName}";

                    string? localDir = null;
                    ulong updateDt = 0;
                    if (etocRows != null && i < etocRows.Count)
                    {
                        localDir = etocRows[i].LocalDir;
                        updateDt = etocRows[i].UpdateDateTime;
                    }

                    ProbeEntryPayload(
                        stream,
                        absOff,
                        fSize,
                        fullPath,
                        out bool isCompressed,
                        out uint compPayloadSize,
                        out uint crilaylaBodySize,
                        out CriCpkNestedKind nestedKind);

                    long effectiveExtract = isCompressed && crilaylaBodySize > 0
                        ? (long)CriLaylaDecompressor.RawPrefixSize + crilaylaBodySize
                        : (extSize > 0 ? extSize : fSize);

                    entries.Add(new CriCpkEntry
                    {
                        Index = entries.Count,
                        Id = id,
                        Directory = normDir,
                        FileName = normName,
                        FullPath = fullPath,
                        Offset = absOff,
                        FileSize = fSize,
                        ExtractSize = effectiveExtract,
                        IsCompressed = isCompressed,
                        CompressedPayloadSize = compPayloadSize,
                        CrilaylaUncompressedBodySize = crilaylaBodySize,
                        NestedKind = nestedKind,
                        UserString = string.IsNullOrEmpty(userString) ? null : userString,
                        LocalDir = string.IsNullOrEmpty(localDir) ? null : localDir,
                        UpdateDateTime = updateDt
                    });

                    seenById.Add(id);
                    seenByOffset.Add(absOff);
                }
            }

            // 2) Parse ITOC (ID-indexed table)
            if (itocOffset > 0 && itocOffset + ChunkHeaderSize < (ulong)fileSize)
            {
                var itocTable = ReadChunkUtfTable(stream, (long)itocOffset, "ITOC", limits, out itocXor, cancellationToken);
                var rawItocItems = new List<(uint Id, long FileSize, long ExtractSize, long? ExplicitOffset)>();

                // Standard CRI extended ITOC: single row containing DataL / DataH nested @UTF blobs
                if (itocTable.Rows.Count > 0
                    && (itocTable.Rows[0].Values.ContainsKey("DataL") || itocTable.Rows[0].Values.ContainsKey("DataH")))
                {
                    var r0 = itocTable.Rows[0];
                    if (r0.TryGetBytes("DataL", out byte[] dataL) && dataL.Length >= 8)
                    {
                        AppendItocSubTable(dataL, limits, rawItocItems);
                    }
                    if (r0.TryGetBytes("DataH", out byte[] dataH) && dataH.Length >= 8)
                    {
                        AppendItocSubTable(dataH, limits, rawItocItems);
                    }
                }
                else
                {
                    // Flat ITOC rows directly exposing ID / FileSize / ExtractSize
                    for (int i = 0; i < itocTable.Rows.Count; i++)
                    {
                        var r = itocTable.Rows[i];
                        uint id = (uint)ReadUInt64OrDefault(r, "ID", (ulong)i);
                        long fSize = (long)ReadUInt64OrDefault(r, "FileSize");
                        long eSize = (long)ReadUInt64OrDefault(r, "ExtractSize", (ulong)Math.Max(0L, fSize));
                        long? explicitOff = r.Values.ContainsKey("FileOffset")
                            ? (long)(contentOffset + ReadUInt64OrDefault(r, "FileOffset"))
                            : null;
                        rawItocItems.Add((id, fSize, eSize, explicitOff));
                    }
                }

                limits.EnsureWithinEntryLimit(entries.Count + rawItocItems.Count, "CPK ITOC");

                // CRI ITOC entries are physically ordered by ID ascending starting at ContentOffset, aligned to Align.
                rawItocItems.Sort((a, b) => a.Id.CompareTo(b.Id));
                long cursor = contentOffset > 0 ? (long)contentOffset : (align > 0 ? align : 2048L);
                long alignMask = align > 0 ? align : 1L;

                for (int i = 0; i < rawItocItems.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = rawItocItems[i];
                    long entryOffset = item.ExplicitOffset ?? cursor;
                    long alignedSize = item.FileSize <= 0
                        ? 0
                        : (alignMask > 1 ? ((item.FileSize + alignMask - 1) / alignMask) * alignMask : item.FileSize);
                    if (!item.ExplicitOffset.HasValue)
                    {
                        cursor += alignedSize;
                    }

                    // Avoid duplicating entries already registered by TOC
                    if (seenById.Contains(item.Id) && seenByOffset.Contains(entryOffset))
                    {
                        continue;
                    }

                    ProbeEntryPayload(
                        stream,
                        entryOffset,
                        item.FileSize,
                        string.Empty,
                        out bool isCompressed,
                        out uint compPayloadSize,
                        out uint crilaylaBodySize,
                        out CriCpkNestedKind nestedKind);

                    string ext = nestedKind switch
                    {
                        CriCpkNestedKind.Acb => ".acb",
                        CriCpkNestedKind.Awb => ".awb",
                        CriCpkNestedKind.Usm => ".usm",
                        CriCpkNestedKind.Hca => ".hca",
                        CriCpkNestedKind.Adx => ".adx",
                        CriCpkNestedKind.Cpk => ".cpk",
                        _ => ".bin"
                    };

                    string fileName = $"{item.Id:D6}{ext}";
                    long effectiveExtract = isCompressed && crilaylaBodySize > 0
                        ? (long)CriLaylaDecompressor.RawPrefixSize + crilaylaBodySize
                        : (item.ExtractSize > 0 ? item.ExtractSize : item.FileSize);

                    entries.Add(new CriCpkEntry
                    {
                        Index = entries.Count,
                        Id = item.Id,
                        Directory = string.Empty,
                        FileName = fileName,
                        FullPath = fileName,
                        Offset = entryOffset,
                        FileSize = item.FileSize,
                        ExtractSize = effectiveExtract,
                        IsCompressed = isCompressed,
                        CompressedPayloadSize = compPayloadSize,
                        CrilaylaUncompressedBodySize = crilaylaBodySize,
                        NestedKind = nestedKind
                    });

                    seenById.Add(item.Id);
                    seenByOffset.Add(entryOffset);
                }
            }

            return new CriCpkArchiveInfo
            {
                FileSize = fileSize,
                HeaderWasXorEncrypted = headerXor,
                TocWasXorEncrypted = tocXor,
                ItocWasXorEncrypted = itocXor,
                TocOffset = tocOffset,
                TocSize = tocSize,
                EtocOffset = etocOffset,
                EtocSize = etocSize,
                ItocOffset = itocOffset,
                ItocSize = itocSize,
                GtocOffset = gtocOffset,
                GtocSize = gtocSize,
                ContentOffset = contentOffset,
                ContentSize = contentSize,
                Align = align,
                DeclaredFiles = declaredFiles,
                CpkMode = cpkMode,
                GroupCount = groupCount,
                Entries = entries,
                Diagnostics = diagnostics
            };
        }

        /// <summary>
        /// Streams a single CPK entry to <paramref name="destination"/>, transparently decompressing CRILAYLA
        /// entries in O(1) constant memory or copying uncompressed entries via a 64 KB pooled buffer.
        /// </summary>
        public static long ExtractEntryToStream(
            Stream cpkStream,
            CriCpkEntry entry,
            Stream destination,
            bool decompressCrilayla = true,
            CancellationToken cancellationToken = default)
        {
            return ExtractEntryToStream(cpkStream, entry, destination, decompressCrilayla, contentXorKey: null, cancellationToken);
        }

        public static long ExtractEntryToStream(
            Stream cpkStream,
            CriCpkEntry entry,
            Stream destination,
            bool decompressCrilayla,
            ulong? contentXorKey,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(cpkStream);
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(destination);

            ValidateEntryPath(entry);

            if (!cpkStream.CanRead || !cpkStream.CanSeek)
            {
                throw new ArgumentException("CPK stream must be readable and seekable.", nameof(cpkStream));
            }
            if (entry.Offset < 0 || entry.FileSize < 0 || entry.Offset + entry.FileSize > cpkStream.Length)
            {
                throw new InvalidDataException(
                    $"CPK entry '{entry.FullPath}' bounds ({entry.Offset}..{entry.Offset + entry.FileSize}) exceed archive length ({cpkStream.Length}).");
            }

            if (entry.FileSize == 0)
            {
                return 0L;
            }

            if (contentXorKey.HasValue)
            {
                using var xorView = new RepeatingXorSubStream(cpkStream, entry.Offset, entry.FileSize, contentXorKey.Value);
                if (decompressCrilayla && entry.IsCompressed)
                {
                    return CriLaylaDecompressor.DecompressStream(
                        xorView,
                        0,
                        entry.FileSize,
                        destination,
                        cancellationToken);
                }

                long xorWritten = 0;
                byte[] xorBuf = ArrayPool<byte>.Shared.Rent(StreamCopyBufferSize);
                try
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int got = xorView.Read(xorBuf, 0, xorBuf.Length);
                        if (got <= 0)
                        {
                            break;
                        }

                        destination.Write(xorBuf, 0, got);
                        xorWritten += got;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(xorBuf);
                }

                return xorWritten;
            }

            if (decompressCrilayla && entry.IsCompressed)
            {
                return CriLaylaDecompressor.DecompressStream(
                    cpkStream,
                    entry.Offset,
                    entry.FileSize,
                    destination,
                    cancellationToken);
            }

            cpkStream.Position = entry.Offset;
            long remaining = entry.FileSize;
            long totalWritten = 0;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamCopyBufferSize);
            try
            {
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int got = cpkStream.Read(buffer, 0, toRead);
                    if (got <= 0)
                    {
                        break;
                    }
                    destination.Write(buffer, 0, got);
                    remaining -= got;
                    totalWritten += got;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return totalWritten;
        }

        private static CriUtfTable ReadChunkUtfTable(
            Stream stream,
            long chunkOffset,
            string expectedFourCc,
            ExternalResourceLimits limits,
            out bool wasXorEncrypted,
            CancellationToken cancellationToken)
        {
            wasXorEncrypted = false;
            cancellationToken.ThrowIfCancellationRequested();

            if (chunkOffset < 0 || chunkOffset + ChunkHeaderSize > stream.Length)
            {
                throw new InvalidDataException($"CPK '{expectedFourCc}' chunk offset 0x{chunkOffset:X} is out of bounds.");
            }

            stream.Position = chunkOffset;
            Span<byte> chunkHeader = stackalloc byte[ChunkHeaderSize];
            if (!TryReadExact(stream, chunkHeader))
            {
                throw new InvalidDataException($"Unexpected EOF reading CPK '{expectedFourCc}' chunk header.");
            }

            if (chunkHeader[0] != (byte)expectedFourCc[0]
                || chunkHeader[1] != (byte)expectedFourCc[1]
                || chunkHeader[2] != (byte)expectedFourCc[2]
                || chunkHeader[3] != (byte)expectedFourCc[3])
            {
                string got = Encoding.ASCII.GetString(chunkHeader.Slice(0, 4));
                throw new InvalidDataException($"Expected CPK chunk '{expectedFourCc}' at 0x{chunkOffset:X}, found '{got}'.");
            }

            ulong declaredSize = BinaryPrimitives.ReadUInt64LittleEndian(chunkHeader.Slice(8, 8));
            long available = stream.Length - (chunkOffset + ChunkHeaderSize);
            if (declaredSize < 8 || declaredSize > (ulong)available || declaredSize > int.MaxValue)
            {
                throw new InvalidDataException(
                    $"CPK '{expectedFourCc}' table size ({declaredSize} bytes) exceeds available file bytes ({available}).");
            }

            limits.EnsureWithinSizeLimit((long)declaredSize, $"CPK {expectedFourCc}");

            int tableLen = (int)declaredSize;
            byte[] buf = ArrayPool<byte>.Shared.Rent(tableLen);
            try
            {
                if (!TryReadExact(stream, buf.AsSpan(0, tableLen)))
                {
                    throw new InvalidDataException($"Unexpected EOF reading CPK '{expectedFourCc}' @UTF payload.");
                }

                Span<byte> payload = buf.AsSpan(0, tableLen);
                if (!CriUtfTableReader.IsUtfTable(payload))
                {
                    if (IsXorEncryptedUtf(payload))
                    {
                        TransformUtfXorInPlace(payload);
                        if (!CriUtfTableReader.IsUtfTable(payload))
                        {
                            throw new InvalidDataException($"CPK '{expectedFourCc}' XOR-decrypted payload does not start with '@UTF'.");
                        }
                        wasXorEncrypted = true;
                    }
                    else
                    {
                        throw new InvalidDataException($"CPK '{expectedFourCc}' payload is neither plain nor standard XOR-obfuscated @UTF.");
                    }
                }

                return CriUtfTableReader.Read(payload, limits);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private static void AppendItocSubTable(
            byte[] rawBlob,
            ExternalResourceLimits limits,
            List<(uint Id, long FileSize, long ExtractSize, long? ExplicitOffset)> target)
        {
            byte[] working = rawBlob;
            if (!CriUtfTableReader.IsUtfTable(working))
            {
                if (!IsXorEncryptedUtf(working))
                {
                    throw new InvalidDataException("CPK ITOC sub-table payload is neither plain nor standard XOR-obfuscated @UTF.");
                }
                working = (byte[])rawBlob.Clone();
                TransformUtfXorInPlace(working);
                if (!CriUtfTableReader.IsUtfTable(working))
                {
                    throw new InvalidDataException("CPK ITOC sub-table XOR-decrypted payload does not start with '@UTF'.");
                }
            }

            var sub = CriUtfTableReader.Read(working, limits, currentDepth: 1);
            for (int i = 0; i < sub.Rows.Count; i++)
            {
                var r = sub.Rows[i];
                uint id = (uint)ReadUInt64OrDefault(r, "ID", (ulong)i);
                long fSize = (long)ReadUInt64OrDefault(r, "FileSize");
                long eSize = (long)ReadUInt64OrDefault(r, "ExtractSize", (ulong)Math.Max(0L, fSize));
                target.Add((id, fSize, eSize, null));
            }
        }

        private static void ProbeEntryPayload(
            Stream stream,
            long offset,
            long size,
            string pathHint,
            out bool isCompressed,
            out uint compressedPayloadSize,
            out uint crilaylaBodySize,
            out CriCpkNestedKind nestedKind)
        {
            isCompressed = false;
            compressedPayloadSize = 0;
            crilaylaBodySize = 0;
            nestedKind = DetectNestedKindFromExtension(pathHint);

            if (offset < 0 || size < 4 || offset + 4 > stream.Length)
            {
                return;
            }

            Span<byte> probe = stackalloc byte[16];
            int toRead = (int)Math.Min(16L, Math.Min(size, stream.Length - offset));
            stream.Position = offset;
            int got = ReadUpTo(stream, probe.Slice(0, toRead));
            ReadOnlySpan<byte> header = probe.Slice(0, got);

            if (got >= CriLaylaDecompressor.HeaderSize
                && CriLaylaDecompressor.TryReadHeader(header, out uint bodySize, out uint compSize, out _))
            {
                isCompressed = true;
                compressedPayloadSize = compSize;
                crilaylaBodySize = bodySize;

                // Peek the uncompressed 0x100 raw prefix at the tail of the CRILAYLA block to classify nested middleware!
                long prefixOffset = offset + CriLaylaDecompressor.HeaderSize + compSize;
                if (prefixOffset >= 0 && prefixOffset + 16 <= offset + size && prefixOffset + 16 <= stream.Length)
                {
                    Span<byte> prefixProbe = stackalloc byte[16];
                    stream.Position = prefixOffset;
                    int prefixRead = ReadUpTo(stream, prefixProbe);
                    var sigKind = DetectNestedKindFromSignature(prefixProbe.Slice(0, prefixRead), pathHint);
                    if (sigKind != CriCpkNestedKind.None)
                    {
                        nestedKind = sigKind;
                    }
                }
                return;
            }

            var detected = DetectNestedKindFromSignature(header, pathHint);
            if (detected != CriCpkNestedKind.None)
            {
                nestedKind = detected;
            }
        }

        private static CriCpkNestedKind DetectNestedKindFromSignature(ReadOnlySpan<byte> header, string pathHint)
        {
            if (header.Length < 4)
            {
                return CriCpkNestedKind.None;
            }

            if (CriAwbReader.IsAfs2Archive(header))
            {
                return CriCpkNestedKind.Awb;
            }
            if (header[0] == (byte)'C' && header[1] == (byte)'R' && header[2] == (byte)'I' && header[3] == (byte)'D')
            {
                return CriCpkNestedKind.Usm;
            }
            if (IsCpkArchive(header))
            {
                return CriCpkNestedKind.Cpk;
            }
            if (CriHcaInspector.IsHcaStream(header))
            {
                return CriCpkNestedKind.Hca;
            }
            if (CriUtfTableReader.IsUtfTable(header) && pathHint.EndsWith(".acb", StringComparison.OrdinalIgnoreCase))
            {
                return CriCpkNestedKind.Acb;
            }
            if (header[0] == 0x80 && header[1] == 0x00 && pathHint.EndsWith(".adx", StringComparison.OrdinalIgnoreCase))
            {
                return CriCpkNestedKind.Adx;
            }

            return CriCpkNestedKind.None;
        }

        private static CriCpkNestedKind DetectNestedKindFromExtension(string pathHint)
        {
            if (string.IsNullOrWhiteSpace(pathHint))
            {
                return CriCpkNestedKind.None;
            }
            string ext = Path.GetExtension(pathHint);
            if (ext.Equals(".acb", StringComparison.OrdinalIgnoreCase)) return CriCpkNestedKind.Acb;
            if (ext.Equals(".awb", StringComparison.OrdinalIgnoreCase)) return CriCpkNestedKind.Awb;
            if (ext.Equals(".usm", StringComparison.OrdinalIgnoreCase)) return CriCpkNestedKind.Usm;
            if (ext.Equals(".hca", StringComparison.OrdinalIgnoreCase)) return CriCpkNestedKind.Hca;
            if (ext.Equals(".adx", StringComparison.OrdinalIgnoreCase)) return CriCpkNestedKind.Adx;
            if (ext.Equals(".cpk", StringComparison.OrdinalIgnoreCase)) return CriCpkNestedKind.Cpk;
            return CriCpkNestedKind.None;
        }

        private static ulong ReadUInt64OrDefault(CriUtfRow row, string colName, ulong defaultValue = 0)
        {
            if (!row.Values.TryGetValue(colName, out object? val) || val == null)
            {
                return defaultValue;
            }

            return val switch
            {
                ulong u64 => u64,
                long i64 when i64 >= 0 => (ulong)i64,
                uint u32 => u32,
                int i32 when i32 >= 0 => (ulong)i32,
                ushort u16 => u16,
                short i16 when i16 >= 0 => (ulong)i16,
                byte u8 => u8,
                sbyte i8 when i8 >= 0 => (ulong)i8,
                _ => defaultValue
            };
        }

        private sealed class RepeatingXorSubStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _baseOffset;
            private readonly long _length;
            private readonly byte[] _keyBytes;
            private long _position;

            public RepeatingXorSubStream(Stream inner, long baseOffset, long length, ulong key)
            {
                _inner = inner;
                _baseOffset = baseOffset;
                _length = length;
                _keyBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(_keyBytes, key);
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _length;

            public override long Position
            {
                get => _position;
                set
                {
                    if (value < 0 || value > _length)
                    {
                        throw new ArgumentOutOfRangeException(nameof(value));
                    }
                    _position = value;
                }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_position >= _length || count <= 0)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(count, _length - _position);
                _inner.Position = _baseOffset + _position;
                int read = _inner.Read(buffer, offset, toRead);
                for (int i = 0; i < read; i++)
                {
                    buffer[offset + i] ^= _keyBytes[(_position + i) & 7];
                }

                _position += read;
                return read;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                long next = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    SeekOrigin.End => _length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };
                Position = next;
                return next;
            }

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private static bool TryReadExact(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int n = stream.Read(destination.Slice(total));
                if (n <= 0)
                {
                    return false;
                }
                total += n;
            }
            return true;
        }

        private static int ReadUpTo(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int n = stream.Read(destination.Slice(total));
                if (n <= 0)
                {
                    break;
                }
                total += n;
            }
            return total;
        }
    }
}
