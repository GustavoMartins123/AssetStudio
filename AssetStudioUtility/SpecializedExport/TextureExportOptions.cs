using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AssetStudio.SpecializedExport
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum TextureExportMode
    {
        Decoded = 0,
        RawPayload = 1
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum TextureTargetFormat
    {
        Auto = 0,
        ExrHalf = 1,
        ExrFloat32 = 2,
        RadianceHdr = 3,
        Float32Tiff = 4,
        Png = 5,
        Tga = 6,
        Bmp = 7,
        Jpeg = 8,
        Webp = 9
    }

    public sealed class TextureExportOptions
    {
        public TextureExportMode Mode { get; set; } = TextureExportMode.Decoded;
        public TextureTargetFormat TargetFormat { get; set; } = TextureTargetFormat.Auto;
        public bool FlipVertical { get; set; } = true;
        public int MipLevel { get; set; } = 0;
        public bool ExportAllMipLevels { get; set; }
        public bool UnpackNormalMap { get; set; } = true;
        public bool ForceNormalMapUnpack { get; set; }
        public bool WriteMetadataSidecar { get; set; } = true;
        public int WebpQuality { get; set; } = 90;
        public bool WebpLossless { get; set; }
    }

    public sealed record TextureMipDescriptor(
        int Level,
        int Width,
        int Height,
        long ByteOffset,
        long ByteSize,
        bool IsAvailable);

    public sealed class TextureMetadataDescriptor
    {
        public int SchemaVersion { get; set; } = 1;
        public string Name { get; set; } = string.Empty;
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public string Platform { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public string Format { get; set; } = string.Empty;
        public int FormatCode { get; set; }
        public bool IsHdr { get; set; }
        public bool IsCompressed { get; set; }
        public bool HasAlpha { get; set; }
        public string ChannelLayout { get; set; } = string.Empty;
        public int BitsPerChannel { get; set; }
        public int DeclaredMipCount { get; set; }
        public int AvailableMipCount { get; set; }
        public string ColorSpace { get; set; } = string.Empty;
        public string FilterMode { get; set; } = string.Empty;
        public string WrapModeU { get; set; } = string.Empty;
        public string WrapModeV { get; set; } = string.Empty;
        public string WrapModeW { get; set; } = string.Empty;
        public int AnisoLevel { get; set; }
        public float MipBias { get; set; }
        public int TextureDimension { get; set; }
        public bool IsReadable { get; set; }
        public bool StreamingMipmaps { get; set; }
        public long RawPayloadSizeBytes { get; set; }
        public string? RawPayloadSha256 { get; set; }
        public IReadOnlyList<TextureMipDescriptor> MipChain { get; set; } = Array.Empty<TextureMipDescriptor>();
        public string ExportMode { get; set; } = string.Empty;
        public string OutputFormat { get; set; } = string.Empty;
        public IReadOnlyList<ExportLossEntry> LossEntries { get; set; } = Array.Empty<ExportLossEntry>();
    }

    public sealed class TextureExportResult
    {
        public bool Success { get; init; }
        public string PrimaryOutputPath { get; init; } = string.Empty;
        public string? MetadataPath { get; init; }
        public IReadOnlyList<string> OutputFilePaths { get; init; } = Array.Empty<string>();
        public TextureMetadataDescriptor Metadata { get; init; } = new();
        public IReadOnlyList<ExportLossEntry> LossEntries { get; init; } = Array.Empty<ExportLossEntry>();
        public string? ErrorMessage { get; init; }
    }
}
