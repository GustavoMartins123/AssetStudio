using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AssetStudio.SpecializedExport
{
    public static class AdvancedTextureExporter
    {
        public static TextureMetadataDescriptor ExtractMetadata(Texture2D texture)
        {
            ArgumentNullException.ThrowIfNull(texture);

            var formatInfo = DescribeFormat(texture.m_TextureFormat);
            var mipChain = TextureMipmapService.ComputeMipChain(texture);
            var mipDescriptors = new List<TextureMipDescriptor>(mipChain.Count);
            int availableMips = 0;
            for (int i = 0; i < mipChain.Count; i++)
            {
                var mip = mipChain[i];
                if (mip.IsAvailable)
                {
                    availableMips++;
                }
                mipDescriptors.Add(new TextureMipDescriptor(
                    mip.Level,
                    mip.Width,
                    mip.Height,
                    mip.ByteOffset,
                    mip.ByteSize,
                    mip.IsAvailable));
            }

            int declaredMips = texture.m_MipCount > 0
                ? texture.m_MipCount
                : (texture.m_MipMap ? Math.Max(1, mipChain.Count) : 1);

            var settings = texture.m_TextureSettings;

            return new TextureMetadataDescriptor
            {
                SchemaVersion = 1,
                Name = texture.m_Name ?? string.Empty,
                PathId = texture.m_PathID,
                SourceFile = texture.assetsFile?.fileName ?? string.Empty,
                Platform = texture.platform.ToString(),
                Width = texture.m_Width,
                Height = texture.m_Height,
                Format = texture.m_TextureFormat.ToString(),
                FormatCode = (int)texture.m_TextureFormat,
                IsHdr = HdrTextureExporter.IsHdrFormat(texture.m_TextureFormat),
                IsCompressed = formatInfo.IsCompressed,
                HasAlpha = formatInfo.HasAlpha,
                ChannelLayout = formatInfo.ChannelLayout,
                BitsPerChannel = formatInfo.BitsPerChannel,
                DeclaredMipCount = declaredMips,
                AvailableMipCount = availableMips,
                ColorSpace = MapColorSpace(texture.m_ColorSpace),
                FilterMode = MapFilterMode(settings?.m_FilterMode ?? 1),
                WrapModeU = MapWrapMode(settings?.m_WrapMode ?? 0),
                WrapModeV = MapWrapMode(settings?.m_WrapV ?? settings?.m_WrapMode ?? 0),
                WrapModeW = MapWrapMode(settings?.m_WrapW ?? settings?.m_WrapMode ?? 0),
                AnisoLevel = settings?.m_Aniso ?? 0,
                MipBias = settings?.m_MipBias ?? 0f,
                TextureDimension = texture.m_TextureDimension,
                IsReadable = texture.m_IsReadable,
                StreamingMipmaps = texture.m_StreamingMipmaps,
                RawPayloadSizeBytes = texture.image_data?.Size ?? 0L,
                MipChain = mipDescriptors
            };
        }

        public static TextureExportResult Export(
            Texture2D texture,
            string outputDirectory,
            string? fileNameBase = null,
            TextureExportOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(texture);
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return new TextureExportResult
                {
                    Success = false,
                    ErrorMessage = "Output directory cannot be empty."
                };
            }

            options ??= new TextureExportOptions();
            string fullDir = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(fullDir);

            string safeBase = SanitizeFileName(string.IsNullOrWhiteSpace(fileNameBase)
                ? (string.IsNullOrWhiteSpace(texture.m_Name) ? $"Texture2D_{texture.m_PathID}" : texture.m_Name)
                : fileNameBase);

            var metadata = ExtractMetadata(texture);
            var losses = new List<ExportLossEntry>();

            if (options.Mode == TextureExportMode.RawPayload)
            {
                return ExportRawPayload(texture, fullDir, safeBase, metadata, losses);
            }

            var resolvedFormat = ResolveTargetFormat(options.TargetFormat, metadata);
            CollectDecodedFormatLosses(metadata, resolvedFormat, options, losses);

            metadata.ExportMode = TextureExportMode.Decoded.ToString();
            metadata.OutputFormat = resolvedFormat.ToString();
            metadata.LossEntries = losses;

            var exportedFiles = new List<string>();
            string primaryPath = string.Empty;

            if (options.ExportAllMipLevels && metadata.AvailableMipCount > 1)
            {
                for (int i = 0; i < metadata.MipChain.Count; i++)
                {
                    var mip = metadata.MipChain[i];
                    if (!mip.IsAvailable)
                    {
                        continue;
                    }

                    string mipPath = Path.Combine(fullDir, $"{safeBase}_mip{mip.Level}{GetExtension(resolvedFormat)}");
                    if (!TryWriteDecodedMip(texture, mip.Level, resolvedFormat, options, mipPath, out string? error))
                    {
                        return new TextureExportResult
                        {
                            Success = false,
                            Metadata = metadata,
                            LossEntries = losses,
                            ErrorMessage = error
                        };
                    }

                    if (string.IsNullOrEmpty(primaryPath))
                    {
                        primaryPath = mipPath;
                    }
                    exportedFiles.Add(mipPath);
                }
            }
            else
            {
                int mipLevel = Math.Max(0, options.MipLevel);
                primaryPath = Path.Combine(fullDir, $"{safeBase}{GetExtension(resolvedFormat)}");
                if (!TryWriteDecodedMip(texture, mipLevel, resolvedFormat, options, primaryPath, out string? error))
                {
                    return new TextureExportResult
                    {
                        Success = false,
                        Metadata = metadata,
                        LossEntries = losses,
                        ErrorMessage = error
                    };
                }
                exportedFiles.Add(primaryPath);
            }

            string? metadataPath = null;
            if (options.WriteMetadataSidecar)
            {
                metadataPath = Path.Combine(fullDir, $"{safeBase}.metadata.json");
                WriteDeterministicJson(metadataPath, metadata);
                exportedFiles.Add(metadataPath);
            }

            return new TextureExportResult
            {
                Success = true,
                PrimaryOutputPath = primaryPath,
                MetadataPath = metadataPath,
                OutputFilePaths = exportedFiles,
                Metadata = metadata,
                LossEntries = losses
            };
        }

        public static void WriteRadianceHdr(
            Stream stream,
            ReadOnlySpan<float> rgbaFloats,
            int width,
            int height)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height), "Image dimensions must be positive.");
            }

            long requiredFloats = (long)width * height * 4L;
            if (rgbaFloats.Length < requiredFloats)
            {
                throw new ArgumentException($"RGBA float span length ({rgbaFloats.Length}) is smaller than required ({requiredFloats}).", nameof(rgbaFloats));
            }

            string header = string.Create(
                CultureInfo.InvariantCulture,
                $"#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y {height} +X {width}\n");
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);

            var rowBuffer = new byte[checked(width * 4)];
            for (int y = 0; y < height; y++)
            {
                int rowFloatBase = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int fIdx = rowFloatBase + x * 4;
                    float r = MathF.Max(0f, float.IsFinite(rgbaFloats[fIdx]) ? rgbaFloats[fIdx] : 0f);
                    float g = MathF.Max(0f, float.IsFinite(rgbaFloats[fIdx + 1]) ? rgbaFloats[fIdx + 1] : 0f);
                    float b = MathF.Max(0f, float.IsFinite(rgbaFloats[fIdx + 2]) ? rgbaFloats[fIdx + 2] : 0f);

                    int bIdx = x * 4;
                    EncodeRgbe(r, g, b, rowBuffer.AsSpan(bIdx, 4));
                }
                stream.Write(rowBuffer, 0, rowBuffer.Length);
            }
        }

        public static bool TryReadRadianceHdrForValidation(
            Stream stream,
            out int width,
            out int height,
            out float[] rgbFloats)
        {
            width = 0;
            height = 0;
            rgbFloats = Array.Empty<float>();
            if (stream == null || !stream.CanRead)
            {
                return false;
            }

            try
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                byte[] data = ms.ToArray();
                int pos = 0;

                if (!TryReadAsciiLine(data, ref pos, out string magic) || !magic.StartsWith("#?RADIANCE", StringComparison.Ordinal))
                {
                    return false;
                }

                bool hasFormat = false;
                while (TryReadAsciiLine(data, ref pos, out string line))
                {
                    if (line.Length == 0)
                    {
                        break;
                    }
                    if (line.StartsWith("FORMAT=32-bit_rle_rgbe", StringComparison.Ordinal))
                    {
                        hasFormat = true;
                    }
                }

                if (!hasFormat || !TryReadAsciiLine(data, ref pos, out string resLine))
                {
                    return false;
                }

                var parts = resLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 4
                    || parts[0] != "-Y"
                    || parts[2] != "+X"
                    || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height)
                    || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out width)
                    || width <= 0
                    || height <= 0)
                {
                    return false;
                }

                long pixelBytes = (long)width * height * 4L;
                if (pos + pixelBytes > data.Length)
                {
                    return false;
                }

                rgbFloats = new float[checked(width * height * 3)];
                int outIdx = 0;
                for (int i = 0; i < width * height; i++)
                {
                    byte r = data[pos++];
                    byte g = data[pos++];
                    byte b = data[pos++];
                    byte e = data[pos++];
                    if (e == 0)
                    {
                        rgbFloats[outIdx++] = 0f;
                        rgbFloats[outIdx++] = 0f;
                        rgbFloats[outIdx++] = 0f;
                    }
                    else
                    {
                        float scale = MathF.ScaleB(1f, e - (128 + 8));
                        rgbFloats[outIdx++] = (r + 0.5f) * scale;
                        rgbFloats[outIdx++] = (g + 0.5f) * scale;
                        rgbFloats[outIdx++] = (b + 0.5f) * scale;
                    }
                }

                return true;
            }
            catch
            {
                width = 0;
                height = 0;
                rgbFloats = Array.Empty<float>();
                return false;
            }
        }

        private static TextureExportResult ExportRawPayload(
            Texture2D texture,
            string fullDir,
            string safeBase,
            TextureMetadataDescriptor metadata,
            List<ExportLossEntry> losses)
        {
            byte[]? rawBytes = texture.image_data?.GetData();
            if (rawBytes == null || rawBytes.Length == 0)
            {
                return new TextureExportResult
                {
                    Success = false,
                    Metadata = metadata,
                    LossEntries = losses,
                    ErrorMessage = $"Texture '{texture.m_Name}' has no raw image payload available."
                };
            }

            string payloadPath = Path.Combine(fullDir, $"{safeBase}.rawtex");
            File.WriteAllBytes(payloadPath, rawBytes);

            byte[] hash = SHA256.HashData(rawBytes);
            metadata.RawPayloadSizeBytes = rawBytes.Length;
            metadata.RawPayloadSha256 = Convert.ToHexString(hash).ToLowerInvariant();
            metadata.ExportMode = TextureExportMode.RawPayload.ToString();
            metadata.OutputFormat = "RawPayload";
            metadata.LossEntries = losses;

            string containerMetaPath = Path.Combine(fullDir, $"{safeBase}.rawtex.json");
            WriteDeterministicJson(containerMetaPath, metadata);

            return new TextureExportResult
            {
                Success = true,
                PrimaryOutputPath = payloadPath,
                MetadataPath = containerMetaPath,
                OutputFilePaths = new[] { payloadPath, containerMetaPath },
                Metadata = metadata,
                LossEntries = losses
            };
        }

        private static bool TryWriteDecodedMip(
            Texture2D texture,
            int mipLevel,
            TextureTargetFormat format,
            TextureExportOptions options,
            string outputPath,
            out string? error)
        {
            error = null;

            if (IsHdrTargetFormat(format))
            {
                if (!HdrTextureExporter.TryDecodeLinearRgbaFloat(
                    texture,
                    out var rgbaFloats,
                    out int width,
                    out int height,
                    out _,
                    options.FlipVertical,
                    mipLevel))
                {
                    error = $"Failed to decode texture '{texture.m_Name}' ({texture.m_TextureFormat}, mip {mipLevel}) to linear RGBA float.";
                    return false;
                }

                using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
                switch (format)
                {
                    case TextureTargetFormat.ExrHalf:
                        HdrTextureExporter.WriteExr(fs, rgbaFloats, width, height, ExrPixelFormat.HalfFloat);
                        return true;
                    case TextureTargetFormat.ExrFloat32:
                        HdrTextureExporter.WriteExr(fs, rgbaFloats, width, height, ExrPixelFormat.Float32);
                        return true;
                    case TextureTargetFormat.Float32Tiff:
                        HdrTextureExporter.WriteFloat32Tiff(fs, rgbaFloats, width, height);
                        return true;
                    case TextureTargetFormat.RadianceHdr:
                        WriteRadianceHdr(fs, rgbaFloats, width, height);
                        return true;
                }
            }

            using SKBitmap? bitmap = mipLevel == 0
                ? texture.ConvertToImage(options.FlipVertical, options.UnpackNormalMap, options.ForceNormalMapUnpack)
                : TextureMipmapService.DecodeMipLevel(texture, mipLevel, options.FlipVertical, options.UnpackNormalMap, options.ForceNormalMapUnpack);

            if (bitmap == null)
            {
                error = $"Failed to decode texture '{texture.m_Name}' ({texture.m_TextureFormat}, mip {mipLevel}).";
                return false;
            }

            var imageFormat = MapToImageFormat(format);
            using var outStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
            bitmap.WriteToStream(outStream, imageFormat, options.WebpQuality, options.WebpLossless);
            return true;
        }

        private static TextureTargetFormat ResolveTargetFormat(TextureTargetFormat requested, TextureMetadataDescriptor metadata)
        {
            if (requested != TextureTargetFormat.Auto)
            {
                return requested;
            }

            if (metadata.IsHdr)
            {
                return metadata.BitsPerChannel >= 32
                    ? TextureTargetFormat.ExrFloat32
                    : TextureTargetFormat.ExrHalf;
            }

            return TextureTargetFormat.Png;
        }

        private static void CollectDecodedFormatLosses(
            TextureMetadataDescriptor metadata,
            TextureTargetFormat targetFormat,
            TextureExportOptions options,
            List<ExportLossEntry> losses)
        {
            bool targetIsHdr = IsHdrTargetFormat(targetFormat);

            if (metadata.IsHdr && !targetIsHdr)
            {
                losses.Add(new ExportLossEntry(
                    Code: "HDR_RANGE_DROPPED",
                    Category: "Texture",
                    Severity: ExportLossSeverity.Loss,
                    Message: $"HDR texture format '{metadata.Format}' exported to LDR format '{targetFormat}'; values outside [0, 1] are clamped or tone-mapped.",
                    SourceDetail: metadata.Format,
                    TargetDetail: targetFormat.ToString()));
            }

            if (metadata.IsHdr && metadata.BitsPerChannel >= 32 && targetFormat == TextureTargetFormat.ExrHalf)
            {
                losses.Add(new ExportLossEntry(
                    Code: "FLOAT32_TO_HALF_PRECISION",
                    Category: "Texture",
                    Severity: ExportLossSeverity.Warning,
                    Message: $"32-bit float texture '{metadata.Format}' quantized to 16-bit half-float EXR.",
                    SourceDetail: "Float32",
                    TargetDetail: "HalfFloat16"));
            }

            if (targetFormat == TextureTargetFormat.RadianceHdr)
            {
                losses.Add(new ExportLossEntry(
                    Code: "RGBE_SHARED_EXPONENT_QUANTIZATION",
                    Category: "Texture",
                    Severity: ExportLossSeverity.Warning,
                    Message: "Radiance HDR (.hdr) encodes RGB with a shared 8-bit exponent and cannot represent negative values.",
                    SourceDetail: metadata.Format,
                    TargetDetail: "RadianceRGBE"));
            }

            if (metadata.HasAlpha && !TargetSupportsAlpha(targetFormat))
            {
                losses.Add(new ExportLossEntry(
                    Code: "ALPHA_CHANNEL_DROPPED",
                    Category: "Texture",
                    Severity: ExportLossSeverity.Loss,
                    Message: $"Target format '{targetFormat}' does not preserve the alpha channel from '{metadata.Format}'.",
                    SourceDetail: metadata.ChannelLayout,
                    TargetDetail: targetFormat.ToString()));
            }

            if (metadata.AvailableMipCount > 1 && !options.ExportAllMipLevels)
            {
                losses.Add(new ExportLossEntry(
                    Code: "MIPMAPS_DROPPED",
                    Category: "Texture",
                    Severity: ExportLossSeverity.Loss,
                    Message: $"Texture contains {metadata.AvailableMipCount} available mip levels, but single-level export wrote only mip {options.MipLevel}.",
                    SourceDetail: $"{metadata.AvailableMipCount} mips",
                    TargetDetail: $"mip {options.MipLevel}"));
            }

            if (!metadata.IsHdr && metadata.BitsPerChannel > 8 && !targetIsHdr)
            {
                losses.Add(new ExportLossEntry(
                    Code: "CHANNEL_PRECISION_REDUCED",
                    Category: "Texture",
                    Severity: ExportLossSeverity.Warning,
                    Message: $"Texture channel depth ({metadata.BitsPerChannel}-bit) reduced to 8-bit per channel in '{targetFormat}'.",
                    SourceDetail: $"{metadata.BitsPerChannel}-bit",
                    TargetDetail: "8-bit"));
            }

            if (targetFormat == TextureTargetFormat.Jpeg || (targetFormat == TextureTargetFormat.Webp && !options.WebpLossless))
            {
                losses.Add(new ExportLossEntry(
                    Code: "LOSSY_COMPRESSION",
                    Category: "Texture",
                    Severity: ExportLossSeverity.Warning,
                    Message: $"Target format '{targetFormat}' applies lossy image compression.",
                    SourceDetail: metadata.Format,
                    TargetDetail: targetFormat.ToString()));
            }
        }

        private static bool IsHdrTargetFormat(TextureTargetFormat format)
        {
            return format is TextureTargetFormat.ExrHalf
                or TextureTargetFormat.ExrFloat32
                or TextureTargetFormat.RadianceHdr
                or TextureTargetFormat.Float32Tiff;
        }

        private static bool TargetSupportsAlpha(TextureTargetFormat format)
        {
            return format is TextureTargetFormat.ExrHalf
                or TextureTargetFormat.ExrFloat32
                or TextureTargetFormat.Float32Tiff
                or TextureTargetFormat.Png
                or TextureTargetFormat.Tga
                or TextureTargetFormat.Webp;
        }

        private static ImageFormat MapToImageFormat(TextureTargetFormat format)
        {
            return format switch
            {
                TextureTargetFormat.Jpeg => ImageFormat.Jpeg,
                TextureTargetFormat.Bmp => ImageFormat.Bmp,
                TextureTargetFormat.Tga => ImageFormat.Tga,
                TextureTargetFormat.Webp => ImageFormat.Webp,
                _ => ImageFormat.Png
            };
        }

        private static string GetExtension(TextureTargetFormat format)
        {
            return format switch
            {
                TextureTargetFormat.ExrHalf => ".exr",
                TextureTargetFormat.ExrFloat32 => ".exr",
                TextureTargetFormat.RadianceHdr => ".hdr",
                TextureTargetFormat.Float32Tiff => ".tif",
                TextureTargetFormat.Jpeg => ".jpg",
                TextureTargetFormat.Bmp => ".bmp",
                TextureTargetFormat.Tga => ".tga",
                TextureTargetFormat.Webp => ".webp",
                _ => ".png"
            };
        }

        private static void EncodeRgbe(float r, float g, float b, Span<byte> dst)
        {
            float maxVal = MathF.Max(r, MathF.Max(g, b));
            if (maxVal < 1e-32f)
            {
                dst[0] = 0;
                dst[1] = 0;
                dst[2] = 0;
                dst[3] = 0;
                return;
            }

            int exp = Math.ILogB(maxVal) + 1;
            float mantissaScale = MathF.ScaleB(256f, -exp);
            dst[0] = (byte)Math.Clamp((int)(r * mantissaScale), 0, 255);
            dst[1] = (byte)Math.Clamp((int)(g * mantissaScale), 0, 255);
            dst[2] = (byte)Math.Clamp((int)(b * mantissaScale), 0, 255);
            dst[3] = (byte)Math.Clamp(exp + 128, 0, 255);
        }

        private static bool TryReadAsciiLine(byte[] data, ref int pos, out string line)
        {
            line = string.Empty;
            if (pos >= data.Length)
            {
                return false;
            }

            int start = pos;
            while (pos < data.Length && data[pos] != (byte)'\n')
            {
                pos++;
            }

            int end = pos;
            if (end > start && data[end - 1] == (byte)'\r')
            {
                end--;
            }

            if (pos < data.Length && data[pos] == (byte)'\n')
            {
                pos++;
            }

            line = Encoding.ASCII.GetString(data, start, end - start);
            return true;
        }

        private static (bool IsCompressed, bool HasAlpha, string ChannelLayout, int BitsPerChannel) DescribeFormat(TextureFormat format)
        {
            return format switch
            {
                TextureFormat.Alpha8 => (false, true, "A", 8),
                TextureFormat.R8 => (false, false, "R", 8),
                TextureFormat.R16 => (false, false, "R", 16),
                TextureFormat.RHalf => (false, false, "R", 16),
                TextureFormat.RFloat => (false, false, "R", 32),
                TextureFormat.RG16 => (false, false, "RG", 8),
                TextureFormat.RG32 => (false, false, "RG", 16),
                TextureFormat.RGHalf => (false, false, "RG", 16),
                TextureFormat.RGFloat => (false, false, "RG", 32),
                TextureFormat.RGB24 => (false, false, "RGB", 8),
                TextureFormat.RGB48 => (false, false, "RGB", 16),
                TextureFormat.RGB565 => (false, false, "RGB", 5),
                TextureFormat.RGB9e5Float => (false, false, "RGBE", 9),
                TextureFormat.RGBFloat => (false, false, "RGB", 32),
                TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.BGRA32 => (false, true, "RGBA", 8),
                TextureFormat.RGBA4444 or TextureFormat.ARGB4444 => (false, true, "RGBA", 4),
                TextureFormat.RGBA64 => (false, true, "RGBA", 16),
                TextureFormat.RGBAHalf => (false, true, "RGBA", 16),
                TextureFormat.RGBAFloat or TextureFormat.ARGBFloat => (false, true, "RGBA", 32),
                TextureFormat.YUY2 => (false, false, "YUY2", 8),
                TextureFormat.DXT1 or TextureFormat.DXT1Crunched => (true, false, "RGB", 8),
                TextureFormat.DXT5 or TextureFormat.DXT5Crunched => (true, true, "RGBA", 8),
                TextureFormat.BC4 => (true, false, "R", 8),
                TextureFormat.BC5 => (true, false, "RG", 8),
                TextureFormat.BC6H => (true, false, "RGB", 16),
                TextureFormat.BC7 => (true, true, "RGBA", 8),
                TextureFormat.ETC_RGB4 or TextureFormat.ETC_RGB4Crunched or TextureFormat.ETC2_RGB => (true, false, "RGB", 8),
                TextureFormat.ETC2_RGBA1 or TextureFormat.ETC2_RGBA8 or TextureFormat.ETC2_RGBA8Crunched => (true, true, "RGBA", 8),
                TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED => (true, false, "R", 8),
                TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED => (true, false, "RG", 8),
                TextureFormat.PVRTC_RGB2 or TextureFormat.PVRTC_RGB4 => (true, false, "RGB", 8),
                TextureFormat.PVRTC_RGBA2 or TextureFormat.PVRTC_RGBA4 => (true, true, "RGBA", 8),
                TextureFormat.ASTC_RGB_4x4 or TextureFormat.ASTC_RGB_5x5 or TextureFormat.ASTC_RGB_6x6
                    or TextureFormat.ASTC_RGB_8x8 or TextureFormat.ASTC_RGB_10x10 or TextureFormat.ASTC_RGB_12x12 => (true, false, "RGB", 8),
                TextureFormat.ASTC_RGBA_4x4 or TextureFormat.ASTC_RGBA_5x5 or TextureFormat.ASTC_RGBA_6x6
                    or TextureFormat.ASTC_RGBA_8x8 or TextureFormat.ASTC_RGBA_10x10 or TextureFormat.ASTC_RGBA_12x12 => (true, true, "RGBA", 8),
                TextureFormat.ASTC_HDR_4x4 or TextureFormat.ASTC_HDR_5x5 or TextureFormat.ASTC_HDR_6x6
                    or TextureFormat.ASTC_HDR_8x8 or TextureFormat.ASTC_HDR_10x10 or TextureFormat.ASTC_HDR_12x12 => (true, true, "RGBA", 16),
                _ => (true, true, "RGBA", 8)
            };
        }

        private static string MapColorSpace(int colorSpace)
        {
            return colorSpace switch
            {
                0 => "Gamma",
                1 => "Linear",
                _ => $"Unknown({colorSpace})"
            };
        }

        private static string MapFilterMode(int filterMode)
        {
            return filterMode switch
            {
                0 => "Point",
                1 => "Bilinear",
                2 => "Trilinear",
                _ => $"Unknown({filterMode})"
            };
        }

        private static string MapWrapMode(int wrapMode)
        {
            return wrapMode switch
            {
                0 => "Repeat",
                1 => "Clamp",
                2 => "Mirror",
                3 => "MirrorOnce",
                _ => $"Unknown({wrapMode})"
            };
        }

        private static string SanitizeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }
            string result = sb.ToString().Trim();
            return result.Length == 0 ? "texture" : result;
        }

        private static void WriteDeterministicJson<T>(string path, T value)
        {
            string json = SpecializedExportJson.NormalizeNewLines(
                JsonSerializer.Serialize(value, SpecializedExportJson.Indented));
            File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }
}
