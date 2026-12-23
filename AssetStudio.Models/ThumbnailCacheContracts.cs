#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using AssetStudio;

namespace AssetStudio.Models
{
    public static class ThumbnailDecoderVersions
    {
        public const int Texture2D = 3;
        public const int Sprite = 3;
        public const int Material = 3;
        public const int Mesh = 2;
        public const int TexturePreviewThumbnailAlgorithmVersion = 2;

        public static int ForClassId(ClassIDType type) => type switch
        {
            ClassIDType.Texture2D => Texture2D,
            ClassIDType.Sprite => Sprite,
            ClassIDType.Material => Material,
            ClassIDType.Mesh => Mesh,
            _ => 1
        };
    }

    public enum ThumbnailFitMode
    {
        Contain = 0,
        Cover = 1,
        Original = 2
    }

    [Flags]
    public enum ThumbnailTransformFlags
    {
        None = 0,
        FlipY = 1 << 0,
        ApplySpriteRotation = 1 << 1,
        TightSpriteCrop = 1 << 2,
        PadSpriteToOriginalRect = 1 << 3,
        DefaultTexture = FlipY,
        DefaultSprite = FlipY | ApplySpriteRotation | TightSpriteCrop | PadSpriteToOriginalRect
    }

    [Flags]
    public enum ThumbnailColorFlags
    {
        None = 0,
        Srgb = 1 << 0,
        HdrToneMap = 1 << 1,
        UnpackNormalMap = 1 << 2,
        ForceNormalMapUnpack = 1 << 3,
        SingleChannelGrayscale = 1 << 4,
        ChannelR = 1 << 5,
        ChannelG = 1 << 6,
        ChannelB = 1 << 7,
        ChannelA = 1 << 8,
        AllChannels = ChannelR | ChannelG | ChannelB | ChannelA,
        Default = Srgb | HdrToneMap | AllChannels
    }

    public readonly record struct ThumbnailDisplaySettings(
        int TargetSideBucket,
        ThumbnailFitMode FitMode = ThumbnailFitMode.Contain,
        ThumbnailTransformFlags TransformFlags = ThumbnailTransformFlags.DefaultTexture,
        ThumbnailColorFlags ColorFlags = ThumbnailColorFlags.Default)
    {
        public static int BucketSide(int desiredPixelSide) => desiredPixelSide switch
        {
            <= 96 => 96,
            <= 128 => 128,
            <= 192 => 192,
            <= 256 => 256,
            <= 384 => 384,
            _ => 512
        };
    }

    public readonly record struct ThumbnailCacheKey
    {
        private const byte CanonicalFormatVersion = 1;

        public ThumbnailCacheKey(
            string projectKey,
            string sourceFileKey,
            string sourceFingerprint,
            string assetUniqueId,
            long assetRevision,
            int targetSideBucket,
            ThumbnailFitMode fitMode,
            int decoderVersion,
            ThumbnailTransformFlags transformFlags,
            ThumbnailColorFlags colorFlags)
        {
            ProjectKey = projectKey ?? string.Empty;
            SourceFileKey = sourceFileKey ?? string.Empty;
            SourceFingerprint = sourceFingerprint ?? string.Empty;
            AssetUniqueId = assetUniqueId ?? string.Empty;
            AssetRevision = assetRevision;
            TargetSideBucket = targetSideBucket;
            FitMode = fitMode;
            DecoderVersion = decoderVersion;
            TransformFlags = transformFlags;
            ColorFlags = colorFlags;
        }

        public string ProjectKey { get; init; }
        public string SourceFileKey { get; init; }
        public string SourceFingerprint { get; init; }
        public string AssetUniqueId { get; init; }
        public long AssetRevision { get; init; }
        public int TargetSideBucket { get; init; }
        public ThumbnailFitMode FitMode { get; init; }
        public int DecoderVersion { get; init; }
        public ThumbnailTransformFlags TransformFlags { get; init; }
        public ThumbnailColorFlags ColorFlags { get; init; }

        public string ComputeKeyHashHex()
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> scalar = stackalloc byte[8];
            scalar[0] = CanonicalFormatVersion;
            hasher.AppendData(scalar.Slice(0, 1));

            AppendLengthPrefixedString(hasher, ProjectKey);
            AppendLengthPrefixedString(hasher, SourceFileKey);
            AppendLengthPrefixedString(hasher, SourceFingerprint);
            AppendLengthPrefixedString(hasher, AssetUniqueId);

            BinaryPrimitives.WriteInt64LittleEndian(scalar, AssetRevision);
            hasher.AppendData(scalar);

            BinaryPrimitives.WriteInt32LittleEndian(scalar, TargetSideBucket);
            hasher.AppendData(scalar.Slice(0, 4));

            BinaryPrimitives.WriteInt32LittleEndian(scalar, (int)FitMode);
            hasher.AppendData(scalar.Slice(0, 4));

            BinaryPrimitives.WriteInt32LittleEndian(scalar, DecoderVersion);
            hasher.AppendData(scalar.Slice(0, 4));

            BinaryPrimitives.WriteInt32LittleEndian(scalar, (int)TransformFlags);
            hasher.AppendData(scalar.Slice(0, 4));

            BinaryPrimitives.WriteInt32LittleEndian(scalar, (int)ColorFlags);
            hasher.AppendData(scalar.Slice(0, 4));

            Span<byte> digest = stackalloc byte[32];
            hasher.GetHashAndReset(digest);
            return Convert.ToHexStringLower(digest);
        }

