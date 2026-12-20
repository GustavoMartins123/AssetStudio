#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace AssetStudio.Containers
{
    /// <summary>
    /// Stream cipher used by a chunked binary catalog VFS container for catalog metadata
    /// and flagged per-entry payloads.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ChunkedVfsCipherKind
    {
        /// <summary>
        /// Plaintext catalog and entry slices (no decryption key required).
        /// </summary>
        None = 0,

        /// <summary>
        /// RFC 7539/8439 ChaCha20 with a 32-byte key, prefix nonce on catalogs, and
        /// little-endian (prefix32 || ivSeed64) per-entry nonces.
        /// </summary>
        ChaCha20 = 1
    }

    /// <summary>
    /// Declarative profile describing a chunked binary catalog VFS container layout
    /// (binary index catalogs paired with content-addressed chunk blob files and
    /// optional multi-layer versioned overlays). All cryptographic material is supplied
    /// externally by the user at runtime.
    /// </summary>
    public sealed class ChunkedCatalogVfsProfile
    {
        public const string DefaultCatalogExtension = ".blc";
        public const string DefaultChunkExtension = ".chk";
        public const int ChaCha20KeyByteLength = 32;
        public const int ChaCha20NonceByteLength = 12;

        private static readonly string[] DefaultUnityBundleExtensions = { ".ab", ".bundle", ".unity3d" };

        private byte[]? _keyBytes;

        [JsonPropertyName("profileId")]
        public string ProfileId { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// File extension for binary catalog index files (default: <c>.blc</c>).
        /// </summary>
        [JsonPropertyName("catalogExtension")]
        public string CatalogExtension { get; set; } = DefaultCatalogExtension;

        /// <summary>
        /// File extension for content-addressed chunk blob files (default: <c>.chk</c>).
        /// </summary>
        [JsonPropertyName("chunkExtension")]
        public string ChunkExtension { get; set; } = DefaultChunkExtension;

        /// <summary>
        /// Optional subdirectory name filter (for example <c>"VFS"</c>) restricting where
        /// chunked catalog trees are discovered beneath a project root. When null or empty,
        /// any matching catalog tree beneath the root is discovered.
        /// </summary>
        [JsonPropertyName("catalogSubdirectory")]
        public string? CatalogSubdirectory { get; set; }

        /// <summary>
        /// Cipher applied to catalog payloads and encrypted entries.
        /// </summary>
        [JsonPropertyName("cipherKind")]
        public ChunkedVfsCipherKind CipherKind { get; set; } = ChunkedVfsCipherKind.None;

        /// <summary>
        /// User-supplied hex-encoded 32-byte key when <see cref="CipherKind"/> is <see cref="ChunkedVfsCipherKind.ChaCha20"/>.
        /// </summary>
        [JsonPropertyName("keyHex")]
        public string? KeyHex { get; set; }

        /// <summary>
        /// Optional programmatic raw key bytes (defensively copied on get/set; never serialized to JSON).
        /// </summary>
        [JsonIgnore]
        public byte[]? KeyBytes
        {
            get => _keyBytes != null ? (byte[])_keyBytes.Clone() : null;
            set => _keyBytes = value != null ? (byte[])value.Clone() : null;
        }

        /// <summary>
        /// Initial ChaCha20 32-bit block counter (default: <c>1</c>).
        /// </summary>
        [JsonPropertyName("initialCounter")]
        public uint InitialCounter { get; set; } = 1u;

        /// <summary>
        /// Leading nonce byte length stored at offset 0 of encrypted catalog files (default: <c>12</c>).
        /// </summary>
        [JsonPropertyName("catalogNonceLength")]
        public int CatalogNonceLength { get; set; } = ChaCha20NonceByteLength;

        /// <summary>
        /// Little-endian 32-bit prefix written into bytes 0..3 of each encrypted entry's 12-byte nonce
        /// before the 8-byte little-endian <c>ivSeed</c> (default: <c>3</c>).
        /// </summary>
        [JsonPropertyName("entryNoncePrefix")]
        public int EntryNoncePrefix { get; set; } = 3;

        /// <summary>
        /// When true (default), verifies the trailing little-endian IEEE CRC32 checksum at the end
        /// of each decrypted catalog payload and rejects mismatched/corrupt catalogs.
        /// </summary>
        [JsonPropertyName("verifyTrailingCrc32")]
        public bool VerifyTrailingCrc32 { get; set; } = true;

        /// <summary>
        /// Optional relative overlay root directories ordered from lowest to highest tie-break precedence
        /// when multiple layers share identical catalog versions. Catalogs with a strictly higher version
        /// always take precedence regardless of list order.
        /// </summary>
        [JsonPropertyName("overlayRoots")]
        public List<string>? OverlayRoots { get; set; }

        /// <summary>
        /// Optional list of entry file extensions classified as Unity bundles by <see cref="ProjectScanner"/>
        /// without reading chunk file payloads. Defaults to <c>.ab</c>, <c>.bundle</c>, and <c>.unity3d</c>.
        /// </summary>
        [JsonPropertyName("unityBundleExtensions")]
        public List<string>? UnityBundleExtensions { get; set; }

        /// <summary>
        /// Creates a built-in keyless profile for unencrypted plaintext chunked catalog VFS trees.
        /// </summary>
        public static ChunkedCatalogVfsProfile CreatePlaintextDefault(string profileId = "chunked-catalog-vfs-plaintext")
        {
            return new ChunkedCatalogVfsProfile
            {
                ProfileId = profileId,
                Description = "Keyless plaintext chunked binary catalog VFS container",
                Enabled = true,
                CatalogExtension = DefaultCatalogExtension,
                ChunkExtension = DefaultChunkExtension,
                CipherKind = ChunkedVfsCipherKind.None,
                VerifyTrailingCrc32 = true
            };
        }

        public string NormalizedCatalogExtension => NormalizeExtension(CatalogExtension, DefaultCatalogExtension);

        public string NormalizedChunkExtension => NormalizeExtension(ChunkExtension, DefaultChunkExtension);

        public bool IsUnityBundleExtension(string? extension)
        {
            if (string.IsNullOrEmpty(extension))
            {
                return false;
            }

            if (UnityBundleExtensions is { Count: > 0 })
            {
                for (int i = 0; i < UnityBundleExtensions.Count; i++)
                {
                    var configured = NormalizeExtension(UnityBundleExtensions[i], string.Empty);
                    if (!string.IsNullOrEmpty(configured)
                        && string.Equals(extension, configured, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }

            for (int i = 0; i < DefaultUnityBundleExtensions.Length; i++)
            {
                if (string.Equals(extension, DefaultUnityBundleExtensions[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public bool TryGetKeyBytes(out byte[] keyBytes)
        {
            if (_keyBytes is { Length: > 0 })
            {
                keyBytes = (byte[])_keyBytes.Clone();
                return true;
            }

            if (!string.IsNullOrWhiteSpace(KeyHex) && TryParseHex(KeyHex, out var parsed))
            {
                keyBytes = parsed;
                return true;
            }

            keyBytes = Array.Empty<byte>();
            return false;
        }

        public bool Validate(out string? error)
        {
            error = null;

            string catExt = NormalizedCatalogExtension;
            string chkExt = NormalizedChunkExtension;
            if (catExt.Length < 2 || catExt[0] != '.')
            {
                error = "CatalogExtension must be a non-empty file extension (for example '.blc').";
                return false;
            }

            if (chkExt.Length < 2 || chkExt[0] != '.')
            {
                error = "ChunkExtension must be a non-empty file extension (for example '.chk').";
                return false;
            }

            if (string.Equals(catExt, chkExt, StringComparison.OrdinalIgnoreCase))
            {
                error = "CatalogExtension and ChunkExtension must be distinct.";
                return false;
            }

            switch (CipherKind)
            {
                case ChunkedVfsCipherKind.None:
                    return true;

                case ChunkedVfsCipherKind.ChaCha20:
                    if (!TryGetKeyBytes(out var key) || key.Length != ChaCha20KeyByteLength)
                    {
                        error = $"ChaCha20 chunked catalog profile requires a {ChaCha20KeyByteLength}-byte key (64 hex characters).";
                        return false;
                    }

                    if (CatalogNonceLength != ChaCha20NonceByteLength)
                    {
                        error = $"ChaCha20 chunked catalog profile requires CatalogNonceLength == {ChaCha20NonceByteLength} (got {CatalogNonceLength}).";
                        return false;
                    }

                    return true;

                default:
                    error = $"Unsupported ChunkedVfsCipherKind value '{CipherKind}'.";
                    return false;
            }
        }

        public ChunkedCatalogVfsProfile Clone()
        {
            return new ChunkedCatalogVfsProfile
            {
                ProfileId = ProfileId,
                Description = Description,
                Enabled = Enabled,
                CatalogExtension = CatalogExtension,
                ChunkExtension = ChunkExtension,
                CatalogSubdirectory = CatalogSubdirectory,
                CipherKind = CipherKind,
                KeyHex = KeyHex,
                _keyBytes = _keyBytes != null ? (byte[])_keyBytes.Clone() : null,
                InitialCounter = InitialCounter,
                CatalogNonceLength = CatalogNonceLength,
                EntryNoncePrefix = EntryNoncePrefix,
                VerifyTrailingCrc32 = VerifyTrailingCrc32,
                OverlayRoots = OverlayRoots != null ? new List<string>(OverlayRoots) : null,
                UnityBundleExtensions = UnityBundleExtensions != null ? new List<string>(UnityBundleExtensions) : null
            };
        }

        internal void AppendDigestContribution(IncrementalHash hasher)
        {
            AppendUtf8(hasher, "VFS|");
            AppendUtf8(hasher, ProfileId ?? string.Empty);
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, NormalizedCatalogExtension);
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, NormalizedChunkExtension);
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, CatalogSubdirectory ?? string.Empty);
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, ((int)CipherKind).ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, InitialCounter.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, CatalogNonceLength.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, EntryNoncePrefix.ToString(CultureInfo.InvariantCulture));
            AppendUtf8(hasher, "|");
            AppendUtf8(hasher, VerifyTrailingCrc32 ? "1" : "0");
            AppendUtf8(hasher, "|");

            if (TryGetKeyBytes(out var key) && key.Length > 0)
            {
                // Hash key material so raw secrets are never materialized in digest strings.
                byte[] keyHash = SHA256.HashData(key);
                hasher.AppendData(keyHash);
            }

            if (OverlayRoots is { Count: > 0 })
            {
                for (int i = 0; i < OverlayRoots.Count; i++)
                {
                    AppendUtf8(hasher, "|O:");
                    AppendUtf8(hasher, OverlayRoots[i] ?? string.Empty);
                }
            }

            if (UnityBundleExtensions is { Count: > 0 })
            {
                for (int i = 0; i < UnityBundleExtensions.Count; i++)
                {
                    AppendUtf8(hasher, "|E:");
                    AppendUtf8(hasher, UnityBundleExtensions[i] ?? string.Empty);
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

        private static string NormalizeExtension(string? value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return fallback;
            }

            string trimmed = value.Trim();
            return trimmed[0] == '.' ? trimmed : "." + trimmed;
        }

        internal static bool TryParseHex(string? hex, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(hex))
            {
                return false;
            }

            ReadOnlySpan<char> span = hex.AsSpan().Trim();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                span = span.Slice(2);
            }

            // Strip optional spaces/hyphens for convenience.
            int hexCharCount = 0;
            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (c is ' ' or '-' or '_')
                {
                    continue;
                }
                hexCharCount++;
            }

            if (hexCharCount == 0 || (hexCharCount & 1) != 0)
            {
                return false;
            }

            byte[] result = new byte[hexCharCount / 2];
            int outIdx = 0;
            int highNibble = -1;
            for (int i = 0; i < span.Length; i++)
            {
                char c = span[i];
                if (c is ' ' or '-' or '_')
                {
                    continue;
                }

                int nibble = c switch
                {
                    >= '0' and <= '9' => c - '0',
                    >= 'a' and <= 'f' => c - 'a' + 10,
                    >= 'A' and <= 'F' => c - 'A' + 10,
                    _ => -1
                };
                if (nibble < 0)
                {
                    return false;
                }

                if (highNibble < 0)
                {
                    highNibble = nibble;
                }
                else
                {
                    result[outIdx++] = (byte)((highNibble << 4) | nibble);
                    highNibble = -1;
                }
            }

            bytes = result;
            return true;
        }
    }
}
