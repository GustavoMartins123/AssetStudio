#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;

namespace AssetStudio
{
    /// <summary>
    /// Algebraic checksum validation formula for an 8-byte obfuscated bundle preamble.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ObfuscatedPreambleFormula
    {
        /// <summary>
        /// Verifies <c>w1 == (((x &lt;&lt; ShiftLeft) &amp; 0xFFFF0000u) ^ RotateRight(x, RotateBits) ^ Xor1)</c>
        /// where <c>x = w0 ^ Xor0</c>.
        /// </summary>
        ShiftLeftRotateRight = 0,

        /// <summary>
        /// Verifies <c>w1 == (rot ^ ((rot &lt;&lt; 16) ^ Xor1))</c>
        /// where <c>rot = RotateRight(w0 ^ Xor0, RotateBits)</c>.
        /// </summary>
        RotateRightShiftLeft16 = 1
    }

    /// <summary>
    /// Field ordering layout inside an obfuscated 40/48-byte bundle header and its blocks/directory tables.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ObfuscatedHeaderFieldLayout
    {
        /// <summary>
        /// Layout A: big-endian 32-byte header body (<c>u16, u32, u32, u32, u32, u16, u32, u16, u32, u16</c>),
        /// little-endian count raw XOR, block entry order <c>(u0, u1, u2, flagsRaw, u4)</c>,
        /// directory entry prefix 4x u32 + path + 1x u32.
        /// </summary>
        LayoutA = 0,

        /// <summary>
        /// Layout B: big-endian 32-byte header body (<c>u32, u16, u16, u32, u16, u32, u32, u16, u32, u32</c>),
        /// big-endian count raw XOR, block entry order <c>(flagsRaw, u0, u1, u2, u3)</c>,
        /// directory entry prefix 3x u32 + path + 2x u32.
        /// </summary>
        LayoutB = 1
    }

    /// <summary>
    /// Byte unmasking rule for null-terminated node paths inside obfuscated directory tables.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ObfuscatedPathMaskMode
    {
        None = 0,
        /// <summary>Each byte at index <c>i</c> is XORed with <c>(byte)((i ^ PathXorMask) &amp; 0xFF)</c>.</summary>
        IndexXorMask = 1,
        /// <summary>Each byte is XORed with constant <c>PathXorMask</c>.</summary>
        ConstantMask = 2
    }

    /// <summary>
    /// Storage block compression codec applied to compressed storage blocks in an obfuscated bundle.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ObfuscatedStorageCodecKind
    {
        StandardLz4 = 0,
        InterleavedBigEndianLz4 = 1,
        SwappedNibbleBigEndianLz4 = 2
    }

    /// <summary>
    /// Declarative, externally supplied profile describing an obfuscated UnityFS-style bundle container:
    /// algebraic preamble check, permuted XOR/bit-rotate header and directory masks, optional scatter-OFB
    /// block cipher material, and compressed storage block codec mapping.
    /// No proprietary keys, S-Boxes, or masks are embedded in code; all values are provided at runtime.
    /// </summary>
    public sealed class ObfuscatedBundleProfile
    {
        private ScatterOfbBlockCipher? _cachedCipher;
        private IBlockCompressionProvider? _cachedCodec;

        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("unityVersion")]
        public string DefaultUnityVersion { get; set; } = "5.x.x";

        [JsonPropertyName("unityRevision")]
        public string DefaultUnityRevision { get; set; } = "2021.3.0f1";

        [JsonPropertyName("preambleFormula")]
        public ObfuscatedPreambleFormula PreambleFormula { get; set; } = ObfuscatedPreambleFormula.ShiftLeftRotateRight;

        [JsonPropertyName("preambleXor0")]
        public uint PreambleXor0 { get; set; }

        [JsonPropertyName("preambleXor1")]
        public uint PreambleXor1 { get; set; }

        [JsonPropertyName("preambleShiftLeft")]
        public int PreambleShiftLeft { get; set; } = 2;

        [JsonPropertyName("preambleRotateBits")]
        public int PreambleRotateBits { get; set; } = 14;

        [JsonPropertyName("headerLayout")]
        public ObfuscatedHeaderFieldLayout HeaderLayout { get; set; } = ObfuscatedHeaderFieldLayout.LayoutA;

        [JsonPropertyName("compactHeaderSize")]
        public int CompactHeaderSize { get; set; } = 40;

        [JsonPropertyName("extendedHeaderSize")]
        public int ExtendedHeaderSize { get; set; } = 48;

