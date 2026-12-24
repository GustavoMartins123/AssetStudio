#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Criware
{
    /// <summary>
    /// CRIWARE HCA byte-substitution cipher supporting Type 1 (fixed default table)
    /// and Type 56 (64-bit keyCode with optional 16-bit subKey multiplier), plus CRC-16/IBM (0x8005)
    /// frame validation and O(frameSize) streaming decryption.
    /// </summary>
    public static class CriHcaCipher
    {
        public const ushort CipherTypeNone = 0;
        public const ushort CipherTypeDefault = 1;
        public const ushort CipherTypeKeyed = 56;

        private static readonly Lazy<ushort[]> Crc16Table = new(static () => BuildCrc16Table(0x8005));

        public static ushort ComputeCrc16(ReadOnlySpan<byte> data)
        {
            ushort crc = 0;
            var table = Crc16Table.Value;
            for (int i = 0; i < data.Length; i++)
            {
                crc = (ushort)((crc << 8) ^ table[(crc >> 8) ^ data[i]]);
            }

            return crc;
        }

        public static ulong ComputeEffectiveKey(ulong keyCode, ushort subKey)
        {
            if (subKey == 0)
            {
                return keyCode;
            }

            ulong mulLow = (ushort)((~subKey) + 2);
            ulong subMix = ((ulong)subKey << 16) | mulLow;
            return unchecked(keyCode * subMix);
        }

        public static byte[] BuildType1Table()
        {
            var table = new byte[256];
            table[0] = 0x00;
            table[0xFF] = 0xFF;

            byte v = 0;
            int pos = 1;
            for (int i = 0; i < 256; i++)
            {
                v = (byte)((v * 13 + 11) & 0xFF);
                if (v != 0 && v != 0xFF)
                {
                    table[pos++] = v;
                }
            }

            return table;
        }

        public static byte[] BuildType56Table(ulong key, ushort awbSubkey = 0)
        {
            ulong effectiveKey = ComputeEffectiveKey(key, awbSubkey);
            if (effectiveKey != 0)
            {
                effectiveKey--;
            }

            Span<byte> b = stackalloc byte[7];
            b[0] = (byte)(effectiveKey & 0xFF);
            b[1] = (byte)((effectiveKey >> 8) & 0xFF);
            b[2] = (byte)((effectiveKey >> 16) & 0xFF);
            b[3] = (byte)((effectiveKey >> 24) & 0xFF);
            b[4] = (byte)((effectiveKey >> 32) & 0xFF);
            b[5] = (byte)((effectiveKey >> 40) & 0xFF);
            b[6] = (byte)((effectiveKey >> 48) & 0xFF);

            Span<byte> rowTable = stackalloc byte[16];
            BuildNibblePermutation(b[0], rowTable);

            Span<byte> colSeeds = stackalloc byte[16];
            colSeeds[0] = b[0];
            colSeeds[1] = (byte)(b[0] ^ b[5]);
            colSeeds[2] = (byte)(b[1] ^ b[2]);
            colSeeds[3] = b[1];
            colSeeds[4] = (byte)(b[1] ^ b[0]);
            colSeeds[5] = (byte)(b[2] ^ b[3]);
            colSeeds[6] = b[2];
            colSeeds[7] = (byte)(b[2] ^ b[1]);
            colSeeds[8] = (byte)(b[3] ^ b[4]);
            colSeeds[9] = b[3];
            colSeeds[10] = (byte)(b[3] ^ b[2]);
            colSeeds[11] = (byte)(b[4] ^ b[5]);
            colSeeds[12] = b[4];
            colSeeds[13] = (byte)(b[4] ^ b[3]);
            colSeeds[14] = (byte)(b[5] ^ b[6]);
            colSeeds[15] = b[5];

            Span<byte> colTables = stackalloc byte[256];
            for (int r = 0; r < 16; r++)
            {
                BuildNibblePermutation(colSeeds[r], colTables.Slice(r * 16, 16));
            }

            var table = new byte[256];
            table[0] = 0x00;
            table[0xFF] = 0xFF;

            int x = 0;
            int pos = 1;
            for (int i = 0; i < 256; i++)
            {
                x = (x + 17) & 0xFF;
                int hi = x >> 4;
                int lo = x & 0x0F;
                byte mapped = (byte)((rowTable[hi] << 4) | colTables[hi * 16 + lo]);
                if (mapped != 0 && mapped != 0xFF)
                {
                    table[pos++] = mapped;
                }
            }

            return table;
        }

        public static byte[] BuildDecryptionTable(ushort cipherType, ulong keyCode = 0, ushort subKey = 0)
        {
            if (cipherType == CipherTypeNone)
            {
                var identity = new byte[256];
                for (int i = 0; i < 256; i++)
                {
                    identity[i] = (byte)i;
                }

                return identity;
            }

            if (cipherType == CipherTypeDefault)
            {
                return BuildType1Table();
            }

            if (cipherType == CipherTypeKeyed)
            {
                return BuildType56Table(keyCode, subKey);
            }

            throw new NotSupportedException($"Unsupported CRI HCA cipher type {cipherType}.");
        }

        public static byte[] BuildEncryptionTable(ushort cipherType, ulong keyCode = 0, ushort subKey = 0)
        {
            byte[] decTable = BuildDecryptionTable(cipherType, keyCode, subKey);
            return cipherType == CipherTypeNone ? decTable : InvertTable(decTable);
        }

        public static byte[] InvertTable(ReadOnlySpan<byte> table)
        {
            if (table.Length != 256)
            {
                throw new ArgumentException("Cipher table must have length 256.", nameof(table));
            }

            var inverse = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                inverse[table[i]] = (byte)i;
            }

            return inverse;
        }

        public static void ApplyTable(Span<byte> data, ReadOnlySpan<byte> table)
        {
            if (table.Length != 256)
            {
                throw new ArgumentException("Cipher table must have length 256.", nameof(table));
            }

            for (int i = 0; i < data.Length; i++)
            {
                data[i] = table[data[i]];
            }
        }

        public static void EncryptFrameInPlace(Span<byte> frame, ReadOnlySpan<byte> encryptionTable)
        {
            if (frame.Length < 4)
            {
                throw new ArgumentException("HCA frame must be at least 4 bytes.", nameof(frame));
            }

            ApplyTable(frame.Slice(0, frame.Length - 2), encryptionTable);
            ushort crc = ComputeCrc16(frame.Slice(0, frame.Length - 2));
            BinaryPrimitives.WriteUInt16BigEndian(frame.Slice(frame.Length - 2, 2), crc);
        }

        public static bool TryDecryptFrameInPlace(Span<byte> frame, ReadOnlySpan<byte> decryptionTable, out string? error)
        {
            error = null;
            if (frame.Length < 4 || frame[0] != 0xFF || frame[1] != 0xFF)
            {
                error = "CRI HCA frame does not start with 0xFFFF sync word.";
                return false;
            }

            // Standard CRI HCA computes CRC-16/IBM over encrypted frame payload [0..^2].
            if (ComputeCrc16(frame) == 0)
            {
                ApplyTable(frame.Slice(0, frame.Length - 2), decryptionTable);
                return true;
            }

            // Alternate layout where CRC-16/IBM was computed prior to byte substitution.
            ApplyTable(frame, decryptionTable);
            if (ComputeCrc16(frame) == 0)
            {
                return true;
            }

            error = "CRI HCA frame CRC16 verification failed with supplied decryption key.";
            return false;
        }

        /// <summary>
        /// Streams an encrypted HCA stream into a plain (cipherType=0) HCA stream in O(frameSize) memory,
        /// rewriting the header ciph chunk + CRC16 and decrypting each frame with CRC16 recomputation.
        /// </summary>
        public static bool TryDecryptHcaToStream(
            Stream encryptedInput,
            Stream plainOutput,
            ulong keyCode,
            ushort awbSubkey,
            out string? diagnostic,
            CancellationToken cancellationToken = default)
        {
            diagnostic = null;
            if (encryptedInput == null || !encryptedInput.CanRead || !encryptedInput.CanSeek)
            {
                diagnostic = "Input HCA stream must be readable and seekable.";
                return false;
            }

            if (plainOutput == null || !plainOutput.CanWrite)
            {
                diagnostic = "Output HCA stream must be writable.";
                return false;
            }

            if (!CriHcaInspector.TryInspect(encryptedInput, awbSubkey, out var header, out string? inspectDiag) || header == null)
            {
                diagnostic = inspectDiag ?? "Failed to inspect CRI HCA header.";
                return false;
            }

            if (!CriHcaDecoder.CanDecode(header, encryptedInput, out string? canDiag, decryptionKey: keyCode, awbSubkey: awbSubkey))
            {
                diagnostic = canDiag ?? "Encrypted HCA requires matching 64-bit key profile.";
                return false;
            }

            byte[]? decTable = BuildTableForHeader(header, keyCode, awbSubkey);
            byte[] headerBuf = ArrayPool<byte>.Shared.Rent(header.HeaderSize);
            byte[] frameBuf = ArrayPool<byte>.Shared.Rent(header.FrameSize);
            try
            {
                encryptedInput.Position = 0;
                int hdrRead = ReadExact(encryptedInput, headerBuf.AsSpan(0, header.HeaderSize));
                if (hdrRead < header.HeaderSize)
                {
                    diagnostic = "Encrypted HCA header is truncated.";
                    return false;
                }

                // Clear header masking bits and reset ciph chunk to 0 when decrypting.
                if (decTable != null)
                {
                    Span<byte> hdrSpan = headerBuf.AsSpan(0, header.HeaderSize);
                    for (int i = 0; i < 4; i++)
                    {
                        hdrSpan[i] &= 0x7F;
                    }

                    int pos = 8;
                    int limit = Math.Max(8, header.HeaderSize - 2);
                    while (pos + 4 <= limit)
                    {
                        byte c0 = (byte)(hdrSpan[pos] & 0x7F);
                        byte c1 = (byte)(hdrSpan[pos + 1] & 0x7F);
                        byte c2 = (byte)(hdrSpan[pos + 2] & 0x7F);
                        byte c3 = (byte)(hdrSpan[pos + 3] & 0x7F);
                        hdrSpan[pos] = c0;
                        hdrSpan[pos + 1] = c1;
                        hdrSpan[pos + 2] = c2;
                        hdrSpan[pos + 3] = c3;

                        if (c0 == (byte)'f' && c1 == (byte)'m' && c2 == (byte)'t')
                        {
                            pos += 16;
                        }
                        else if (c0 == (byte)'c' && c1 == (byte)'o' && c2 == (byte)'m' && c3 == (byte)'p')
                        {
                            pos += 16;
                        }
                        else if (c0 == (byte)'d' && c1 == (byte)'e' && c2 == (byte)'c')
                        {
                            pos += 12;
                        }
                        else if (c0 == (byte)'v' && c1 == (byte)'b' && c2 == (byte)'r')
                        {
                            pos += 8;
                        }
                        else if (c0 == (byte)'a' && c1 == (byte)'t' && c2 == (byte)'h')
                        {
                            pos += 6;
                        }
                        else if (c0 == (byte)'l' && c1 == (byte)'o' && c2 == (byte)'o' && c3 == (byte)'p')
                        {
                            pos += 16;
                        }
                        else if (c0 == (byte)'c' && c1 == (byte)'i' && c2 == (byte)'p' && c3 == (byte)'h' && pos + 6 <= limit)
                        {
                            BinaryPrimitives.WriteUInt16BigEndian(hdrSpan.Slice(pos + 4, 2), CipherTypeNone);
                            pos += 6;
                        }
                        else if (c0 == (byte)'r' && c1 == (byte)'v' && c2 == (byte)'a')
                        {
                            pos += 8;
                        }
                        else if (c0 == (byte)'c' && c1 == (byte)'o' && c2 == (byte)'m' && c3 == (byte)'m' && pos + 5 <= limit)
                        {
                            pos += 5 + hdrSpan[pos + 4];
                        }
                        else
                        {
                            break;
                        }
                    }

                    ushort newHdrCrc = ComputeCrc16(hdrSpan.Slice(0, header.HeaderSize - 2));
                    BinaryPrimitives.WriteUInt16BigEndian(hdrSpan.Slice(header.HeaderSize - 2, 2), newHdrCrc);
                }

                plainOutput.Write(headerBuf, 0, header.HeaderSize);

                encryptedInput.Position = header.HeaderSize;
                long availableFrames = (encryptedInput.Length - header.HeaderSize) / header.FrameSize;
                long frames = Math.Min((long)header.FrameCount, availableFrames);
                for (long f = 0; f < frames; f++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = ReadExact(encryptedInput, frameBuf.AsSpan(0, header.FrameSize));
                    if (read < header.FrameSize)
                    {
                        diagnostic = $"Encrypted HCA frame {f} is truncated.";
                        return false;
                    }

                    Span<byte> frameSpan = frameBuf.AsSpan(0, header.FrameSize);
                    if (decTable != null)
                    {
                        if (!TryDecryptFrameInPlace(frameSpan, decTable, out string? decErr))
                        {
                            diagnostic = $"Encrypted HCA frame {f}: {decErr}";
                            return false;
                        }

                        ushort plainCrc = ComputeCrc16(frameSpan.Slice(0, header.FrameSize - 2));
                        BinaryPrimitives.WriteUInt16BigEndian(frameSpan.Slice(header.FrameSize - 2, 2), plainCrc);
                    }

                    plainOutput.Write(frameSpan);
                }

                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(headerBuf);
                ArrayPool<byte>.Shared.Return(frameBuf);
            }
        }

        internal static byte[]? BuildTableForHeader(CriHcaHeader header, ulong? userKey, ushort awbSubkey)
        {
            if (!header.IsEncrypted)
            {
                return null;
            }

            if (!userKey.HasValue)
            {
                return null;
            }

            if (header.CipherType == CipherTypeDefault)
            {
                return BuildType1Table();
            }

            return BuildType56Table(userKey.Value, awbSubkey);
        }

        private static void BuildNibblePermutation(byte seed, Span<byte> output)
        {
            int mul = ((seed & 1) << 3) | 5;
            int add = (seed & 0x0E) | 1;
            byte val = (byte)(seed >> 4);
            for (int i = 0; i < 16; i++)
            {
                val = (byte)((val * mul + add) & 0x0F);
                output[i] = val;
            }
        }

        private static ushort[] BuildCrc16Table(ushort polynomial)
        {
            var table = new ushort[256];
            for (int i = 0; i < 256; i++)
            {
                ushort cur = (ushort)(i << 8);
                for (int bit = 0; bit < 8; bit++)
                {
                    bool xorFlag = (cur & 0x8000) != 0;
                    cur <<= 1;
                    if (xorFlag)
                    {
                        cur ^= polynomial;
                    }
                }

                table[i] = cur;
            }

            return table;
        }

        private static int ReadExact(Stream stream, Span<byte> destination)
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
