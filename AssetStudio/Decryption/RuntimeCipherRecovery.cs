#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace AssetStudio
{
    public sealed class CapturedCipher
    {
        internal CapturedCipher(CapturedKey key, bool ivFromStreamPrefix, byte[] fixedIv, byte[] mask, int verifiedBytes, int zeroBlocksAfterMask)
        {
            Key = key;
            IvFromStreamPrefix = ivFromStreamPrefix;
            FixedIv = fixedIv;
            Mask = mask;
            VerifiedBytes = verifiedBytes;
            ZeroBlocksAfterMask = zeroBlocksAfterMask;
        }

        public CapturedKey Key { get; }
        public bool IvFromStreamPrefix { get; }
        public byte[] FixedIv { get; }
        public byte[] Mask { get; }
        public int VerifiedBytes { get; }
        public int ZeroBlocksAfterMask { get; }
    }

    public static class RuntimeCipherRecovery
    {
        private const int MinimumEvidenceBytes = 64;

        public static bool TryRecover(CapturedKey key, IReadOnlyList<string> sampleFiles, IReadOnlyList<PlaintextBundleDump> dumps, out CapturedCipher? cipher)
        {
            cipher = null;
            if (sampleFiles.Count == 0)
            {
                return false;
            }

            if (key.Kind is CapturedCipherKind.ChaCha20 or CapturedCipherKind.Xor)
            {
                return TryRecoverDirect(key, sampleFiles, candidateIvs: null, out cipher);
            }

            if (dumps.Count == 0)
            {
                return false;
            }

            var lengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in sampleFiles)
            {
                try
                {
                    lengths[file] = new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            if (lengths.Count == 0)
            {
                return false;
            }

            using var state = new CipherState(key);
            int[] offsets = key.Mode == CapturedCipherMode.Ecb ? new[] { 0 } : new[] { 0, key.BlockSize };
            CapturedCipher? best = null;
            long bestScore = -1;
            foreach (PlaintextBundleDump dump in dumps.OrderByDescending(static item => item.Data.Length))
            {
                if (!GameMemoryCapture.TryReadBundleHeader(dump.Data, out long declaredSize, out _))
                {
                    continue;
                }

                foreach ((string path, long length) in lengths)
                {
                    foreach (int offset in offsets)
                    {
                        long padding = length - offset - declaredSize;
                        bool requiresBlockAlignment = key.Mode != CapturedCipherMode.Ctr;
                        if ((key.Padding ? padding is < 1 or > 16 : padding != 0)
                            || (requiresBlockAlignment && (length - offset) % key.BlockSize != 0))
                        {
                            continue;
                        }

                        byte[] head;
                        try
                        {
                            head = ReadHead(path, (int)Math.Min(length, dump.Data.Length + 64L));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            continue;
                        }

                        CapturedCipher? candidate = TryDerive(state, key, offset > 0, dump.Data, declaredSize, head);
                        if (candidate == null || !IsTrustworthy(candidate))
                        {
                            continue;
                        }

                        long score = (long)candidate.VerifiedBytes * 64 + Math.Min(candidate.ZeroBlocksAfterMask, 64);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = candidate;
                        }
                    }
                }
            }

            cipher = best;
            return best != null;
        }

        public static bool TryRecoverDirect(
            CapturedKey key,
            IReadOnlyList<string> sampleFiles,
            IReadOnlyList<byte[]>? candidateIvs,
            out CapturedCipher? cipher)
        {
            cipher = null;
            if (sampleFiles.Count == 0 || key.Key.Length == 0)
            {
                return false;
            }

            var files = new List<(string Path, long Length)>();
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in sampleFiles)
            {
                if (string.IsNullOrWhiteSpace(file) || !seenFiles.Add(file))
                {
                    continue;
                }

                try
                {
                    long length = new FileInfo(file).Length;
                    if (length >= 32)
                    {
                        files.Add((file, length));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            if (files.Count == 0)
            {
                return false;
            }

            string[] probeList = files.OrderByDescending(static item => item.Length).Take(16).Select(static item => item.Path).ToArray();
            int maxValidate = Math.Min(8, probeList.Length);

            var uniqueIv12 = new List<byte[]>();
            var uniqueIv16 = new List<byte[]>();
            var uniqueIv32 = new List<byte[]>();
            if (candidateIvs != null && candidateIvs.Count > 0)
            {
                var seenIvs = new HashSet<string>(StringComparer.Ordinal);
                foreach (byte[] iv in candidateIvs)
                {
                    if (iv == null || iv.Length is not (12 or 16 or 32))
                    {
                        continue;
                    }

                    if (!HasNonZeroByte(iv) || !seenIvs.Add(Convert.ToHexString(iv)))
                    {
                        continue;
                    }

                    if (iv.Length == 12)
                    {
                        uniqueIv12.Add(iv);
                    }
                    else if (iv.Length == 16)
                    {
                        uniqueIv16.Add(iv);
                    }
                    else
                    {
                        uniqueIv32.Add(iv);
                    }
                }
            }

            CapturedCipher? best = null;
            int bestValidated = 0;
            int bestChecked = 0;

            void Evaluate(CapturedCipher candidate, Stream? probeStream)
            {
                if (probeStream != null)
                {
                    try
                    {
                        probeStream.Position = 0;
                        if (!TryOpenDecoded(probeStream, candidate, out Stream decoded))
                        {
                            return;
                        }

                        using (decoded)
                        {
                            if (!DeclarativeProfileTransformProvider.ValidateDecryptedUnityHeader(decoded, out _))
                            {
                                return;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
                    {
                        return;
                    }
                }

                int valid = ValidateOnFiles(candidate, probeList, out int checkedCount, maxValidate);
                if (valid <= 0)
                {
                    return;
                }

                if (best == null || valid > bestValidated || (valid == bestValidated && checkedCount > bestChecked))
                {
                    best = candidate;
                    bestValidated = valid;
                    bestChecked = checkedCount;
                }
            }

            if (key.Kind == CapturedCipherKind.Xor)
            {
                using FileStream? probeStream = TryOpenReadOnly(probeList[0]);
                var candidate = new CapturedCipher(
                    new CapturedKey(key.Key, CapturedCipherKind.Xor, CapturedCipherMode.Stream, padding: false),
                    ivFromStreamPrefix: false,
                    fixedIv: Array.Empty<byte>(),
                    mask: Array.Empty<byte>(),
                    verifiedBytes: 256,
                    zeroBlocksAfterMask: 1);
                Evaluate(candidate, probeStream);
                cipher = best;
                return best != null;
            }

            if (key.Kind == CapturedCipherKind.ChaCha20)
            {
                if (key.Key.Length != 32)
                {
                    return false;
                }

                using FileStream? probeStream = TryOpenReadOnly(probeList[0]);
                uint firstCounter = key.CounterStart <= 1 ? key.CounterStart : 0u;
                uint[] counterStarts = firstCounter == 0u ? new[] { 0u, 1u } : new[] { 1u, 0u };
                byte[] zeroNonce = new byte[12];
                foreach (uint counterStart in counterStarts)
                {
                    var variantKey = new CapturedKey(key.Key, CapturedCipherKind.ChaCha20, CapturedCipherMode.Stream, padding: false, counterStart, counterLittleEndian: false);
                    Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, zeroNonce, Array.Empty<byte>(), 256, 1), probeStream);
                    if (bestValidated >= maxValidate)
                    {
                        break;
                    }

                    Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: true, Array.Empty<byte>(), Array.Empty<byte>(), 256, 1), probeStream);
                    if (bestValidated >= maxValidate)
                    {
                        break;
                    }

                    foreach (byte[] nonce in uniqueIv12)
                    {
                        Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, nonce, Array.Empty<byte>(), 256, 1), probeStream);
                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }
                    }

                    if (bestValidated >= maxValidate)
                    {
                        break;
                    }
                }

                cipher = best;
                return best != null;
            }

            if (key.Kind == CapturedCipherKind.Rijndael256)
            {
                if (key.Key.Length is not (16 or 24 or 32))
                {
                    return false;
                }

                string? aligned32File = files.OrderByDescending(static item => item.Length)
                    .FirstOrDefault(static item => item.Length % 32 == 0).Path;
                if (aligned32File == null)
                {
                    return false;
                }

                using FileStream? probeStream = TryOpenReadOnly(aligned32File);
                byte[] zeroIv32 = new byte[32];
                foreach (bool padding in new[] { false, true })
                {
                    var variantKey = new CapturedKey(key.Key, CapturedCipherKind.Rijndael256, CapturedCipherMode.Cbc, padding);
                    Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, zeroIv32, Array.Empty<byte>(), 256, 1), probeStream);
                    Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: true, Array.Empty<byte>(), Array.Empty<byte>(), 256, 1), probeStream);
                    foreach (byte[] iv32 in uniqueIv32)
                    {
                        Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, iv32, Array.Empty<byte>(), 256, 1), probeStream);
                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }
                    }

                    if (bestValidated >= maxValidate)
                    {
                        break;
                    }
                }

                cipher = best;
                return best != null;
            }

            // AES (CBC, ECB, CTR): try key.Mode first, then fall back to remaining AES modes if none validated.
            if (key.Key.Length is not (16 or 24 or 32))
            {
                return false;
            }

            string? aligned16File = files.OrderByDescending(static item => item.Length)
                .FirstOrDefault(static item => item.Length % 16 == 0).Path;

            CapturedCipherMode[] modesToTry = key.Mode switch
            {
                CapturedCipherMode.Ecb => new[] { CapturedCipherMode.Ecb, CapturedCipherMode.Cbc, CapturedCipherMode.Ctr },
                CapturedCipherMode.Ctr => new[] { CapturedCipherMode.Ctr, CapturedCipherMode.Cbc, CapturedCipherMode.Ecb },
                _ => new[] { CapturedCipherMode.Cbc, CapturedCipherMode.Ecb, CapturedCipherMode.Ctr },
            };

            byte[] zeroIv16 = new byte[16];
            foreach (CapturedCipherMode mode in modesToTry)
            {
                if (mode == CapturedCipherMode.Ecb)
                {
                    if (aligned16File == null)
                    {
                        continue;
                    }

                    using FileStream? probeStream = TryOpenReadOnly(aligned16File);
                    foreach (bool padding in new[] { false, true })
                    {
                        var variantKey = new CapturedKey(key.Key, CapturedCipherKind.Aes, CapturedCipherMode.Ecb, padding);
                        Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, Array.Empty<byte>(), Array.Empty<byte>(), 256, 1), probeStream);
                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }
                    }
                }
                else if (mode == CapturedCipherMode.Cbc)
                {
                    if (aligned16File == null)
                    {
                        continue;
                    }

                    using FileStream? probeStream = TryOpenReadOnly(aligned16File);
                    foreach (bool padding in new[] { false, true })
                    {
                        var variantKey = new CapturedKey(key.Key, CapturedCipherKind.Aes, CapturedCipherMode.Cbc, padding);
                        Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, zeroIv16, Array.Empty<byte>(), 256, 1), probeStream);
                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }

                        Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: true, Array.Empty<byte>(), Array.Empty<byte>(), 256, 1), probeStream);
                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }

                        foreach (byte[] iv16 in uniqueIv16)
                        {
                            Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, iv16, Array.Empty<byte>(), 256, 1), probeStream);
                            if (bestValidated >= maxValidate)
                            {
                                break;
                            }
                        }

                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }
                    }
                }
                else if (mode == CapturedCipherMode.Ctr)
                {
                    using FileStream? probeStream = TryOpenReadOnly(probeList[0]);
                    var ctrVariants = new List<(uint CounterStart, bool LittleEndian)>(4);
                    if (key.Mode == CapturedCipherMode.Ctr && key.CounterStart <= 1)
                    {
                        ctrVariants.Add((key.CounterStart, key.CounterLittleEndian));
                    }

                    foreach ((uint cs, bool le) in new[] { (0u, false), (0u, true), (1u, false), (1u, true) })
                    {
                        if (!ctrVariants.Contains((cs, le)))
                        {
                            ctrVariants.Add((cs, le));
                        }
                    }

                    foreach ((uint cs, bool le) in ctrVariants)
                    {
                        var variantKey = new CapturedKey(key.Key, CapturedCipherKind.Aes, CapturedCipherMode.Ctr, padding: false, cs, le);
                        Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, zeroIv16, Array.Empty<byte>(), 256, 1), probeStream);
                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }

                        Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: true, Array.Empty<byte>(), Array.Empty<byte>(), 256, 1), probeStream);
                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }

                        foreach (byte[] iv16 in uniqueIv16)
                        {
                            Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, iv16, Array.Empty<byte>(), 256, 1), probeStream);
                            if (bestValidated >= maxValidate)
                            {
                                break;
                            }
                        }

                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }

                        foreach (byte[] nonce12 in uniqueIv12)
                        {
                            var paddedIv = new byte[16];
                            nonce12.CopyTo(paddedIv, 0);
                            Evaluate(new CapturedCipher(variantKey, ivFromStreamPrefix: false, paddedIv, Array.Empty<byte>(), 256, 1), probeStream);
                            if (bestValidated >= maxValidate)
                            {
                                break;
                            }
                        }

                        if (bestValidated >= maxValidate)
                        {
                            break;
                        }
                    }
                }

                if (best != null && bestValidated > 0)
                {
                    break;
                }
            }

            cipher = best;
            return best != null;
        }

        private static bool HasNonZeroByte(byte[] data)
        {
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] != 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static FileStream? TryOpenReadOnly(string path)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public static bool IsMaskConfirmed(CapturedCipher cipher) => cipher.VerifiedBytes >= MinimumEvidenceBytes || cipher.ZeroBlocksAfterMask > 0;

        private static bool IsTrustworthy(CapturedCipher cipher) => cipher.VerifiedBytes >= cipher.Key.BlockSize || cipher.ZeroBlocksAfterMask > 0;

        public static int ValidateOnFiles(CapturedCipher cipher, IReadOnlyList<string> files, out int checkedCount, int maxFiles = 8)
        {
            int valid = 0;
            checkedCount = 0;
            foreach (string file in files)
            {
                if (checkedCount >= maxFiles)
                {
                    break;
                }

                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (!TryOpenDecoded(stream, cipher, out Stream decoded))
                    {
                        continue;
                    }

                    using (decoded)
                    {
                        checkedCount++;
                        if (DeclarativeProfileTransformProvider.ValidateDecryptedUnityHeader(decoded, out _))
                        {
                            valid++;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
                {
                }
            }

            return valid;
        }

        public static bool TryOpenDecoded(Stream raw, CapturedCipher cipher, out Stream decoded)
        {
            decoded = Stream.Null;
            CapturedKey key = cipher.Key;
            if (key.Kind == CapturedCipherKind.Xor)
            {
                if (key.Key.Length == 0 || raw.Length == 0)
                {
                    return false;
                }

                Stream xorStream = new XorTransformStream(raw, key.Key, headerSkipBytes: 0, rangeStart: 0, rangeLength: -1)
                {
                    LeaveBaseStreamOpen = true,
                };
                decoded = cipher.Mask.Length > 0 ? new HeaderMaskStream(xorStream, cipher.Mask) : xorStream;
                return true;
            }

            int ivSize = key.IvSize;
            byte[] iv = cipher.FixedIv;
            long skip = 0;
            if (cipher.IvFromStreamPrefix)
            {
                int minLength = ivSize + 20;
                if (ivSize <= 0 || raw.Length < minLength)
                {
                    return false;
                }

                iv = new byte[ivSize];
                raw.Position = 0;
                int read = 0;
                while (read < iv.Length)
                {
                    int count = raw.Read(iv, read, iv.Length - read);
                    if (count <= 0)
                    {
                        return false;
                    }

                    read += count;
                }

                skip = ivSize;
            }

            Stream cipherStream;
            if (key.Kind == CapturedCipherKind.Rijndael256)
            {
                byte[] effectiveIv = iv.Length == 32 ? iv : new byte[32];
                cipherStream = new RijndaelCbcTransformStream(raw, new RijndaelBlockCipher(key.Key, 256), effectiveIv, headerSkipBytes: skip, pkcs7Padding: key.Padding)
                {
                    LeaveBaseStreamOpen = true,
                };
            }
            else if (key.Kind == CapturedCipherKind.ChaCha20)
            {
                byte[] effectiveNonce = iv.Length == 12 ? iv : new byte[12];
                cipherStream = new CipherTransformStream(
                    raw,
                    StreamCipherAlgorithm.ChaCha20,
                    key.Key,
                    effectiveNonce,
                    headerSkipBytes: skip,
                    rangeLength: -1,
                    pkcs7Padding: false,
                    counterStart: key.CounterStart,
                    counterLittleEndian: false)
                {
                    LeaveBaseStreamOpen = true,
                };
            }
            else
            {
                cipherStream = new CipherTransformStream(
                    raw,
                    key.Mode == CapturedCipherMode.Cbc ? StreamCipherAlgorithm.AesCbc
                        : key.Mode == CapturedCipherMode.Ecb ? StreamCipherAlgorithm.AesEcb
                        : StreamCipherAlgorithm.AesCtr,
                    key.Key,
                    key.Mode == CapturedCipherMode.Ecb ? null : iv,
                    headerSkipBytes: skip,
                    rangeLength: -1,
                    pkcs7Padding: key.Padding,
                    counterStart: key.CounterStart,
                    counterLittleEndian: key.CounterLittleEndian)
                {
                    LeaveBaseStreamOpen = true,
                };
            }

            decoded = cipher.Mask.Length > 0 ? new HeaderMaskStream(cipherStream, cipher.Mask) : cipherStream;
            return true;
        }

        private static CapturedCipher? TryDerive(CipherState state, CapturedKey key, bool ivPrefix, byte[] plain, long declaredSize, byte[] head)
        {
            int blockSize = key.BlockSize;
            int offset = ivPrefix ? blockSize : 0;
            int usable = (int)Math.Min(declaredSize, plain.Length);
            int availableBlocks = (head.Length - offset) / blockSize;
            int blocks = Math.Min(usable / blockSize, availableBlocks);
            if (blocks < 2)
            {
                return null;
            }

            var mask = new byte[blocks * blockSize];
            var iv = new byte[blockSize];
            if (ivPrefix)
            {
                Array.Copy(head, 0, iv, 0, blockSize);
            }
            else if (key.Mode == CapturedCipherMode.Ctr)
            {
                if (!TryRecoverCtrFixedIv(state, key, plain, head, offset, blocks, iv))
                {
                    return null;
                }
            }

            for (int i = 0; i < blocks; i++)
            {
                ComputeUnmasked(state, key, head, offset, i, iv);
                for (int m = 0; m < blockSize; m++)
                {
                    mask[i * blockSize + m] = (byte)(plain[i * blockSize + m] ^ state.Block[m]);
                }

                if (i == 0 && key.Mode == CapturedCipherMode.Cbc && !ivPrefix)
                {
                    Array.Copy(mask, 0, iv, 0, blockSize);
                    Array.Clear(mask, 0, blockSize);
                }
            }

            int first = 0;
            while (first < blocks && IsZeroBlock(mask, first, blockSize))
            {
                first++;
            }

            int maskBlocks = first >= blocks ? 0 : first;
            while (maskBlocks < blocks && !IsZeroBlock(mask, maskBlocks, blockSize))
            {
                maskBlocks++;
            }

            int zeroBlocksAfterMask = 0;
            while (maskBlocks + zeroBlocksAfterMask < blocks && IsZeroBlock(mask, maskBlocks + zeroBlocksAfterMask, blockSize))
            {
                zeroBlocksAfterMask++;
            }

            int verified = 0;
            bool matching = true;
            for (int i = maskBlocks; i < blocks && matching; i++)
            {
                ComputeUnmasked(state, key, head, offset, i, iv);
                int limit = Math.Min(blockSize, usable - i * blockSize);
                for (int m = 0; m < limit; m++)
                {
                    if (state.Block[m] != plain[i * blockSize + m])
                    {
                        matching = false;
                        break;
                    }

                    verified++;
                }
            }

            if (matching && key.Mode == CapturedCipherMode.Ctr)
            {
                int tailStart = blocks * blockSize;
                int tailBytes = Math.Min(usable, head.Length - offset) - tailStart;
                if (tailBytes > 0)
                {
                    GameMemoryCapture.BuildCounterBlock(iv, (ulong)blocks + key.CounterStart, key.CounterLittleEndian, state.Counter);
                    state.Aes!.EncryptEcb(state.Counter, state.Block, PaddingMode.None);
                    for (int m = 0; m < tailBytes; m++)
                    {
                        byte unmasked = (byte)(state.Block[m] ^ head[offset + tailStart + m]);
                        if (unmasked != plain[tailStart + m])
                        {
                            matching = false;
                            break;
                        }

                        verified++;
                    }
                }
            }

            return new CapturedCipher(key, ivPrefix, iv, mask.AsSpan(0, maskBlocks * blockSize).ToArray(), verified, zeroBlocksAfterMask);
        }

        private static bool TryRecoverCtrFixedIv(CipherState state, CapturedKey key, byte[] plain, byte[] head, int offset, int blocks, byte[] recoveredIv)
        {
            if (state.Aes == null || blocks < 2)
            {
                return false;
            }

            const int blockSize = 16;
            Span<byte> prevKeystream = stackalloc byte[blockSize];
            Span<byte> currKeystream = stackalloc byte[blockSize];
            Span<byte> prevCounter = stackalloc byte[blockSize];
            Span<byte> currCounter = stackalloc byte[blockSize];
            Span<byte> expectedCurr = stackalloc byte[blockSize];

            for (int i = blocks - 1; i >= 1; i--)
            {
                int prevOff = (i - 1) * blockSize;
                int currOff = i * blockSize;
                for (int m = 0; m < blockSize; m++)
                {
                    prevKeystream[m] = (byte)(head[offset + prevOff + m] ^ plain[prevOff + m]);
                    currKeystream[m] = (byte)(head[offset + currOff + m] ^ plain[currOff + m]);
                }

                state.Aes.DecryptEcb(prevKeystream, prevCounter, PaddingMode.None);
                state.Aes.DecryptEcb(currKeystream, currCounter, PaddingMode.None);
                GameMemoryCapture.BuildCounterBlock(prevCounter, 1, key.CounterLittleEndian, expectedCurr);
                if (expectedCurr.SequenceEqual(currCounter))
                {
                    GameMemoryCapture.SubtractCounterBlock(currCounter, (ulong)i + key.CounterStart, key.CounterLittleEndian, recoveredIv);
                    return true;
                }
            }

            return false;
        }

        private static void ComputeUnmasked(CipherState state, CapturedKey key, byte[] head, int offset, int index, byte[] iv)
        {
            int blockSize = key.BlockSize;
            ReadOnlySpan<byte> cipher = head.AsSpan(offset + index * blockSize, blockSize);
            Span<byte> output = state.Block;
            switch (key.Mode)
            {
                case CapturedCipherMode.Cbc:
                {
                    DecryptBlock(state, key, cipher, output);
                    ReadOnlySpan<byte> previous = index == 0 ? iv : head.AsSpan(offset + (index - 1) * blockSize, blockSize);
                    for (int i = 0; i < blockSize; i++)
                    {
                        output[i] ^= previous[i];
                    }

                    break;
                }

                case CapturedCipherMode.Ecb:
                {
                    DecryptBlock(state, key, cipher, output);
                    break;
                }

                default:
                {
                    GameMemoryCapture.BuildCounterBlock(iv, (ulong)index + key.CounterStart, key.CounterLittleEndian, state.Counter);
                    state.Aes!.EncryptEcb(state.Counter, output, PaddingMode.None);
                    for (int i = 0; i < blockSize; i++)
                    {
                        output[i] ^= cipher[i];
                    }

                    break;
                }
            }
        }

        private static void DecryptBlock(CipherState state, CapturedKey key, ReadOnlySpan<byte> cipher, Span<byte> output)
        {
            if (key.Kind == CapturedCipherKind.Rijndael256)
            {
                RijndaelBlockCipher.DecryptBlock(state.Schedule, 256, state.RijndaelRounds, cipher, output);
            }
            else
            {
                state.Aes!.DecryptEcb(cipher, output, PaddingMode.None);
            }
        }

        private static bool IsZeroBlock(byte[] mask, int block, int blockSize)
        {
            for (int i = block * blockSize; i < (block + 1) * blockSize; i++)
            {
                if (mask[i] != 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static byte[] ReadHead(string path, int count)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int size = (int)Math.Min(count, stream.Length);
            var buffer = new byte[size];
            int total = 0;
            while (total < size)
            {
                int read = stream.Read(buffer, total, size - total);
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            return total == size ? buffer : buffer.AsSpan(0, total).ToArray();
        }

        private sealed class CipherState : IDisposable
        {
            public CipherState(CapturedKey key)
            {
                Block = new byte[key.BlockSize];
                Counter = new byte[16];
                if (key.Kind == CapturedCipherKind.Rijndael256)
                {
                    Schedule = new uint[RijndaelBlockCipher.MaxKeyScheduleWords];
                    RijndaelRounds = RijndaelBlockCipher.ExpandDecryptKey(key.Key, 256, Schedule);
                    return;
                }

                Aes = Aes.Create();
                Aes.Mode = CipherMode.ECB;
                Aes.Padding = PaddingMode.None;
                Aes.Key = key.Key;
            }

            public Aes? Aes { get; }
            public uint[] Schedule { get; } = Array.Empty<uint>();
            public int RijndaelRounds { get; }
            public byte[] Block { get; }
            public byte[] Counter { get; }

            public void Dispose()
            {
                Aes?.Dispose();
            }
        }
    }
}