        [JsonPropertyName("extendedHeaderEncFlagThreshold")]
        public uint ExtendedHeaderEncFlagThreshold { get; set; } = 7;

        /// <summary>
        /// Left bit-rotation count applied uniformly to decoded 16-bit, 32-bit, and 64-bit split fields.
        /// </summary>
        [JsonPropertyName("rotateLeftBits")]
        public int RotateLeftBits { get; set; } = 14;

        [JsonPropertyName("size32HalfXor")]
        public ushort Size32HalfXor { get; set; }

        [JsonPropertyName("size32Xor")]
        public uint Size32Xor { get; set; }

        [JsonPropertyName("size64HalfXor")]
        public uint Size64HalfXor { get; set; }

        [JsonPropertyName("size64Xor")]
        public ulong Size64Xor { get; set; }

        [JsonPropertyName("flagsXor")]
        public uint FlagsXor { get; set; }

        [JsonPropertyName("countLittleEndianXor")]
        public bool CountLittleEndianXor { get; set; } = true;

        [JsonPropertyName("blockCountRawXor")]
        public uint BlockCountRawXor { get; set; }

        [JsonPropertyName("blockCountXor")]
        public uint BlockCountXor { get; set; }

        [JsonPropertyName("blockFlagsRawXor")]
        public ushort BlockFlagsRawXor { get; set; }

        [JsonPropertyName("blockFlagsXor")]
        public ushort BlockFlagsXor { get; set; }

        [JsonPropertyName("nodeCountRawXor")]
        public uint NodeCountRawXor { get; set; }

        [JsonPropertyName("nodeCountXor")]
        public uint NodeCountXor { get; set; }

        [JsonPropertyName("nodeFlagsRawXor")]
        public uint NodeFlagsRawXor { get; set; }

        [JsonPropertyName("nodeFlagsXor")]
        public uint NodeFlagsXor { get; set; }

        [JsonPropertyName("pathMaskMode")]
        public ObfuscatedPathMaskMode PathMaskMode { get; set; } = ObfuscatedPathMaskMode.IndexXorMask;

        [JsonPropertyName("pathXorMask")]
        public byte PathXorMask { get; set; }

        [JsonPropertyName("compressedBlockCodecId")]
        public int CompressedBlockCodecId { get; set; } = InterleavedLz4BlockCodec.DefaultCodecId;

        [JsonPropertyName("storageCodecKind")]
        public ObfuscatedStorageCodecKind StorageCodecKind { get; set; } = ObfuscatedStorageCodecKind.InterleavedBigEndianLz4;

        [JsonPropertyName("encryptUncompressedBlocks")]
        public bool EncryptUncompressedBlocks { get; set; }

        [JsonPropertyName("scatterStride")]
        public int ScatterStride { get; set; } = ScatterOfbBlockCipher.DefaultStride;

        /// <summary>Optional precomputed 256-byte OFB keystream (512 hex chars).</summary>
        [JsonPropertyName("keystream256Hex")]
        public string? Keystream256Hex { get; set; }

        /// <summary>Optional 256-byte custom S-Box (512 hex chars) used with Key16Hex, Iv16Hex, and FeedbackXor64.</summary>
        [JsonPropertyName("sBox256Hex")]
        public string? SBox256Hex { get; set; }

        /// <summary>Optional 16-byte AES-128 key (32 hex chars).</summary>
        [JsonPropertyName("key16Hex")]
        public string? Key16Hex { get; set; }

        /// <summary>Optional 16-byte initial IV (32 hex chars).</summary>
        [JsonPropertyName("iv16Hex")]
        public string? Iv16Hex { get; set; }

        /// <summary>Optional 64-bit OFB feedback XOR constant.</summary>
        [JsonPropertyName("feedbackXor64")]
        public ulong FeedbackXor64 { get; set; }

        [JsonIgnore]
        public byte[]? PrecomputedKeystream256 { get; set; }

        [JsonIgnore]
        public byte[]? SBox256 { get; set; }

        [JsonIgnore]
        public byte[]? Key16 { get; set; }

        [JsonIgnore]
        public byte[]? Iv16 { get; set; }

