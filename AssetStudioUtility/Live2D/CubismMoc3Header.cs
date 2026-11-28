#nullable enable
using System;

namespace AssetStudio.Live2D
{
    public sealed record CubismMoc3Header(
        byte FormatVersion,
        bool IsBigEndian,
        int ByteLength,
        string CubismVersionLabel,
        bool IsVerifiedVersion,
        string? Warning);

    /// <summary>
    /// Parses and validates Live2D Cubism 3/4/5 .moc3 binary headers (magic "MOC3").
    /// Verified format versions: 1 (Cubism 3.0), 2 (3.3), 3 (4.0), 4 (4.2), 5 (5.0 / 5.3).
    /// Newer format versions are preserved on export with an explicit unverified-version warning.
    /// </summary>
    public static class CubismMoc3Parser
    {
        public const int MinimumHeaderSize = 64;
        public const byte MaxVerifiedFormatVersion = 5;

        public static bool IsMoc3(ReadOnlySpan<byte> data)
        {
            return data.Length >= 8
                && data[0] == (byte)'M'
                && data[1] == (byte)'O'
                && data[2] == (byte)'C'
                && data[3] == (byte)'3';
        }

        public static bool TryParse(ReadOnlySpan<byte> data, out CubismMoc3Header? header, out string? error)
        {
            header = null;
            error = null;
            if (!IsMoc3(data))
            {
                error = "Data does not begin with the 'MOC3' magic signature.";
                return false;
            }

            if (data.Length < MinimumHeaderSize)
            {
                error = $"MOC3 payload is too small ({data.Length} bytes; minimum header size is {MinimumHeaderSize} bytes).";
                return false;
            }

            byte version = data[4];
            bool isBigEndian = data[5] != 0;
            bool verified = version is >= 1 and <= MaxVerifiedFormatVersion;
            string label = version switch
            {
                1 => "Cubism 3.0 (MOC3 v1)",
                2 => "Cubism 3.3 (MOC3 v2)",
                3 => "Cubism 4.0 (MOC3 v3)",
                4 => "Cubism 4.2 (MOC3 v4)",
                5 => "Cubism 5.0-5.3 (MOC3 v5)",
                _ => $"Unverified Cubism (MOC3 v{version})"
            };

            string? warning = verified
                ? null
                : $"MOC3 format version {version} is outside the verified range (1..{MaxVerifiedFormatVersion}); exported raw .moc3 as-is.";

            header = new CubismMoc3Header(version, isBigEndian, data.Length, label, verified, warning);
            return true;
        }
    }
}
