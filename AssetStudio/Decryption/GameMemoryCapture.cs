#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    public sealed class GameMemoryAccessException : Exception
    {
        public GameMemoryAccessException(int nativeErrorCode, bool processExited = false)
            : base(processExited
                ? $"The game process exited before its memory could be read (native error {nativeErrorCode})."
                : $"Unable to read the game process memory (native error {nativeErrorCode}).")
        {
            NativeErrorCode = nativeErrorCode;
            ProcessExited = processExited;
        }

        public int NativeErrorCode { get; }
        public bool ProcessExited { get; }
    }

    public enum CapturedCipherKind
    {
        Aes,
        Rijndael256,
        ChaCha20,
        Xor,
    }

    public enum CapturedCipherMode
    {
        Cbc,
        Ecb,
        Ctr,
        Stream,
    }

    public sealed class CapturedKey
    {
        internal CapturedKey(byte[] key, CapturedCipherKind kind, CapturedCipherMode mode, bool padding, uint counterStart = 0, bool counterLittleEndian = false)
        {
            Key = key;
            Kind = kind;
            Mode = mode;
            Padding = padding;
            CounterStart = counterStart;
            CounterLittleEndian = counterLittleEndian;
        }

        public byte[] Key { get; }
        public CapturedCipherKind Kind { get; }
        public CapturedCipherMode Mode { get; }
        public bool Padding { get; }
        public uint CounterStart { get; }
        public bool CounterLittleEndian { get; }
        public int BlockSize => Kind switch
        {
            CapturedCipherKind.Aes => 16,
            CapturedCipherKind.Rijndael256 => 32,
            CapturedCipherKind.ChaCha20 => 64,
            CapturedCipherKind.Xor => Math.Max(1, Key.Length),
            _ => 16,
        };

        public int IvSize => Kind switch
        {
            CapturedCipherKind.Aes => Mode == CapturedCipherMode.Ecb ? 0 : 16,
            CapturedCipherKind.Rijndael256 => Mode == CapturedCipherMode.Ecb ? 0 : 32,
            CapturedCipherKind.ChaCha20 => 12,
            CapturedCipherKind.Xor => 0,
            _ => 0,
        };

        public string Id => $"{Kind}|{Mode}|{Padding}|{CounterStart}|{CounterLittleEndian}|{Convert.ToHexString(Key)}";
        public string DisplayName => Kind switch
        {
            CapturedCipherKind.Aes => "AES-" + Mode.ToString().ToUpperInvariant() + (Padding ? " (PKCS7)" : string.Empty),
            CapturedCipherKind.Rijndael256 => "Rijndael-256-" + Mode.ToString().ToUpperInvariant() + (Padding ? " (PKCS7)" : string.Empty),
            CapturedCipherKind.ChaCha20 => "ChaCha20",
            CapturedCipherKind.Xor => "XOR",
            _ => Kind.ToString(),
        };
    }

    public sealed class PlaintextBundleDump
    {
        internal PlaintextBundleDump(byte[] data, long declaredSize, string revision, long address)
        {
            Data = data;
            DeclaredSize = declaredSize;
            Revision = revision;
            Address = address;
            Id = declaredSize + "-" + Convert.ToHexString(SHA256.HashData(data.AsSpan(0, IdentityBytes)));
        }

        public byte[] Data { get; }
        public long DeclaredSize { get; }
        public string Revision { get; }
        public long Address { get; }
        public string Id { get; }

        internal const int IdentityBytes = 16;

        public static PlaintextBundleDump? FromMemory(byte[] data, long address = 0)
        {
            ArgumentNullException.ThrowIfNull(data);
            return GameMemoryCapture.TryReadBundleHeader(data, out long declaredSize, out string revision)
                ? new PlaintextBundleDump(data, declaredSize, revision, address)
                : null;
        }
    }

    public sealed class FileTail
    {
        internal FileTail(byte[] bytes, long length)
        {
            Bytes = bytes;
            Length = length;
        }

        public byte[] Bytes { get; }
        public long Length { get; }
    }

    public sealed class KnownPlainProbe
    {
        internal KnownPlainProbe(
            PlaintextBundleDump dump,
            string filePath,
            int offset,
            bool padding,
            int blockIndex,
            byte[] ivBlock,
            byte[] cipherBlock,
            byte[] previousCipherBlock,
            byte[] plainBlock,
            byte[] previousPlainBlock,
            bool blockAligned)
        {
            Dump = dump;
            FilePath = filePath;
            Offset = offset;
            Padding = padding;
            BlockIndex = blockIndex;
            IvBlock = ivBlock;
            CipherBlock = cipherBlock;
            PreviousCipherBlock = previousCipherBlock;
            PlainBlock = plainBlock;
            PreviousPlainBlock = previousPlainBlock;
            BlockAligned = blockAligned;
        }

        public PlaintextBundleDump Dump { get; }
        public string FilePath { get; }
        public int Offset { get; }
        public bool Padding { get; }
        public int BlockIndex { get; }
        public byte[] IvBlock { get; }
        public byte[] CipherBlock { get; }
        public byte[] PreviousCipherBlock { get; }
        public byte[] PlainBlock { get; }
        public byte[] PreviousPlainBlock { get; }
        public bool BlockAligned { get; }
    }

    public sealed class FileHeadSample
    {
        internal FileHeadSample(string filePath, byte[] bytes, long length)
        {
            FilePath = filePath;
            Bytes = bytes;
            Length = length;
        }

        public string FilePath { get; }
        public byte[] Bytes { get; }
        public long Length { get; }
    }

    public sealed class KeyValidationContext
    {
        public const int MaximumProbes = 24;
        public const int MaximumFileHeads = 16;
        public const int DefaultFileHeadBytes = 256;
        private const int MaximumTails = 8;

        internal KeyValidationContext(
            IReadOnlyList<FileTail> tails,
            IReadOnlyList<KnownPlainProbe> probes,
            IReadOnlyList<FileHeadSample>? fileHeadSamples = null,
            IReadOnlyList<byte[]>? candidateIvs = null)
        {
            Tails = tails;
            Probes = probes;
            FileHeadSamples = fileHeadSamples ?? Array.Empty<FileHeadSample>();
            CandidateIvs = candidateIvs ?? Array.Empty<byte[]>();

            for (int i = 0; i < FileHeadSamples.Count; i++)
            {
                FileHeadSample sample = FileHeadSamples[i];
                if (FirstHead == null && sample.Bytes.Length >= 32)
                {
                    FirstHead = sample;
                }

                if (FirstAligned16Head == null && sample.Length % 16 == 0 && sample.Bytes.Length >= 32)
                {
                    FirstAligned16Head = sample;
                }

                if (FirstAligned32Head == null && sample.Length % 32 == 0 && sample.Bytes.Length >= 32)
                {
                    FirstAligned32Head = sample;
                }
            }
        }

        public IReadOnlyList<FileTail> Tails { get; }
        public IReadOnlyList<KnownPlainProbe> Probes { get; }
        public IReadOnlyList<FileHeadSample> FileHeadSamples { get; }
        public IReadOnlyList<byte[]> CandidateIvs { get; }
        internal FileHeadSample? FirstHead { get; }
        internal FileHeadSample? FirstAligned16Head { get; }
        internal FileHeadSample? FirstAligned32Head { get; }

        public static KeyValidationContext Create(
            IReadOnlyList<FileTail> tails,
            IReadOnlyList<string> sampleFiles,
            IReadOnlyList<PlaintextBundleDump>? dumps)
            => Create(tails, sampleFiles, dumps, fileHeadSamples: null, candidateIvs: null);

        public static KeyValidationContext Create(
            IReadOnlyList<FileTail> tails,
            IReadOnlyList<string> sampleFiles,
            IReadOnlyList<PlaintextBundleDump>? dumps,
            IReadOnlyList<FileHeadSample>? fileHeadSamples,
            IReadOnlyList<byte[]>? candidateIvs = null)
        {
            var probes = new List<KnownPlainProbe>();
            if (dumps != null)
            {
                foreach (PlaintextBundleDump dump in dumps.OrderByDescending(static item => item.Data.Length))
                {
                    if (probes.Count >= MaximumProbes)
                    {
                        break;
                    }

                    int lastBlock = (int)Math.Min(dump.DeclaredSize, dump.Data.Length) / 16 - 1;
                    if (lastBlock < 2)
                    {
                        continue;
                    }

                    foreach (string file in sampleFiles)
                    {
                        long length;
                        try
                        {
                            length = new FileInfo(file).Length;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            continue;
                        }

                        foreach (int offset in new[] { 0, 16 })
                        {
                            long padding = length - offset - dump.DeclaredSize;
                            bool blockAligned = (length - offset) % 16 == 0;
                            if (padding < 0 || padding > 16 || (padding > 0 && !blockAligned))
                            {
                                continue;
                            }

                            int[] candidateBlocks = offset == 0
                                ? new[] { 257, 17, lastBlock, 256, 16 }
                                : new[] { 256, 16, lastBlock };

                            foreach (int blockIndex in candidateBlocks.Distinct())
                            {
                                if (blockIndex < 1 || blockIndex > lastBlock || probes.Count >= MaximumProbes)
                                {
                                    continue;
                                }

                                try
                                {
                                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                                    var cipher = new byte[32];
                                    stream.Seek(offset + (blockIndex - 1) * 16L, SeekOrigin.Begin);
                                    stream.ReadExactly(cipher);
                                    var iv = new byte[16];
                                    if (offset == 16)
                                    {
                                        stream.Seek(0, SeekOrigin.Begin);
                                        stream.ReadExactly(iv);
                                    }

                                    var plain = new byte[16];
                                    dump.Data.AsSpan(blockIndex * 16, 16).CopyTo(plain);
                                    var previousPlain = new byte[16];
                                    dump.Data.AsSpan((blockIndex - 1) * 16, 16).CopyTo(previousPlain);
                                    probes.Add(new KnownPlainProbe(
                                        dump,
                                        file,
                                        offset,
                                        padding > 0,
                                        blockIndex,
                                        iv,
                                        cipher.AsSpan(16, 16).ToArray(),
                                        cipher.AsSpan(0, 16).ToArray(),
                                        plain,
                                        previousPlain,
                                        blockAligned));
                                }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
                                {
                                }
                            }
                        }
                    }
                }
            }

            return new KeyValidationContext(tails, probes, fileHeadSamples, candidateIvs);
        }

        public static List<FileHeadSample> LoadFileHeads(
            IEnumerable<string> files,
            int maxHeads = MaximumFileHeads,
            int maxBytesPerFile = DefaultFileHeadBytes)
        {
            var heads = new List<FileHeadSample>();
            if (maxHeads <= 0 || maxBytesPerFile < 32)
            {
                return heads;
            }

            var ordered = new List<(string Path, long Length)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                if (string.IsNullOrWhiteSpace(file) || !seen.Add(file))
                {
                    continue;
                }

                try
                {
                    long length = new FileInfo(file).Length;
                    if (length >= 32)
                    {
                        ordered.Add((file, length));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            foreach ((string path, long length) in ordered.OrderByDescending(static item => item.Length))
            {
                if (heads.Count >= maxHeads)
                {
                    break;
                }

                try
                {
                    int toRead = (int)Math.Min(maxBytesPerFile, length);
                    var bytes = new byte[toRead];
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    int total = 0;
                    while (total < toRead)
                    {
                        int read = stream.Read(bytes, total, toRead - total);
                        if (read <= 0)
                        {
                            break;
                        }

                        total += read;
                    }

                    if (total < 32)
                    {
                        continue;
                    }

                    byte[] sampleBytes = total == toRead ? bytes : bytes.AsSpan(0, total).ToArray();
                    if (UnityHeaderProbe.TryParseUnityBundleHeader(sampleBytes, 0, length, out _, out _, out _, out _, requireStrictValidation: true))
                    {
                        continue;
                    }

                    heads.Add(new FileHeadSample(path, sampleBytes, length));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return heads;
        }

        public static List<FileTail> LoadTails(IEnumerable<string> files, int maxTails = MaximumTails)
        {
            var tails = new List<FileTail>();
            var ordered = new List<(string Path, long Length)>();
            foreach (string file in files)
            {
                try
                {
                    ordered.Add((file, new FileInfo(file).Length));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            foreach ((string path, long length) in ordered.OrderByDescending(static item => item.Length))
            {
                if (tails.Count >= maxTails)
                {
                    break;
                }

                if (length < 64 || length % 16 != 0)
                {
                    continue;
                }

                try
                {
                    var bytes = new byte[64];
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    stream.Seek(-64, SeekOrigin.End);
                    stream.ReadExactly(bytes);
                    tails.Add(new FileTail(bytes, length));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return tails;
        }
    }

    public sealed class GameMemoryScanResult
    {
        internal GameMemoryScanResult(IReadOnlyList<CapturedKey> keys, IReadOnlyList<PlaintextBundleDump> dumps)
            : this(keys, dumps, Array.Empty<byte[]>())
        {
        }

        internal GameMemoryScanResult(
            IReadOnlyList<CapturedKey> keys,
            IReadOnlyList<PlaintextBundleDump> dumps,
            IReadOnlyList<byte[]>? ivCandidates)
        {
            Keys = keys;
            Dumps = dumps;
            IvCandidates = ivCandidates ?? Array.Empty<byte[]>();
        }

        public IReadOnlyList<CapturedKey> Keys { get; }
        public IReadOnlyList<PlaintextBundleDump> Dumps { get; }
        public IReadOnlyList<byte[]> IvCandidates { get; }
    }

    public static class GameMemoryCapture
    {
        public const int DefaultDumpBytes = 65536;
        private const int ChunkSize = 4 << 20;
        private const int OverlapBytes = 256;
        private const int MaximumWindowArrayBytes = 64;
        private const int MaximumTextLength = 128;
        private const int MaximumIvCandidatesPerScan = 256;
        private const int MaximumPlainStringIvsPerChunk = 64;
        private const int MaximumDirectStreamIvChecks = 64;
        private const int MaximumDirectHeaderBytes = 256;
        private const ulong MaximumClassPointer = 0x7FFFFFFFFFFFUL;
        private const int AesBlockSize = 16;

        [ThreadStatic]
        private static Aes? aes;

        [ThreadStatic]
        private static byte[]? aesKey16;

        [ThreadStatic]
        private static byte[]? aesKey24;

        [ThreadStatic]
        private static byte[]? aesKey32;

        [ThreadStatic]
        private static uint[]? rijndaelSchedule;

        public static bool TryReadBundleHeader(ReadOnlySpan<byte> data, out long declaredSize, out string revision)
        {
            declaredSize = 0;
            revision = string.Empty;
            if (data.Length < 32 || !data.StartsWith("UnityFS\0"u8))
            {
                return false;
            }

            uint version = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
            if (version is 0 or > 30 || !data.Slice(12).StartsWith("5.x.x\0"u8))
            {
                return false;
            }

            int end = 18;
            while (end < data.Length && data[end] != 0 && end - 18 <= 32)
            {
                end++;
            }

            int revisionLength = end - 18;
            if (end + 9 > data.Length || revisionLength is 0 or > 32)
            {
                return false;
            }

            if (data.Slice(18, revisionLength).IndexOfAnyExcept("0123456789.abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ"u8) >= 0)
            {
                return false;
            }

            ulong size = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(end + 1, 8));
            if (size == 0 || size > 1UL << 40)
            {
                return false;
            }

            declaredSize = (long)size;
            revision = Encoding.ASCII.GetString(data.Slice(18, revisionLength));
            return true;
        }

        public static void ScanBuffer(
            ReadOnlySpan<byte> data,
            KeyValidationContext context,
            int maxDumpBytes,
            IDictionary<string, CapturedKey> keys,
            IDictionary<string, PlaintextBundleDump> dumps,
            long address = 0)
            => ScanBuffer(data, context, maxDumpBytes, keys, dumps, ivCandidates: null, address);

        public static void ScanBuffer(
            ReadOnlySpan<byte> data,
            KeyValidationContext context,
            int maxDumpBytes,
            IDictionary<string, CapturedKey> keys,
            IDictionary<string, PlaintextBundleDump> dumps,
            IDictionary<string, byte[]>? ivCandidates,
            long address = 0)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (data.Length < 64 || data.IndexOfAnyExcept((byte)0) < 0)
            {
                return;
            }

            bool shouldScanKeys = context.Tails.Count > 0 || context.Probes.Count > 0 || context.FileHeadSamples.Count > 0;
            if (shouldScanKeys || ivCandidates != null)
            {
                List<byte[]>? chunkIvs = (context.FileHeadSamples.Count > 0 || ivCandidates != null)
                    ? CollectChunkIvCandidates(data, context.CandidateIvs, ivCandidates)
                    : null;

                if (shouldScanKeys)
                {
                    ScanManagedArrays(data, context, keys, chunkIvs);
                    ScanManagedStrings(data, context, keys, chunkIvs);
                }
            }

            if (maxDumpBytes > 0)
            {
                ScanPlaintextBundles(data, maxDumpBytes, dumps, address);
            }
        }

        public static GameMemoryScanResult ScanProcess(
            int processId,
            KeyValidationContext context,
            int maxDumpBytes = DefaultDumpBytes,
            CancellationToken cancellationToken = default,
            long minimumAddress = 0,
            long maximumAddress = long.MaxValue)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!ProcessMemoryReader.IsSupported)
            {
                throw new PlatformNotSupportedException("Capturing keys from a running game is only available on Windows and Linux.");
            }

            var keys = new ConcurrentDictionary<string, CapturedKey>();
            var dumps = new ConcurrentDictionary<string, PlaintextBundleDump>();
            var ivCandidates = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
            using ProcessMemoryHandle? process = ProcessMemoryReader.Open(processId, out int errorCode);
            if (process == null)
            {
                bool exited = ProcessMemoryReader.IsProcessExitedError(errorCode) || !ProcessMemoryReader.IsProcessAlive(processId);
                throw new GameMemoryAccessException(errorCode, processExited: exited);
            }

            var chunks = ProcessMemoryReader.EnumerateReadableChunks(process, ChunkSize);
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2), CancellationToken = cancellationToken };
            Parallel.ForEach(chunks, options, chunk =>
            {
                if (chunk.Address + chunk.Size <= minimumAddress || chunk.Address >= maximumAddress)
                {
                    return;
                }

                int length = (int)Math.Min(chunk.Size + OverlapBytes, chunk.RegionEnd - chunk.Address);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    if (ProcessMemoryReader.TryRead(process, chunk.Address, buffer, length))
                    {
                        ScanBuffer(buffer.AsSpan(0, length), context, maxDumpBytes, keys, dumps, ivCandidates, chunk.Address);
                    }
                    else
                    {
                        for (long offset = 0; offset < chunk.Size; offset += 65536)
                        {
                            int piece = (int)Math.Min(65536, chunk.Size - offset);
                            if (ProcessMemoryReader.TryRead(process, chunk.Address + offset, buffer, piece))
                            {
                                ScanBuffer(buffer.AsSpan(0, piece), context, maxDumpBytes, keys, dumps, ivCandidates, chunk.Address + offset);
                            }
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            });

            return new GameMemoryScanResult(
                keys.Values.OrderBy(static key => key.Key.Length).ThenBy(static key => key.Id, StringComparer.Ordinal).ToArray(),
                dumps.Values.OrderByDescending(static dump => dump.Data.Length).ThenBy(static dump => dump.Address).ToArray(),
                ivCandidates.Values
                    .OrderBy(static iv => iv.Length)
                    .ThenBy(static iv => Convert.ToHexString(iv), StringComparer.Ordinal)
                    .ToArray());
        }

        internal static CapturedKey? Identify(
            ReadOnlySpan<byte> key,
            KeyValidationContext context,
            bool exhaustive,
            int requiredMatches,
            IReadOnlyList<byte[]>? candidateIvs = null)
        {
            if (context.FileHeadSamples.Count > 0)
            {
                CapturedKey? xorMatch = IdentifyXor(key, context);
                if (xorMatch != null)
                {
                    return xorMatch;
                }
            }

            if (key.Length is not (16 or 24 or 32))
            {
                return null;
            }

            Aes? cipher = null;
            if (context.FileHeadSamples.Count > 0 && context.FirstAligned16Head != null)
            {
                cipher = GetAes(key);
                CapturedKey? directAesBlock = IdentifyAesBlockByFileHeads(cipher, key, context.FirstAligned16Head, candidateIvs);
                if (directAesBlock != null)
                {
                    return directAesBlock;
                }
            }

            int cbc = 0;
            int ecb = 0;
            int eligible = 0;
            if (requiredMatches > 0 && context.Tails.Count >= requiredMatches)
            {
                cipher ??= GetAes(key);
                Span<byte> last = stackalloc byte[AesBlockSize];
                foreach (FileTail tail in context.Tails)
                {
                    cipher.DecryptEcb(tail.Bytes.AsSpan(48, AesBlockSize), last, PaddingMode.None);
                    eligible++;
                    if (HasValidPadding(last))
                    {
                        ecb++;
                    }

                    for (int i = 0; i < AesBlockSize; i++)
                    {
                        last[i] ^= tail.Bytes[32 + i];
                    }

                    if (HasValidPadding(last))
                    {
                        cbc++;
                    }
                }

                if (eligible >= requiredMatches)
                {
                    if (cbc >= requiredMatches)
                    {
                        return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Cbc, true);
                    }

                    if (ecb >= requiredMatches)
                    {
                        return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ecb, true);
                    }
                }
            }

            if (!exhaustive)
            {
                return null;
            }

            if (context.FileHeadSamples.Count > 0 && context.FirstHead != null)
            {
                cipher ??= GetAes(key);
                CapturedKey? directCtr = IdentifyAesCtrByFileHeads(cipher, key, context.FirstHead, candidateIvs);
                if (directCtr != null)
                {
                    return directCtr;
                }

                if (key.Length == 32)
                {
                    CapturedKey? directChaCha = IdentifyChaCha20ByFileHeads(key, context.FirstHead, candidateIvs);
                    if (directChaCha != null)
                    {
                        return directChaCha;
                    }
                }
            }

            CapturedKey? probed = IdentifyByProbes(cipher, key, context);
            if (probed != null)
            {
                return probed;
            }

            if (requiredMatches > 0 || context.FirstAligned32Head != null)
            {
                return IdentifyRijndael(key, context, requiredMatches);
            }

            return null;
        }

        private static bool StartsWithUnityBundleMagic(ReadOnlySpan<byte> block)
        {
            if (block.Length < 8 || block[0] != (byte)'U' || block[1] != (byte)'n')
            {
                return false;
            }

            return block.StartsWith("UnityFS\0"u8)
                || block.StartsWith("UnityWeb\0"u8)
                || block.StartsWith("UnityRaw\0"u8);
        }

        internal static bool ValidateDecryptedBundleHeader(
            ReadOnlySpan<byte> decryptedHeader,
            long ciphertextPayloadLength,
            int blockSize,
            bool allowPkcs7Padding,
            out bool usesPkcs7Padding)
        {
            usesPkcs7Padding = false;
            if (decryptedHeader.Length < 32 || !StartsWithUnityBundleMagic(decryptedHeader))
            {
                return false;
            }

            if (!UnityHeaderProbe.TryParseUnityBundleHeader(
                decryptedHeader,
                0,
                totalStreamLength: 0,
                out string signature,
                out _,
                out _,
                out long declaredSize,
                requireStrictValidation: true))
            {
                return false;
            }

            if (string.Equals(signature, "UnityFS", StringComparison.Ordinal))
            {
                if (declaredSize <= 0 || declaredSize > ciphertextPayloadLength)
                {
                    return false;
                }

                long diff = ciphertextPayloadLength - declaredSize;
                if (diff == 0)
                {
                    usesPkcs7Padding = false;
                    return true;
                }

                if (allowPkcs7Padding
                    && blockSize > 0
                    && ciphertextPayloadLength % blockSize == 0
                    && diff >= 1
                    && diff <= blockSize)
                {
                    usesPkcs7Padding = true;
                    return true;
                }

                return false;
            }

            if (allowPkcs7Padding && blockSize > 0 && ciphertextPayloadLength % blockSize != 0)
            {
                return false;
            }

            return ciphertextPayloadLength >= 32;
        }

        private static CapturedKey? IdentifyXor(ReadOnlySpan<byte> key, KeyValidationContext context)
        {
            FileHeadSample? head = context.FirstHead;
            if (head == null || key.Length < 4 || key.Length > MaximumWindowArrayBytes || head.Bytes.Length < 32)
            {
                return null;
            }

            if (key.IndexOfAnyExcept((byte)0) < 0)
            {
                return null;
            }

            Span<byte> first8 = stackalloc byte[8];
            for (int i = 0; i < 8; i++)
            {
                first8[i] = (byte)(head.Bytes[i] ^ key[i % key.Length]);
            }

            if (!StartsWithUnityBundleMagic(first8))
            {
                return null;
            }

            int decodeLength = Math.Min(head.Bytes.Length, MaximumDirectHeaderBytes);
            Span<byte> decoded = stackalloc byte[MaximumDirectHeaderBytes];
            Span<byte> slice = decoded.Slice(0, decodeLength);
            head.Bytes.AsSpan(0, decodeLength).CopyTo(slice);
            UnityHeaderProbe.XorBytesRepeating(slice, 0, key);

            if (ValidateDecryptedBundleHeader(slice, head.Length, blockSize: 0, allowPkcs7Padding: false, out _))
            {
                return new CapturedKey(key.ToArray(), CapturedCipherKind.Xor, CapturedCipherMode.Stream, padding: false);
            }

            return null;
        }

        private static CapturedKey? IdentifyAesBlockByFileHeads(
            Aes cipher,
            ReadOnlySpan<byte> key,
            FileHeadSample head,
            IReadOnlyList<byte[]>? candidateIvs)
        {
            if (head.Bytes.Length < 32 || head.Length % AesBlockSize != 0)
            {
                return null;
            }

            Span<byte> dec0 = stackalloc byte[AesBlockSize];
            Span<byte> dec1 = stackalloc byte[AesBlockSize];
            Span<byte> plain1 = stackalloc byte[AesBlockSize];
            Span<byte> candidateFirst8 = stackalloc byte[8];
            Span<byte> zeroIv = stackalloc byte[AesBlockSize];
            zeroIv.Clear();

            cipher.DecryptEcb(head.Bytes.AsSpan(0, AesBlockSize), dec0, PaddingMode.None);
            if (StartsWithUnityBundleMagic(dec0))
            {
                if (TryVerifyAesCbcHeader(cipher, head, zeroIv, dataOffset: 0, out bool cbcPadding))
                {
                    return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Cbc, cbcPadding);
                }

                if (TryVerifyAesEcbHeader(cipher, head, out bool ecbPadding))
                {
                    return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ecb, ecbPadding);
                }
            }

            if (candidateIvs != null && candidateIvs.Count > 0)
            {
                for (int idx = 0; idx < candidateIvs.Count; idx++)
                {
                    byte[] iv = candidateIvs[idx];
                    if (iv.Length != AesBlockSize)
                    {
                        continue;
                    }

                    for (int i = 0; i < 8; i++)
                    {
                        candidateFirst8[i] = (byte)(dec0[i] ^ iv[i]);
                    }

                    if (StartsWithUnityBundleMagic(candidateFirst8)
                        && TryVerifyAesCbcHeader(cipher, head, iv, dataOffset: 0, out bool cbcIvPadding))
                    {
                        return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Cbc, cbcIvPadding);
                    }
                }
            }

            cipher.DecryptEcb(head.Bytes.AsSpan(AesBlockSize, AesBlockSize), dec1, PaddingMode.None);
            for (int i = 0; i < AesBlockSize; i++)
            {
                plain1[i] = (byte)(dec1[i] ^ head.Bytes[i]);
            }

            if (StartsWithUnityBundleMagic(plain1)
                && head.Bytes.Length >= 48
                && head.Length >= 48
                && TryVerifyAesCbcHeader(cipher, head, head.Bytes.AsSpan(0, AesBlockSize), dataOffset: AesBlockSize, out bool prefixPadding))
            {
                return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Cbc, prefixPadding);
            }

            if (plain1[0] == (byte)'x'
                && plain1[1] == 0
                && head.Bytes.Length >= 64
                && TryVerifyAesCbcFromBlock1(cipher, head, plain1, out bool unknownIvPadding))
            {
                return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Cbc, unknownIvPadding);
            }

            return null;
        }

        private static bool TryVerifyAesCbcHeader(
            Aes cipher,
            FileHeadSample head,
            ReadOnlySpan<byte> iv,
            int dataOffset,
            out bool usesPkcs7Padding)
        {
            usesPkcs7Padding = false;
            int available = Math.Min(head.Bytes.Length - dataOffset, MaximumDirectHeaderBytes);
            int blocks = available / AesBlockSize;
            if (blocks < 2)
            {
                return false;
            }

            int decodeLen = blocks * AesBlockSize;
            Span<byte> plain = stackalloc byte[MaximumDirectHeaderBytes];
            Span<byte> slice = plain.Slice(0, decodeLen);
            ReadOnlySpan<byte> cipherSpan = head.Bytes.AsSpan(dataOffset, decodeLen);
            cipher.DecryptEcb(cipherSpan, slice, PaddingMode.None);

            for (int i = 0; i < AesBlockSize; i++)
            {
                slice[i] ^= iv[i];
            }

            for (int i = AesBlockSize; i < decodeLen; i++)
            {
                slice[i] ^= cipherSpan[i - AesBlockSize];
            }

            return ValidateDecryptedBundleHeader(slice, head.Length - dataOffset, AesBlockSize, allowPkcs7Padding: true, out usesPkcs7Padding);
        }

        private static bool TryVerifyAesEcbHeader(
            Aes cipher,
            FileHeadSample head,
            out bool usesPkcs7Padding)
        {
            usesPkcs7Padding = false;
            int available = Math.Min(head.Bytes.Length, MaximumDirectHeaderBytes);
            int blocks = available / AesBlockSize;
            if (blocks < 2)
            {
                return false;
            }

            int decodeLen = blocks * AesBlockSize;
            Span<byte> plain = stackalloc byte[MaximumDirectHeaderBytes];
            Span<byte> slice = plain.Slice(0, decodeLen);
            cipher.DecryptEcb(head.Bytes.AsSpan(0, decodeLen), slice, PaddingMode.None);
            return ValidateDecryptedBundleHeader(slice, head.Length, AesBlockSize, allowPkcs7Padding: true, out usesPkcs7Padding);
        }

        private static bool TryVerifyAesCbcFromBlock1(
            Aes cipher,
            FileHeadSample head,
            ReadOnlySpan<byte> plainBlock1,
            out bool usesPkcs7Padding)
        {
            usesPkcs7Padding = false;
            if (head.Bytes.Length < 64 || head.Length % AesBlockSize != 0)
            {
                return false;
            }

            Span<byte> plain = stackalloc byte[48];
            plainBlock1.CopyTo(plain.Slice(0, AesBlockSize));

            cipher.DecryptEcb(head.Bytes.AsSpan(32, 32), plain.Slice(AesBlockSize, 32), PaddingMode.None);
            for (int i = 0; i < 32; i++)
            {
                plain[AesBlockSize + i] ^= head.Bytes[AesBlockSize + i];
            }

            int end = 2;
            while (end < plain.Length && plain[end] != 0 && end - 2 <= 32)
            {
                end++;
            }

            int revLen = end - 2;
            if (revLen < 3 || revLen > 32 || end + 9 > plain.Length)
            {
                return false;
            }

            bool hasDigit = false;
            bool hasDot = false;
            for (int i = 2; i < end; i++)
            {
                byte c = plain[i];
                if (c is >= (byte)'0' and <= (byte)'9')
                {
                    hasDigit = true;
                }
                else if (c == (byte)'.')
                {
                    hasDot = true;
                }
                else if (c is not ((>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (byte)'_' or (byte)'-'))
                {
                    return false;
                }
            }

            if (!hasDigit || !hasDot)
            {
                return false;
            }

            long declaredSize = BinaryPrimitives.ReadInt64BigEndian(plain.Slice(end + 1, 8));
            if (declaredSize <= 0 || declaredSize > head.Length)
            {
                return false;
            }

            long diff = head.Length - declaredSize;
            if (diff == 0)
            {
                usesPkcs7Padding = false;
                return true;
            }

            if (diff >= 1 && diff <= AesBlockSize)
            {
                usesPkcs7Padding = true;
                return true;
            }

            return false;
        }

        private static CapturedKey? IdentifyAesCtrByFileHeads(
            Aes cipher,
            ReadOnlySpan<byte> key,
            FileHeadSample head,
            IReadOnlyList<byte[]>? candidateIvs)
        {
            if (head.Bytes.Length < 32)
            {
                return null;
            }

            Span<byte> zeroIv = stackalloc byte[AesBlockSize];
            zeroIv.Clear();
            if (TryVerifyAesCtrWithIv(cipher, head, zeroIv, dataOffset: 0, out uint counterStart, out bool littleEndian))
            {
                return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ctr, padding: false, counterStart, littleEndian);
            }

            if (head.Bytes.Length >= 48
                && TryVerifyAesCtrWithIv(cipher, head, head.Bytes.AsSpan(0, AesBlockSize), dataOffset: AesBlockSize, out counterStart, out littleEndian))
            {
                return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ctr, padding: false, counterStart, littleEndian);
            }

            if (candidateIvs != null && candidateIvs.Count > 0)
            {
                Span<byte> paddedIv = stackalloc byte[AesBlockSize];
                int tested = 0;
                for (int idx = 0; idx < candidateIvs.Count && tested < MaximumDirectStreamIvChecks; idx++)
                {
                    byte[] iv = candidateIvs[idx];
                    if (iv.Length == AesBlockSize)
                    {
                        tested++;
                        if (TryVerifyAesCtrWithIv(cipher, head, iv, dataOffset: 0, out counterStart, out littleEndian))
                        {
                            return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ctr, padding: false, counterStart, littleEndian);
                        }
                    }
                    else if (iv.Length == 12)
                    {
                        paddedIv.Clear();
                        iv.CopyTo(paddedIv);
                        tested++;
                        if (TryVerifyAesCtrWithIv(cipher, head, paddedIv, dataOffset: 0, out counterStart, out littleEndian))
                        {
                            return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ctr, padding: false, counterStart, littleEndian);
                        }
                    }
                }
            }

            return null;
        }

        private static bool TryVerifyAesCtrWithIv(
            Aes cipher,
            FileHeadSample head,
            ReadOnlySpan<byte> iv16,
            int dataOffset,
            out uint matchedCounterStart,
            out bool matchedLittleEndian)
        {
            matchedCounterStart = 0;
            matchedLittleEndian = false;
            int available = head.Bytes.Length - dataOffset;
            if (available < 32)
            {
                return false;
            }

            Span<byte> counter = stackalloc byte[AesBlockSize];
            Span<byte> keystream = stackalloc byte[AesBlockSize];
            Span<byte> first8 = stackalloc byte[8];
            ReadOnlySpan<byte> cipherHead = head.Bytes.AsSpan(dataOffset, 8);

            // CounterStart == 0 (block 0 counter is identical for big-endian and little-endian)
            cipher.EncryptEcb(iv16, keystream, PaddingMode.None);
            for (int i = 0; i < 8; i++)
            {
                first8[i] = (byte)(cipherHead[i] ^ keystream[i]);
            }

            if (StartsWithUnityBundleMagic(first8))
            {
                if (TryVerifyAesCtrFullHeader(cipher, head, iv16, dataOffset, counterStart: 0, littleEndian: false))
                {
                    matchedCounterStart = 0;
                    matchedLittleEndian = false;
                    return true;
                }

                if (TryVerifyAesCtrFullHeader(cipher, head, iv16, dataOffset, counterStart: 0, littleEndian: true))
                {
                    matchedCounterStart = 0;
                    matchedLittleEndian = true;
                    return true;
                }
            }

            // CounterStart == 1, big-endian
            BuildCounterBlock(iv16, 1, littleEndian: false, counter);
            cipher.EncryptEcb(counter, keystream, PaddingMode.None);
            for (int i = 0; i < 8; i++)
            {
                first8[i] = (byte)(cipherHead[i] ^ keystream[i]);
            }

            if (StartsWithUnityBundleMagic(first8)
                && TryVerifyAesCtrFullHeader(cipher, head, iv16, dataOffset, counterStart: 1, littleEndian: false))
            {
                matchedCounterStart = 1;
                matchedLittleEndian = false;
                return true;
            }

            // CounterStart == 1, little-endian
            BuildCounterBlock(iv16, 1, littleEndian: true, counter);
            cipher.EncryptEcb(counter, keystream, PaddingMode.None);
            for (int i = 0; i < 8; i++)
            {
                first8[i] = (byte)(cipherHead[i] ^ keystream[i]);
            }

            if (StartsWithUnityBundleMagic(first8)
                && TryVerifyAesCtrFullHeader(cipher, head, iv16, dataOffset, counterStart: 1, littleEndian: true))
            {
                matchedCounterStart = 1;
                matchedLittleEndian = true;
                return true;
            }

            return false;
        }

        private static bool TryVerifyAesCtrFullHeader(
            Aes cipher,
            FileHeadSample head,
            ReadOnlySpan<byte> iv16,
            int dataOffset,
            uint counterStart,
            bool littleEndian)
        {
            int decodeLen = Math.Min(head.Bytes.Length - dataOffset, MaximumDirectHeaderBytes);
            Span<byte> plain = stackalloc byte[MaximumDirectHeaderBytes];
            Span<byte> counter = stackalloc byte[AesBlockSize];
            Span<byte> keystream = stackalloc byte[AesBlockSize];

            int offset = 0;
            ulong blockIndex = 0;
            while (offset < decodeLen)
            {
                BuildCounterBlock(iv16, blockIndex + counterStart, littleEndian, counter);
                cipher.EncryptEcb(counter, keystream, PaddingMode.None);
                int count = Math.Min(AesBlockSize, decodeLen - offset);
                for (int i = 0; i < count; i++)
                {
                    plain[offset + i] = (byte)(head.Bytes[dataOffset + offset + i] ^ keystream[i]);
                }

                offset += count;
                blockIndex++;
            }

            return ValidateDecryptedBundleHeader(plain.Slice(0, decodeLen), head.Length - dataOffset, blockSize: 0, allowPkcs7Padding: false, out _);
        }

        private static CapturedKey? IdentifyChaCha20ByFileHeads(
            ReadOnlySpan<byte> key32,
            FileHeadSample head,
            IReadOnlyList<byte[]>? candidateIvs)
        {
            if (key32.Length != 32 || head.Bytes.Length < 32)
            {
                return null;
            }

            Span<byte> zeroNonce = stackalloc byte[12];
            zeroNonce.Clear();
            if (TryVerifyChaCha20WithNonce(key32, head, zeroNonce, dataOffset: 0, out uint counterStart))
            {
                return new CapturedKey(key32.ToArray(), CapturedCipherKind.ChaCha20, CapturedCipherMode.Stream, padding: false, counterStart, counterLittleEndian: false);
            }

            if (head.Bytes.Length >= 44
                && TryVerifyChaCha20WithNonce(key32, head, head.Bytes.AsSpan(0, 12), dataOffset: 12, out counterStart))
            {
                return new CapturedKey(key32.ToArray(), CapturedCipherKind.ChaCha20, CapturedCipherMode.Stream, padding: false, counterStart, counterLittleEndian: false);
            }

            if (candidateIvs != null && candidateIvs.Count > 0)
            {
                int tested = 0;
                for (int idx = 0; idx < candidateIvs.Count && tested < MaximumDirectStreamIvChecks; idx++)
                {
                    byte[] iv = candidateIvs[idx];
                    if (iv.Length != 12)
                    {
                        continue;
                    }

                    tested++;
                    if (TryVerifyChaCha20WithNonce(key32, head, iv, dataOffset: 0, out counterStart))
                    {
                        return new CapturedKey(key32.ToArray(), CapturedCipherKind.ChaCha20, CapturedCipherMode.Stream, padding: false, counterStart, counterLittleEndian: false);
                    }
                }
            }

            return null;
        }

        private static bool TryVerifyChaCha20WithNonce(
            ReadOnlySpan<byte> key32,
            FileHeadSample head,
            ReadOnlySpan<byte> nonce12,
            int dataOffset,
            out uint matchedCounterStart)
        {
            matchedCounterStart = 0;
            int decodeLen = Math.Min(head.Bytes.Length - dataOffset, MaximumDirectHeaderBytes);
            if (decodeLen < 32)
            {
                return false;
            }

            Span<byte> keystream = stackalloc byte[64];
            Span<byte> first8 = stackalloc byte[8];
            Span<byte> plain = stackalloc byte[MaximumDirectHeaderBytes];
            ReadOnlySpan<byte> cipherHead = head.Bytes.AsSpan(dataOffset, 8);

            for (uint counterStart = 0; counterStart <= 1; counterStart++)
            {
                CipherTransformStream.GenerateChaCha20Block(key32, nonce12, counterStart, keystream);
                for (int i = 0; i < 8; i++)
                {
                    first8[i] = (byte)(cipherHead[i] ^ keystream[i]);
                }

                if (!StartsWithUnityBundleMagic(first8))
                {
                    continue;
                }

                int firstCount = Math.Min(64, decodeLen);
                for (int i = 0; i < firstCount; i++)
                {
                    plain[i] = (byte)(head.Bytes[dataOffset + i] ^ keystream[i]);
                }

                int offset = firstCount;
                uint blockCounter = unchecked(counterStart + 1);
                while (offset < decodeLen)
                {
                    CipherTransformStream.GenerateChaCha20Block(key32, nonce12, blockCounter, keystream);
                    int count = Math.Min(64, decodeLen - offset);
                    for (int i = 0; i < count; i++)
                    {
                        plain[offset + i] = (byte)(head.Bytes[dataOffset + offset + i] ^ keystream[i]);
                    }

                    offset += count;
                    blockCounter = unchecked(blockCounter + 1);
                }

                if (ValidateDecryptedBundleHeader(plain.Slice(0, decodeLen), head.Length - dataOffset, blockSize: 0, allowPkcs7Padding: false, out _))
                {
                    matchedCounterStart = counterStart;
                    return true;
                }
            }

            return false;
        }

        private static CapturedKey? IdentifyByProbes(Aes? existingCipher, ReadOnlySpan<byte> key, KeyValidationContext context)
        {
            if (context.Probes.Count == 0)
            {
                return null;
            }

            Aes cipher = existingCipher ?? GetAes(key);
            Span<byte> block = stackalloc byte[AesBlockSize];
            Span<byte> counter = stackalloc byte[AesBlockSize];
            Span<byte> prevKeystream = stackalloc byte[AesBlockSize];
            Span<byte> currKeystream = stackalloc byte[AesBlockSize];
            Span<byte> prevCounter = stackalloc byte[AesBlockSize];
            Span<byte> currCounter = stackalloc byte[AesBlockSize];
            foreach (KnownPlainProbe probe in context.Probes)
            {
                if (probe.BlockAligned)
                {
                    cipher.DecryptEcb(probe.CipherBlock, block, PaddingMode.None);
                    if (probe.Offset == 0 && block.SequenceEqual(probe.PlainBlock))
                    {
                        return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ecb, probe.Padding);
                    }

                    for (int i = 0; i < AesBlockSize; i++)
                    {
                        block[i] ^= probe.PreviousCipherBlock[i];
                    }

                    if (block.SequenceEqual(probe.PlainBlock))
                    {
                        return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Cbc, probe.Padding);
                    }
                }

                if (probe.Padding)
                {
                    continue;
                }

                if (probe.Offset == 16)
                {
                    for (int variant = 0; variant < 4; variant++)
                    {
                        uint start = (uint)(variant & 1);
                        bool littleEndian = (variant & 2) != 0;
                        BuildCounterBlock(probe.IvBlock, (ulong)probe.BlockIndex + start, littleEndian, counter);
                        cipher.EncryptEcb(counter, block, PaddingMode.None);
                        for (int i = 0; i < AesBlockSize; i++)
                        {
                            block[i] ^= probe.CipherBlock[i];
                        }

                        if (block.SequenceEqual(probe.PlainBlock))
                        {
                            return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ctr, false, start, littleEndian);
                        }
                    }
                }
                else if (probe.Offset == 0)
                {
                    for (int i = 0; i < AesBlockSize; i++)
                    {
                        prevKeystream[i] = (byte)(probe.PreviousCipherBlock[i] ^ probe.PreviousPlainBlock[i]);
                        currKeystream[i] = (byte)(probe.CipherBlock[i] ^ probe.PlainBlock[i]);
                    }

                    cipher.DecryptEcb(prevKeystream, prevCounter, PaddingMode.None);
                    cipher.DecryptEcb(currKeystream, currCounter, PaddingMode.None);

                    BuildCounterBlock(prevCounter, 1, littleEndian: false, counter);
                    if (counter.SequenceEqual(currCounter))
                    {
                        return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ctr, false, counterStart: 0, counterLittleEndian: false);
                    }

                    BuildCounterBlock(prevCounter, 1, littleEndian: true, counter);
                    if (counter.SequenceEqual(currCounter))
                    {
                        return new CapturedKey(key.ToArray(), CapturedCipherKind.Aes, CapturedCipherMode.Ctr, false, counterStart: 0, counterLittleEndian: true);
                    }
                }
            }

            return null;
        }

        private static CapturedKey? IdentifyRijndael(ReadOnlySpan<byte> key, KeyValidationContext context, int requiredMatches)
        {
            rijndaelSchedule ??= new uint[RijndaelBlockCipher.MaxKeyScheduleWords];
            int rounds = RijndaelBlockCipher.ExpandDecryptKey(key, 256, rijndaelSchedule);
            if (rounds < 0)
            {
                return null;
            }

            const int blockSize = 32;
            FileHeadSample? head = context.FirstAligned32Head;
            if (head != null && head.Bytes.Length >= blockSize && head.Length % blockSize == 0)
            {
                Span<byte> dec0 = stackalloc byte[blockSize];
                Span<byte> zeroIv = stackalloc byte[blockSize];
                zeroIv.Clear();
                RijndaelBlockCipher.DecryptBlock(rijndaelSchedule, 256, rounds, head.Bytes.AsSpan(0, blockSize), dec0);
                if (StartsWithUnityBundleMagic(dec0)
                    && TryVerifyRijndaelCbcHeader(rijndaelSchedule, rounds, head, zeroIv, dataOffset: 0, out bool zeroIvPadding))
                {
                    return new CapturedKey(key.ToArray(), CapturedCipherKind.Rijndael256, CapturedCipherMode.Cbc, zeroIvPadding);
                }

                if (head.Bytes.Length >= blockSize * 2 && head.Length >= blockSize * 2)
                {
                    Span<byte> dec1 = stackalloc byte[blockSize];
                    RijndaelBlockCipher.DecryptBlock(rijndaelSchedule, 256, rounds, head.Bytes.AsSpan(blockSize, blockSize), dec1);
                    for (int i = 0; i < blockSize; i++)
                    {
                        dec1[i] ^= head.Bytes[i];
                    }

                    if (StartsWithUnityBundleMagic(dec1)
                        && TryVerifyRijndaelCbcHeader(rijndaelSchedule, rounds, head, head.Bytes.AsSpan(0, blockSize), dataOffset: blockSize, out bool prefixPadding))
                    {
                        return new CapturedKey(key.ToArray(), CapturedCipherKind.Rijndael256, CapturedCipherMode.Cbc, prefixPadding);
                    }
                }
            }

            if (requiredMatches <= 0 || context.Tails.Count < requiredMatches)
            {
                return null;
            }

            Span<byte> block = stackalloc byte[blockSize];
            int cbc = 0;
            int ecb = 0;
            int eligible = 0;
            foreach (FileTail tail in context.Tails)
            {
                if (tail.Length % blockSize != 0)
                {
                    continue;
                }

                RijndaelBlockCipher.DecryptBlock(rijndaelSchedule, 256, rounds, tail.Bytes.AsSpan(32, blockSize), block);
                eligible++;
                if (HasValidPadding(block))
                {
                    ecb++;
                }

                for (int i = 0; i < blockSize; i++)
                {
                    block[i] ^= tail.Bytes[i];
                }

                if (HasValidPadding(block))
                {
                    cbc++;
                }
            }

            if (eligible < requiredMatches)
            {
                return null;
            }

            if (cbc >= requiredMatches)
            {
                return new CapturedKey(key.ToArray(), CapturedCipherKind.Rijndael256, CapturedCipherMode.Cbc, true);
            }

            return ecb >= requiredMatches
                ? new CapturedKey(key.ToArray(), CapturedCipherKind.Rijndael256, CapturedCipherMode.Ecb, true)
                : null;
        }

        private static bool TryVerifyRijndaelCbcHeader(
            ReadOnlySpan<uint> schedule,
            int rounds,
            FileHeadSample head,
            ReadOnlySpan<byte> iv32,
            int dataOffset,
            out bool usesPkcs7Padding)
        {
            const int blockSize = 32;
            usesPkcs7Padding = false;
            int available = Math.Min(head.Bytes.Length - dataOffset, MaximumDirectHeaderBytes);
            int blocks = available / blockSize;
            if (blocks < 1)
            {
                return false;
            }

            int decodeLen = blocks * blockSize;
            Span<byte> plain = stackalloc byte[MaximumDirectHeaderBytes];
            for (int b = 0; b < blocks; b++)
            {
                int off = b * blockSize;
                RijndaelBlockCipher.DecryptBlock(schedule, 256, rounds, head.Bytes.AsSpan(dataOffset + off, blockSize), plain.Slice(off, blockSize));
                ReadOnlySpan<byte> prev = b == 0 ? iv32 : head.Bytes.AsSpan(dataOffset + off - blockSize, blockSize);
                for (int i = 0; i < blockSize; i++)
                {
                    plain[off + i] ^= prev[i];
                }
            }

            return ValidateDecryptedBundleHeader(plain.Slice(0, decodeLen), head.Length - dataOffset, blockSize, allowPkcs7Padding: true, out usesPkcs7Padding);
        }

        internal static void BuildCounterBlock(ReadOnlySpan<byte> iv, ulong addition, bool littleEndian, Span<byte> target)
        {
            iv.CopyTo(target);
            ulong carry = addition;
            if (littleEndian)
            {
                for (int i = 0; i < target.Length && carry != 0; i++)
                {
                    ulong sum = target[i] + (carry & 0xFFUL);
                    target[i] = (byte)sum;
                    carry = (carry >> 8) + (sum >> 8);
                }
            }
            else
            {
                for (int i = target.Length - 1; i >= 0 && carry != 0; i--)
                {
                    ulong sum = target[i] + (carry & 0xFFUL);
                    target[i] = (byte)sum;
                    carry = (carry >> 8) + (sum >> 8);
                }
            }
        }

        internal static void SubtractCounterBlock(ReadOnlySpan<byte> counter, ulong subtraction, bool littleEndian, Span<byte> target)
        {
            counter.CopyTo(target);
            ulong borrow = subtraction;
            if (littleEndian)
            {
                for (int i = 0; i < target.Length && borrow != 0; i++)
                {
                    ulong sub = borrow & 0xFFUL;
                    ulong nextBorrow = borrow >> 8;
                    if (target[i] < sub)
                    {
                        target[i] = (byte)(target[i] + 256UL - sub);
                        nextBorrow++;
                    }
                    else
                    {
                        target[i] = (byte)(target[i] - sub);
                    }

                    borrow = nextBorrow;
                }
            }
            else
            {
                for (int i = target.Length - 1; i >= 0 && borrow != 0; i--)
                {
                    ulong sub = borrow & 0xFFUL;
                    ulong nextBorrow = borrow >> 8;
                    if (target[i] < sub)
                    {
                        target[i] = (byte)(target[i] + 256UL - sub);
                        nextBorrow++;
                    }
                    else
                    {
                        target[i] = (byte)(target[i] - sub);
                    }

                    borrow = nextBorrow;
                }
            }
        }

        private static Aes GetAes(ReadOnlySpan<byte> key)
        {
            aes ??= Aes.Create();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            if (key.Length == 16)
            {
                aesKey16 ??= new byte[16];
                key.CopyTo(aesKey16);
                aes.Key = aesKey16;
            }
            else if (key.Length == 24)
            {
                aesKey24 ??= new byte[24];
                key.CopyTo(aesKey24);
                aes.Key = aesKey24;
            }
            else
            {
                aesKey32 ??= new byte[32];
                key.CopyTo(aesKey32);
                aes.Key = aesKey32;
            }

            return aes;
        }

        private static bool HasValidPadding(ReadOnlySpan<byte> block)
        {
            int pad = block[block.Length - 1];
            if (pad < 1 || pad > block.Length)
            {
                return false;
            }

            for (int i = block.Length - pad; i < block.Length; i++)
            {
                if (block[i] != pad)
                {
                    return false;
                }
            }

            return true;
        }

        private static List<byte[]> CollectChunkIvCandidates(
            ReadOnlySpan<byte> data,
            IReadOnlyList<byte[]> contextIvs,
            IDictionary<string, byte[]>? globalIvs)
        {
            var local = new List<byte[]>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var deferredPlainStrings = new List<byte[]>();

            void AddIvCandidate(ReadOnlySpan<byte> candidate)
            {
                if (candidate.Length is not (12 or 16) || candidate.IndexOfAnyExcept((byte)0) < 0)
                {
                    return;
                }

                string hex = Convert.ToHexString(candidate);
                if (!seen.Add(hex))
                {
                    return;
                }

                byte[] copy = candidate.ToArray();
                if (local.Count < MaximumIvCandidatesPerScan)
                {
                    local.Add(copy);
                }

                TryRecordGlobalIv(globalIvs, hex, copy);
            }

            Span<byte> decoded = stackalloc byte[32];

            // Pass 1: Managed byte[] arrays (exact 12/16B or ASCII hex/base64 encoding 12/16B).
            for (int offset = 32; offset + 12 <= data.Length; offset += 8)
            {
                long length = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 8, 8));
                if (length < 12 || length > 32)
                {
                    continue;
                }

                if (BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 16, 8)) != 0
                    || BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 24, 8)) != 0)
                {
                    continue;
                }

                long classPointer = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 32, 8));
                if (classPointer <= 0 || (ulong)classPointer > MaximumClassPointer || offset + length > data.Length)
                {
                    continue;
                }

                ReadOnlySpan<byte> bytes = data.Slice(offset, (int)length);
                if (length is 12 or 16)
                {
                    AddIvCandidate(bytes);
                }

                if (IsPrintableAscii(bytes))
                {
                    if (length is 24 or 32 && TryDecodeHex(bytes, decoded, out int hexWritten) && hexWritten is 12 or 16)
                    {
                        AddIvCandidate(decoded.Slice(0, hexWritten));
                    }

                    if (length is 16 or 22 or 24 && TryDecodeBase64(bytes, decoded, out int b64Written) && b64Written is 12 or 16)
                    {
                        AddIvCandidate(decoded.Slice(0, b64Written));
                    }
                }
            }

            // Pass 2: Managed strings (hex/base64 prioritized; plain 12/16-char ASCII deferred & bounded).
            Span<byte> chars = stackalloc byte[32];
            for (int offset = 20; offset + 24 <= data.Length; offset += 8)
            {
                int length = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset - 4, 4));
                if (length < 12 || length > 32)
                {
                    continue;
                }

                long classPointer = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 20, 8));
                if (classPointer <= 0 || (ulong)classPointer > MaximumClassPointer || offset + (long)length * 2 > data.Length)
                {
                    continue;
                }

                bool ascii = true;
                for (int i = 0; i < length; i++)
                {
                    if (data[offset + i * 2 + 1] != 0)
                    {
                        ascii = false;
                        break;
                    }

                    byte ch = data[offset + i * 2];
                    if (ch < 0x20 || ch > 0x7E)
                    {
                        ascii = false;
                        break;
                    }

                    chars[i] = ch;
                }

                if (!ascii)
                {
                    continue;
                }

                ReadOnlySpan<byte> text = chars.Slice(0, length);
                if (length is 24 or 32 && TryDecodeHex(text, decoded, out int hexWritten) && hexWritten is 12 or 16)
                {
                    AddIvCandidate(decoded.Slice(0, hexWritten));
                }

                if (length is 16 or 22 or 24 && TryDecodeBase64(text, decoded, out int b64Written) && b64Written is 12 or 16)
                {
                    AddIvCandidate(decoded.Slice(0, b64Written));
                }

                if (length is 12 or 16 && deferredPlainStrings.Count < MaximumPlainStringIvsPerChunk)
                {
                    deferredPlainStrings.Add(text.ToArray());
                }
            }

            foreach (byte[] plainIv in deferredPlainStrings)
            {
                AddIvCandidate(plainIv);
            }

            for (int i = 0; i < contextIvs.Count && local.Count < MaximumIvCandidatesPerScan; i++)
            {
                byte[] iv = contextIvs[i];
                if (iv.Length is not (12 or 16) || iv.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                {
                    continue;
                }

                if (seen.Add(Convert.ToHexString(iv)))
                {
                    local.Add(iv);
                }
            }

            return local;
        }

        private static void TryRecordGlobalIv(IDictionary<string, byte[]>? globalIvs, string hex, byte[] iv)
        {
            if (globalIvs == null)
            {
                return;
            }

            if (globalIvs is ConcurrentDictionary<string, byte[]> concurrent)
            {
                if (concurrent.Count < MaximumIvCandidatesPerScan)
                {
                    concurrent.TryAdd(hex, iv);
                }
            }
            else if (globalIvs.Count < MaximumIvCandidatesPerScan && !globalIvs.ContainsKey(hex))
            {
                globalIvs[hex] = iv;
            }
        }

        private static bool IsPrintableAscii(ReadOnlySpan<byte> bytes)
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] < 0x20 || bytes[i] > 0x7E)
                {
                    return false;
                }
            }

            return true;
        }

        private static void ScanManagedArrays(
            ReadOnlySpan<byte> data,
            KeyValidationContext context,
            IDictionary<string, CapturedKey> keys,
            IReadOnlyList<byte[]>? chunkIvs)
        {
            int required = Math.Min(2, context.Tails.Count);
            int strict = context.Tails.Count;
            bool hasDirectHeads = context.FileHeadSamples.Count > 0;
            int minLength = hasDirectHeads ? 4 : 16;

            for (int offset = 32; offset + minLength <= data.Length; offset += 8)
            {
                long length = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 8, 8));
                if (length < minLength || length > MaximumWindowArrayBytes)
                {
                    continue;
                }

                if (BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 16, 8)) != 0
                    || BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 24, 8)) != 0)
                {
                    continue;
                }

                long classPointer = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 32, 8));
                if (classPointer <= 0 || (ulong)classPointer > MaximumClassPointer || offset + length > data.Length)
                {
                    continue;
                }

                ReadOnlySpan<byte> bytes = data.Slice(offset, (int)length);
                if (length is 16 or 24 or 32)
                {
                    Add(keys, Identify(bytes, context, true, required, chunkIvs));
                }
                else if (hasDirectHeads)
                {
                    Add(keys, IdentifyXor(bytes, context));
                }

                AddTextCandidates(bytes, context, keys, required, chunkIvs);
                if (length > 32)
                {
                    for (int start = 0; start + 16 <= length; start += 8)
                    {
                        for (int size = 32; size >= 16; size -= 8)
                        {
                            if (start + size <= length)
                            {
                                Add(keys, Identify(bytes.Slice(start, size), context, false, strict, chunkIvs));
                            }
                        }
                    }
                }
            }
        }

        private static void ScanManagedStrings(
            ReadOnlySpan<byte> data,
            KeyValidationContext context,
            IDictionary<string, CapturedKey> keys,
            IReadOnlyList<byte[]>? chunkIvs)
        {
            int required = Math.Min(2, context.Tails.Count);
            bool hasDirectHeads = context.FileHeadSamples.Count > 0;
            int minLength = hasDirectHeads ? 4 : 16;
            int maxLength = hasDirectHeads ? MaximumTextLength : 64;
            Span<byte> chars = stackalloc byte[MaximumTextLength];
            Span<byte> decoded = stackalloc byte[64];

            for (int offset = 20; offset + minLength * 2 <= data.Length; offset += 8)
            {
                int length = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset - 4, 4));
                if (length < minLength || length > maxLength)
                {
                    continue;
                }

                long classPointer = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset - 20, 8));
                if (classPointer <= 0 || (ulong)classPointer > MaximumClassPointer || offset + (long)length * 2 > data.Length)
                {
                    continue;
                }

                bool ascii = true;
                for (int i = 0; i < length; i++)
                {
                    if (data[offset + i * 2 + 1] != 0)
                    {
                        ascii = false;
                        break;
                    }

                    chars[i] = data[offset + i * 2];
                }

                if (!ascii)
                {
                    continue;
                }

                ReadOnlySpan<byte> text = chars.Slice(0, length);
                if (length is 16 or 24 or 32)
                {
                    Add(keys, Identify(text, context, true, required, chunkIvs));
                }
                else if (hasDirectHeads && length <= MaximumWindowArrayBytes)
                {
                    Add(keys, IdentifyXor(text, context));
                }

                if (length is 32 or 48 or 64 && TryDecodeHex(text, decoded, out int written))
                {
                    Add(keys, Identify(decoded.Slice(0, written), context, true, required, chunkIvs));
                }
                else if (hasDirectHeads && (length & 1) == 0 && length >= 8 && TryDecodeHex(text, decoded, out written))
                {
                    Add(keys, IdentifyXor(decoded.Slice(0, written), context));
                }

                if (length is 22 or 24 or 32 or 43 or 44 && TryDecodeBase64(text, decoded, out written) && written is 16 or 24 or 32)
                {
                    Add(keys, Identify(decoded.Slice(0, written), context, true, required, chunkIvs));
                }
                else if (hasDirectHeads && length >= 6 && length <= 88 && TryDecodeBase64(text, decoded, out written) && written is >= 4 and <= MaximumWindowArrayBytes)
                {
                    Add(keys, IdentifyXor(decoded.Slice(0, written), context));
                }
            }
        }

        private static void AddTextCandidates(
            ReadOnlySpan<byte> bytes,
            KeyValidationContext context,
            IDictionary<string, CapturedKey> keys,
            int required,
            IReadOnlyList<byte[]>? chunkIvs)
        {
            if (!IsPrintableAscii(bytes))
            {
                return;
            }

            Span<byte> decoded = stackalloc byte[64];
            if (bytes.Length is 32 or 48 or 64 && TryDecodeHex(bytes, decoded, out int written))
            {
                Add(keys, Identify(decoded.Slice(0, written), context, true, required, chunkIvs));
            }
            else if (context.FileHeadSamples.Count > 0 && (bytes.Length & 1) == 0 && bytes.Length >= 8 && TryDecodeHex(bytes, decoded, out written))
            {
                Add(keys, IdentifyXor(decoded.Slice(0, written), context));
            }

            if (bytes.Length is 22 or 24 or 32 or 43 or 44 && TryDecodeBase64(bytes, decoded, out written) && written is 16 or 24 or 32)
            {
                Add(keys, Identify(decoded.Slice(0, written), context, true, required, chunkIvs));
            }
            else if (context.FileHeadSamples.Count > 0 && bytes.Length >= 6 && TryDecodeBase64(bytes, decoded, out written) && written is >= 4 and <= MaximumWindowArrayBytes)
            {
                Add(keys, IdentifyXor(decoded.Slice(0, written), context));
            }
        }

        private static void Add(IDictionary<string, CapturedKey> keys, CapturedKey? key)
        {
            if (key != null)
            {
                keys[key.Id] = key;
            }
        }

        private static bool TryDecodeHex(ReadOnlySpan<byte> text, Span<byte> output, out int written)
        {
            written = 0;
            for (int i = 0; i + 1 < text.Length; i += 2)
            {
                int high = HexValue(text[i]);
                int low = HexValue(text[i + 1]);
                if (high < 0 || low < 0 || written >= output.Length)
                {
                    return false;
                }

                output[written++] = (byte)(high << 4 | low);
            }

            return written > 0;
        }

        private static int HexValue(byte value)
        {
            if (value is >= (byte)'0' and <= (byte)'9')
            {
                return value - '0';
            }

            if (value is >= (byte)'a' and <= (byte)'f')
            {
                return value - 'a' + 10;
            }

            return value is >= (byte)'A' and <= (byte)'F' ? value - 'A' + 10 : -1;
        }

        private static bool TryDecodeBase64(ReadOnlySpan<byte> text, Span<byte> output, out int written)
        {
            written = 0;
            uint accumulator = 0;
            int bits = 0;
            int padding = 0;
            for (int i = 0; i < text.Length; i++)
            {
                byte value = text[i];
                if (value == (byte)'=')
                {
                    padding++;
                    continue;
                }

                if (padding > 0)
                {
                    return false;
                }

                int digit = Base64Value(value);
                if (digit < 0)
                {
                    return false;
                }

                accumulator = (accumulator << 6) | (uint)digit;
                bits += 6;
                if (bits >= 8)
                {
                    bits -= 8;
                    if (written >= output.Length)
                    {
                        return false;
                    }

                    output[written++] = (byte)(accumulator >> bits);
                }
            }

            return written > 0 && (padding == 0 || text.Length % 4 == 0);
        }

        private static int Base64Value(byte value)
        {
            if (value is >= (byte)'A' and <= (byte)'Z')
            {
                return value - 'A';
            }

            if (value is >= (byte)'a' and <= (byte)'z')
            {
                return value - 'a' + 26;
            }

            if (value is >= (byte)'0' and <= (byte)'9')
            {
                return value - '0' + 52;
            }

            return value == (byte)'+' ? 62 : value == (byte)'/' ? 63 : -1;
        }

        private static void ScanPlaintextBundles(ReadOnlySpan<byte> data, int maxDumpBytes, IDictionary<string, PlaintextBundleDump> dumps, long address)
        {
            int position = 0;
            while (position + 48 <= data.Length)
            {
                int found = data.Slice(position).IndexOf("UnityFS\0"u8);
                if (found < 0)
                {
                    break;
                }

                int at = position + found;
                position = at + 8;
                if (at + 48 > data.Length || !TryReadBundleHeader(data.Slice(at), out long declaredSize, out string revision))
                {
                    continue;
                }

                int available = Math.Min(maxDumpBytes, data.Length - at);
                if (available < PlaintextBundleDump.IdentityBytes)
                {
                    continue;
                }

                var dump = new PlaintextBundleDump(data.Slice(at, available).ToArray(), declaredSize, revision, address + at);
                if (!dumps.TryGetValue(dump.Id, out PlaintextBundleDump? existing) || existing.Data.Length < dump.Data.Length)
                {
                    dumps[dump.Id] = dump;
                }
            }
        }
    }
}