        public ObfuscatedBundleProfile Clone()
        {
            return new ObfuscatedBundleProfile
            {
                Id = Id,
                Description = Description,
                Enabled = Enabled,
                DefaultUnityVersion = DefaultUnityVersion,
                DefaultUnityRevision = DefaultUnityRevision,
                PreambleFormula = PreambleFormula,
                PreambleXor0 = PreambleXor0,
                PreambleXor1 = PreambleXor1,
                PreambleShiftLeft = PreambleShiftLeft,
                PreambleRotateBits = PreambleRotateBits,
                HeaderLayout = HeaderLayout,
                CompactHeaderSize = CompactHeaderSize,
                ExtendedHeaderSize = ExtendedHeaderSize,
                ExtendedHeaderEncFlagThreshold = ExtendedHeaderEncFlagThreshold,
                RotateLeftBits = RotateLeftBits,
                Size32HalfXor = Size32HalfXor,
                Size32Xor = Size32Xor,
                Size64HalfXor = Size64HalfXor,
                Size64Xor = Size64Xor,
                FlagsXor = FlagsXor,
                CountLittleEndianXor = CountLittleEndianXor,
                BlockCountRawXor = BlockCountRawXor,
                BlockCountXor = BlockCountXor,
                BlockFlagsRawXor = BlockFlagsRawXor,
                BlockFlagsXor = BlockFlagsXor,
                NodeCountRawXor = NodeCountRawXor,
                NodeCountXor = NodeCountXor,
                NodeFlagsRawXor = NodeFlagsRawXor,
                NodeFlagsXor = NodeFlagsXor,
                PathMaskMode = PathMaskMode,
                PathXorMask = PathXorMask,
                CompressedBlockCodecId = CompressedBlockCodecId,
                StorageCodecKind = StorageCodecKind,
                EncryptUncompressedBlocks = EncryptUncompressedBlocks,
                ScatterStride = ScatterStride,
                Keystream256Hex = Keystream256Hex,
                SBox256Hex = SBox256Hex,
                Key16Hex = Key16Hex,
                Iv16Hex = Iv16Hex,
                FeedbackXor64 = FeedbackXor64,
                PrecomputedKeystream256 = PrecomputedKeystream256 != null ? (byte[])PrecomputedKeystream256.Clone() : null,
                SBox256 = SBox256 != null ? (byte[])SBox256.Clone() : null,
                Key16 = Key16 != null ? (byte[])Key16.Clone() : null,
                Iv16 = Iv16 != null ? (byte[])Iv16.Clone() : null
            };
        }

