#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetStudio.Containers;

namespace AssetStudio.Profiles
{
    public enum ExternalVariantProfileDiagnosticSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2
    }

    public sealed record ExternalVariantProfileDiagnostic(
        string Code,
        ExternalVariantProfileDiagnosticSeverity Severity,
        string Message,
        string? Field = null);

    public sealed record ExternalVariantProfileValidationResult(
        bool IsValid,
        string ProfileId,
        IReadOnlyList<ExternalVariantProfileDiagnostic> Diagnostics);

    public sealed class ExternalVariantVersionRange
    {
        [JsonPropertyName("min")]
        public string? Min { get; set; }

        [JsonPropertyName("max")]
        public string? Max { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
    }

    public sealed class ExternalVariantFileMatchers
    {
        [JsonPropertyName("fileNamePatterns")]
        public List<string>? FileNamePatterns { get; set; }

        [JsonPropertyName("pathPatterns")]
        public List<string>? PathPatterns { get; set; }

        [JsonPropertyName("magicHex")]
        public string? MagicHex { get; set; }

        [JsonPropertyName("magicOffset")]
        public int MagicOffset { get; set; }

        [JsonPropertyName("minFileSize")]
        public long MinFileSize { get; set; }

        [JsonPropertyName("sizeMultiple")]
        public int SizeMultiple { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
    }

    public sealed class ExternalVariantHeaderMask
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "raw";

        [JsonPropertyName("length")]
        public int Length { get; set; }

        [JsonPropertyName("dataHex")]
        public string? DataHex { get; set; }

        [JsonPropertyName("dataBase64")]
        public string? DataBase64 { get; set; }

        [JsonPropertyName("seed")]
        public string? Seed { get; set; }

        [JsonPropertyName("leftShift1")]
        public int LeftShift1 { get; set; } = 13;

        [JsonPropertyName("rightShift")]
        public int RightShift { get; set; } = 17;

        [JsonPropertyName("leftShift2")]
        public int LeftShift2 { get; set; } = 5;

        [JsonPropertyName("byteShift")]
        public int ByteShift { get; set; } = 11;

        [JsonPropertyName("blockLength")]
        public int BlockLength { get; set; } = 32;

        [JsonPropertyName("applyBeforeCipher")]
        public bool ApplyBeforeCipher { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
    }

    public sealed class ExternalVariantStreamTransform
    {
        [JsonPropertyName("offsetShift")]
        public long OffsetShift { get; set; }

        [JsonPropertyName("algorithm")]
        public string Algorithm { get; set; } = "none";

        [JsonPropertyName("xorKeyHex")]
        public string? XorKeyHex { get; set; }

        [JsonPropertyName("keyHex")]
        public string? KeyHex { get; set; }

        [JsonPropertyName("keyUtf8")]
        public string? KeyUtf8 { get; set; }

        [JsonPropertyName("ivHex")]
        public string? IvHex { get; set; }

        [JsonPropertyName("nonceHex")]
        public string? NonceHex { get; set; }

        [JsonPropertyName("ivUtf8")]
        public string? IvUtf8 { get; set; }

        [JsonPropertyName("ivFromStreamPrefix")]
        public bool IvFromStreamPrefix { get; set; }

        [JsonPropertyName("padding")]
        public string? Padding { get; set; }

        [JsonPropertyName("counterStart")]
        public uint CounterStart { get; set; }

        [JsonPropertyName("counterLittleEndian")]
        public bool CounterLittleEndian { get; set; }

        [JsonPropertyName("blockSizeBits")]
        public int BlockSizeBits { get; set; }

        [JsonPropertyName("rangeStart")]
        public long RangeStart { get; set; }

        [JsonPropertyName("rangeLength")]
        public long RangeLength { get; set; } = -1;

        [JsonPropertyName("headerMask")]
        public ExternalVariantHeaderMask? HeaderMask { get; set; }

        [JsonPropertyName("validateUnityHeader")]
        public bool ValidateUnityHeader { get; set; } = true;

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
    }

    public sealed class ExternalVariantCompressionRules
    {
        [JsonPropertyName("customBundleSignature")]
        public string? CustomBundleSignature { get; set; }

        [JsonPropertyName("blockFlagsMask")]
        public uint? BlockFlagsMask { get; set; }

        [JsonPropertyName("compressionTypeMap")]
        public Dictionary<string, string>? CompressionTypeMap { get; set; }

        [JsonPropertyName("defaultBlockHint")]
        public string? DefaultBlockHint { get; set; }

        [JsonPropertyName("forceBlockInfoAtEnd")]
        public bool? ForceBlockInfoAtEnd { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
    }

    public sealed class ExternalVariantAddressablesHint
    {
        [JsonPropertyName("catalogPath")]
        public string? CatalogPath { get; set; }

        [JsonPropertyName("layoutHint")]
        public string LayoutHint { get; set; } = "auto";

        [JsonPropertyName("keyEncoding")]
        public string? KeyEncoding { get; set; }

        [JsonPropertyName("bundlePathPrefix")]
        public string? BundlePathPrefix { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
    }

    public sealed class ExternalVariantProfile
    {
        public const int CurrentSchemaVersion = 1;
        public const int MaxKeyBytes = 65536;
        public const int MaxHeaderMaskBytes = 65536;
        public const int MaxMagicBytes = 256;
        public const long MaxOffsetShiftBytes = 1024L * 1024L * 1024L;
        public const int MaxTypeTreeOverrides = 256;
        public const int MaxProfileJsonBytes = 4 * 1024 * 1024;

        private static readonly HashSet<string> ExecutablePropertyNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "assembly",
            "entryAssembly",
            "entryType",
            "executable",
            "command",
            "shell",
            "script",
            "code",
            "pluginDll",
            "binary",
            "nativeLibrary",
            "powershell",
            "cmd"
        };

        private static readonly HashSet<string> DisallowedFileExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".dll", ".exe", ".so", ".dylib", ".bat", ".cmd", ".ps1", ".psm1", ".sh",
            ".vbs", ".vbe", ".js", ".jse", ".mjs", ".wsf", ".wsh", ".msi", ".msp",
            ".com", ".scr", ".pif", ".jar", ".py", ".rb", ".pl", ".php", ".cs", ".csx"
        };

        private static readonly HashSet<string> AllowedTypeTreeExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".tpk", ".json"
        };

        private static readonly HashSet<string> AllowedCompressionTargets = new(StringComparer.OrdinalIgnoreCase)
        {
            "none", "uncompressed", "lzma", "lz4", "lz4hc", "lzham", "zstd"
        };

        private static readonly HashSet<string> AllowedAddressablesLayouts = new(StringComparer.OrdinalIgnoreCase)
        {
            "auto", "json", "binary", "bin"
        };

        public static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; set; } = "1.0.0";

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("priority")]
        public int Priority { get; set; } = 100;

        [JsonPropertyName("unityVersionRange")]
        public ExternalVariantVersionRange? UnityVersionRange { get; set; }

        [JsonPropertyName("matchers")]
        public ExternalVariantFileMatchers? Matchers { get; set; }

        [JsonPropertyName("streamTransform")]
        public ExternalVariantStreamTransform? StreamTransform { get; set; }

        [JsonPropertyName("compressionRules")]
        public ExternalVariantCompressionRules? CompressionRules { get; set; }

        [JsonPropertyName("typeTreeOverrides")]
        public List<string>? TypeTreeOverrides { get; set; }

        [JsonPropertyName("addressablesCatalog")]
        public ExternalVariantAddressablesHint? AddressablesCatalog { get; set; }

        [JsonPropertyName("chunkedCatalogVfs")]
        public ChunkedCatalogVfsProfile? ChunkedCatalogVfs { get; set; }

        [JsonPropertyName("obfuscatedBundleContainer")]
        public ObfuscatedBundleProfile? ObfuscatedBundleContainer { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }

        public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

        public static ExternalVariantProfile FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidDataException("External variant profile JSON cannot be empty.");
            }

            if (Encoding.UTF8.GetByteCount(json) > MaxProfileJsonBytes)
            {
                throw new InvalidDataException($"External variant profile JSON exceeds the maximum allowed size of {MaxProfileJsonBytes} bytes.");
            }

            ExternalVariantProfile? parsed = JsonSerializer.Deserialize<ExternalVariantProfile>(json, SerializerOptions);
            if (parsed is null)
            {
                throw new InvalidDataException("External variant profile JSON deserialized to null.");
            }

            return parsed;
        }

        public static ExternalVariantProfile LoadFromFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Profile file path is required.", nameof(filePath));
            }

            string fullPath = Path.GetFullPath(filePath);
            var fi = new FileInfo(fullPath);
            if (!fi.Exists)
            {
                throw new FileNotFoundException($"Profile file not found: '{fullPath}'.", fullPath);
            }

            if (fi.Length > MaxProfileJsonBytes)
            {
                throw new InvalidDataException($"Profile file '{fullPath}' exceeds the maximum allowed size of {MaxProfileJsonBytes} bytes.");
            }

            string json = File.ReadAllText(fullPath, Encoding.UTF8);
            return FromJson(json);
        }

        public ExternalVariantProfileValidationResult Validate(string? profileRootDirectory = null)
        {
            var diagnostics = new List<ExternalVariantProfileDiagnostic>();

            CheckAdditionalProperties(AdditionalProperties, "root", diagnostics);

            if (SchemaVersion != CurrentSchemaVersion)
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_SCHEMA_VERSION",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Unsupported profile schemaVersion {SchemaVersion}. Expected {CurrentSchemaVersion}.",
                    "schemaVersion"));
            }

            if (!IsValidProfileId(Id))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_ID",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Invalid profile id '{Id}'. Use lowercase letters, digits, '.', '-', or '_' (1..128 chars, no '..').",
                    "id"));
            }

            if (string.IsNullOrWhiteSpace(Name))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_NAME_REQUIRED",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    "Profile name is required.",
                    "name"));
            }

            if (!IsValidSemVer(Version))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_VERSION",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Invalid semantic version '{Version}'. Expected 'MAJOR.MINOR.PATCH'.",
                    "version"));
            }

            if (UnityVersionRange is not null)
            {
                CheckAdditionalProperties(UnityVersionRange.AdditionalProperties, "unityVersionRange", diagnostics);
            }

            if (Matchers is not null)
            {
                ValidateMatchers(Matchers, diagnostics);
            }

            if (StreamTransform is not null)
            {
                ValidateStreamTransform(StreamTransform, diagnostics);
            }

            if (CompressionRules is not null)
            {
                ValidateCompressionRules(CompressionRules, diagnostics);
            }

            if (TypeTreeOverrides is not null)
            {
                ValidateTypeTreeOverrides(TypeTreeOverrides, profileRootDirectory, diagnostics);
            }

            if (AddressablesCatalog is not null)
            {
                ValidateAddressablesCatalog(AddressablesCatalog, profileRootDirectory, diagnostics);
            }

            if (ChunkedCatalogVfs is not null && !ChunkedCatalogVfs.Validate(out string? vfsError))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_CHUNKED_VFS",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    vfsError ?? "Invalid chunkedCatalogVfs specification.",
                    "chunkedCatalogVfs"));
            }

            if (ObfuscatedBundleContainer is not null && !ObfuscatedBundleContainer.Validate(out string? bundleError))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_OBFUSCATED_BUNDLE",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    bundleError ?? "Invalid obfuscatedBundleContainer specification.",
                    "obfuscatedBundleContainer"));
            }

            bool hasErrors = false;
            for (int i = 0; i < diagnostics.Count; i++)
            {
                if (diagnostics[i].Severity == ExternalVariantProfileDiagnosticSeverity.Error)
                {
                    hasErrors = true;
                    break;
                }
            }

            return new ExternalVariantProfileValidationResult(!hasErrors, Id ?? string.Empty, diagnostics);
        }

        internal static bool TryParseAlgorithm(string? raw, out StreamCipherAlgorithm algorithm)
        {
            string normalized = (raw ?? "none").Trim().ToLowerInvariant();
            switch (normalized)
            {
                case "":
                case "none":
                case "skip":
                case "offset":
                    algorithm = StreamCipherAlgorithm.None;
                    return true;
                case "xor":
                    algorithm = StreamCipherAlgorithm.Xor;
                    return true;
                case "aes":
                case "aes-cbc":
                case "aescbc":
                case "aes_cbc":
                    algorithm = StreamCipherAlgorithm.AesCbc;
                    return true;
                case "aes-ecb":
                case "aesecb":
                case "aes_ecb":
                    algorithm = StreamCipherAlgorithm.AesEcb;
                    return true;
                case "aes-ctr":
                case "aesctr":
                case "aes_ctr":
                    algorithm = StreamCipherAlgorithm.AesCtr;
                    return true;
                case "chacha20":
                case "chacha":
                case "chacha-20":
                    algorithm = StreamCipherAlgorithm.ChaCha20;
                    return true;
                case "rijndael":
                case "rijndael-cbc":
                case "rijndaelcbc":
                case "rijndael_cbc":
                    algorithm = StreamCipherAlgorithm.RijndaelCbc;
                    return true;
                default:
                    algorithm = StreamCipherAlgorithm.None;
                    return false;
            }
        }

        internal static bool TryParseBoundedHex(string? hex, int maxBytes, out byte[] bytes, out string? error)
        {
            bytes = Array.Empty<byte>();
            error = null;
            if (string.IsNullOrWhiteSpace(hex))
            {
                return false;
            }

            string cleaned = hex.Trim();
            if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned.Substring(2);
            }

            var compact = new StringBuilder(cleaned.Length);
            for (int i = 0; i < cleaned.Length; i++)
            {
                char ch = cleaned[i];
                if (ch is ' ' or '-' or '_')
                {
                    continue;
                }

                bool isHex = (ch >= '0' && ch <= '9')
                    || (ch >= 'a' && ch <= 'f')
                    || (ch >= 'A' && ch <= 'F');
                if (!isHex)
                {
                    error = "Hex value contains non-hexadecimal characters.";
                    return false;
                }

                compact.Append(ch);
            }

            if (compact.Length == 0 || (compact.Length & 1) != 0)
            {
                error = "Hex value must contain a positive even number of hex digits.";
                return false;
            }

            int byteLength = compact.Length / 2;
            if (byteLength > maxBytes)
            {
                error = $"Decoded hex length ({byteLength} bytes) exceeds maximum allowed limit of {maxBytes} bytes.";
                return false;
            }

            bytes = Convert.FromHexString(compact.ToString());
            return true;
        }

        internal static bool TryResolveKeyBytes(
            ExternalVariantStreamTransform transform,
            out byte[] keyBytes,
            out string? error)
        {
            keyBytes = Array.Empty<byte>();
            error = null;

            string? hexSource = !string.IsNullOrWhiteSpace(transform.XorKeyHex)
                ? transform.XorKeyHex
                : transform.KeyHex;

            if (!string.IsNullOrWhiteSpace(hexSource))
            {
                return TryParseBoundedHex(hexSource, MaxKeyBytes, out keyBytes, out error);
            }

            if (!string.IsNullOrEmpty(transform.KeyUtf8))
            {
                int byteLen = Encoding.UTF8.GetByteCount(transform.KeyUtf8);
                if (byteLen > MaxKeyBytes)
                {
                    error = $"UTF-8 key length ({byteLen} bytes) exceeds maximum allowed limit of {MaxKeyBytes} bytes.";
                    return false;
                }

                keyBytes = Encoding.UTF8.GetBytes(transform.KeyUtf8);
                return keyBytes.Length > 0;
            }

            return false;
        }

        internal static bool TryResolveIvOrNonce(
            ExternalVariantStreamTransform transform,
            StreamCipherAlgorithm algorithm,
            out byte[]? ivOrNonce,
            out string? error)
        {
            ivOrNonce = null;
            error = null;

            string? hex = !string.IsNullOrWhiteSpace(transform.IvHex)
                ? transform.IvHex
                : transform.NonceHex;

            if (!string.IsNullOrWhiteSpace(hex))
            {
                if (!TryParseBoundedHex(hex, 64, out byte[] parsed, out error))
                {
                    return false;
                }

                ivOrNonce = parsed;
            }
            else if (!string.IsNullOrEmpty(transform.IvUtf8))
            {
                int len = Encoding.UTF8.GetByteCount(transform.IvUtf8);
                if (len > 64)
                {
                    error = "IV/nonce UTF-8 exceeds maximum length of 64 bytes.";
                    return false;
                }

                ivOrNonce = Encoding.UTF8.GetBytes(transform.IvUtf8);
            }

            if (ivOrNonce is null || ivOrNonce.Length == 0)
            {
                return true;
            }

            if (algorithm == StreamCipherAlgorithm.ChaCha20 && ivOrNonce.Length != 12)
            {
                error = $"ChaCha20 nonce must be 12 bytes (got {ivOrNonce.Length}).";
                return false;
            }

            if (algorithm == StreamCipherAlgorithm.AesCbc && ivOrNonce.Length != 16)
            {
                error = $"AES-CBC IV must be 16 bytes (got {ivOrNonce.Length}).";
                return false;
            }

            if (algorithm == StreamCipherAlgorithm.AesCtr && ivOrNonce.Length is not (12 or 16))
            {
                error = $"AES-CTR IV/nonce must be 12 or 16 bytes (got {ivOrNonce.Length}).";
                return false;
            }

            if (algorithm == StreamCipherAlgorithm.RijndaelCbc)
            {
                int blockBytes = (transform.BlockSizeBits == 0 ? 128 : transform.BlockSizeBits) / 8;
                if (ivOrNonce.Length != blockBytes)
                {
                    error = $"Rijndael-CBC IV must be {blockBytes} bytes (got {ivOrNonce.Length}).";
                    return false;
                }
            }

            return true;
        }

        internal static bool TryBuildHeaderMaskBytes(
            ExternalVariantHeaderMask maskSpec,
            ReadOnlySpan<byte> keyBytes,
            long availableLength,
            out byte[] maskBytes,
            out string? error)
        {
            maskBytes = Array.Empty<byte>();
            error = null;

            string kind = (maskSpec.Type ?? string.Empty).Trim().ToLowerInvariant();
            if (kind == "raw")
            {
                byte[]? raw = null;
                if (!string.IsNullOrWhiteSpace(maskSpec.DataHex))
                {
                    if (!TryParseBoundedHex(maskSpec.DataHex, MaxHeaderMaskBytes, out raw, out error))
                    {
                        return false;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(maskSpec.DataBase64))
                {
                    if (maskSpec.DataBase64.Length > ((MaxHeaderMaskBytes + 2) / 3) * 4 + 16)
                    {
                        error = $"Header mask dataBase64 exceeds maximum allowed mask size of {MaxHeaderMaskBytes} bytes.";
                        return false;
                    }

                    try
                    {
                        raw = Convert.FromBase64String(maskSpec.DataBase64.Trim());
                    }
                    catch (FormatException)
                    {
                        error = "Header mask dataBase64 is not valid Base64.";
                        return false;
                    }

                    if (raw.Length == 0 || raw.Length > MaxHeaderMaskBytes)
                    {
                        error = $"Decoded header mask length ({raw.Length}) must be between 1 and {MaxHeaderMaskBytes} bytes.";
                        return false;
                    }
                }
                else
                {
                    error = "Raw header mask requires dataHex or dataBase64.";
                    return false;
                }

                if (maskSpec.Length > 0 && maskSpec.Length != raw.Length)
                {
                    error = $"Raw header mask length ({maskSpec.Length}) does not match decoded mask size ({raw.Length}).";
                    return false;
                }

                int effectiveLen = availableLength > 0 ? (int)Math.Min(raw.Length, availableLength) : raw.Length;
                maskBytes = effectiveLen == raw.Length ? raw : raw.AsSpan(0, effectiveLen).ToArray();
                return true;
            }

            if (maskSpec.Length <= 0 || maskSpec.Length > MaxHeaderMaskBytes)
            {
                error = $"Header mask length ({maskSpec.Length}) must be between 1 and {MaxHeaderMaskBytes} bytes.";
                return false;
            }

            int length = availableLength > 0 ? (int)Math.Min(maskSpec.Length, availableLength) : maskSpec.Length;
            if (kind == "xorshift32")
            {
                if (!TryParseSeed(maskSpec.Seed, out uint seed, out error))
                {
                    return false;
                }

                if (maskSpec.LeftShift1 is < 1 or > 31
                    || maskSpec.RightShift is < 1 or > 31
                    || maskSpec.LeftShift2 is < 1 or > 31
                    || maskSpec.ByteShift is < 0 or > 24)
                {
                    error = "xorshift32 shifts must be in [1..31] and byteShift in [0..24].";
                    return false;
                }

                maskBytes = HeaderMasks.XorShift32(
                    seed,
                    length,
                    maskSpec.LeftShift1,
                    maskSpec.RightShift,
                    maskSpec.LeftShift2,
                    maskSpec.ByteShift);
                return true;
            }

            if (kind == "hmac-sha256-counter")
            {
                if (maskSpec.BlockLength is <= 0 or > 32)
                {
                    error = "HMAC-SHA256 counter blockLength must be between 1 and 32.";
                    return false;
                }

                maskBytes = HeaderMasks.HmacSha256Counter(keyBytes, length, maskSpec.BlockLength);
                return true;
            }

            error = $"Unsupported headerMask type '{maskSpec.Type}'. Supported: raw, xorshift32, hmac-sha256-counter.";
            return false;
        }

        private static void ValidateMatchers(
            ExternalVariantFileMatchers matchers,
            List<ExternalVariantProfileDiagnostic> diagnostics)
        {
            CheckAdditionalProperties(matchers.AdditionalProperties, "matchers", diagnostics);

            if (matchers.MagicOffset < 0 || matchers.MagicOffset > MaxKeyBytes)
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_MAGIC_OFFSET",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Magic offset {matchers.MagicOffset} is out of valid range [0..{MaxKeyBytes}].",
                    "matchers.magicOffset"));
            }

            if (matchers.MinFileSize < 0)
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_MIN_SIZE",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    "minFileSize cannot be negative.",
                    "matchers.minFileSize"));
            }

            if (matchers.SizeMultiple < 0)
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_SIZE_MULTIPLE",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    "sizeMultiple cannot be negative.",
                    "matchers.sizeMultiple"));
            }

            if (!string.IsNullOrWhiteSpace(matchers.MagicHex)
                && !TryParseBoundedHex(matchers.MagicHex, MaxMagicBytes, out _, out string? magicError))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_MAGIC_HEX",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    magicError ?? "Invalid matchers.magicHex.",
                    "matchers.magicHex"));
            }
        }

        private static void ValidateStreamTransform(
            ExternalVariantStreamTransform transform,
            List<ExternalVariantProfileDiagnostic> diagnostics)
        {
            CheckAdditionalProperties(transform.AdditionalProperties, "streamTransform", diagnostics);

            if (transform.OffsetShift < 0 || transform.OffsetShift > MaxOffsetShiftBytes)
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_OFFSET_SHIFT",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"offsetShift ({transform.OffsetShift}) must be between 0 and {MaxOffsetShiftBytes} bytes.",
                    "streamTransform.offsetShift"));
            }

            if (transform.RangeStart < 0)
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_RANGE",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    "rangeStart cannot be negative.",
                    "streamTransform.rangeStart"));
            }

            if (transform.RangeLength < -1)
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_RANGE",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    "rangeLength must be -1 (full range) or >= 0.",
                    "streamTransform.rangeLength"));
            }

            if (!TryParseAlgorithm(transform.Algorithm, out StreamCipherAlgorithm algorithm))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_UNSUPPORTED_ALGORITHM",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Unsupported stream transform algorithm '{transform.Algorithm}'.",
                    "streamTransform.algorithm"));
                return;
            }

            byte[] resolvedKey = Array.Empty<byte>();
            if (algorithm != StreamCipherAlgorithm.None)
            {
                if (!TryResolveKeyBytes(transform, out resolvedKey, out string? keyError) || resolvedKey.Length == 0)
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_INVALID_KEY",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        keyError ?? $"Algorithm '{transform.Algorithm}' requires a valid bounded key.",
                        "streamTransform.keyHex"));
                }
                else
                {
                    ValidateAlgorithmKeySize(algorithm, resolvedKey.Length, transform.BlockSizeBits, diagnostics);
                }

                if (!transform.IvFromStreamPrefix
                    && !TryResolveIvOrNonce(transform, algorithm, out _, out string? ivError))
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_INVALID_IV",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        ivError ?? "Invalid IV/nonce.",
                        "streamTransform.ivHex"));
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(transform.XorKeyHex)
                    || !string.IsNullOrWhiteSpace(transform.KeyHex)
                    || !string.IsNullOrEmpty(transform.KeyUtf8))
                {
                    if (!TryResolveKeyBytes(transform, out resolvedKey, out string? keyError))
                    {
                        string keyField = !string.IsNullOrEmpty(transform.KeyUtf8)
                            && string.IsNullOrWhiteSpace(transform.XorKeyHex)
                            && string.IsNullOrWhiteSpace(transform.KeyHex)
                            ? "streamTransform.keyUtf8"
                            : "streamTransform.keyHex";
                        diagnostics.Add(new ExternalVariantProfileDiagnostic(
                            "PROFILE_INVALID_KEY",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            keyError ?? "Invalid stream transform key.",
                            keyField));
                    }
                }
            }

            if (!string.IsNullOrEmpty(transform.KeyUtf8)
                && (!string.IsNullOrWhiteSpace(transform.XorKeyHex) || !string.IsNullOrWhiteSpace(transform.KeyHex)))
            {
                int utf8Len = Encoding.UTF8.GetByteCount(transform.KeyUtf8);
                if (utf8Len > MaxKeyBytes)
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_INVALID_KEY",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        $"UTF-8 key length ({utf8Len} bytes) exceeds maximum allowed limit of {MaxKeyBytes} bytes.",
                        "streamTransform.keyUtf8"));
                }
            }

            if (!string.IsNullOrWhiteSpace(transform.Padding))
            {
                string pad = transform.Padding.Trim().ToLowerInvariant();
                if (pad is not ("none" or "pkcs7"))
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_INVALID_PADDING",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        $"Unsupported padding mode '{transform.Padding}'. Supported: none, pkcs7.",
                        "streamTransform.padding"));
                }
            }

            if (transform.HeaderMask is not null)
            {
                CheckAdditionalProperties(transform.HeaderMask.AdditionalProperties, "streamTransform.headerMask", diagnostics);
                if (!TryBuildHeaderMaskBytes(transform.HeaderMask, resolvedKey, availableLength: 0, out _, out string? maskError))
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_INVALID_HEADER_MASK",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        maskError ?? "Invalid headerMask specification.",
                        "streamTransform.headerMask"));
                }
            }
        }

        private static void ValidateAlgorithmKeySize(
            StreamCipherAlgorithm algorithm,
            int keyLength,
            int blockSizeBits,
            List<ExternalVariantProfileDiagnostic> diagnostics)
        {
            switch (algorithm)
            {
                case StreamCipherAlgorithm.AesCbc:
                case StreamCipherAlgorithm.AesEcb:
                case StreamCipherAlgorithm.AesCtr:
                    if (keyLength is not (16 or 24 or 32))
                    {
                        diagnostics.Add(new ExternalVariantProfileDiagnostic(
                            "PROFILE_INVALID_KEY_SIZE",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            $"AES key must be 16, 24, or 32 bytes (got {keyLength}).",
                            "streamTransform.keyHex"));
                    }
                    break;
                case StreamCipherAlgorithm.ChaCha20:
                    if (keyLength != 32)
                    {
                        diagnostics.Add(new ExternalVariantProfileDiagnostic(
                            "PROFILE_INVALID_KEY_SIZE",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            $"ChaCha20 key must be 32 bytes (got {keyLength}).",
                            "streamTransform.keyHex"));
                    }
                    break;
                case StreamCipherAlgorithm.RijndaelCbc:
                    if (keyLength is not (16 or 24 or 32))
                    {
                        diagnostics.Add(new ExternalVariantProfileDiagnostic(
                            "PROFILE_INVALID_KEY_SIZE",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            $"Rijndael key must be 16, 24, or 32 bytes (got {keyLength}).",
                            "streamTransform.keyHex"));
                    }

                    if (blockSizeBits is not (0 or 128 or 192 or 256))
                    {
                        diagnostics.Add(new ExternalVariantProfileDiagnostic(
                            "PROFILE_INVALID_BLOCK_SIZE",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            "Rijndael blockSizeBits must be 128, 192, or 256.",
                            "streamTransform.blockSizeBits"));
                    }
                    break;
            }
        }

        private static void ValidateCompressionRules(
            ExternalVariantCompressionRules rules,
            List<ExternalVariantProfileDiagnostic> diagnostics)
        {
            CheckAdditionalProperties(rules.AdditionalProperties, "compressionRules", diagnostics);

            if (!string.IsNullOrWhiteSpace(rules.CustomBundleSignature))
            {
                string sig = rules.CustomBundleSignature;
                if (sig.Length > 32)
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_INVALID_SIGNATURE",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        "customBundleSignature cannot exceed 32 ASCII characters.",
                        "compressionRules.customBundleSignature"));
                }
                else
                {
                    foreach (char ch in sig)
                    {
                        if (ch < 0x20 || ch > 0x7E)
                        {
                            diagnostics.Add(new ExternalVariantProfileDiagnostic(
                                "PROFILE_INVALID_SIGNATURE",
                                ExternalVariantProfileDiagnosticSeverity.Error,
                                "customBundleSignature must contain only printable ASCII characters.",
                                "compressionRules.customBundleSignature"));
                            break;
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(rules.DefaultBlockHint)
                && !AllowedCompressionTargets.Contains(rules.DefaultBlockHint.Trim()))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_COMPRESSION_HINT",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Unsupported defaultBlockHint '{rules.DefaultBlockHint}'.",
                    "compressionRules.defaultBlockHint"));
            }

            if (rules.CompressionTypeMap is not null)
            {
                foreach (KeyValuePair<string, string> entry in rules.CompressionTypeMap)
                {
                    if (!int.TryParse(entry.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int flagVal)
                        || flagVal < 0 || flagVal > 63)
                    {
                        diagnostics.Add(new ExternalVariantProfileDiagnostic(
                            "PROFILE_INVALID_COMPRESSION_MAP",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            $"Compression map key '{entry.Key}' must be an integer in [0..63].",
                            "compressionRules.compressionTypeMap"));
                    }

                    if (string.IsNullOrWhiteSpace(entry.Value) || !AllowedCompressionTargets.Contains(entry.Value.Trim()))
                    {
                        diagnostics.Add(new ExternalVariantProfileDiagnostic(
                            "PROFILE_INVALID_COMPRESSION_MAP",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            $"Unsupported compression target '{entry.Value}' for flag '{entry.Key}'.",
                            "compressionRules.compressionTypeMap"));
                    }
                }
            }
        }

        private static void ValidateTypeTreeOverrides(
            List<string> overrides,
            string? profileRootDirectory,
            List<ExternalVariantProfileDiagnostic> diagnostics)
        {
            if (overrides.Count > MaxTypeTreeOverrides)
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_TOO_MANY_TYPETREE_OVERRIDES",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"typeTreeOverrides count ({overrides.Count}) exceeds maximum allowed ({MaxTypeTreeOverrides}).",
                    "typeTreeOverrides"));
                return;
            }

            for (int i = 0; i < overrides.Count; i++)
            {
                string raw = overrides[i];
                string field = $"typeTreeOverrides[{i}]";
                ValidateContainedRelativeFilePath(
                    raw,
                    field,
                    profileRootDirectory,
                    allowedExtensions: AllowedTypeTreeExtensions,
                    diagnostics);
            }
        }

        private static void ValidateAddressablesCatalog(
            ExternalVariantAddressablesHint catalog,
            string? profileRootDirectory,
            List<ExternalVariantProfileDiagnostic> diagnostics)
        {
            CheckAdditionalProperties(catalog.AdditionalProperties, "addressablesCatalog", diagnostics);

            if (!string.IsNullOrWhiteSpace(catalog.LayoutHint)
                && !AllowedAddressablesLayouts.Contains(catalog.LayoutHint.Trim()))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_INVALID_CATALOG_LAYOUT",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Unsupported addressablesCatalog.layoutHint '{catalog.LayoutHint}'. Supported: auto, json, binary.",
                    "addressablesCatalog.layoutHint"));
            }

            if (!string.IsNullOrWhiteSpace(catalog.CatalogPath))
            {
                ValidateContainedRelativeFilePath(
                    catalog.CatalogPath,
                    "addressablesCatalog.catalogPath",
                    profileRootDirectory,
                    allowedExtensions: null,
                    diagnostics);
            }

            if (!string.IsNullOrWhiteSpace(catalog.BundlePathPrefix))
            {
                string trimmed = catalog.BundlePathPrefix.TrimEnd('/', '\\');
                if (!SafePathValidator.TryNormalizeRelativePath(trimmed, out _, out string? prefixError))
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_UNSAFE_PATH",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        $"Unsafe addressablesCatalog.bundlePathPrefix '{catalog.BundlePathPrefix}': {prefixError}",
                        "addressablesCatalog.bundlePathPrefix"));
                }
            }
        }

        private static void ValidateContainedRelativeFilePath(
            string? rawPath,
            string fieldName,
            string? profileRootDirectory,
            HashSet<string>? allowedExtensions,
            List<ExternalVariantProfileDiagnostic> diagnostics)
        {
            if (!SafePathValidator.TryNormalizeRelativePath(rawPath, out string normalized, out string? pathError))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_UNSAFE_PATH",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Unsafe relative path '{rawPath}': {pathError}",
                    fieldName));
                return;
            }

            string ext = Path.GetExtension(normalized);
            if (!string.IsNullOrEmpty(ext) && DisallowedFileExtensions.Contains(ext))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_EXECUTABLE_PAYLOAD_REJECTED",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Executable or script file extension '{ext}' is forbidden in declarative profiles ('{rawPath}').",
                    fieldName));
                return;
            }

            if (allowedExtensions is not null && !allowedExtensions.Contains(ext))
            {
                diagnostics.Add(new ExternalVariantProfileDiagnostic(
                    "PROFILE_UNSUPPORTED_FILE_EXTENSION",
                    ExternalVariantProfileDiagnosticSeverity.Error,
                    $"Unsupported extension '{ext}' for {fieldName}. Allowed: {string.Join(", ", allowedExtensions)}.",
                    fieldName));
                return;
            }

            if (!string.IsNullOrWhiteSpace(profileRootDirectory))
            {
                if (!SafePathValidator.TryResolveSafeOutputPath(
                        profileRootDirectory,
                        normalized,
                        out string resolvedFullPath,
                        out string? containmentError))
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_PATH_ESCAPE",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        $"Path '{rawPath}' escapes profile root: {containmentError}",
                        fieldName));
                    return;
                }

                if (File.Exists(resolvedFullPath) && HasExecutableMagicHeader(resolvedFullPath))
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_EXECUTABLE_PAYLOAD_REJECTED",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        $"Referenced file '{rawPath}' contains an executable binary or script header and is rejected.",
                        fieldName));
                }
            }
        }

        private static bool HasExecutableMagicHeader(string filePath)
        {
            try
            {
                Span<byte> header = stackalloc byte[4];
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int read = fs.Read(header);
                if (read < 2)
                {
                    return false;
                }

                // Windows PE (MZ) or POSIX script shebang
                if ((header[0] == (byte)'M' && header[1] == (byte)'Z')
                    || (header[0] == (byte)'#' && header[1] == (byte)'!'))
                {
                    return true;
                }

                if (read < 4)
                {
                    return false;
                }

                // ELF (\x7FELF) or Mach-O magic headers
                if (header[0] == 0x7F && header[1] == (byte)'E' && header[2] == (byte)'L' && header[3] == (byte)'F')
                {
                    return true;
                }

                uint magic = (uint)((header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3]);
                return magic is 0xFEEDFACEu or 0xFEEDFACFu or 0xCEFAEDFEu or 0xCFFAEDFEu or 0xCAFEBABEu;
            }
            catch
            {
                return false;
            }
        }

        private static void CheckAdditionalProperties(
            Dictionary<string, JsonElement>? additional,
            string scope,
            List<ExternalVariantProfileDiagnostic> diagnostics)
        {
            if (additional is null || additional.Count == 0)
            {
                return;
            }

            foreach (string key in additional.Keys)
            {
                if (ExecutablePropertyNames.Contains(key))
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_EXECUTABLE_PAYLOAD_REJECTED",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        $"Executable/code-execution property '{key}' is forbidden in declarative profile '{scope}'.",
                        $"{scope}.{key}"));
                }
                else
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_UNKNOWN_PROPERTY",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        $"Unknown property '{key}' in declarative profile '{scope}'.",
                        $"{scope}.{key}"));
                }
            }
        }

        private static bool IsValidProfileId(string? id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
            {
                return false;
            }

            if (id.StartsWith('.') || id.EndsWith('.') || id.Contains("..", StringComparison.Ordinal))
            {
                return false;
            }

            for (int i = 0; i < id.Length; i++)
            {
                char ch = id[i];
                bool ok = (ch >= 'a' && ch <= 'z')
                    || (ch >= '0' && ch <= '9')
                    || ch is '.' or '-' or '_';
                if (!ok)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsValidSemVer(string? version)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                return false;
            }

            string trimmed = version.Trim();
            int dash = trimmed.IndexOf('-');
            string core = dash >= 0 ? trimmed.Substring(0, dash) : trimmed;
            string[] parts = core.Split('.');
            if (parts.Length != 3)
            {
                return false;
            }

            for (int i = 0; i < 3; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int num) || num < 0)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryParseSeed(string? rawSeed, out uint seed, out string? error)
        {
            seed = 0;
            error = null;
            string text = (rawSeed ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                return true;
            }

            bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (hex)
            {
                text = text.Substring(2);
            }
            else
            {
                hex = text.IndexOfAny(new[] { 'a', 'b', 'c', 'd', 'e', 'f', 'A', 'B', 'C', 'D', 'E', 'F' }) >= 0;
            }

            if (uint.TryParse(text, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out seed))
            {
                return true;
            }

            error = "Header mask seed must be a 32-bit unsigned integer.";
            return false;
        }
    }
}
