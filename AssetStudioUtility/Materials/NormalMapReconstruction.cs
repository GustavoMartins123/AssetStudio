#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace AssetStudio
{
    public enum NormalMapEncoding
    {
        Unknown = 0,
        TangentRgb = 1,
        Dxt5nm = 2,
        Bc5UnsignedRg = 3,
        Bc5SignedRg = 4,
        EacRg = 5,
        EacSignedRg = 6,
        AstcAg = 7,
        ObjectSpaceRgb = 8
    }

    public enum NormalMapSpace
    {
        TangentSpace = 0,
        ObjectSpace = 1
    }

    public enum NormalMapVerticalOrientation
    {
        OpenGLPositiveY = 0,
        DirectXNegativeY = 1
    }

    public sealed record NormalMapDescriptor(
        NormalMapEncoding Encoding,
        NormalMapSpace Space,
        NormalMapVerticalOrientation VerticalOrientation,
        float Scale,
        bool ReconstructZ,
        TextureFormat? SourceFormat,
        string FormatProvenance,
        bool IsEncodingVerifiedFromPixels = false)
    {
        public string SwizzleHint => NormalMapReconstruction.GetSwizzleHint(this);
    }

    public static class NormalMapReconstruction
    {
        public static bool IsAstcFormat(TextureFormat format)
        {
            return format is TextureFormat.ASTC_RGB_4x4
                or TextureFormat.ASTC_RGB_5x5
                or TextureFormat.ASTC_RGB_6x6
                or TextureFormat.ASTC_RGB_8x8
                or TextureFormat.ASTC_RGB_10x10
                or TextureFormat.ASTC_RGB_12x12
                or TextureFormat.ASTC_RGBA_4x4
                or TextureFormat.ASTC_RGBA_5x5
                or TextureFormat.ASTC_RGBA_6x6
                or TextureFormat.ASTC_RGBA_8x8
                or TextureFormat.ASTC_RGBA_10x10
                or TextureFormat.ASTC_RGBA_12x12
                or TextureFormat.ASTC_HDR_4x4
                or TextureFormat.ASTC_HDR_5x5
                or TextureFormat.ASTC_HDR_6x6
                or TextureFormat.ASTC_HDR_8x8
                or TextureFormat.ASTC_HDR_10x10
                or TextureFormat.ASTC_HDR_12x12;
        }

        public static NormalMapDescriptor Classify(
            TextureFormat format,
            string? textureName = null,
            string? propertyName = null,
            string? shaderName = null,
            IReadOnlyCollection<string>? keywords = null,
            ReadOnlySpan<byte> decodedBgraSample = default,
            float normalScale = 1f,
            NormalMapVerticalOrientation? explicitOrientation = null)
        {
            float safeScale = float.IsFinite(normalScale) ? normalScale : 1f;
            var space = InferSpace(textureName, propertyName, shaderName, keywords);
            var orientation = explicitOrientation ?? InferOrientation(textureName, propertyName, shaderName, keywords);

            if (space == NormalMapSpace.ObjectSpace)
            {
                return new NormalMapDescriptor(
                    Encoding: NormalMapEncoding.ObjectSpaceRgb,
                    Space: NormalMapSpace.ObjectSpace,
                    VerticalOrientation: orientation,
                    Scale: safeScale,
                    ReconstructZ: false,
                    SourceFormat: format,
                    FormatProvenance: BuildProvenance(format, "object-space indicator in name/shader/keywords"));
            }

            if (format is TextureFormat.DXT5 or TextureFormat.DXT5Crunched)
            {
                if (!decodedBgraSample.IsEmpty)
                {
                    if (Texture2DConverter.IsLikelyDxt5NormalMap(decodedBgraSample))
                    {
                        return new NormalMapDescriptor(
                            Encoding: NormalMapEncoding.Dxt5nm,
                            Space: NormalMapSpace.TangentSpace,
                            VerticalOrientation: orientation,
                            Scale: safeScale,
                            ReconstructZ: true,
                            SourceFormat: format,
                            FormatProvenance: $"{format} (DXT5nm AG heuristic confirmed)",
                            IsEncodingVerifiedFromPixels: true);
                    }

                    return new NormalMapDescriptor(
                        Encoding: NormalMapEncoding.TangentRgb,
                        Space: NormalMapSpace.TangentSpace,
                        VerticalOrientation: orientation,
                        Scale: safeScale,
                        ReconstructZ: false,
                        SourceFormat: format,
                        FormatProvenance: $"{format} (RGB tangent-space layout)",
                        IsEncodingVerifiedFromPixels: true);
                }

                return new NormalMapDescriptor(
                    Encoding: NormalMapEncoding.Dxt5nm,
                    Space: NormalMapSpace.TangentSpace,
                    VerticalOrientation: orientation,
                    Scale: safeScale,
                    ReconstructZ: true,
                    SourceFormat: format,
                    FormatProvenance: $"{format} (Unity DXT5nm AG packing)",
                    IsEncodingVerifiedFromPixels: false);
            }

            if (format == TextureFormat.BC5)
            {
                return new NormalMapDescriptor(
                    Encoding: NormalMapEncoding.Bc5UnsignedRg,
                    Space: NormalMapSpace.TangentSpace,
                    VerticalOrientation: orientation,
                    Scale: safeScale,
                    ReconstructZ: true,
                    SourceFormat: format,
                    FormatProvenance: "BC5 (unsigned RG, reconstruct Z)",
                    IsEncodingVerifiedFromPixels: false);
            }

            if (format == TextureFormat.EAC_RG)
            {
                return new NormalMapDescriptor(
                    Encoding: NormalMapEncoding.EacRg,
                    Space: NormalMapSpace.TangentSpace,
                    VerticalOrientation: orientation,
                    Scale: safeScale,
                    ReconstructZ: true,
                    SourceFormat: format,
                    FormatProvenance: "EAC_RG (unsigned RG, reconstruct Z)");
            }

            if (format == TextureFormat.EAC_RG_SIGNED)
            {
                return new NormalMapDescriptor(
                    Encoding: NormalMapEncoding.EacSignedRg,
                    Space: NormalMapSpace.TangentSpace,
                    VerticalOrientation: orientation,
                    Scale: safeScale,
                    ReconstructZ: true,
                    SourceFormat: format,
                    FormatProvenance: "EAC_RG_SIGNED (decoded to unsigned RG, reconstruct Z)");
            }

            if (IsAstcFormat(format))
            {
                if (!decodedBgraSample.IsEmpty)
                {
                    if (IsLikelyAstcAgNormalMap(decodedBgraSample))
                    {
                        return new NormalMapDescriptor(
                            Encoding: NormalMapEncoding.AstcAg,
                            Space: NormalMapSpace.TangentSpace,
                            VerticalOrientation: orientation,
                            Scale: safeScale,
                            ReconstructZ: true,
                            SourceFormat: format,
                            FormatProvenance: $"{format} (ASTC AG-packed heuristic confirmed)",
                            IsEncodingVerifiedFromPixels: true);
                    }

                    return new NormalMapDescriptor(
                        Encoding: NormalMapEncoding.TangentRgb,
                        Space: NormalMapSpace.TangentSpace,
                        VerticalOrientation: orientation,
                        Scale: safeScale,
                        ReconstructZ: false,
                        SourceFormat: format,
                        FormatProvenance: $"{format} (ASTC RGB tangent-space layout)",
                        IsEncodingVerifiedFromPixels: true);
                }

                return new NormalMapDescriptor(
                    Encoding: NormalMapEncoding.AstcAg,
                    Space: NormalMapSpace.TangentSpace,
                    VerticalOrientation: orientation,
                    Scale: safeScale,
                    ReconstructZ: true,
                    SourceFormat: format,
                    FormatProvenance: $"{format} (Unity mobile ASTC AG normal packing)",
                    IsEncodingVerifiedFromPixels: false);
            }

            return new NormalMapDescriptor(
                Encoding: format == 0 ? NormalMapEncoding.Unknown : NormalMapEncoding.TangentRgb,
                Space: NormalMapSpace.TangentSpace,
                VerticalOrientation: orientation,
                Scale: safeScale,
                ReconstructZ: false,
                SourceFormat: format,
                FormatProvenance: format == 0
                    ? "Unspecified texture format"
                    : $"{format} (standard tangent-space RGB)");
        }

        public static string GetSwizzleHint(NormalMapDescriptor descriptor)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            return descriptor.Encoding switch
            {
                NormalMapEncoding.Dxt5nm => "DXT5nm_AG_To_RG",
                NormalMapEncoding.Bc5UnsignedRg => "BC5_RG_ReconstructZ",
                NormalMapEncoding.Bc5SignedRg => "BC5_Signed_RG_ReconstructZ",
                NormalMapEncoding.EacRg => "EAC_RG_ReconstructZ",
                NormalMapEncoding.EacSignedRg => "EAC_Signed_RG_ReconstructZ",
                NormalMapEncoding.AstcAg => "ASTC_Normal_AG",
                NormalMapEncoding.ObjectSpaceRgb => "ObjectSpace_RGB",
                NormalMapEncoding.TangentRgb => "RGB_TangentSpace",
                _ => "Unknown"
            };
        }

        /// <summary>
        /// Heuristic detection for Unity mobile ASTC AG-packed tangent-space normal maps decoded to BGRA32.
        /// Unity stores X in Alpha and Y in Green, duplicating either (255, G, 255, A) or (G, G, G, A).
        /// </summary>
        public static bool IsLikelyAstcAgNormalMap(ReadOnlySpan<byte> bgra)
        {
            int pixelCount = bgra.Length / 4;
            if (pixelCount <= 0)
            {
                return false;
            }

            int step = Math.Max(1, pixelCount / 65536);
            int sampled = 0;
            int redNearMax = 0;
            int grayRgb = 0;
            int inUnitDisk = 0;
            int alphaInterior = 0;
            int whitePixels = 0;
            int opaquePixels = 0;

            const float inv127_5 = 2f / 255f;
            for (int p = 0; p < pixelCount; p += step)
            {
                int o = p * 4;
                byte b = bgra[o];
                byte g = bgra[o + 1];
                byte r = bgra[o + 2];
                byte a = bgra[o + 3];
                sampled++;

                if (a >= 250)
                {
                    opaquePixels++;
                }
                else if (a >= 5)
                {
                    alphaInterior++;
                }

                if (r >= 245)
                {
                    redNearMax++;
                    if (g >= 245 && b >= 245)
                    {
                        whitePixels++;
                    }
                }

                if (Math.Abs(r - g) <= 8 && Math.Abs(b - g) <= 8)
                {
                    grayRgb++;
                }

                float nx = a * inv127_5 - 1f;
                float ny = g * inv127_5 - 1f;
                if (nx * nx + ny * ny <= 1.15f)
                {
                    inUnitDisk++;
                }
            }

            if (sampled == 0)
            {
                return false;
            }

            if ((long)whitePixels * 100L >= (long)sampled * 95L)
            {
                return false;
            }

            if ((long)opaquePixels * 100L >= (long)sampled * 95L)
            {
                return false;
            }

            bool isMaxRedAg = (long)redNearMax * 100L >= (long)sampled * 90L;
            bool isSplatGrayAg = (long)grayRgb * 100L >= (long)sampled * 90L;

            return (isMaxRedAg || isSplatGrayAg)
                && (long)inUnitDisk * 100L >= (long)sampled * 90L
                && (long)alphaInterior * 100L >= (long)sampled * 10L;
        }

        private static NormalMapSpace InferSpace(
            string? textureName,
            string? propertyName,
            string? shaderName,
            IReadOnlyCollection<string>? keywords)
        {
            if (ContainsObjectSpaceToken(propertyName)
                || ContainsObjectSpaceToken(textureName)
                || ContainsObjectSpaceToken(shaderName))
            {
                return NormalMapSpace.ObjectSpace;
            }

            if (keywords != null)
            {
                foreach (var kw in keywords)
                {
                    if (string.IsNullOrWhiteSpace(kw))
                    {
                        continue;
                    }

                    if (kw.Contains("OBJECTSPACE", StringComparison.OrdinalIgnoreCase)
                        || kw.Contains("OBJECT_SPACE", StringComparison.OrdinalIgnoreCase)
                        || kw.Contains("OBJNORMAL", StringComparison.OrdinalIgnoreCase))
                    {
                        return NormalMapSpace.ObjectSpace;
                    }
                }
            }

            return NormalMapSpace.TangentSpace;
        }

        private static NormalMapVerticalOrientation InferOrientation(
            string? textureName,
            string? propertyName,
            string? shaderName,
            IReadOnlyCollection<string>? keywords)
        {
            if (ContainsDirectXToken(propertyName) || ContainsDirectXToken(textureName) || ContainsDirectXToken(shaderName))
            {
                return NormalMapVerticalOrientation.DirectXNegativeY;
            }

            if (keywords != null)
            {
                foreach (var kw in keywords)
                {
                    if (string.IsNullOrWhiteSpace(kw))
                    {
                        continue;
                    }

                    if (kw.Contains("DIRECTX", StringComparison.OrdinalIgnoreCase)
                        || kw.Contains("FLIP_GREEN", StringComparison.OrdinalIgnoreCase)
                        || kw.Contains("NORMAL_DX", StringComparison.OrdinalIgnoreCase))
                    {
                        return NormalMapVerticalOrientation.DirectXNegativeY;
                    }

                    if (kw.Contains("OPENGL", StringComparison.OrdinalIgnoreCase)
                        || kw.Contains("NORMAL_GL", StringComparison.OrdinalIgnoreCase))
                    {
                        return NormalMapVerticalOrientation.OpenGLPositiveY;
                    }
                }
            }

            return NormalMapVerticalOrientation.OpenGLPositiveY;
        }

        private static bool ContainsObjectSpaceToken(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            return value.Contains("objectspace", StringComparison.OrdinalIgnoreCase)
                || value.Contains("object_space", StringComparison.OrdinalIgnoreCase)
                || value.Contains("objnormal", StringComparison.OrdinalIgnoreCase)
                || value.Contains("obj_normal", StringComparison.OrdinalIgnoreCase)
                || value.Contains("objectnormal", StringComparison.OrdinalIgnoreCase)
                || value.Contains("object_normal", StringComparison.OrdinalIgnoreCase)
                || value.Contains("_osn", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsDirectXToken(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            return value.Contains("directx", StringComparison.OrdinalIgnoreCase)
                || value.Contains("flipgreen", StringComparison.OrdinalIgnoreCase)
                || value.Contains("_dx_", StringComparison.OrdinalIgnoreCase)
                || value.EndsWith("_dx", StringComparison.OrdinalIgnoreCase)
                || value.Contains("_dxn", StringComparison.OrdinalIgnoreCase)
                || value.EndsWith("_nrm_dx", StringComparison.OrdinalIgnoreCase);
        }

        private static string BuildProvenance(TextureFormat format, string note)
            => string.Create(CultureInfo.InvariantCulture, $"{format} ({note})");
    }
}