        public bool Validate([NotNullWhen(false)] out string? error)
        {
            if (CompactHeaderSize < 40 || ExtendedHeaderSize < CompactHeaderSize)
            {
                error = $"Invalid header sizes (compact={CompactHeaderSize}, extended={ExtendedHeaderSize}; compact must be >= 40 and extended >= compact).";
                return false;
            }

            if (PreambleRotateBits is < 0 or > 31)
            {
                error = $"PreambleRotateBits must be in 0..31 (got {PreambleRotateBits}).";
                return false;
            }

            if (PreambleShiftLeft is < 0 or > 31)
            {
                error = $"PreambleShiftLeft must be in 0..31 (got {PreambleShiftLeft}).";
                return false;
            }

            if (RotateLeftBits is < 0 or > 15)
            {
                error = $"RotateLeftBits must be in 0..15 (got {RotateLeftBits}).";
                return false;
            }

            if (CompressedBlockCodecId < 0 || CompressedBlockCodecId > (int)StorageBlockFlags.CompressionTypeMask)
            {
                error = $"CompressedBlockCodecId must be in 0..{(int)StorageBlockFlags.CompressionTypeMask} (got {CompressedBlockCodecId}).";
                return false;
            }

            if (ScatterStride <= 0)
            {
                error = $"ScatterStride must be positive (got {ScatterStride}).";
                return false;
            }

            if (!TryResolveCipherMaterial(out _, out _, out _, out _, out error))
            {
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>
        /// Lazily constructs and caches the immutable, thread-safe <see cref="ScatterOfbBlockCipher"/>
        /// for this profile (returns <c>null</c> when no block cipher material is configured).
        /// </summary>
        public ScatterOfbBlockCipher? GetOrCreateBlockCipher()
        {
            var cached = Volatile.Read(ref _cachedCipher);
            if (cached != null)
            {
                return cached;
            }

            if (!TryResolveCipherMaterial(out var keystream, out var sBox, out var key, out var iv, out var error))
            {
                throw new InvalidOperationException($"Invalid obfuscated bundle cipher profile '{Id}': {error}");
            }

            ScatterOfbBlockCipher? created = null;
            if (keystream != null)
            {
                created = new ScatterOfbBlockCipher(keystream, ScatterStride);
            }
            else if (sBox != null && key != null && iv != null)
            {
                created = new ScatterOfbBlockCipher(sBox, key, iv, FeedbackXor64, ScatterStride);
            }

            if (created == null)
            {
                return null;
            }

            return Interlocked.CompareExchange(ref _cachedCipher, created, null) ?? _cachedCipher;
        }

        /// <summary>
        /// Resolves the storage block compression codec provider configured by this profile
        /// (returns <c>null</c> when standard UnityFS LZ4 is used).
        /// </summary>
        public IBlockCompressionProvider? GetOrCreateBlockCodec()
        {
            var cached = Volatile.Read(ref _cachedCodec);
            if (cached != null)
            {
                return cached;
            }

            IBlockCompressionProvider? created = StorageCodecKind switch
            {
                ObfuscatedStorageCodecKind.InterleavedBigEndianLz4 =>
                    CompressedBlockCodecId == InterleavedLz4BlockCodec.DefaultCodecId
                        ? InterleavedLz4BlockCodec.Instance
                        : new InterleavedLz4BlockCodec(CompressedBlockCodecId, Lz4VariantTokenLayout.InterleavedBigEndian),
                ObfuscatedStorageCodecKind.SwappedNibbleBigEndianLz4 =>
                    CompressedBlockCodecId == InterleavedLz4BlockCodec.DefaultCodecId
                        ? InterleavedLz4BlockCodec.SwappedNibbleInstance
                        : new InterleavedLz4BlockCodec(CompressedBlockCodecId, Lz4VariantTokenLayout.SwappedNibbleBigEndian),
                _ => null
            };

            if (created == null)
            {
                return null;
            }

            return Interlocked.CompareExchange(ref _cachedCodec, created, null) ?? _cachedCodec;
        }

        private bool TryResolveCipherMaterial(
            out byte[]? keystream,
            out byte[]? sBox,
            out byte[]? key,
            out byte[]? iv,
            [NotNullWhen(false)] out string? error)
        {
            keystream = null;
            sBox = null;
            key = null;
            iv = null;
            error = null;

            if (PrecomputedKeystream256 != null || !string.IsNullOrWhiteSpace(Keystream256Hex))
            {
                if (!TryResolveBytes(PrecomputedKeystream256, Keystream256Hex, ScatterOfbBlockCipher.KeystreamLength, "keystream256", out keystream, out error))
                {
                    return false;
                }
                return true;
            }

            bool hasAnyAes = SBox256 != null || Key16 != null || Iv16 != null
                || !string.IsNullOrWhiteSpace(SBox256Hex)
                || !string.IsNullOrWhiteSpace(Key16Hex)
                || !string.IsNullOrWhiteSpace(Iv16Hex);

            if (!hasAnyAes)
            {
                return true;
            }

            if (!TryResolveBytes(SBox256, SBox256Hex, 256, "sBox256", out sBox, out error)
                || !TryResolveBytes(Key16, Key16Hex, 16, "key16", out key, out error)
                || !TryResolveBytes(Iv16, Iv16Hex, 16, "iv16", out iv, out error))
            {
                return false;
            }

            return true;
        }

        private static bool TryResolveBytes(
            byte[]? rawBytes,
            string? hex,
            int expectedLength,
            string fieldName,
            out byte[]? resolved,
            [NotNullWhen(false)] out string? error)
        {
            resolved = null;
            error = null;

            if (rawBytes != null)
            {
                if (rawBytes.Length != expectedLength)
                {
                    error = $"{fieldName} must be exactly {expectedLength} bytes (got {rawBytes.Length}).";
                    return false;
                }
                resolved = rawBytes;
                return true;
            }

            if (string.IsNullOrWhiteSpace(hex))
            {
                error = $"{fieldName} is required when configuring scatter-OFB cipher material.";
                return false;
            }

            if (!TryParseHexBytes(hex, out var parsed) || parsed.Length != expectedLength)
            {
                error = $"{fieldName} must be a valid hex string of {expectedLength} bytes ({expectedLength * 2} hex chars).";
                return false;
            }

            resolved = parsed;
            return true;
        }

        internal static bool TryParseHexBytes(string? hex, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(hex))
            {
                return false;
            }

            var cleaned = new char[hex.Length];
            int count = 0;
            for (int i = 0; i < hex.Length; i++)
            {
                char ch = hex[i];
                if (ch is ' ' or '\t' or '\r' or '\n' or '-' or ':' or '_')
                {
                    continue;
                }
                if (ch == '0' && i + 1 < hex.Length && (hex[i + 1] == 'x' || hex[i + 1] == 'X') && count == 0)
                {
                    i++;
                    continue;
                }
                cleaned[count++] = ch;
            }

            if (count == 0 || (count & 1) != 0)
            {
                return false;
            }

            var result = new byte[count >> 1];
            for (int i = 0; i < result.Length; i++)
            {
                if (!byte.TryParse(cleaned.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result[i]))
                {
                    return false;
                }
            }

            bytes = result;
            return true;
        }

        internal void AppendDigestContribution(IncrementalHash hasher)
        {
            AppendUtf8(hasher, "OBF|");
            AppendUtf8(hasher, Id ?? string.Empty);
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, ((int)PreambleFormula).ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, PreambleXor0.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, PreambleXor1.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, PreambleShiftLeft.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, PreambleRotateBits.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, ((int)HeaderLayout).ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, CompactHeaderSize.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, ExtendedHeaderSize.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, ExtendedHeaderEncFlagThreshold.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, RotateLeftBits.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, Size32HalfXor.ToString("x4", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, Size32Xor.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, Size64HalfXor.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, Size64Xor.ToString("x16", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, FlagsXor.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, CountLittleEndianXor ? "1" : "0");
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, BlockCountRawXor.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, BlockCountXor.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, BlockFlagsRawXor.ToString("x4", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, BlockFlagsXor.ToString("x4", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, NodeCountRawXor.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, NodeCountXor.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, NodeFlagsRawXor.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, NodeFlagsXor.ToString("x8", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, ((int)PathMaskMode).ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, PathXorMask.ToString("x2", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, CompressedBlockCodecId.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, ((int)StorageCodecKind).ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, EncryptUncompressedBlocks ? "1" : "0");
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, ScatterStride.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, FeedbackXor64.ToString("x16", CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");

            if (TryResolveCipherMaterial(out var keystream, out var sBox, out var key, out var iv, out _))
            {
                if (keystream != null)
                {
                    hasher.AppendData(SHA256.HashData(keystream));
                }
                else if (sBox != null && key != null && iv != null)
                {
                    using var matHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    matHash.AppendData(sBox);
                    matHash.AppendData(key);
                    matHash.AppendData(iv);
                    hasher.AppendData(matHash.GetHashAndReset());
                }
            }

            AppendUtf8(hasher, "\0");
        }

        private static void AppendUtf8(IncrementalHash hasher, string text)
        {
            if (text.Length > 0)
            {
                hasher.AppendData(Encoding.UTF8.GetBytes(text));
            }
        }
    }

    /// <summary>
    /// Thread-safe, copy-on-write registry of user-supplied <see cref="ObfuscatedBundleProfile"/> definitions.
    /// Zero overhead on standard UnityFS files when no profiles are registered.
    /// </summary>
    public static class ObfuscatedBundleRegistry
    {
        private readonly record struct ProfileEntry(ObfuscatedBundleProfile Profile, long RegistrationId);

        private static readonly object RegistryLock = new();
        private static long s_nextRegistrationId;
        private static ProfileEntry[] s_entries = Array.Empty<ProfileEntry>();

        private sealed class RegistrationHandle : IDisposable
        {
            private long _registrationId;

            public RegistrationHandle(long registrationId)
            {
                _registrationId = registrationId;
            }

            public void Dispose()
            {
                long id = Interlocked.Exchange(ref _registrationId, 0);
                if (id != 0)
                {
                    UnregisterById(id);
                }
            }
        }

        public static bool HasProfiles => Volatile.Read(ref s_entries).Length > 0;

        internal static bool HasEnabledProfiles()
        {
            var snapshot = Volatile.Read(ref s_entries);
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (snapshot[i].Profile.Enabled)
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool AppendDigestContribution(IncrementalHash hasher)
        {
            var snapshot = Volatile.Read(ref s_entries);
            if (snapshot.Length == 0)
            {
                return false;
            }

            var enabled = new List<ObfuscatedBundleProfile>(snapshot.Length);
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (snapshot[i].Profile.Enabled)
                {
                    enabled.Add(snapshot[i].Profile);
                }
            }

            if (enabled.Count == 0)
            {
                return false;
            }

            enabled.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id ?? string.Empty, b.Id ?? string.Empty));
            for (int i = 0; i < enabled.Count; i++)
            {
                enabled[i].AppendDigestContribution(hasher);
            }

            return true;
        }

        public static IDisposable RegisterProfile(ObfuscatedBundleProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (!profile.Validate(out var error))
            {
                throw new ArgumentException($"Invalid ObfuscatedBundleProfile: {error}", nameof(profile));
            }

            var copy = profile.Clone();
            if (string.IsNullOrWhiteSpace(copy.Id))
            {
                copy.Id = $"obfuscated-bundle-{Guid.NewGuid():N}".Substring(0, 26);
            }
            // Precompute immutable keystream & codec immediately on registration so first read is lock-free.
            _ = copy.GetOrCreateBlockCipher();
            _ = copy.GetOrCreateBlockCodec();

            lock (RegistryLock)
            {
                long id = Interlocked.Increment(ref s_nextRegistrationId);
                var current = s_entries;
                var list = new List<ProfileEntry>(current.Length + 1);
                for (int i = 0; i < current.Length; i++)
                {
                    if (!string.Equals(current[i].Profile.Id, copy.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(current[i]);
                    }
                }
                list.Add(new ProfileEntry(copy, id));
                Volatile.Write(ref s_entries, list.ToArray());
                return new RegistrationHandle(id);
            }
        }

        public static bool UnregisterProfile(string profileId)
        {
            if (string.IsNullOrWhiteSpace(profileId))
            {
                return false;
            }

            lock (RegistryLock)
            {
                var current = s_entries;
                var list = new List<ProfileEntry>(current.Length);
                bool removed = false;
                for (int i = 0; i < current.Length; i++)
                {
                    if (string.Equals(current[i].Profile.Id, profileId, StringComparison.OrdinalIgnoreCase))
                    {
                        removed = true;
                        continue;
                    }
                    list.Add(current[i]);
                }

                if (removed)
                {
                    Volatile.Write(ref s_entries, list.Count == 0 ? Array.Empty<ProfileEntry>() : list.ToArray());
                }
                return removed;
            }
        }

        public static void ClearProfiles()
        {
            lock (RegistryLock)
            {
                Volatile.Write(ref s_entries, Array.Empty<ProfileEntry>());
            }
        }

        public static IReadOnlyList<ObfuscatedBundleProfile> GetRegisteredProfiles()
        {
            var snapshot = Volatile.Read(ref s_entries);
            if (snapshot.Length == 0)
            {
                return Array.Empty<ObfuscatedBundleProfile>();
            }

            var result = new ObfuscatedBundleProfile[snapshot.Length];
            for (int i = 0; i < snapshot.Length; i++)
            {
                result[i] = snapshot[i].Profile.Clone();
            }
            return result;
        }

        public static bool TryMatchHeader(
            ReadOnlySpan<byte> headerBytes,
            long totalStreamLength,
            [NotNullWhen(true)] out ObfuscatedBundleProfile? matchedProfile)
            => TryMatchHeader(headerBytes, totalStreamLength, out matchedProfile, out _, requireExactSizeMatch: false);

        public static bool TryMatchHeader(
            ReadOnlySpan<byte> headerBytes,
            long totalStreamLength,
            [NotNullWhen(true)] out ObfuscatedBundleProfile? matchedProfile,
            [NotNullWhen(true)] out BundleFile.Header? parsedHeader,
            bool requireExactSizeMatch = false)
        {
            matchedProfile = null;
            parsedHeader = null;

            var snapshot = Volatile.Read(ref s_entries);
            if (snapshot.Length == 0 || headerBytes.Length < ObfuscatedBundleReader.MinHeaderBytes)
            {
                return false;
            }

            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                var profile = snapshot[i].Profile;
                if (!profile.Enabled)
                {
                    continue;
                }

                if (ObfuscatedBundleReader.TryParseHeader(
                    headerBytes,
                    totalStreamLength,
                    profile,
                    requireExactSizeMatch,
                    out var header,
                    out _,
                    out _,
                    out _))
                {
                    matchedProfile = profile;
                    parsedHeader = header;
                    return true;
                }
            }

            return false;
        }

        private static void UnregisterById(long registrationId)
        {
            lock (RegistryLock)
            {
                var current = s_entries;
                int index = -1;
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i].RegistrationId == registrationId)
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                {
                    return;
                }

                if (current.Length == 1)
                {
                    Volatile.Write(ref s_entries, Array.Empty<ProfileEntry>());
                    return;
                }

                var updated = new ProfileEntry[current.Length - 1];
                if (index > 0)
                {
                    Array.Copy(current, 0, updated, 0, index);
                }
                if (index < current.Length - 1)
                {
                    Array.Copy(current, index + 1, updated, index, current.Length - index - 1);
                }
                Volatile.Write(ref s_entries, updated);
            }
        }
    }
}
