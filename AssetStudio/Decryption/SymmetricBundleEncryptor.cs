#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AssetStudio
{
    /// <summary>
    /// Re-encrypts plaintext UnityFS bundles using any reversible declarative <see cref="DecryptionProfile"/>
    /// so that passing the encrypted output back through <see cref="DeclarativeProfileTransformProvider"/>
    /// reproduces the exact plaintext byte-for-byte.
    /// </summary>
    public static class SymmetricBundleEncryptor
    {
        private const int AesBlockSize = 16;
        private const int ChaChaNonceSize = 12;
        private const int ChaChaBlockSize = 64;
        private const int Block512HeaderSize = 26;
        private const int Block512ChunkSize = 512;
        private const int StreamingChunkSize = 128 * 1024;

        public static bool CanEncrypt(DecryptionProfile profile, out string? unsupportedReason)
        {
            unsupportedReason = null;
            if (profile == null)
            {
                unsupportedReason = "Decryption profile is null.";
                return false;
            }

            if (profile.SkipBytes < 0 || profile.SkipBytes > int.MaxValue)
            {
                unsupportedReason = $"Unsupported SkipBytes value ({profile.SkipBytes}).";
                return false;
            }

            if (profile.RangeStart < 0 || profile.RangeStart > int.MaxValue)
            {
                unsupportedReason = $"Unsupported RangeStart value ({profile.RangeStart}).";
                return false;
            }

            if (!profile.Validate(out string? validationError))
            {
                unsupportedReason = validationError ?? "Decryption profile validation failed.";
                return false;
            }

            StreamCipherAlgorithm algo;
            try
            {
                algo = profile.ResolveAlgorithm();
            }
            catch (Exception ex)
            {
                unsupportedReason = ex.Message;
                return false;
            }

            if (algo is not (StreamCipherAlgorithm.None
                or StreamCipherAlgorithm.Xor
                or StreamCipherAlgorithm.AesCbc
                or StreamCipherAlgorithm.AesEcb
                or StreamCipherAlgorithm.AesCtr
                or StreamCipherAlgorithm.ChaCha20
                or StreamCipherAlgorithm.RijndaelCbc
                or StreamCipherAlgorithm.Block512))
            {
                unsupportedReason = $"Unsupported stream cipher algorithm '{algo}'.";
                return false;
            }

            if (!profile.IvFromStreamPrefix && !string.IsNullOrWhiteSpace(profile.IvFromFileNameHash))
            {
                string mode = profile.IvFromFileNameHash!.Trim().ToLowerInvariant();
                if (mode is not ("md5" or "sha256" or "sha-256"))
                {
                    unsupportedReason = $"Unsupported IvFromFileNameHash mode '{profile.IvFromFileNameHash}'.";
                    return false;
                }

                if (algo == StreamCipherAlgorithm.RijndaelCbc)
                {
                    int blockSize = DeclarativeProfileTransformProvider.ResolveBlockSizeBits(profile) / 8;
                    if (blockSize != 16)
                    {
                        unsupportedReason = $"Filename-hash IV derivation produces 16 bytes, which does not match Rijndael block size ({blockSize} bytes).";
                        return false;
                    }
                }
            }

            return true;
        }

        public static bool TryEncrypt(
            byte[] plaintext,
            DecryptionProfile profile,
            string targetFilePath,
            ReadOnlySpan<byte> originalEncryptedPrefix,
            out byte[] encryptedBytes,
            out string? error)
        {
            encryptedBytes = Array.Empty<byte>();
            error = null;

            if (plaintext == null)
            {
                error = "Plaintext buffer cannot be null.";
                return false;
            }

            if (!CanEncrypt(profile, out string? unsupportedReason))
            {
                error = unsupportedReason;
                return false;
            }

            StreamCipherAlgorithm algo = profile.ResolveAlgorithm();
            string fileName = string.IsNullOrEmpty(targetFilePath) ? string.Empty : Path.GetFileName(targetFilePath);
            string fileToken = ResolveFileToken(profile, fileName);

            if (algo == StreamCipherAlgorithm.Block512)
            {
                return TryEncryptBlock512(plaintext, profile, targetFilePath, originalEncryptedPrefix, out encryptedBytes, out error);
            }

            int skipBytes = checked((int)Math.Max(0L, profile.SkipBytes));
            byte[] skipPrefix = BuildSkipPrefix(profile, skipBytes, originalEncryptedPrefix);

            if (algo == StreamCipherAlgorithm.None)
            {
                var skippedOutput = new byte[skipBytes + plaintext.Length];
                if (skipBytes > 0)
                {
                    Buffer.BlockCopy(skipPrefix, 0, skippedOutput, 0, skipBytes);
                }
                Buffer.BlockCopy(plaintext, 0, skippedOutput, skipBytes, plaintext.Length);
                encryptedBytes = skippedOutput;
                return true;
            }

            byte[]? keyBytes = DeclarativeProfileTransformProvider.TryResolveKeyBytes(profile, algo, out string? keyError, fileToken);
            if (keyBytes == null || keyBytes.Length == 0)
            {
                error = keyError ?? "Unable to resolve encryption key bytes from profile.";
                return false;
            }

            if (algo == StreamCipherAlgorithm.Xor)
            {
                return TryEncryptXor(plaintext, profile, keyBytes, skipPrefix, out encryptedBytes, out error);
            }

            if (!TryResolveIvOrNonce(
                profile,
                algo,
                fileToken,
                skipBytes,
                originalEncryptedPrefix,
                out byte[] ivOrNonce,
                out byte[]? ivPrefixToWrite,
                out string? ivError))
            {
                error = ivError;
                return false;
            }

            bool pkcs7 = string.Equals(profile.Padding?.Trim(), "pkcs7", StringComparison.OrdinalIgnoreCase);

            if (algo == StreamCipherAlgorithm.RijndaelCbc)
            {
                return TryEncryptRijndaelCbc(
                    plaintext,
                    profile,
                    keyBytes,
                    ivOrNonce,
                    pkcs7,
                    skipPrefix,
                    ivPrefixToWrite,
                    out encryptedBytes,
                    out error);
            }

            if (algo is StreamCipherAlgorithm.AesCbc or StreamCipherAlgorithm.AesEcb)
            {
                return TryEncryptAesBlock(
                    plaintext,
                    profile,
                    algo,
                    keyBytes,
                    ivOrNonce,
                    pkcs7,
                    skipPrefix,
                    ivPrefixToWrite,
                    out encryptedBytes,
                    out error);
            }

            if (algo == StreamCipherAlgorithm.AesCtr)
            {
                return TryEncryptAesCtr(
                    plaintext,
                    profile,
                    keyBytes,
                    ivOrNonce,
                    skipPrefix,
                    ivPrefixToWrite,
                    out encryptedBytes,
                    out error);
            }

            if (algo == StreamCipherAlgorithm.ChaCha20)
            {
                return TryEncryptChaCha20(
                    plaintext,
                    profile,
                    keyBytes,
                    ivOrNonce,
                    skipPrefix,
                    ivPrefixToWrite,
                    out encryptedBytes,
                    out error);
            }

            error = $"Unsupported encryption algorithm '{algo}'.";
            return false;
        }

        public static bool TryEncryptStream(
            Stream plaintext,
            Stream destination,
            DecryptionProfile profile,
            string targetFilePath,
            ReadOnlySpan<byte> originalEncryptedPrefix,
            out long bytesWritten,
            out string? error,
            CancellationToken cancellationToken = default)
        {
            bytesWritten = 0;
            error = null;

            if (plaintext == null)
            {
                error = "Plaintext stream cannot be null.";
                return false;
            }

            if (destination == null)
            {
                error = "Destination stream cannot be null.";
                return false;
            }

            if (!plaintext.CanRead)
            {
                error = "Plaintext stream must be readable.";
                return false;
            }

            if (!plaintext.CanSeek)
            {
                error = "Plaintext stream must be seekable.";
                return false;
            }

            if (!destination.CanWrite)
            {
                error = "Destination stream must be writable.";
                return false;
            }

            if (!CanEncrypt(profile, out string? unsupportedReason))
            {
                error = unsupportedReason;
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            long plaintextLength = checked(plaintext.Length - plaintext.Position);
            if (plaintextLength < 0)
            {
                error = "Plaintext stream position exceeds stream length.";
                return false;
            }

            StreamCipherAlgorithm algo = profile.ResolveAlgorithm();
            string fileName = string.IsNullOrEmpty(targetFilePath) ? string.Empty : Path.GetFileName(targetFilePath);
            string fileToken = ResolveFileToken(profile, fileName);

            if (algo == StreamCipherAlgorithm.Block512)
            {
                return TryEncryptBlock512Stream(
                    plaintext,
                    plaintextLength,
                    destination,
                    profile,
                    targetFilePath,
                    originalEncryptedPrefix,
                    out bytesWritten,
                    out error,
                    cancellationToken);
            }

            int skipBytes = checked((int)Math.Max(0L, profile.SkipBytes));
            byte[] skipPrefix = BuildSkipPrefix(profile, skipBytes, originalEncryptedPrefix);

            if (algo == StreamCipherAlgorithm.None)
            {
                if (skipPrefix.Length > 0)
                {
                    destination.Write(skipPrefix);
                }

                byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingChunkSize);
                try
                {
                    long remaining = plaintextLength;
                    while (remaining > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int toRead = (int)Math.Min(StreamingChunkSize, remaining);
                        ReadExactFromStream(plaintext, buffer.AsSpan(0, toRead), cancellationToken);
                        destination.Write(buffer, 0, toRead);
                        remaining -= toRead;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                bytesWritten = checked(skipPrefix.Length + plaintextLength);
                return true;
            }

            byte[]? keyBytes = DeclarativeProfileTransformProvider.TryResolveKeyBytes(profile, algo, out string? keyError, fileToken);
            if (keyBytes == null || keyBytes.Length == 0)
            {
                error = keyError ?? "Unable to resolve encryption key bytes from profile.";
                return false;
            }

            if (algo == StreamCipherAlgorithm.Xor)
            {
                return TryEncryptXorStream(
                    plaintext,
                    plaintextLength,
                    destination,
                    profile,
                    keyBytes,
                    skipPrefix,
                    out bytesWritten,
                    out error,
                    cancellationToken);
            }

            if (!TryResolveIvOrNonce(
                profile,
                algo,
                fileToken,
                skipBytes,
                originalEncryptedPrefix,
                out byte[] ivOrNonce,
                out byte[]? ivPrefixToWrite,
                out string? ivError))
            {
                error = ivError;
                return false;
            }

            bool pkcs7 = string.Equals(profile.Padding?.Trim(), "pkcs7", StringComparison.OrdinalIgnoreCase);

            if (algo == StreamCipherAlgorithm.RijndaelCbc)
            {
                return TryEncryptRijndaelCbcStream(
                    plaintext,
                    plaintextLength,
                    destination,
                    profile,
                    keyBytes,
                    ivOrNonce,
                    pkcs7,
                    skipPrefix,
                    ivPrefixToWrite,
                    out bytesWritten,
                    out error,
                    cancellationToken);
            }

            if (algo is StreamCipherAlgorithm.AesCbc or StreamCipherAlgorithm.AesEcb)
            {
                return TryEncryptAesBlockStream(
                    plaintext,
                    plaintextLength,
                    destination,
                    profile,
                    algo,
                    keyBytes,
                    ivOrNonce,
                    pkcs7,
                    skipPrefix,
                    ivPrefixToWrite,
                    out bytesWritten,
                    out error,
                    cancellationToken);
            }

            if (algo == StreamCipherAlgorithm.AesCtr)
            {
                return TryEncryptAesCtrStream(
                    plaintext,
                    plaintextLength,
                    destination,
                    profile,
                    keyBytes,
                    ivOrNonce,
                    skipPrefix,
                    ivPrefixToWrite,
                    out bytesWritten,
                    out error,
                    cancellationToken);
            }

            if (algo == StreamCipherAlgorithm.ChaCha20)
            {
                return TryEncryptChaCha20Stream(
                    plaintext,
                    plaintextLength,
                    destination,
                    profile,
                    keyBytes,
                    ivOrNonce,
                    skipPrefix,
                    ivPrefixToWrite,
                    out bytesWritten,
                    out error,
                    cancellationToken);
            }

            error = $"Unsupported encryption algorithm '{algo}'.";
            return false;
        }

        private static bool TryEncryptBlock512Stream(
            Stream plaintext,
            long plaintextLength,
            Stream destination,
            DecryptionProfile profile,
            string targetFilePath,
            ReadOnlySpan<byte> originalEncryptedPrefix,
            out long bytesWritten,
            out string? error,
            CancellationToken cancellationToken)
        {
            bytesWritten = 0;
            error = null;

            string? token = !string.IsNullOrWhiteSpace(profile.Block512Token)
                ? profile.Block512Token!.Trim()
                : (!string.IsNullOrEmpty(profile.KeyUtf8)
                    ? profile.KeyUtf8
                    : DecryptionHelper.TryResolveBlock512Token(targetFilePath, profile.CatalogPath));

            if (string.IsNullOrWhiteSpace(token))
            {
                error = "Unable to resolve Block512 stream token for encryption.";
                return false;
            }

            byte[] header = new byte[Block512HeaderSize];
            if (originalEncryptedPrefix.Length >= Block512HeaderSize)
            {
                originalEncryptedPrefix.Slice(0, Block512HeaderSize).CopyTo(header);
            }
            else if (originalEncryptedPrefix.IsEmpty)
            {
                DecryptionHelper.EncryptionMagicBytes.CopyTo(header);
            }
            else
            {
                error = $"Original Block512 prefix must be at least {Block512HeaderSize} bytes (got {originalEncryptedPrefix.Length}).";
                return false;
            }

            destination.Write(header);

            var keyGen = new Block512KeyGenerator(token);
            byte[] keyBlock = new byte[Block512ChunkSize];
            byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingChunkSize);
            try
            {
                long offset = 0;
                long remaining = plaintextLength;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int chunkLen = (int)Math.Min(StreamingChunkSize, remaining);
                    ReadExactFromStream(plaintext, buffer.AsSpan(0, chunkLen), cancellationToken);

                    int local = 0;
                    while (local < chunkLen)
                    {
                        uint blockIndex = checked((uint)((offset + local) / Block512ChunkSize));
                        keyGen.FillKey(blockIndex, keyBlock);
                        int count = Math.Min(Block512ChunkSize, chunkLen - local);
                        UnityHeaderProbe.XorBytes(buffer, local, keyBlock, 0, count);
                        local += count;
                    }

                    destination.Write(buffer, 0, chunkLen);
                    offset += chunkLen;
                    remaining -= chunkLen;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            bytesWritten = checked(Block512HeaderSize + plaintextLength);
            return true;
        }

        private static bool TryEncryptXorStream(
            Stream plaintext,
            long plaintextLength,
            Stream destination,
            DecryptionProfile profile,
            byte[] keyBytes,
            byte[] skipPrefix,
            out long bytesWritten,
            out string? error,
            CancellationToken cancellationToken)
        {
            bytesWritten = 0;
            error = null;

            if (!TryCreateHeaderMask(profile, keyBytes, plaintextLength, out byte[]? headerMask, out error))
            {
                return false;
            }

            if (skipPrefix.Length > 0)
            {
                destination.Write(skipPrefix);
            }

            long rangeStart = Math.Max(0L, profile.RangeStart);
            long xorStart = Math.Min(rangeStart, plaintextLength);
            long xorEnd = profile.RangeLength < 0
                ? plaintextLength
                : Math.Min(plaintextLength, rangeStart + profile.RangeLength);

            byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingChunkSize);
            try
            {
                long pos = 0;
                while (pos < plaintextLength)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int chunkLen = (int)Math.Min(StreamingChunkSize, plaintextLength - pos);
                    Span<byte> span = buffer.AsSpan(0, chunkLen);
                    ReadExactFromStream(plaintext, span, cancellationToken);
                    ApplyHeaderMask(span, pos, headerMask);

                    long ovStart = Math.Max(pos, xorStart);
                    long ovEnd = Math.Min(pos + chunkLen, xorEnd);
                    if (ovEnd > ovStart)
                    {
                        UnityHeaderProbe.XorBytesRepeating(
                            span.Slice((int)(ovStart - pos), (int)(ovEnd - ovStart)),
                            ovStart - xorStart,
                            keyBytes);
                    }

                    destination.Write(span);
                    pos += chunkLen;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            bytesWritten = checked(skipPrefix.Length + plaintextLength);
            return true;
        }

        private static bool TryEncryptAesBlockStream(
            Stream plaintext,
            long plaintextLength,
            Stream destination,
            DecryptionProfile profile,
            StreamCipherAlgorithm algo,
            byte[] keyBytes,
            byte[] ivOrNonce,
            bool pkcs7,
            byte[] skipPrefix,
            byte[]? ivPrefixToWrite,
            out long bytesWritten,
            out string? error,
            CancellationToken cancellationToken)
        {
            bytesWritten = 0;
            error = null;

            long rangeStart = Math.Min(Math.Max(0L, profile.RangeStart), plaintextLength);
            long tailLen = plaintextLength - rangeStart;
            int candidatePad = (int)(AesBlockSize - (tailLen % AesBlockSize));

            bool applyPkcs7 = pkcs7 && (profile.RangeLength < 0 || rangeStart + profile.RangeLength >= plaintextLength + candidatePad);
            long cipherLength = applyPkcs7 ? checked(plaintextLength + candidatePad) : plaintextLength;

            if (!TryCreateHeaderMask(profile, keyBytes, cipherLength, out byte[]? headerMask, out error))
            {
                return false;
            }

            WritePrefixes(destination, skipPrefix, ivPrefixToWrite);

            using var aes = Aes.Create();
            aes.KeySize = keyBytes.Length * 8;
            aes.Key = keyBytes;

            byte[] plainBuf = ArrayPool<byte>.Shared.Rent(StreamingChunkSize + AesBlockSize);
            byte[] cipherBuf = ArrayPool<byte>.Shared.Rent(StreamingChunkSize + AesBlockSize);
            try
            {
                CopyPlainWithHeaderMask(plaintext, destination, 0, rangeStart, headerMask, plainBuf, cancellationToken);

                Span<byte> currentIv = stackalloc byte[AesBlockSize];
                if (algo == StreamCipherAlgorithm.AesCbc)
                {
                    ivOrNonce.AsSpan(0, AesBlockSize).CopyTo(currentIv);
                }

                if (applyPkcs7)
                {
                    if (tailLen == 0)
                    {
                        plainBuf.AsSpan(0, candidatePad).Fill((byte)candidatePad);
                        EncryptAesChunk(aes, algo, plainBuf.AsSpan(0, candidatePad), cipherBuf.AsSpan(0, candidatePad), currentIv);
                        destination.Write(cipherBuf, 0, candidatePad);
                    }
                    else
                    {
                        long pos = rangeStart;
                        long remaining = tailLen;
                        while (remaining > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int toRead = (int)Math.Min(StreamingChunkSize, remaining);
                            ReadExactFromStream(plaintext, plainBuf.AsSpan(0, toRead), cancellationToken);
                            ApplyHeaderMask(plainBuf.AsSpan(0, toRead), pos, headerMask);
                            pos += toRead;
                            remaining -= toRead;

                            int encLen = toRead;
                            if (remaining == 0)
                            {
                                plainBuf.AsSpan(toRead, candidatePad).Fill((byte)candidatePad);
                                encLen += candidatePad;
                            }

                            EncryptAesChunk(aes, algo, plainBuf.AsSpan(0, encLen), cipherBuf.AsSpan(0, encLen), currentIv);
                            destination.Write(cipherBuf, 0, encLen);
                        }
                    }
                }
                else
                {
                    long rangeEnd = profile.RangeLength < 0
                        ? plaintextLength
                        : Math.Min(plaintextLength, rangeStart + profile.RangeLength);
                    long rangeBytes = Math.Max(0L, rangeEnd - rangeStart);
                    long fullBlockBytes = (rangeBytes / AesBlockSize) * AesBlockSize;

                    long pos = rangeStart;
                    long remaining = fullBlockBytes;
                    while (remaining > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int toRead = (int)Math.Min(StreamingChunkSize, remaining);
                        ReadExactFromStream(plaintext, plainBuf.AsSpan(0, toRead), cancellationToken);
                        ApplyHeaderMask(plainBuf.AsSpan(0, toRead), pos, headerMask);
                        EncryptAesChunk(aes, algo, plainBuf.AsSpan(0, toRead), cipherBuf.AsSpan(0, toRead), currentIv);
                        destination.Write(cipherBuf, 0, toRead);
                        pos += toRead;
                        remaining -= toRead;
                    }

                    long afterFullBlocks = rangeStart + fullBlockBytes;
                    if (afterFullBlocks < plaintextLength)
                    {
                        CopyPlainWithHeaderMask(plaintext, destination, afterFullBlocks, plaintextLength - afterFullBlocks, headerMask, plainBuf, cancellationToken);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(plainBuf);
                ArrayPool<byte>.Shared.Return(cipherBuf);
            }

            bytesWritten = checked(skipPrefix.Length + (ivPrefixToWrite?.Length ?? 0) + cipherLength);
            return true;
        }

        private static void EncryptAesChunk(
            Aes aes,
            StreamCipherAlgorithm algo,
            ReadOnlySpan<byte> plain,
            Span<byte> cipher,
            Span<byte> currentIv)
        {
            if (algo == StreamCipherAlgorithm.AesCbc)
            {
                aes.EncryptCbc(plain, currentIv, cipher, PaddingMode.None);
                cipher.Slice(cipher.Length - AesBlockSize, AesBlockSize).CopyTo(currentIv);
            }
            else
            {
                aes.EncryptEcb(plain, cipher, PaddingMode.None);
            }
        }

        private static bool TryEncryptAesCtrStream(
            Stream plaintext,
            long plaintextLength,
            Stream destination,
            DecryptionProfile profile,
            byte[] keyBytes,
            byte[] ivOrNonce,
            byte[] skipPrefix,
            byte[]? ivPrefixToWrite,
            out long bytesWritten,
            out string? error,
            CancellationToken cancellationToken)
        {
            bytesWritten = 0;
            error = null;

            if (!TryCreateHeaderMask(profile, keyBytes, plaintextLength, out byte[]? headerMask, out error))
            {
                return false;
            }

            WritePrefixes(destination, skipPrefix, ivPrefixToWrite);

            long rangeStart = Math.Min(Math.Max(0L, profile.RangeStart), plaintextLength);
            long rangeEnd = profile.RangeLength < 0
                ? plaintextLength
                : Math.Min(plaintextLength, rangeStart + profile.RangeLength);

            byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingChunkSize);
            try
            {
                CopyPlainWithHeaderMask(plaintext, destination, 0, rangeStart, headerMask, buffer, cancellationToken);

                if (rangeEnd > rangeStart)
                {
                    using var aes = Aes.Create();
                    aes.KeySize = keyBytes.Length * 8;
                    aes.Key = keyBytes;

                    Span<byte> ctrBlock = stackalloc byte[AesBlockSize];
                    Span<byte> keystream = stackalloc byte[AesBlockSize];
                    long total = rangeEnd - rangeStart;
                    long processed = 0;

                    while (processed < total)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int chunkLen = (int)Math.Min(StreamingChunkSize, total - processed);
                        Span<byte> span = buffer.AsSpan(0, chunkLen);
                        ReadExactFromStream(plaintext, span, cancellationToken);
                        ApplyHeaderMask(span, rangeStart + processed, headerMask);

                        int local = 0;
                        while (local < chunkLen)
                        {
                            long blockIndex = (processed + local) / AesBlockSize;
                            BuildAesCounterBlock(ivOrNonce, blockIndex, profile.CounterStart, profile.CounterLittleEndian, ctrBlock);
                            aes.EncryptEcb(ctrBlock, keystream, PaddingMode.None);

                            int count = Math.Min(AesBlockSize, chunkLen - local);
                            for (int i = 0; i < count; i++)
                            {
                                span[local + i] ^= keystream[i];
                            }
                            local += count;
                        }

                        destination.Write(span);
                        processed += chunkLen;
                    }
                }

                if (rangeEnd < plaintextLength)
                {
                    CopyPlainWithHeaderMask(plaintext, destination, rangeEnd, plaintextLength - rangeEnd, headerMask, buffer, cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            bytesWritten = checked(skipPrefix.Length + (ivPrefixToWrite?.Length ?? 0) + plaintextLength);
            return true;
        }

        private static bool TryEncryptChaCha20Stream(
            Stream plaintext,
            long plaintextLength,
            Stream destination,
            DecryptionProfile profile,
            byte[] keyBytes,
            byte[] nonce12,
            byte[] skipPrefix,
            byte[]? ivPrefixToWrite,
            out long bytesWritten,
            out string? error,
            CancellationToken cancellationToken)
        {
            bytesWritten = 0;
            error = null;

            if (!TryCreateHeaderMask(profile, keyBytes, plaintextLength, out byte[]? headerMask, out error))
            {
                return false;
            }

            WritePrefixes(destination, skipPrefix, ivPrefixToWrite);

            long rangeStart = Math.Min(Math.Max(0L, profile.RangeStart), plaintextLength);
            long rangeEnd = profile.RangeLength < 0
                ? plaintextLength
                : Math.Min(plaintextLength, rangeStart + profile.RangeLength);

            byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingChunkSize);
            try
            {
                CopyPlainWithHeaderMask(plaintext, destination, 0, rangeStart, headerMask, buffer, cancellationToken);

                if (rangeEnd > rangeStart)
                {
                    Span<byte> keystream = stackalloc byte[ChaChaBlockSize];
                    long total = rangeEnd - rangeStart;
                    long processed = 0;

                    while (processed < total)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int chunkLen = (int)Math.Min(StreamingChunkSize, total - processed);
                        Span<byte> span = buffer.AsSpan(0, chunkLen);
                        ReadExactFromStream(plaintext, span, cancellationToken);
                        ApplyHeaderMask(span, rangeStart + processed, headerMask);

                        int local = 0;
                        while (local < chunkLen)
                        {
                            uint blockCounter = unchecked(profile.CounterStart + (uint)((processed + local) / ChaChaBlockSize));
                            CipherTransformStream.GenerateChaCha20Block(keyBytes, nonce12, blockCounter, keystream);

                            int count = Math.Min(ChaChaBlockSize, chunkLen - local);
                            for (int i = 0; i < count; i++)
                            {
                                span[local + i] ^= keystream[i];
                            }
                            local += count;
                        }

                        destination.Write(span);
                        processed += chunkLen;
                    }
                }

                if (rangeEnd < plaintextLength)
                {
                    CopyPlainWithHeaderMask(plaintext, destination, rangeEnd, plaintextLength - rangeEnd, headerMask, buffer, cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            bytesWritten = checked(skipPrefix.Length + (ivPrefixToWrite?.Length ?? 0) + plaintextLength);
            return true;
        }

        private static bool TryEncryptRijndaelCbcStream(
            Stream plaintext,
            long plaintextLength,
            Stream destination,
            DecryptionProfile profile,
            byte[] keyBytes,
            byte[] iv,
            bool pkcs7,
            byte[] skipPrefix,
            byte[]? ivPrefixToWrite,
            out long bytesWritten,
            out string? error,
            CancellationToken cancellationToken)
        {
            bytesWritten = 0;
            error = null;

            int blockSizeBits = DeclarativeProfileTransformProvider.ResolveBlockSizeBits(profile);
            int blockSize = blockSizeBits / 8;

            int pad = pkcs7 ? (int)(blockSize - (plaintextLength % blockSize)) : 0;
            if (!pkcs7 && (plaintextLength % blockSize) != 0)
            {
                error = $"Unpadded Rijndael-CBC requires plaintext length ({plaintextLength}) to be a multiple of the block size ({blockSize} bytes).";
                return false;
            }

            long cipherLength = checked(plaintextLength + pad);
            if (!TryCreateHeaderMask(profile, keyBytes, cipherLength, out byte[]? headerMask, out error))
            {
                return false;
            }

            WritePrefixes(destination, skipPrefix, ivPrefixToWrite);

            var cipher = new RijndaelBlockCipher(keyBytes, blockSizeBits);
            int chunkCapacity = (StreamingChunkSize / blockSize) * blockSize;
            byte[] plainBuf = ArrayPool<byte>.Shared.Rent(chunkCapacity + blockSize);
            byte[] cipherBuf = ArrayPool<byte>.Shared.Rent(chunkCapacity + blockSize);
            Span<byte> previous = stackalloc byte[blockSize];
            Span<byte> xored = stackalloc byte[blockSize];
            iv.AsSpan(0, blockSize).CopyTo(previous);

            try
            {
                if (plaintextLength == 0)
                {
                    if (pkcs7)
                    {
                        plainBuf.AsSpan(0, pad).Fill((byte)pad);
                        for (int i = 0; i < blockSize; i++)
                        {
                            xored[i] = (byte)(plainBuf[i] ^ previous[i]);
                        }
                        cipher.EncryptBlock(xored, cipherBuf.AsSpan(0, blockSize));
                        destination.Write(cipherBuf, 0, blockSize);
                    }
                }
                else
                {
                    long pos = 0;
                    long remaining = plaintextLength;
                    while (remaining > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int toRead = (int)Math.Min(chunkCapacity, remaining);
                        ReadExactFromStream(plaintext, plainBuf.AsSpan(0, toRead), cancellationToken);
                        ApplyHeaderMask(plainBuf.AsSpan(0, toRead), pos, headerMask);
                        pos += toRead;
                        remaining -= toRead;

                        int encLen = toRead;
                        if (remaining == 0 && pkcs7)
                        {
                            plainBuf.AsSpan(toRead, pad).Fill((byte)pad);
                            encLen += pad;
                        }

                        for (int offset = 0; offset < encLen; offset += blockSize)
                        {
                            for (int i = 0; i < blockSize; i++)
                            {
                                xored[i] = (byte)(plainBuf[offset + i] ^ previous[i]);
                            }
                            Span<byte> outBlock = cipherBuf.AsSpan(offset, blockSize);
                            cipher.EncryptBlock(xored, outBlock);
                            outBlock.CopyTo(previous);
                        }

                        destination.Write(cipherBuf, 0, encLen);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(plainBuf);
                ArrayPool<byte>.Shared.Return(cipherBuf);
            }

            bytesWritten = checked(skipPrefix.Length + (ivPrefixToWrite?.Length ?? 0) + cipherLength);
            return true;
        }

        private static bool TryCreateHeaderMask(
            DecryptionProfile profile,
            byte[] keyBytes,
            long cipherLength,
            out byte[]? mask,
            out string? error)
        {
            error = null;
            mask = null;
            if (profile.HeaderMask == null)
            {
                return true;
            }

            if (!profile.HeaderMask.TryCreate(keyBytes, cipherLength, out byte[] created))
            {
                error = "Failed to generate header mask for encryption.";
                return false;
            }

            mask = created;
            return true;
        }

        private static void ApplyHeaderMask(Span<byte> chunk, long chunkPlaintextStart, byte[]? headerMask)
        {
            if (headerMask == null || chunkPlaintextStart >= headerMask.Length)
            {
                return;
            }

            int maskStart = (int)chunkPlaintextStart;
            int overlap = (int)Math.Min(chunk.Length, headerMask.Length - maskStart);
            for (int i = 0; i < overlap; i++)
            {
                chunk[i] ^= headerMask[maskStart + i];
            }
        }

        private static void CopyPlainWithHeaderMask(
            Stream plaintext,
            Stream destination,
            long startOffset,
            long count,
            byte[]? headerMask,
            byte[] buffer,
            CancellationToken cancellationToken)
        {
            long pos = startOffset;
            long remaining = count;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(StreamingChunkSize, remaining);
                Span<byte> span = buffer.AsSpan(0, toRead);
                ReadExactFromStream(plaintext, span, cancellationToken);
                ApplyHeaderMask(span, pos, headerMask);
                destination.Write(span);
                pos += toRead;
                remaining -= toRead;
            }
        }

        private static void WritePrefixes(Stream destination, byte[] skipPrefix, byte[]? ivPrefix)
        {
            if (skipPrefix.Length > 0)
            {
                destination.Write(skipPrefix);
            }

            if (ivPrefix is { Length: > 0 })
            {
                destination.Write(ivPrefix);
            }
        }

        private static void ReadExactFromStream(Stream source, Span<byte> destination, CancellationToken cancellationToken)
        {
            int total = 0;
            while (total < destination.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = source.Read(destination.Slice(total));
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of plaintext stream while encrypting ({destination.Length - total} bytes remaining).");
                }
                total += read;
            }
        }

        private static bool TryEncryptBlock512(
            byte[] plaintext,
            DecryptionProfile profile,
            string targetFilePath,
            ReadOnlySpan<byte> originalEncryptedPrefix,
            out byte[] encryptedBytes,
            out string? error)
        {
            encryptedBytes = Array.Empty<byte>();
            error = null;

            string? token = !string.IsNullOrWhiteSpace(profile.Block512Token)
                ? profile.Block512Token!.Trim()
                : (!string.IsNullOrEmpty(profile.KeyUtf8)
                    ? profile.KeyUtf8
                    : DecryptionHelper.TryResolveBlock512Token(targetFilePath, profile.CatalogPath));

            if (string.IsNullOrWhiteSpace(token))
            {
                error = "Unable to resolve Block512 stream token for encryption.";
                return false;
            }

            byte[] header = new byte[Block512HeaderSize];
            if (originalEncryptedPrefix.Length >= Block512HeaderSize)
            {
                originalEncryptedPrefix.Slice(0, Block512HeaderSize).CopyTo(header);
            }
            else if (originalEncryptedPrefix.IsEmpty)
            {
                DecryptionHelper.EncryptionMagicBytes.CopyTo(header);
            }
            else
            {
                error = $"Original Block512 prefix must be at least {Block512HeaderSize} bytes (got {originalEncryptedPrefix.Length}).";
                return false;
            }

            var output = new byte[Block512HeaderSize + plaintext.Length];
            Buffer.BlockCopy(header, 0, output, 0, Block512HeaderSize);
            Buffer.BlockCopy(plaintext, 0, output, Block512HeaderSize, plaintext.Length);

            var keyGen = new Block512KeyGenerator(token);
            byte[] keyBlock = new byte[Block512ChunkSize];
            for (int offset = 0; offset < plaintext.Length; offset += Block512ChunkSize)
            {
                uint blockIndex = (uint)(offset / Block512ChunkSize);
                keyGen.FillKey(blockIndex, keyBlock);
                int count = Math.Min(Block512ChunkSize, plaintext.Length - offset);
                UnityHeaderProbe.XorBytes(output, Block512HeaderSize + offset, keyBlock, 0, count);
            }

            encryptedBytes = output;
            return true;
        }

        private static bool TryEncryptXor(
            byte[] plaintext,
            DecryptionProfile profile,
            byte[] keyBytes,
            byte[] skipPrefix,
            out byte[] encryptedBytes,
            out string? error)
        {
            encryptedBytes = Array.Empty<byte>();
            error = null;

            if (!TryPrepareHeaderMaskedPlaintext(plaintext, profile, keyBytes, plaintext.Length, out byte[] working, out error))
            {
                return false;
            }

            long rangeStart = Math.Max(0L, profile.RangeStart);
            long rangeLength = profile.RangeLength < 0 ? working.Length : profile.RangeLength;
            long xorStart = Math.Min(rangeStart, working.Length);
            long xorEnd = Math.Min(working.Length, rangeStart + rangeLength);
            if (xorEnd > xorStart)
            {
                UnityHeaderProbe.XorBytesRepeating(
                    working.AsSpan((int)xorStart, (int)(xorEnd - xorStart)),
                    0,
                    keyBytes);
            }

            encryptedBytes = AssembleOutput(skipPrefix, null, working);
            return true;
        }

        private static bool TryEncryptAesBlock(
            byte[] plaintext,
            DecryptionProfile profile,
            StreamCipherAlgorithm algo,
            byte[] keyBytes,
            byte[] ivOrNonce,
            bool pkcs7,
            byte[] skipPrefix,
            byte[]? ivPrefixToWrite,
            out byte[] encryptedBytes,
            out string? error)
        {
            encryptedBytes = Array.Empty<byte>();
            error = null;

            int rangeStart = (int)Math.Min(Math.Max(0L, profile.RangeStart), plaintext.Length);
            int tailLen = plaintext.Length - rangeStart;
            int candidatePad = AesBlockSize - (tailLen % AesBlockSize);

            bool applyPkcs7 = pkcs7 && (profile.RangeLength < 0 || (long)rangeStart + profile.RangeLength >= (long)plaintext.Length + candidatePad);
            long cipherLength = applyPkcs7 ? (long)plaintext.Length + candidatePad : plaintext.Length;

            if (!TryPrepareHeaderMaskedPlaintext(plaintext, profile, keyBytes, cipherLength, out byte[] maskedPlain, out error))
            {
                return false;
            }

            byte[] ciphertext = new byte[checked((int)cipherLength)];
            if (rangeStart > 0)
            {
                Buffer.BlockCopy(maskedPlain, 0, ciphertext, 0, rangeStart);
            }

            using var aes = Aes.Create();
            aes.KeySize = keyBytes.Length * 8;
            aes.Key = keyBytes;

            if (applyPkcs7)
            {
                byte[] paddedSlice = new byte[tailLen + candidatePad];
                Buffer.BlockCopy(maskedPlain, rangeStart, paddedSlice, 0, tailLen);
                paddedSlice.AsSpan(tailLen, candidatePad).Fill((byte)candidatePad);

                if (algo == StreamCipherAlgorithm.AesCbc)
                {
                    aes.EncryptCbc(paddedSlice, ivOrNonce, ciphertext.AsSpan(rangeStart, paddedSlice.Length), PaddingMode.None);
                }
                else
                {
                    aes.EncryptEcb(paddedSlice, ciphertext.AsSpan(rangeStart, paddedSlice.Length), PaddingMode.None);
                }
            }
            else
            {
                int rangeEnd = profile.RangeLength < 0
                    ? maskedPlain.Length
                    : (int)Math.Min(maskedPlain.Length, rangeStart + profile.RangeLength);
                int rangeBytes = Math.Max(0, rangeEnd - rangeStart);
                int fullBlockBytes = (rangeBytes / AesBlockSize) * AesBlockSize;

                if (fullBlockBytes > 0)
                {
                    var srcSpan = maskedPlain.AsSpan(rangeStart, fullBlockBytes);
                    var dstSpan = ciphertext.AsSpan(rangeStart, fullBlockBytes);
                    if (algo == StreamCipherAlgorithm.AesCbc)
                    {
                        aes.EncryptCbc(srcSpan, ivOrNonce, dstSpan, PaddingMode.None);
                    }
                    else
                    {
                        aes.EncryptEcb(srcSpan, dstSpan, PaddingMode.None);
                    }
                }

                int afterFullBlocks = rangeStart + fullBlockBytes;
                if (afterFullBlocks < maskedPlain.Length)
                {
                    Buffer.BlockCopy(maskedPlain, afterFullBlocks, ciphertext, afterFullBlocks, maskedPlain.Length - afterFullBlocks);
                }
            }

            encryptedBytes = AssembleOutput(skipPrefix, ivPrefixToWrite, ciphertext);
            return true;
        }

        private static bool TryEncryptAesCtr(
            byte[] plaintext,
            DecryptionProfile profile,
            byte[] keyBytes,
            byte[] ivOrNonce,
            byte[] skipPrefix,
            byte[]? ivPrefixToWrite,
            out byte[] encryptedBytes,
            out string? error)
        {
            encryptedBytes = Array.Empty<byte>();
            error = null;

            if (!TryPrepareHeaderMaskedPlaintext(plaintext, profile, keyBytes, plaintext.Length, out byte[] ciphertext, out error))
            {
                return false;
            }

            int rangeStart = (int)Math.Min(Math.Max(0L, profile.RangeStart), ciphertext.Length);
            int rangeEnd = profile.RangeLength < 0
                ? ciphertext.Length
                : (int)Math.Min(ciphertext.Length, rangeStart + profile.RangeLength);

            if (rangeEnd > rangeStart)
            {
                using var aes = Aes.Create();
                aes.KeySize = keyBytes.Length * 8;
                aes.Key = keyBytes;

                byte[] ctrBlock = new byte[AesBlockSize];
                byte[] keystream = new byte[AesBlockSize];
                int total = rangeEnd - rangeStart;
                int processed = 0;

                while (processed < total)
                {
                    long blockIndex = processed / AesBlockSize;
                    BuildAesCounterBlock(ivOrNonce, blockIndex, profile.CounterStart, profile.CounterLittleEndian, ctrBlock);
                    aes.EncryptEcb(ctrBlock, keystream, PaddingMode.None);

                    int count = Math.Min(AesBlockSize, total - processed);
                    for (int i = 0; i < count; i++)
                    {
                        ciphertext[rangeStart + processed + i] ^= keystream[i];
                    }
                    processed += count;
                }
            }

            encryptedBytes = AssembleOutput(skipPrefix, ivPrefixToWrite, ciphertext);
            return true;
        }

        private static bool TryEncryptChaCha20(
            byte[] plaintext,
            DecryptionProfile profile,
            byte[] keyBytes,
            byte[] nonce12,
            byte[] skipPrefix,
            byte[]? ivPrefixToWrite,
            out byte[] encryptedBytes,
            out string? error)
        {
            encryptedBytes = Array.Empty<byte>();
            error = null;

            if (!TryPrepareHeaderMaskedPlaintext(plaintext, profile, keyBytes, plaintext.Length, out byte[] ciphertext, out error))
            {
                return false;
            }

            int rangeStart = (int)Math.Min(Math.Max(0L, profile.RangeStart), ciphertext.Length);
            int rangeEnd = profile.RangeLength < 0
                ? ciphertext.Length
                : (int)Math.Min(ciphertext.Length, rangeStart + profile.RangeLength);

            if (rangeEnd > rangeStart)
            {
                Span<byte> keystream = stackalloc byte[ChaChaBlockSize];
                int total = rangeEnd - rangeStart;
                int processed = 0;

                while (processed < total)
                {
                    uint blockCounter = unchecked(profile.CounterStart + (uint)(processed / ChaChaBlockSize));
                    CipherTransformStream.GenerateChaCha20Block(keyBytes, nonce12, blockCounter, keystream);

                    int count = Math.Min(ChaChaBlockSize, total - processed);
                    for (int i = 0; i < count; i++)
                    {
                        ciphertext[rangeStart + processed + i] ^= keystream[i];
                    }
                    processed += count;
                }
            }

            encryptedBytes = AssembleOutput(skipPrefix, ivPrefixToWrite, ciphertext);
            return true;
        }

        private static bool TryEncryptRijndaelCbc(
            byte[] plaintext,
            DecryptionProfile profile,
            byte[] keyBytes,
            byte[] iv,
            bool pkcs7,
            byte[] skipPrefix,
            byte[]? ivPrefixToWrite,
            out byte[] encryptedBytes,
            out string? error)
        {
            encryptedBytes = Array.Empty<byte>();
            error = null;

            int blockSizeBits = DeclarativeProfileTransformProvider.ResolveBlockSizeBits(profile);
            int blockSize = blockSizeBits / 8;

            int pad = pkcs7 ? blockSize - (plaintext.Length % blockSize) : 0;
            if (!pkcs7 && (plaintext.Length % blockSize) != 0)
            {
                error = $"Unpadded Rijndael-CBC requires plaintext length ({plaintext.Length}) to be a multiple of the block size ({blockSize} bytes).";
                return false;
            }

            long cipherLength = (long)plaintext.Length + pad;
            if (!TryPrepareHeaderMaskedPlaintext(plaintext, profile, keyBytes, cipherLength, out byte[] maskedPlain, out error))
            {
                return false;
            }

            byte[] padded;
            if (pkcs7)
            {
                padded = new byte[checked((int)cipherLength)];
                Buffer.BlockCopy(maskedPlain, 0, padded, 0, maskedPlain.Length);
                padded.AsSpan(maskedPlain.Length, pad).Fill((byte)pad);
            }
            else
            {
                padded = maskedPlain;
            }

            var cipher = new RijndaelBlockCipher(keyBytes, blockSizeBits);
            byte[] ciphertext = new byte[padded.Length];
            byte[] xored = new byte[blockSize];
            ReadOnlySpan<byte> previous = iv;

            for (int offset = 0; offset < padded.Length; offset += blockSize)
            {
                for (int i = 0; i < blockSize; i++)
                {
                    xored[i] = (byte)(padded[offset + i] ^ previous[i]);
                }

                cipher.EncryptBlock(xored, ciphertext.AsSpan(offset, blockSize));
                previous = ciphertext.AsSpan(offset, blockSize);
            }

            encryptedBytes = AssembleOutput(skipPrefix, ivPrefixToWrite, ciphertext);
            return true;
        }

        private static bool TryPrepareHeaderMaskedPlaintext(
            byte[] plaintext,
            DecryptionProfile profile,
            byte[] keyBytes,
            long cipherLength,
            out byte[] maskedPlaintext,
            out string? error)
        {
            error = null;
            maskedPlaintext = (byte[])plaintext.Clone();

            if (profile.HeaderMask == null)
            {
                return true;
            }

            if (!profile.HeaderMask.TryCreate(keyBytes, cipherLength, out byte[] mask))
            {
                error = "Failed to generate header mask for encryption.";
                return false;
            }

            int maskLen = Math.Min(mask.Length, maskedPlaintext.Length);
            for (int i = 0; i < maskLen; i++)
            {
                maskedPlaintext[i] ^= mask[i];
            }

            return true;
        }

        private static byte[] BuildSkipPrefix(DecryptionProfile profile, int skipBytes, ReadOnlySpan<byte> originalEncryptedPrefix)
        {
            if (skipBytes == 0)
            {
                return Array.Empty<byte>();
            }

            var prefix = new byte[skipBytes];
            if (originalEncryptedPrefix.Length >= skipBytes)
            {
                originalEncryptedPrefix.Slice(0, skipBytes).CopyTo(prefix);
                return prefix;
            }

            if (!originalEncryptedPrefix.IsEmpty)
            {
                originalEncryptedPrefix.CopyTo(prefix);
            }

            if (!string.IsNullOrWhiteSpace(profile.MagicHex))
            {
                byte[]? magic = DeclarativeProfileTransformProvider.TryParseHexBytes(profile.MagicHex);
                if (magic != null && profile.MagicOffset >= 0 && profile.MagicOffset + magic.Length <= skipBytes)
                {
                    magic.CopyTo(prefix.AsSpan(profile.MagicOffset));
                }
            }

            return prefix;
        }

        private static bool TryResolveIvOrNonce(
            DecryptionProfile profile,
            StreamCipherAlgorithm algo,
            string fileToken,
            int skipBytes,
            ReadOnlySpan<byte> originalEncryptedPrefix,
            out byte[] ivOrNonce,
            out byte[]? ivPrefixToWrite,
            out string? error)
        {
            ivOrNonce = Array.Empty<byte>();
            ivPrefixToWrite = null;
            error = null;

            if (algo == StreamCipherAlgorithm.AesEcb)
            {
                return true;
            }

            int expectedLen = algo == StreamCipherAlgorithm.ChaCha20
                ? ChaChaNonceSize
                : algo == StreamCipherAlgorithm.RijndaelCbc
                    ? DeclarativeProfileTransformProvider.ResolveBlockSizeBits(profile) / 8
                    : AesBlockSize;

            if (profile.IvFromStreamPrefix)
            {
                var prefixIv = new byte[expectedLen];
                if (originalEncryptedPrefix.Length >= skipBytes + expectedLen)
                {
                    originalEncryptedPrefix.Slice(skipBytes, expectedLen).CopyTo(prefixIv);
                }
                else
                {
                    RandomNumberGenerator.Fill(prefixIv);
                }

                ivOrNonce = prefixIv;
                ivPrefixToWrite = prefixIv;
                return true;
            }

            if (!string.IsNullOrWhiteSpace(profile.IvFromFileNameHash))
            {
                byte[] tokenBytes = Encoding.UTF8.GetBytes(fileToken ?? string.Empty);
                int targetLen = algo == StreamCipherAlgorithm.ChaCha20 ? ChaChaNonceSize : AesBlockSize;
                string mode = profile.IvFromFileNameHash!.Trim().ToLowerInvariant();
                byte[] hash = mode switch
                {
                    "md5" => MD5.HashData(tokenBytes),
                    "sha256" or "sha-256" => SHA256.HashData(tokenBytes),
                    _ => Array.Empty<byte>()
                };

                if (hash.Length < targetLen || targetLen != expectedLen)
                {
                    error = $"Failed to derive {expectedLen}-byte IV/nonce from filename hash '{profile.IvFromFileNameHash}'.";
                    return false;
                }

                ivOrNonce = hash.AsSpan(0, targetLen).ToArray();
                return true;
            }

            if (!DeclarativeProfileTransformProvider.TryParseExplicitIvOrNonce(profile, algo, out byte[]? parsedIv, out string? ivErr))
            {
                error = ivErr ?? "Invalid IV/nonce in profile.";
                return false;
            }

            var normalized = new byte[expectedLen];
            if (parsedIv != null && parsedIv.Length > 0)
            {
                Buffer.BlockCopy(parsedIv, 0, normalized, 0, Math.Min(parsedIv.Length, expectedLen));
            }

            ivOrNonce = normalized;
            return true;
        }

        private static void BuildAesCounterBlock(
            ReadOnlySpan<byte> iv16,
            long blockIndex,
            uint counterStart,
            bool counterLittleEndian,
            Span<byte> target16)
        {
            iv16.Slice(0, AesBlockSize).CopyTo(target16);
            ulong add = (ulong)blockIndex + counterStart;

            if (counterLittleEndian)
            {
                ulong carry = add;
                for (int i = 0; i < AesBlockSize && carry != 0; i++)
                {
                    ulong sum = target16[i] + (carry & 0xFFUL);
                    target16[i] = (byte)sum;
                    carry = (carry >> 8) + (sum >> 8);
                }
            }
            else
            {
                ulong carry = add;
                for (int i = AesBlockSize - 1; i >= 0 && carry != 0; i--)
                {
                    ulong sum = target16[i] + (carry & 0xFFUL);
                    target16[i] = (byte)sum;
                    carry = (carry >> 8) + (sum >> 8);
                }
            }
        }

        private static byte[] AssembleOutput(byte[] skipPrefix, byte[]? ivPrefix, byte[] ciphertext)
        {
            int skipLen = skipPrefix.Length;
            int ivLen = ivPrefix?.Length ?? 0;
            if (skipLen == 0 && ivLen == 0)
            {
                return ciphertext;
            }

            var output = new byte[skipLen + ivLen + ciphertext.Length];
            if (skipLen > 0)
            {
                Buffer.BlockCopy(skipPrefix, 0, output, 0, skipLen);
            }
            if (ivLen > 0)
            {
                Buffer.BlockCopy(ivPrefix!, 0, output, skipLen, ivLen);
            }
            Buffer.BlockCopy(ciphertext, 0, output, skipLen + ivLen, ciphertext.Length);
            return output;
        }

        private static string ResolveFileToken(DecryptionProfile profile, string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return string.Empty;
            }

            return profile.UseFileNameWithoutExtension
                ? Path.GetFileNameWithoutExtension(fileName)
                : fileName;
        }
    }
}
