#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Auxiliary
{
    /// <summary>
    /// Clean-room standard XXTEA (Corrected Block TEA) + Base64 text decoder parameterized exclusively
    /// by caller-supplied 128-bit keys or <see cref="XxteaTextProfile"/> entries in
    /// <see cref="ExternalMiddlewareKeyProfileSet"/>. Uses <see cref="ArrayPool{T}"/> and
    /// <see cref="Span{T}"/> for zero retained intermediate heap buffers and fails closed on invalid
    /// Base64, wrong keys, invalid length trailers, or non-UTF-8 output.
    /// </summary>
    public static class Base64XxteaTextDecoder
    {
        private const uint Delta = 0x9E3779B9u;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Mix(uint z, uint y, uint sum, uint keyWord)
        {
            return unchecked((((z >> 5) ^ (y << 2)) + ((y >> 3) ^ (z << 4))) ^ ((sum ^ y) + (keyWord ^ z)));
        }

        /// <summary>
        /// Encrypts <paramref name="plaintext"/> with standard XXTEA using <paramref name="key16"/>.
        /// When <paramref name="includeLengthTrailer"/> is true, appends a 4-byte little-endian length word.
        /// </summary>
        public static byte[] EncryptBytes(
            ReadOnlySpan<byte> plaintext,
            ReadOnlySpan<byte> key16,
            bool includeLengthTrailer = true)
        {
            if (key16.Length != 16)
            {
                throw new ArgumentException($"XXTEA key must be exactly 16 bytes (got {key16.Length}).", nameof(key16));
            }

            if (plaintext.IsEmpty && !includeLengthTrailer)
            {
                return Array.Empty<byte>();
            }

            int dataWords = (plaintext.Length + 3) >> 2;
            if (dataWords == 0)
            {
                dataWords = 1;
            }

            int wordCount = includeLengthTrailer ? dataWords + 1 : Math.Max(2, dataWords);
            byte[] output = new byte[wordCount * 4];
            plaintext.CopyTo(output);

            if (includeLengthTrailer)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan((wordCount - 1) * 4, 4), (uint)plaintext.Length);
            }

            EncryptBlocksInPlace(output, key16);
            return output;
        }

        /// <summary>
        /// Encrypts UTF-8 text with standard XXTEA (with length trailer) and encodes as Base64.
        /// </summary>
        public static string EncryptToBase64(
            string plaintextUtf8,
            ReadOnlySpan<byte> key16,
            bool includeLengthTrailer = true)
        {
            ArgumentNullException.ThrowIfNull(plaintextUtf8);
            byte[] utf8 = Encoding.UTF8.GetBytes(plaintextUtf8);
            byte[] cipher = EncryptBytes(utf8, key16, includeLengthTrailer);
            return Convert.ToBase64String(cipher);
        }

        /// <summary>
        /// Encrypts 32-bit little-endian word blocks in place using standard XXTEA.
        /// </summary>
        public static void EncryptBlocksInPlace(Span<byte> blocks, ReadOnlySpan<byte> key16)
        {
            if (key16.Length != 16)
            {
                throw new ArgumentException($"XXTEA key must be exactly 16 bytes (got {key16.Length}).", nameof(key16));
            }

            if ((blocks.Length & 3) != 0)
            {
                throw new ArgumentException("XXTEA block buffer length must be a multiple of 4 bytes.", nameof(blocks));
            }

            int n = blocks.Length >> 2;
            if (n < 2)
            {
                return;
            }

            Span<uint> k = stackalloc uint[4];
            k[0] = BinaryPrimitives.ReadUInt32LittleEndian(key16.Slice(0, 4));
            k[1] = BinaryPrimitives.ReadUInt32LittleEndian(key16.Slice(4, 4));
            k[2] = BinaryPrimitives.ReadUInt32LittleEndian(key16.Slice(8, 4));
            k[3] = BinaryPrimitives.ReadUInt32LittleEndian(key16.Slice(12, 4));

            if (BitConverter.IsLittleEndian)
            {
                EncryptWordsInPlace(MemoryMarshal.Cast<byte, uint>(blocks), k);
            }
            else
            {
                uint[] rented = ArrayPool<uint>.Shared.Rent(n);
                try
                {
                    var words = rented.AsSpan(0, n);
                    for (int i = 0; i < n; i++)
                    {
                        words[i] = BinaryPrimitives.ReadUInt32LittleEndian(blocks.Slice(i * 4, 4));
                    }

                    EncryptWordsInPlace(words, k);

                    for (int i = 0; i < n; i++)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(blocks.Slice(i * 4, 4), words[i]);
                    }
                }
                finally
                {
                    ArrayPool<uint>.Shared.Return(rented);
                }
            }
        }

        /// <summary>
        /// Decrypts 32-bit little-endian word blocks in place using standard XXTEA and validates the
        /// optional length trailer and zero-padding tail bytes so wrong keys fail closed.
        /// </summary>
        public static bool TryDecryptBlocksInPlace(
            Span<byte> blocks,
            ReadOnlySpan<byte> key16,
            bool hasLengthTrailer,
            out int plaintextLength,
            out string? error)
        {
            plaintextLength = 0;
            error = null;

            if (key16.Length != 16)
            {
                error = $"XXTEA key must be exactly 16 bytes (got {key16.Length}).";
                return false;
            }

            if (blocks.Length < 8 || (blocks.Length & 3) != 0)
            {
                error = $"XXTEA ciphertext length ({blocks.Length} bytes) must be at least 8 bytes and a multiple of 4.";
                return false;
            }

            int n = blocks.Length >> 2;
            Span<uint> k = stackalloc uint[4];
            k[0] = BinaryPrimitives.ReadUInt32LittleEndian(key16.Slice(0, 4));
            k[1] = BinaryPrimitives.ReadUInt32LittleEndian(key16.Slice(4, 4));
            k[2] = BinaryPrimitives.ReadUInt32LittleEndian(key16.Slice(8, 4));
            k[3] = BinaryPrimitives.ReadUInt32LittleEndian(key16.Slice(12, 4));

            if (BitConverter.IsLittleEndian)
            {
                DecryptWordsInPlace(MemoryMarshal.Cast<byte, uint>(blocks), k);
            }
            else
            {
                uint[] rented = ArrayPool<uint>.Shared.Rent(n);
                try
                {
                    var words = rented.AsSpan(0, n);
                    for (int i = 0; i < n; i++)
                    {
                        words[i] = BinaryPrimitives.ReadUInt32LittleEndian(blocks.Slice(i * 4, 4));
                    }

                    DecryptWordsInPlace(words, k);

                    for (int i = 0; i < n; i++)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(blocks.Slice(i * 4, 4), words[i]);
                    }
                }
                finally
                {
                    ArrayPool<uint>.Shared.Return(rented);
                }
            }

            if (!hasLengthTrailer)
            {
                plaintextLength = blocks.Length;
                return true;
            }

            uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(blocks.Slice((n - 1) * 4, 4));
            int maxDataBytes = (n - 1) * 4;
            int minDataBytes = Math.Max(0, maxDataBytes - 3);
            if (declaredLength > (uint)maxDataBytes || (declaredLength < (uint)minDataBytes && !(n == 2 && declaredLength == 0)))
            {
                error = $"XXTEA decrypted length trailer ({declaredLength}) is outside valid range [{minDataBytes}..{maxDataBytes}] (wrong key or corrupt payload).";
                return false;
            }

            int len = (int)declaredLength;
            for (int i = len; i < maxDataBytes; i++)
            {
                if (blocks[i] != 0)
                {
                    error = "XXTEA decrypted padding bytes are non-zero (wrong key or corrupt payload).";
                    return false;
                }
            }

            plaintextLength = len;
            return true;
        }

        /// <summary>
        /// Decodes an optional Base64 envelope and decrypts XXTEA ciphertext into UTF-8 text using pooled buffers.
        /// </summary>
        public static bool TryDecode(
            ReadOnlySpan<byte> inputBytes,
            ReadOnlySpan<byte> key16,
            out string? decodedText,
            out string? error,
            bool expectBase64 = true,
            bool requireValidUtf8 = true,
            bool normalizeLineEndings = false)
        {
            decodedText = null;
            error = null;

            if (key16.Length != 16)
            {
                error = $"XXTEA key must be exactly 16 bytes (got {key16.Length}).";
                return false;
            }

            if (inputBytes.IsEmpty)
            {
                error = "Input payload is empty.";
                return false;
            }

            byte[]? rentedCipher = null;
            try
            {
                int cipherLen;
                if (expectBase64)
                {
                    if (!TryDecodeBase64ToPooledBuffer(inputBytes, out rentedCipher, out cipherLen, out error))
                    {
                        return false;
                    }
                }
                else
                {
                    rentedCipher = ArrayPool<byte>.Shared.Rent(inputBytes.Length);
                    inputBytes.CopyTo(rentedCipher);
                    cipherLen = inputBytes.Length;
                }

                Span<byte> cipherSpan = rentedCipher!.AsSpan(0, cipherLen);
                if (!TryDecryptBlocksInPlace(cipherSpan, key16, hasLengthTrailer: true, out int plainLen, out error))
                {
                    return false;
                }

                ReadOnlySpan<byte> plainSpan = cipherSpan.Slice(0, plainLen);
                if (requireValidUtf8 && !BinarySafetyClassifier.IsSafeUtf8Text(plainSpan, out string? utf8Reason))
                {
                    error = $"XXTEA decrypted bytes failed strict UTF-8 validation: {utf8Reason}";
                    return false;
                }

                string text = requireValidUtf8
                    ? BinarySafetyClassifier.DecodeStrictUtf8(plainSpan)
                    : Encoding.UTF8.GetString(plainSpan);

                if (normalizeLineEndings)
                {
                    text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
                }

                decodedText = text;
                return true;
            }
            finally
            {
                if (rentedCipher != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedCipher, clearArray: true);
                }
            }
        }

        /// <summary>
        /// Attempts to decode <paramref name="inputBytes"/> against matching <see cref="XxteaTextProfile"/> entries
        /// from <paramref name="keyProfiles"/>, failing closed when no profile validates.
        /// </summary>
        public static bool TryDecodeWithProfiles(
            ReadOnlySpan<byte> inputBytes,
            string? pathOrName,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            out string? decodedText,
            out XxteaTextProfile? matchedProfile,
            out string? error,
            bool requireValidUtf8 = true,
            bool normalizeLineEndings = false)
        {
            decodedText = null;
            matchedProfile = null;
            error = null;

            if (keyProfiles == null || keyProfiles.XxteaTextProfiles.Count == 0)
            {
                error = "No XXTEA text key profiles are configured.";
                return false;
            }

            var candidates = keyProfiles.ResolveXxteaTextProfiles(pathOrName);
            if (candidates.Count == 0)
            {
                error = $"No XXTEA key profile matches '{pathOrName ?? "<unnamed>"}'.";
                return false;
            }

            string? lastError = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                var profile = candidates[i];
                if (!profile.TryResolveKeyBytes(out byte[] keyBytes, out string? keyErr))
                {
                    lastError = keyErr;
                    continue;
                }

                if (TryDecode(
                        inputBytes,
                        keyBytes,
                        out decodedText,
                        out string? decErr,
                        expectBase64: profile.ExpectBase64,
                        requireValidUtf8: requireValidUtf8,
                        normalizeLineEndings: normalizeLineEndings))
                {
                    matchedProfile = profile;
                    return true;
                }

                lastError = decErr;
            }

            error = lastError ?? $"Failed to decode XXTEA payload with {candidates.Count} configured profile(s).";
            return false;
        }

        /// <summary>
        /// Streams XXTEA payload bytes from <paramref name="input"/>, decrypts using pooled scratch memory,
        /// and writes raw decrypted UTF-8 bytes directly to <paramref name="outputUtf8"/>.
        /// </summary>
        public static bool TryDecodeStream(
            Stream input,
            Stream outputUtf8,
            ReadOnlySpan<byte> key16,
            out string? error,
            bool expectBase64 = true,
            bool requireValidUtf8 = true,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(outputUtf8);
            limits ??= ExternalResourceLimits.Default;
            error = null;

            if (key16.Length != 16)
            {
                error = $"XXTEA key must be exactly 16 bytes (got {key16.Length}).";
                return false;
            }

            byte[]? rentedInput = null;
            byte[]? rentedCipher = null;
            try
            {
                int inputLen;
                if (input.CanSeek)
                {
                    long remaining = input.Length - input.Position;
                    if (remaining <= 0)
                    {
                        error = "Input stream is empty.";
                        return false;
                    }

                    if (remaining > int.MaxValue || (limits.MaxContainerSizeBytes > 0 && remaining > limits.MaxContainerSizeBytes))
                    {
                        error = $"Input stream size ({remaining} bytes) exceeds container size limit.";
                        return false;
                    }

                    inputLen = (int)remaining;
                    rentedInput = ArrayPool<byte>.Shared.Rent(inputLen);
                    int read = 0;
                    while (read < inputLen)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int n = input.Read(rentedInput, read, inputLen - read);
                        if (n <= 0)
                        {
                            break;
                        }

                        read += n;
                    }

                    inputLen = read;
                }
                else
                {
                    using var ms = new MemoryStream();
                    byte[] copyBuf = ArrayPool<byte>.Shared.Rent(65536);
                    try
                    {
                        long total = 0;
                        int n;
                        while ((n = input.Read(copyBuf, 0, copyBuf.Length)) > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            total += n;
                            if (total > int.MaxValue || (limits.MaxContainerSizeBytes > 0 && total > limits.MaxContainerSizeBytes))
                            {
                                error = $"Input stream size ({total} bytes) exceeds container size limit.";
                                return false;
                            }

                            ms.Write(copyBuf, 0, n);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(copyBuf);
                    }

                    inputLen = (int)ms.Length;
                    if (inputLen == 0)
                    {
                        error = "Input stream is empty.";
                        return false;
                    }

                    rentedInput = ArrayPool<byte>.Shared.Rent(inputLen);
                    Buffer.BlockCopy(ms.GetBuffer(), 0, rentedInput, 0, inputLen);
                }

                ReadOnlySpan<byte> rawInput = rentedInput.AsSpan(0, inputLen);
                int cipherLen;
                Span<byte> cipherSpan;
                if (expectBase64)
                {
                    if (!TryDecodeBase64ToPooledBuffer(rawInput, out rentedCipher, out cipherLen, out error))
                    {
                        return false;
                    }

                    cipherSpan = rentedCipher!.AsSpan(0, cipherLen);
                }
                else
                {
                    cipherLen = inputLen;
                    cipherSpan = rentedInput.AsSpan(0, cipherLen);
                }

                if (!TryDecryptBlocksInPlace(cipherSpan, key16, hasLengthTrailer: true, out int plainLen, out error))
                {
                    return false;
                }

                ReadOnlySpan<byte> plainSpan = cipherSpan.Slice(0, plainLen);
                if (requireValidUtf8 && !BinarySafetyClassifier.IsSafeUtf8Text(plainSpan, out string? utf8Reason))
                {
                    error = $"XXTEA decrypted bytes failed strict UTF-8 validation: {utf8Reason}";
                    return false;
                }

                outputUtf8.Write(plainSpan);
                return true;
            }
            finally
            {
                if (rentedCipher != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedCipher, clearArray: true);
                }

                if (rentedInput != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedInput, clearArray: true);
                }
            }
        }

        /// <summary>
        /// Streams XXTEA payload bytes from <paramref name="input"/> and attempts decoding against
        /// matching <see cref="XxteaTextProfile"/> entries, writing validated UTF-8 bytes to
        /// <paramref name="outputUtf8"/>.
        /// </summary>
        public static bool TryDecodeStreamWithProfiles(
            Stream input,
            Stream outputUtf8,
            string? pathOrName,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            out XxteaTextProfile? matchedProfile,
            out string? error,
            bool requireValidUtf8 = true,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(outputUtf8);
            limits ??= ExternalResourceLimits.Default;
            matchedProfile = null;
            error = null;

            if (keyProfiles == null || keyProfiles.XxteaTextProfiles.Count == 0)
            {
                error = "No XXTEA text key profiles are configured.";
                return false;
            }

            var candidates = keyProfiles.ResolveXxteaTextProfiles(pathOrName);
            if (candidates.Count == 0)
            {
                error = $"No XXTEA key profile matches '{pathOrName ?? "<unnamed>"}'.";
                return false;
            }

            byte[]? rentedInput = null;
            try
            {
                if (!TryReadAllInputToPooledBuffer(input, limits, cancellationToken, out rentedInput, out int inputLen, out error))
                {
                    return false;
                }

                ReadOnlySpan<byte> rawInput = rentedInput!.AsSpan(0, inputLen);
                string? lastError = null;
                for (int i = 0; i < candidates.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var profile = candidates[i];
                    if (!profile.TryResolveKeyBytes(out byte[] keyBytes, out string? keyErr))
                    {
                        lastError = keyErr;
                        continue;
                    }

                    byte[]? rentedCipher = null;
                    try
                    {
                        int cipherLen;
                        if (profile.ExpectBase64)
                        {
                            if (!TryDecodeBase64ToPooledBuffer(rawInput, out rentedCipher, out cipherLen, out string? b64Err))
                            {
                                lastError = b64Err;
                                continue;
                            }
                        }
                        else
                        {
                            rentedCipher = ArrayPool<byte>.Shared.Rent(inputLen);
                            rawInput.CopyTo(rentedCipher);
                            cipherLen = inputLen;
                        }

                        Span<byte> cipherSpan = rentedCipher!.AsSpan(0, cipherLen);
                        if (!TryDecryptBlocksInPlace(cipherSpan, keyBytes, hasLengthTrailer: true, out int plainLen, out string? decErr))
                        {
                            lastError = decErr;
                            continue;
                        }

                        ReadOnlySpan<byte> plainSpan = cipherSpan.Slice(0, plainLen);
                        if (requireValidUtf8 && !BinarySafetyClassifier.IsSafeUtf8Text(plainSpan, out string? utf8Reason))
                        {
                            lastError = $"XXTEA decrypted bytes failed strict UTF-8 validation: {utf8Reason}";
                            continue;
                        }

                        outputUtf8.Write(plainSpan);
                        matchedProfile = profile;
                        return true;
                    }
                    finally
                    {
                        if (rentedCipher != null)
                        {
                            ArrayPool<byte>.Shared.Return(rentedCipher, clearArray: true);
                        }
                    }
                }

                error = lastError ?? $"Failed to decode XXTEA stream with {candidates.Count} configured profile(s).";
                return false;
            }
            finally
            {
                if (rentedInput != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedInput, clearArray: true);
                }
            }
        }

        private static bool TryReadAllInputToPooledBuffer(
            Stream input,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken,
            out byte[]? rentedInput,
            out int inputLen,
            out string? error)
        {
            rentedInput = null;
            inputLen = 0;
            error = null;

            if (input.CanSeek)
            {
                long remaining = input.Length - input.Position;
                if (remaining <= 0)
                {
                    error = "Input stream is empty.";
                    return false;
                }

                if (remaining > int.MaxValue || (limits.MaxContainerSizeBytes > 0 && remaining > limits.MaxContainerSizeBytes))
                {
                    error = $"Input stream size ({remaining} bytes) exceeds container size limit.";
                    return false;
                }

                int len = (int)remaining;
                byte[] rented = ArrayPool<byte>.Shared.Rent(len);
                int read = 0;
                while (read < len)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int n = input.Read(rented, read, len - read);
                    if (n <= 0)
                    {
                        break;
                    }

                    read += n;
                }

                if (read == 0)
                {
                    ArrayPool<byte>.Shared.Return(rented, clearArray: true);
                    error = "Input stream is empty.";
                    return false;
                }

                rentedInput = rented;
                inputLen = read;
                return true;
            }

            using var ms = new MemoryStream();
            byte[] copyBuf = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                long total = 0;
                int n;
                while ((n = input.Read(copyBuf, 0, copyBuf.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    total += n;
                    if (total > int.MaxValue || (limits.MaxContainerSizeBytes > 0 && total > limits.MaxContainerSizeBytes))
                    {
                        error = $"Input stream size ({total} bytes) exceeds container size limit.";
                        return false;
                    }

                    ms.Write(copyBuf, 0, n);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copyBuf, clearArray: true);
            }

            if (ms.Length == 0)
            {
                error = "Input stream is empty.";
                return false;
            }

            int totalLen = (int)ms.Length;
            rentedInput = ArrayPool<byte>.Shared.Rent(totalLen);
            Buffer.BlockCopy(ms.GetBuffer(), 0, rentedInput, 0, totalLen);
            inputLen = totalLen;
            return true;
        }

        private static bool TryDecodeBase64ToPooledBuffer(
            ReadOnlySpan<byte> input,
            out byte[]? decodedBuffer,
            out int decodedLength,
            out string? error)
        {
            decodedBuffer = null;
            decodedLength = 0;
            error = null;

            // Strip optional UTF-8 BOM
            if (input.Length >= 3 && input[0] == 0xEF && input[1] == 0xBB && input[2] == 0xBF)
            {
                input = input.Slice(3);
            }

            byte[] cleaned = ArrayPool<byte>.Shared.Rent(Math.Max(1, input.Length));
            try
            {
                int cleanLen = 0;
                for (int i = 0; i < input.Length; i++)
                {
                    byte b = input[i];
                    if (b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n')
                    {
                        continue;
                    }

                    cleaned[cleanLen++] = b;
                }

                if (cleanLen == 0 || (cleanLen & 3) != 0)
                {
                    error = $"Base64 input length ({cleanLen}) is empty or not a multiple of 4.";
                    return false;
                }

                int maxOut = Base64.GetMaxDecodedFromUtf8Length(cleanLen);
                byte[] output = ArrayPool<byte>.Shared.Rent(Math.Max(1, maxOut));
                OperationStatus status = Base64.DecodeFromUtf8(
                    cleaned.AsSpan(0, cleanLen),
                    output.AsSpan(0, maxOut),
                    out int consumed,
                    out int written,
                    isFinalBlock: true);

                if (status != OperationStatus.Done || consumed != cleanLen)
                {
                    ArrayPool<byte>.Shared.Return(output, clearArray: true);
                    error = "Input is not valid Base64.";
                    return false;
                }

                decodedBuffer = output;
                decodedLength = written;
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(cleaned, clearArray: true);
            }
        }

        private static void EncryptWordsInPlace(Span<uint> v, ReadOnlySpan<uint> k)
        {
            int n = v.Length;
            int rounds = 6 + 52 / n;
            uint sum = 0;
            uint z = v[n - 1];

            for (int r = 0; r < rounds; r++)
            {
                sum = unchecked(sum + Delta);
                int e = (int)((sum >> 2) & 3u);
                for (int p = 0; p < n - 1; p++)
                {
                    uint y = v[p + 1];
                    v[p] = unchecked(v[p] + Mix(z, y, sum, k[(p & 3) ^ e]));
                    z = v[p];
                }

                uint yLast = v[0];
                v[n - 1] = unchecked(v[n - 1] + Mix(z, yLast, sum, k[((n - 1) & 3) ^ e]));
                z = v[n - 1];
            }
        }

        private static void DecryptWordsInPlace(Span<uint> v, ReadOnlySpan<uint> k)
        {
            int n = v.Length;
            int rounds = 6 + 52 / n;
            uint sum = unchecked((uint)rounds * Delta);
            uint y = v[0];

            while (sum != 0)
            {
                int e = (int)((sum >> 2) & 3u);
                for (int p = n - 1; p > 0; p--)
                {
                    uint z = v[p - 1];
                    v[p] = unchecked(v[p] - Mix(z, y, sum, k[(p & 3) ^ e]));
                    y = v[p];
                }

                uint zFirst = v[n - 1];
                v[0] = unchecked(v[0] - Mix(zFirst, y, sum, k[e]));
                y = v[0];
                sum = unchecked(sum - Delta);
            }
        }
    }
}