        public bool Equals(ThumbnailCacheKey other)
        {
            return AssetRevision == other.AssetRevision
                && TargetSideBucket == other.TargetSideBucket
                && FitMode == other.FitMode
                && DecoderVersion == other.DecoderVersion
                && TransformFlags == other.TransformFlags
                && ColorFlags == other.ColorFlags
                && string.Equals(ProjectKey ?? string.Empty, other.ProjectKey ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(SourceFileKey ?? string.Empty, other.SourceFileKey ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(SourceFingerprint ?? string.Empty, other.SourceFingerprint ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(AssetUniqueId ?? string.Empty, other.AssetUniqueId ?? string.Empty, StringComparison.Ordinal);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(ProjectKey ?? string.Empty, StringComparer.Ordinal);
            hash.Add(SourceFileKey ?? string.Empty, StringComparer.Ordinal);
            hash.Add(SourceFingerprint ?? string.Empty, StringComparer.Ordinal);
            hash.Add(AssetUniqueId ?? string.Empty, StringComparer.Ordinal);
            hash.Add(AssetRevision);
            hash.Add(TargetSideBucket);
            hash.Add(FitMode);
            hash.Add(DecoderVersion);
            hash.Add(TransformFlags);
            hash.Add(ColorFlags);
            return hash.ToHashCode();
        }

        private static void AppendLengthPrefixedString(IncrementalHash hasher, string? value)
        {
            var text = value ?? string.Empty;
            var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
            Span<byte> lengthBytes = stackalloc byte[4];
            if (maxBytes <= 512)
            {
                Span<byte> utf8 = stackalloc byte[512];
                var written = Encoding.UTF8.GetBytes(text.AsSpan(), utf8);
                BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, written);
                hasher.AppendData(lengthBytes);
                if (written > 0)
                {
                    hasher.AppendData(utf8.Slice(0, written));
                }
                return;
            }

            var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                var written = Encoding.UTF8.GetBytes(text.AsSpan(), rented);
                BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, written);
                hasher.AppendData(lengthBytes);
                if (written > 0)
                {
                    hasher.AppendData(rented.AsSpan(0, written));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public sealed record ThumbnailMetadataEntry(
        int SourceWidth = 0,
        int SourceHeight = 0,
        int DecodedWidth = 0,
        int DecodedHeight = 0,
        int TextureFormat = 0,
        int MipCount = 0,
        int SelectedMipLevel = 0,
        bool HasAlpha = false,
        int ColorSpace = 0,
        string Subtitle = "",
        string SwatchHex = "",
        string AtlasSourceKey = "",
        long AssetRevision = 0,
        string SourceFingerprint = "",
        int DecoderVersion = 0);

    public sealed record PersistentThumbnailRecord(
        ThumbnailMetadataEntry Metadata,
        byte[] CompressedBytes,
        string PayloadHashHex,
        DateTimeOffset UpdatedUtc);
}
