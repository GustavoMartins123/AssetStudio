#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace AssetStudio.ExternalMiddleware.Auxiliary
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum AuxiliaryFormatKind
    {
        Spine2D = 0,
        Live2DModel3 = 1,
        DragonBones = 2,
        LocalizationTable = 3,
        StructuredData = 4,
        UnknownBinary = 5
    }

    public sealed class LocalizationEntry
    {
        public string Key { get; init; } = string.Empty;
        public string Locale { get; init; } = string.Empty;
        public string Value { get; init; } = string.Empty;
        public string? Context { get; init; }
    }

    public sealed class LocalizationTableSummary
    {
        public string FormatName { get; init; } = string.Empty;
        public string? Locale { get; init; }
        public int EntryCount { get; init; }
        public IReadOnlyList<LocalizationEntry> Entries { get; init; } = Array.Empty<LocalizationEntry>();
        public IReadOnlyList<string> Columns { get; init; } = Array.Empty<string>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public sealed class Format2DAssetSummary
    {
        public AuxiliaryFormatKind FormatKind { get; init; }
        public string FormatName { get; init; } = string.Empty;
        public string? RuntimeVersion { get; init; }
        public int BoneCount { get; init; }
        public int SlotCount { get; init; }
        public int AnimationCount { get; init; }
        public int SkinCount { get; init; }
        public IReadOnlyList<string> TextureReferences { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> CompanionReferences { get; init; } = Array.Empty<string>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
        public bool IsBinaryContainer { get; init; }
        public BinaryPreservationResult? BinaryPreservation { get; init; }
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    /// <summary>
    /// Guarantees that raw bytes, cryptographic checksum, and header hex preview are preserved
    /// intact whenever a file is binary or cannot be safely decoded as structured text.
    /// </summary>
    public sealed class BinaryPreservationResult
    {
        public string FileName { get; init; } = string.Empty;
        public long SizeBytes { get; init; }
        public string Sha256Hex { get; init; } = string.Empty;
        public string HexPreview { get; init; } = string.Empty;
        public string? DetectedMagic { get; init; }
        public bool RawBytesPreserved { get; init; }
        public string Reason { get; init; } = string.Empty;

        [JsonIgnore]
        public ReadOnlyMemory<byte> RawBytes { get; init; } = ReadOnlyMemory<byte>.Empty;

        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public sealed class AuxiliaryInspectionResult
    {
        public AuxiliaryFormatKind FormatKind { get; init; } = AuxiliaryFormatKind.UnknownBinary;
        public string FormatId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public LocalizationTableSummary? Localization { get; init; }
        public Format2DAssetSummary? Format2D { get; init; }
        public BinaryPreservationResult? BinaryPreservation { get; init; }
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = EmptyStringDictionary.Instance;
        public IReadOnlyList<ExternalDiagnostic> Diagnostics { get; init; } = Array.Empty<ExternalDiagnostic>();
    }

    public static class BinarySafetyClassifier
    {
        public const int DefaultHexPreviewBytes = 64;

        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>
        /// Verifies that the provided byte span is valid UTF-8 text free of NUL and binary control characters.
        /// Any NUL byte, non-whitespace control byte, non-UTF-8 BOM, or invalid UTF-8 sequence returns false.
        /// </summary>
        public static bool IsSafeUtf8Text(ReadOnlySpan<byte> data, out string? failureReason)
        {
            failureReason = null;
            if (data.IsEmpty)
            {
                return true;
            }

            // Reject UTF-32 / UTF-16 BOMs so binary/wide-char files are not misclassified as UTF-8 text.
            if (data.Length >= 4
                && ((data[0] == 0xFF && data[1] == 0xFE && data[2] == 0x00 && data[3] == 0x00)
                    || (data[0] == 0x00 && data[1] == 0x00 && data[2] == 0xFE && data[3] == 0xFF)))
            {
                failureReason = "Detected UTF-32 BOM rather than UTF-8 text.";
                return false;
            }

            if (data.Length >= 2
                && ((data[0] == 0xFF && data[1] == 0xFE) || (data[0] == 0xFE && data[1] == 0xFF)))
            {
                failureReason = "Detected UTF-16 BOM rather than UTF-8 text.";
                return false;
            }

            ReadOnlySpan<byte> payload = data;
            if (payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF)
            {
                payload = payload.Slice(3);
            }

            for (int i = 0; i < payload.Length; i++)
            {
                byte b = payload[i];
                if (b == 0x00)
                {
                    failureReason = $"Detected NUL byte (0x00) at offset {i}.";
                    return false;
                }

                if ((b < 0x20 && b != (byte)'\t' && b != (byte)'\n' && b != (byte)'\r') || b == 0x7F)
                {
                    failureReason = $"Detected binary control byte (0x{b:X2}) at offset {i}.";
                    return false;
                }
            }

            try
            {
                _ = StrictUtf8.GetCharCount(payload);
                return true;
            }
            catch (DecoderFallbackException)
            {
                failureReason = "Input contains invalid UTF-8 byte sequences.";
                return false;
            }
        }

        public static string DecodeStrictUtf8(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return string.Empty;
            }

            ReadOnlySpan<byte> payload = data;
            if (payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF)
            {
                payload = payload.Slice(3);
            }

            return StrictUtf8.GetString(payload);
        }

        public static string? TryIdentifyKnownBinaryMagic(ReadOnlySpan<byte> data)
        {
            if (data.Length >= 4)
            {
                uint le = BinaryPrimitives.ReadUInt32LittleEndian(data);
                if (le == 0x950412DEu)
                {
                    return "GETTEXT_MO_LE";
                }

                if (le == 0xDE120495u)
                {
                    return "GETTEXT_MO_BE";
                }

                if (data[0] == (byte)'M' && data[1] == (byte)'O' && data[2] == (byte)'C' && data[3] == (byte)'3')
                {
                    return "MOC3";
                }

                if (data[0] == 0x89 && data[1] == (byte)'P' && data[2] == (byte)'N' && data[3] == (byte)'G')
                {
                    return "PNG";
                }

                if (data[0] == (byte)'P' && data[1] == (byte)'K' && (data[2] == 0x03 || data[2] == 0x05 || data[2] == 0x07))
                {
                    return "ZIP";
                }

                if (data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F')
                {
                    return "RIFF";
                }

                if (data[0] == (byte)'F' && data[1] == (byte)'S' && data[2] == (byte)'B' && data[3] == (byte)'5')
                {
                    return "FSB5";
                }

                if (data[0] == (byte)'B' && data[1] == (byte)'K' && data[2] == (byte)'H' && data[3] == (byte)'D')
                {
                    return "BKHD";
                }

                if (data[0] == (byte)'A' && data[1] == (byte)'F' && data[2] == (byte)'S' && data[3] == (byte)'2')
                {
                    return "AFS2";
                }

                if (data[0] == (byte)'@' && data[1] == (byte)'U' && data[2] == (byte)'T' && data[3] == (byte)'F')
                {
                    return "@UTF";
                }

                if (data[0] == (byte)'C' && data[1] == (byte)'R' && data[2] == (byte)'I' && data[3] == (byte)'D')
                {
                    return "CRID";
                }

                if (data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3)
                {
                    return "EBML";
                }

                if (data[0] == (byte)'O' && data[1] == (byte)'g' && data[2] == (byte)'g' && data[3] == (byte)'S')
                {
                    return "OGG";
                }

                if (data[0] == 0x7F && data[1] == (byte)'E' && data[2] == (byte)'L' && data[3] == (byte)'F')
                {
                    return "ELF";
                }

                if (data[0] == 0x28 && data[1] == 0xB5 && data[2] == 0x2F && data[3] == 0xFD)
                {
                    return "ZSTD";
                }

                if (data[0] == 0x04 && data[1] == 0x22 && data[2] == 0x4D && data[3] == 0x18)
                {
                    return "LZ4";
                }
            }

            if (data.Length >= 8
                && data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p')
            {
                return "ISOBMFF";
            }

            if (data.Length >= 16
                && data[0] == (byte)'S' && data[1] == (byte)'Q' && data[2] == (byte)'L' && data[3] == (byte)'i'
                && data[4] == (byte)'t' && data[5] == (byte)'e' && data[6] == (byte)' ' && data[7] == (byte)'f')
            {
                return "SQLITE";
            }

            if (data.Length >= 2)
            {
                if (data[0] == 0x1F && data[1] == 0x8B)
                {
                    return "GZIP";
                }

                if (data[0] == (byte)'M' && data[1] == (byte)'Z')
                {
                    return "PE_MZ";
                }
            }

            return null;
        }

        public static bool IsSpecializedAudioOrVideoMagic(ReadOnlySpan<byte> data)
        {
            string? magic = TryIdentifyKnownBinaryMagic(data);
            return magic is "RIFF" or "FSB5" or "BKHD" or "AFS2" or "@UTF" or "CRID" or "EBML" or "OGG" or "ISOBMFF";
        }

        public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(data, hash);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public static string FormatHexPreview(ReadOnlySpan<byte> data, int maxBytes = DefaultHexPreviewBytes)
        {
            if (data.IsEmpty || maxBytes <= 0)
            {
                return string.Empty;
            }

            int count = Math.Min(data.Length, maxBytes);
            var sb = new StringBuilder(count * 3 - 1);
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    sb.Append(' ');
                }
                sb.Append(data[i].ToString("X2"));
            }

            return sb.ToString();
        }

        public static BinaryPreservationResult CreatePreservationResult(
            byte[] rawBytes,
            string fileName,
            string reason,
            string? detectedMagic = null,
            IReadOnlyList<ExternalDiagnostic>? diagnostics = null)
        {
            ArgumentNullException.ThrowIfNull(rawBytes);

            byte[] preservedCopy = new byte[rawBytes.Length];
            Buffer.BlockCopy(rawBytes, 0, preservedCopy, 0, rawBytes.Length);

            string? magic = detectedMagic ?? TryIdentifyKnownBinaryMagic(preservedCopy);
            string sha256 = ComputeSha256Hex(preservedCopy);
            string hexPreview = FormatHexPreview(preservedCopy);

            var diagList = new List<ExternalDiagnostic>();
            if (diagnostics != null && diagnostics.Count > 0)
            {
                diagList.AddRange(diagnostics);
            }

            if (diagList.Count == 0)
            {
                diagList.Add(new ExternalDiagnostic(
                    "AUX_BINARY_PRESERVED",
                    ExternalDiagnosticSeverity.Info,
                    reason,
                    fileName));
            }

            return new BinaryPreservationResult
            {
                FileName = fileName ?? string.Empty,
                SizeBytes = preservedCopy.Length,
                Sha256Hex = sha256,
                HexPreview = hexPreview,
                DetectedMagic = magic,
                RawBytesPreserved = true,
                Reason = reason,
                RawBytes = preservedCopy,
                Diagnostics = diagList
            };
        }
    }
}
