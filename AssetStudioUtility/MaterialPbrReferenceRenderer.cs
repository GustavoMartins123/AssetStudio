using System;
using System.Security.Cryptography;
using SkiaSharp;
using SysMat4 = System.Numerics.Matrix4x4;
using SysVec2 = System.Numerics.Vector2;
using SysVec3 = System.Numerics.Vector3;
using SysVec4 = System.Numerics.Vector4;

namespace AssetStudio
{
    /// <summary>
    /// Immutable RGBA8888 texture buffer used by the headless deterministic PBR reference renderer.
    /// </summary>
    public sealed class PbrTextureImage
    {
        public int Width { get; }
        public int Height { get; }
        public byte[] RgbaPixels { get; }

        public PbrTextureImage(int width, int height, byte[] rgbaPixels)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (rgbaPixels == null) throw new ArgumentNullException(nameof(rgbaPixels));
            int expected = checked(width * height * 4);
            if (rgbaPixels.Length < expected)
            {
                throw new ArgumentException($"RGBA buffer length ({rgbaPixels.Length}) is smaller than {expected}.", nameof(rgbaPixels));
            }

            Width = width;
            Height = height;
            RgbaPixels = rgbaPixels;
        }

        public static PbrTextureImage FromSolid(int width, int height, byte r, byte g, byte b, byte a = 255)
        {
            var pixels = new byte[checked(width * height * 4)];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i + 0] = r;
                pixels[i + 1] = g;
                pixels[i + 2] = b;
                pixels[i + 3] = a;
            }
            return new PbrTextureImage(width, height, pixels);
        }

        public static PbrTextureImage FromSkBitmap(SKBitmap bitmap)
        {
            if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
            int w = bitmap.Width;
            int h = bitmap.Height;
            var rgba = new byte[checked(w * h * 4)];
            bitmap.CopyBgraPixelsTo(rgba);
            for (int i = 0; i < rgba.Length; i += 4)
            {
                (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
            }
            return new PbrTextureImage(w, h, rgba);
        }

        public SysVec4 SampleBilinear(float u, float v)
        {
            float uw = u - MathF.Floor(u);
            float vw = v - MathF.Floor(v);

            float fx = uw * Width - 0.5f;
            float fy = vw * Height - 0.5f;
            int x0 = (int)MathF.Floor(fx);
            int y0 = (int)MathF.Floor(fy);
            float tx = fx - x0;
            float ty = fy - y0;

            int ix0 = WrapIndex(x0, Width);
            int ix1 = WrapIndex(x0 + 1, Width);
            int iy0 = WrapIndex(y0, Height);
            int iy1 = WrapIndex(y0 + 1, Height);

            var c00 = ReadTexel(ix0, iy0);
            var c10 = ReadTexel(ix1, iy0);
            var c01 = ReadTexel(ix0, iy1);
            var c11 = ReadTexel(ix1, iy1);

            var top = SysVec4.Lerp(c00, c10, tx);
            var bot = SysVec4.Lerp(c01, c11, tx);
            return SysVec4.Lerp(top, bot, ty);
        }

        private SysVec4 ReadTexel(int x, int y)
        {
            int off = (y * Width + x) * 4;
            const float inv = 1f / 255f;
            return new SysVec4(
                RgbaPixels[off + 0] * inv,
                RgbaPixels[off + 1] * inv,
                RgbaPixels[off + 2] * inv,
                RgbaPixels[off + 3] * inv);
        }

        private static int WrapIndex(int i, int size)
        {
            int m = i % size;
            return m < 0 ? m + size : m;
        }
    }

    public sealed class MaterialPbrTextureSet
    {
        public PbrTextureImage? BaseColor { get; init; }
        public PbrTextureImage? Normal { get; init; }
        public PbrTextureImage? MaskOrMetallicRoughness { get; init; }
        public PbrTextureImage? Occlusion { get; init; }
        public PbrTextureImage? Emission { get; init; }
        public PbrTextureImage? Specular { get; init; }
    }

    public sealed class RenderedFrame
    {
        public int Width { get; init; }
        public int Height { get; init; }
        public byte[] RgbaPixels { get; init; } = Array.Empty<byte>();
        public byte[] CoverageMask { get; init; } = Array.Empty<byte>();
        public string Sha256Hex { get; init; } = string.Empty;
        public float OpaquePixelCoverage { get; init; }
        public SysVec3 AverageSphereRgb { get; init; }
        public float AverageSphereLuminance { get; init; }
        public float MaxSphereLuminance { get; init; }
        public float LitHemisphereLuminance { get; init; }
        public float ShadowHemisphereLuminance { get; init; }

        public SysVec3 ComputeRegionAverageRgb(int x0, int y0, int x1, int y1)
        {
            int cx0 = Math.Clamp(x0, 0, Width);
            int cy0 = Math.Clamp(y0, 0, Height);
            int cx1 = Math.Clamp(x1, cx0, Width);
            int cy1 = Math.Clamp(y1, cy0, Height);

            double sr = 0, sg = 0, sb = 0;
            int count = 0;
            for (int y = cy0; y < cy1; y++)
            {
                for (int x = cx0; x < cx1; x++)
                {
                    int off = (y * Width + x) * 4;
                    sr += RgbaPixels[off + 0] / 255.0;
                    sg += RgbaPixels[off + 1] / 255.0;
                    sb += RgbaPixels[off + 2] / 255.0;
                    count++;
                }
            }

            if (count == 0) return SysVec3.Zero;
            return new SysVec3((float)(sr / count), (float)(sg / count), (float)(sb / count));
        }

        public float ComputeRegionLuminance(int x0, int y0, int x1, int y1)
        {
            var rgb = ComputeRegionAverageRgb(x0, y0, x1, y1);
            return 0.2126f * rgb.X + 0.7152f * rgb.Y + 0.0722f * rgb.Z;
        }
    }

    public sealed class VisualComparisonResult
    {
        public double Mae { get; init; }
        public double Rmse { get; init; }
        public double PsnrDb { get; init; }
        public byte MaxChannelDelta { get; init; }
        public double ChangedPixelRatio { get; init; }
        public string FrameASha256 { get; init; } = string.Empty;
        public string FrameBSha256 { get; init; } = string.Empty;
        public bool AreBitIdentical => string.Equals(FrameASha256, FrameBSha256, StringComparison.Ordinal);
    }

    /// <summary>
    /// Deterministic, zero-GPU Cook-Torrance GGX PBR reference sphere renderer mirroring the
    /// cross-platform OpenGL preview shader for reproducible visual regression verification in CI.
    /// </summary>
    public static class MaterialPbrReferenceRenderer
    {
        private const float Pi = MathF.PI;
        private const float SphereRadius = 0.8f;

        private static readonly SysVec3 DefaultBackgroundRgb = new(0.3f, 0.4f, 0.5f);
        private static readonly SysVec3 ViewDir = new(0f, 0f, -1f);

        private static readonly SysVec3 KeyLightDir = SysVec3.Normalize(new SysVec3(0.55f, 0.65f, -0.72f));
        private static readonly SysVec3 KeyLightRadiance = new(2.8f, 2.72f, 2.55f);

        private static readonly SysVec3 FillLightDir = SysVec3.Normalize(new SysVec3(-0.65f, -0.25f, -0.55f));
        private static readonly SysVec3 FillLightRadiance = new(0.35f, 0.42f, 0.52f);

        private static readonly SysVec3 RimLightDir = SysVec3.Normalize(new SysVec3(-0.35f, 0.55f, 0.75f));
        private static readonly SysVec3 RimLightRadiance = new(0.70f, 0.76f, 0.90f);

        // Matches MeshPreviewControl.CreateUnityAutoViewMatrix(): CreateRotationY(-PI/4) * CreateRotationX(-PI/6)
        private static readonly SysMat4 AutoViewMatrix =
            SysMat4.CreateRotationY(-Pi / 4f) * SysMat4.CreateRotationX(-Pi / 6f);
        private static readonly SysMat4 InverseAutoViewMatrix =
            SysMat4.Transpose(AutoViewMatrix);

        public static RenderedFrame RenderSphere(
            MaterialPbrSurface surface,
            MaterialPbrTextureSet? textures = null,
            int size = 128,
            SysVec3? backgroundRgb = null)
        {
            if (surface == null) throw new ArgumentNullException(nameof(surface));
            if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size));

            var bg = backgroundRgb ?? DefaultBackgroundRgb;
            byte bgR = FloatToByte(bg.X);
            byte bgG = FloatToByte(bg.Y);
            byte bgB = FloatToByte(bg.Z);

            var pixels = new byte[checked(size * size * 4)];
            var coverage = new byte[checked(size * size)];

            int coveredPixels = 0;
            double sumR = 0, sumG = 0, sumB = 0, sumLum = 0;
            float maxLum = 0f;
            double litLumSum = 0;
            int litCount = 0;
            double shadowLumSum = 0;
            int shadowCount = 0;

            float r2 = SphereRadius * SphereRadius;
            float invSize = 1f / size;

            for (int y = 0; y < size; y++)
            {
                float ny = 1f - ((y + 0.5f) * invSize) * 2f;
                for (int x = 0; x < size; x++)
                {
                    float nx = ((x + 0.5f) * invSize) * 2f - 1f;
                    int pixIdx = y * size + x;
                    int off = pixIdx * 4;

                    float d2 = nx * nx + ny * ny;
                    if (d2 > r2)
                    {
                        pixels[off + 0] = bgR;
                        pixels[off + 1] = bgG;
                        pixels[off + 2] = bgB;
                        pixels[off + 3] = 255;
                        continue;
                    }

                    float vzFront = -MathF.Sqrt(Math.Max(0f, r2 - d2));
                    var nFrontView = SysVec3.Normalize(new SysVec3(nx, ny, vzFront));

                    bool frontHit = TryShadeSurfacePoint(
                        surface,
                        textures,
                        nFrontView,
                        isFrontFacing: true,
                        out var frontSrgb,
                        out float frontAlpha);

                    bool wrotePixel = false;
                    SysVec3 finalSrgb = bg;

                    if (surface.AlphaMode == MaterialPbrAlphaMode.Blend)
                    {
                        var accum = bg;
                        if (surface.IsDoubleSided)
                        {
                            var nBackView = SysVec3.Normalize(new SysVec3(nx, ny, -vzFront));
                            if (TryShadeSurfacePoint(surface, textures, nBackView, isFrontFacing: false, out var backSrgb, out float backAlpha))
                            {
                                accum = SysVec3.Lerp(accum, backSrgb, backAlpha);
                                wrotePixel = true;
                            }
                        }

                        if (frontHit)
                        {
                            accum = SysVec3.Lerp(accum, frontSrgb, frontAlpha);
                            wrotePixel = true;
                        }

                        finalSrgb = accum;
                    }
                    else if (frontHit)
                    {
                        finalSrgb = frontSrgb;
                        wrotePixel = true;
                    }
                    else if (surface.IsDoubleSided)
                    {
                        // Alpha-clipped front face discarded: show interior backface when double-sided.
                        var nBackView = SysVec3.Normalize(new SysVec3(nx, ny, -vzFront));
                        if (TryShadeSurfacePoint(surface, textures, nBackView, isFrontFacing: false, out var backSrgb, out _))
                        {
                            finalSrgb = backSrgb;
                            wrotePixel = true;
                        }
                    }

                    pixels[off + 0] = FloatToByte(finalSrgb.X);
                    pixels[off + 1] = FloatToByte(finalSrgb.Y);
                    pixels[off + 2] = FloatToByte(finalSrgb.Z);
                    pixels[off + 3] = 255;

                    if (wrotePixel)
                    {
                        coverage[pixIdx] = 1;
                        coveredPixels++;
                        float sr = pixels[off + 0] / 255f;
                        float sg = pixels[off + 1] / 255f;
                        float sb = pixels[off + 2] / 255f;
                        float lum = 0.2126f * sr + 0.7152f * sg + 0.0722f * sb;

                        sumR += sr;
                        sumG += sg;
                        sumB += sb;
                        sumLum += lum;
                        if (lum > maxLum) maxLum = lum;

                        float ndlGeom = SysVec3.Dot(nFrontView, KeyLightDir);
                        if (ndlGeom > 0.35f)
                        {
                            litLumSum += lum;
                            litCount++;
                        }
                        else if (ndlGeom < -0.15f)
                        {
                            shadowLumSum += lum;
                            shadowCount++;
                        }
                    }
                }
            }

            var hashBytes = SHA256.HashData(pixels);
            var sha256Hex = Convert.ToHexString(hashBytes);

            int totalPixels = size * size;
            return new RenderedFrame
            {
                Width = size,
                Height = size,
                RgbaPixels = pixels,
                CoverageMask = coverage,
                Sha256Hex = sha256Hex,
                OpaquePixelCoverage = totalPixels > 0 ? (float)coveredPixels / totalPixels : 0f,
                AverageSphereRgb = coveredPixels > 0
                    ? new SysVec3((float)(sumR / coveredPixels), (float)(sumG / coveredPixels), (float)(sumB / coveredPixels))
                    : SysVec3.Zero,
                AverageSphereLuminance = coveredPixels > 0 ? (float)(sumLum / coveredPixels) : 0f,
                MaxSphereLuminance = maxLum,
                LitHemisphereLuminance = litCount > 0 ? (float)(litLumSum / litCount) : 0f,
                ShadowHemisphereLuminance = shadowCount > 0 ? (float)(shadowLumSum / shadowCount) : 0f
            };
        }

        public static VisualComparisonResult CompareFrames(RenderedFrame a, RenderedFrame b)
        {
            if (a == null) throw new ArgumentNullException(nameof(a));
            if (b == null) throw new ArgumentNullException(nameof(b));
            if (a.Width != b.Width || a.Height != b.Height || a.RgbaPixels.Length != b.RgbaPixels.Length)
            {
                throw new ArgumentException("Rendered frames must have matching dimensions.");
            }

            int pixelCount = a.Width * a.Height;
            double sumAbs = 0;
            double sumSq = 0;
            byte maxDelta = 0;
            int changedPixels = 0;

            for (int p = 0; p < pixelCount; p++)
            {
                int off = p * 4;
                int dr = Math.Abs(a.RgbaPixels[off + 0] - b.RgbaPixels[off + 0]);
                int dg = Math.Abs(a.RgbaPixels[off + 1] - b.RgbaPixels[off + 1]);
                int db = Math.Abs(a.RgbaPixels[off + 2] - b.RgbaPixels[off + 2]);

                int maxPix = Math.Max(dr, Math.Max(dg, db));
                if (maxPix > maxDelta) maxDelta = (byte)maxPix;
                if (maxPix > 1) changedPixels++;

                double nr = dr / 255.0;
                double ng = dg / 255.0;
                double nb = db / 255.0;
                sumAbs += nr + ng + nb;
                sumSq += nr * nr + ng * ng + nb * nb;
            }

            double channelCount = Math.Max(1.0, pixelCount * 3.0);
            double mae = sumAbs / channelCount;
            double mse = sumSq / channelCount;
            double rmse = Math.Sqrt(mse);
            double psnr = mse <= 1e-12 ? double.PositiveInfinity : 10.0 * Math.Log10(1.0 / mse);

            return new VisualComparisonResult
            {
                Mae = mae,
                Rmse = rmse,
                PsnrDb = psnr,
                MaxChannelDelta = maxDelta,
                ChangedPixelRatio = pixelCount > 0 ? (double)changedPixels / pixelCount : 0.0,
                FrameASha256 = a.Sha256Hex,
                FrameBSha256 = b.Sha256Hex
            };
        }

        private static bool TryShadeSurfacePoint(
            MaterialPbrSurface surface,
            MaterialPbrTextureSet? textures,
            SysVec3 geometricViewNormal,
            bool isFrontFacing,
            out SysVec3 srgbOut,
            out float alphaOut)
        {
            // Transform view-space hit normal into object space to match MaterialPreviewGeometry.CreateSphere UVs.
            var objPos = SysVec3.Normalize(SysVec3.TransformNormal(geometricViewNormal, InverseAutoViewMatrix));
            float theta = MathF.Acos(Math.Clamp(objPos.Y, -1f, 1f));
            float phi = MathF.Atan2(objPos.Z, objPos.X);
            if (phi < 0f) phi += MathF.Tau;

            float rawU = phi / MathF.Tau;
            float rawVTopLeft = theta / Pi; // matches vsPbrSource texCoord = (u, 1 - v_unity) = (lon/L, lat/Lat)

            // Apply Unity _ST UV scale & offset (Unity V origin is bottom-left)
            float u = rawU * surface.BaseColorScale.X + surface.BaseColorOffset.X;
            float vUnity = (1f - rawVTopLeft) * surface.BaseColorScale.Y + surface.BaseColorOffset.Y;
            float v = 1f - vUnity;

            // Base color & alpha
            var baseColorLinear = SrgbToLinear(new SysVec3(surface.BaseColor.X, surface.BaseColor.Y, surface.BaseColor.Z));
            float alpha = surface.BaseColor.W;

            if (textures?.BaseColor != null)
            {
                var texSample = textures.BaseColor.SampleBilinear(u, v);
                baseColorLinear *= SrgbToLinear(new SysVec3(texSample.X, texSample.Y, texSample.Z));
                alpha *= texSample.W;
            }

            if (surface.AlphaMode == MaterialPbrAlphaMode.Mask)
            {
                if (alpha < surface.AlphaCutoff)
                {
                    srgbOut = SysVec3.Zero;
                    alphaOut = 0f;
                    return false;
                }
                alphaOut = 1f;
            }
            else if (surface.AlphaMode == MaterialPbrAlphaMode.Blend)
            {
                alphaOut = Math.Clamp(alpha, 0f, 1f);
            }
            else
            {
                alphaOut = 1f;
            }

            // Emission
            var emission = new SysVec3(
                Math.Max(0f, surface.EmissionColor.X),
                Math.Max(0f, surface.EmissionColor.Y),
                Math.Max(0f, surface.EmissionColor.Z));
            if (textures?.Emission != null)
            {
                var emSample = textures.Emission.SampleBilinear(u, v);
                emission *= SrgbToLinear(new SysVec3(emSample.X, emSample.Y, emSample.Z));
            }

            if (surface.IsUnlit || surface.Workflow == MaterialPbrWorkflow.Unlit)
            {
                var unlitLinear = baseColorLinear + emission;
                var unlitMapped = (unlitLinear.X > 1f || unlitLinear.Y > 1f || unlitLinear.Z > 1f)
                    ? AcesToneMap(unlitLinear)
                    : ClampVec3(unlitLinear, 0f, 1f);
                srgbOut = LinearToSrgb(unlitMapped);
                return true;
            }

            // Surface Normal & Normal Map Perturbation
            var n = isFrontFacing ? geometricViewNormal : -geometricViewNormal;
            if (textures?.Normal != null)
            {
                var ns = textures.Normal.SampleBilinear(u, v);
                float nx = (ns.X * 2f - 1f) * surface.NormalScale;
                float ny = (ns.Y * 2f - 1f) * surface.NormalScale;
                float nz = MathF.Sqrt(Math.Max(0.001f, 1f - Math.Min(0.999f, nx * nx + ny * ny)));
                var tn = SysVec3.Normalize(new SysVec3(nx, ny, nz));

                // Object-space analytical tangent (+phi) & bitangent (+theta / +vTopLeft) rotated to view space
                var objTangent = new SysVec3(-MathF.Sin(phi), 0f, MathF.Cos(phi));
                var objBitangent = new SysVec3(MathF.Cos(phi) * MathF.Cos(theta), -MathF.Sin(theta), MathF.Sin(phi) * MathF.Cos(theta));
                var tView = SafeNormalize(SysVec3.TransformNormal(objTangent, AutoViewMatrix), new SysVec3(1f, 0f, 0f));
                var bView = SafeNormalize(SysVec3.TransformNormal(objBitangent, AutoViewMatrix), new SysVec3(0f, -1f, 0f));
                if (!isFrontFacing)
                {
                    tView = -tView;
                }

                // Gram-Schmidt orthogonalize against n
                tView = SafeNormalize(tView - n * SysVec3.Dot(n, tView), tView);
                bView = SafeNormalize(bView - n * SysVec3.Dot(n, bView), bView);
                n = SafeNormalize(tView * tn.X + bView * tn.Y + n * tn.Z, n);
            }

            // Channel unpacking (Metallic / Roughness / AO / Specular)
            float metallic = surface.Metallic;
            float roughness = Math.Clamp(surface.Roughness, 0.04f, 1f);
            float ao = 1f;
            var specTint = SrgbToLinear(surface.SpecularColor);

            var maskTex = textures?.MaskOrMetallicRoughness ?? textures?.Specular;
            if (maskTex != null && surface.MaskPacking != MaskMapPackingKind.None)
            {
                var m = maskTex.SampleBilinear(u, v);
                switch (surface.MaskPacking)
                {
                    case MaskMapPackingKind.UnityMetallicAlphaSmoothness:
                        metallic = Math.Clamp(m.X, 0f, 1f);
                        roughness = Math.Clamp(1f - Math.Clamp(m.W * surface.Smoothness, 0f, 1f), 0.04f, 1f);
                        break;

                    case MaskMapPackingKind.HdrpMaskMapRgba:
                        metallic = Math.Clamp(Lerp(surface.MetallicRemapMin, surface.MetallicRemapMax, m.X), 0f, 1f);
                        ao = Math.Clamp(Lerp(surface.AoRemapMin, surface.AoRemapMax, m.Y), 0f, 1f);
                        float smHdrp = Math.Clamp(Lerp(surface.SmoothnessRemapMin, surface.SmoothnessRemapMax, m.W), 0f, 1f);
                        roughness = Math.Clamp(1f - smHdrp, 0.04f, 1f);
                        break;

                    case MaskMapPackingKind.SpecularAlphaSmoothness:
                        specTint = SrgbToLinear(new SysVec3(m.X, m.Y, m.Z)) * specTint;
                        metallic = 0f;
                        roughness = Math.Clamp(1f - Math.Clamp(m.W * surface.Smoothness, 0f, 1f), 0.04f, 1f);
                        break;

                    case MaskMapPackingKind.SeparateRoughness:
                        bool invert = surface.MetallicRoughnessOrMaskSlot?.IsInvertedSmoothness == true;
                        float rVal = invert ? (1f - m.X) : m.X;
                        roughness = Math.Clamp(rVal, 0.04f, 1f);
                        break;

                    case MaskMapPackingKind.SeparateMetallic:
                        metallic = Math.Clamp(m.X, 0f, 1f);
                        break;
                }
            }

            if (textures?.Occlusion != null)
            {
                var occSample = textures.Occlusion.SampleBilinear(u, v);
                ao *= occSample.X;
            }
            ao = Lerp(1f, Math.Clamp(ao, 0f, 1f), Math.Clamp(surface.OcclusionStrength, 0f, 1f));

            // F0 and diffuse albedo base
            SysVec3 f0;
            SysVec3 kdBase;
            if (surface.Workflow == MaterialPbrWorkflow.SpecularGlossiness)
            {
                f0 = ClampVec3(specTint, 0.02f, 1f);
                float maxSpec = MathF.Max(f0.X, MathF.Max(f0.Y, f0.Z));
                kdBase = baseColorLinear * (1f - maxSpec);
            }
            else
            {
                f0 = SysVec3.Lerp(new SysVec3(0.04f), baseColorLinear, metallic);
                kdBase = baseColorLinear * (1f - metallic);
            }

            bool isToon = surface.Workflow == MaterialPbrWorkflow.ToonApproximation;
            float clearCoat = Math.Clamp(surface.ClearCoat, 0f, 1f);
            float clearCoatRoughness = Math.Clamp(surface.ClearCoatRoughness, 0.04f, 1f);

            // Direct studio lighting (key + fill + rim)
            var direct = EvalDirectLight(n, ViewDir, KeyLightDir, KeyLightRadiance, kdBase, f0, roughness, clearCoat, clearCoatRoughness, isToon)
                + EvalDirectLight(n, ViewDir, FillLightDir, FillLightRadiance, kdBase, f0, roughness, clearCoat, clearCoatRoughness, isToon)
                + EvalDirectLight(n, ViewDir, RimLightDir, RimLightRadiance, kdBase, f0, roughness, clearCoat, clearCoatRoughness, isToon);

            // Hemisphere environment IBL modulated by AO
            float ndotv = Math.Max(SysVec3.Dot(n, ViewDir), 0.001f);
            float hemi = n.Y * 0.5f + 0.5f;
            var envDiff = SysVec3.Lerp(new SysVec3(0.18f, 0.16f, 0.14f), new SysVec3(0.34f, 0.42f, 0.58f), hemi);

            var refl = SysVec3.Reflect(-ViewDir, n);
            float reflHemi = Math.Clamp(refl.Y * 0.5f + 0.5f, 0f, 1f);
            var envSpec = SysVec3.Lerp(new SysVec3(0.14f, 0.15f, 0.18f), new SysVec3(0.75f, 0.84f, 0.98f), reflHemi)
                * Lerp(1f, 0.35f, roughness);

            var fMax = new SysVec3(
                MathF.Max(1f - roughness, f0.X),
                MathF.Max(1f - roughness, f0.Y),
                MathF.Max(1f - roughness, f0.Z));
            float fresnelPow = MathF.Pow(Math.Clamp(1f - ndotv, 0f, 1f), 5f);
            var fIbl = f0 + (fMax - f0) * fresnelPow;

            var ambient = ((SysVec3.One - fIbl) * kdBase * envDiff + fIbl * envSpec) * ao;
            if (clearCoat > 0.001f)
            {
                float fCc = 0.04f + 0.96f * fresnelPow;
                var ccEnv = SysVec3.Lerp(new SysVec3(0.15f), new SysVec3(0.85f, 0.92f, 1.0f), reflHemi)
                    * Lerp(1f, 0.3f, clearCoatRoughness);
                ambient += ccEnv * (clearCoat * fCc * ao);
            }

            if (surface.Transmission > 0.01f)
            {
                var transTint = SysVec3.Lerp(baseColorLinear, new SysVec3(0.30f, 0.45f, 0.58f), 0.35f);
                ambient = SysVec3.Lerp(ambient, transTint * envSpec + ambient * 0.5f, surface.Transmission * 0.45f);
            }

            var hdr = ambient + direct + emission;
            var mapped = AcesToneMap(hdr);
            srgbOut = LinearToSrgb(mapped);
            return true;
        }

        private static SysVec3 EvalDirectLight(
            SysVec3 n,
            SysVec3 v,
            SysVec3 l,
            SysVec3 radiance,
            SysVec3 kdBase,
            SysVec3 f0,
            float roughness,
            float clearCoat,
            float clearCoatRoughness,
            bool isToon)
        {
            float ndotl = Math.Max(SysVec3.Dot(n, l), 0f);
            if (ndotl <= 1e-5f)
            {
                return SysVec3.Zero;
            }

            float ndotv = Math.Max(SysVec3.Dot(n, v), 0.001f);
            var h = SafeNormalize(v + l, n);
            float ndoth = Math.Max(SysVec3.Dot(n, h), 0f);
            float vdoth = Math.Max(SysVec3.Dot(v, h), 0f);

            float d = DistributionGgx(ndoth, roughness);
            float g = GeometrySmith(ndotv, ndotl, roughness);
            var f = FresnelSchlick(vdoth, f0);

            var spec = (f * (d * g)) / Math.Max(4f * ndotv * ndotl, 0.0001f);
            float diffuseNdotL = isToon
                ? Lerp(0.18f, 1f, SmoothStep(0.12f, 0.22f, ndotl) * 0.65f + SmoothStep(0.52f, 0.62f, ndotl) * 0.35f)
                : ndotl;
            var diff = (SysVec3.One - f) * kdBase * (1f / Pi);

            var baseContrib = diff * radiance * diffuseNdotL + spec * radiance * ndotl;

            if (clearCoat > 0.001f)
            {
                float dCc = DistributionGgx(ndoth, clearCoatRoughness);
                float gCc = GeometrySmith(ndotv, ndotl, clearCoatRoughness);
                float fCc = 0.04f + 0.96f * MathF.Pow(Math.Clamp(1f - vdoth, 0f, 1f), 5f);
                float specCc = clearCoat * (dCc * gCc * fCc) / Math.Max(4f * ndotv * ndotl, 0.0001f);
                baseContrib = baseContrib * (1f - clearCoat * fCc) + radiance * (specCc * ndotl);
            }

            return baseContrib;
        }

        private static float DistributionGgx(float ndoth, float roughness)
        {
            float a = roughness * roughness;
            float a2 = a * a;
            float denom = ndoth * ndoth * (a2 - 1f) + 1f;
            return a2 / Math.Max(Pi * denom * denom, 1e-6f);
        }

        private static float GeometrySchlickGgx(float ndotx, float k)
            => ndotx / Math.Max(ndotx * (1f - k) + k, 1e-5f);

        private static float GeometrySmith(float ndotv, float ndotl, float roughness)
        {
            float r = roughness + 1f;
            float k = (r * r) * 0.125f;
            return GeometrySchlickGgx(ndotv, k) * GeometrySchlickGgx(ndotl, k);
        }

        private static SysVec3 FresnelSchlick(float cosTheta, SysVec3 f0)
        {
            float p = MathF.Pow(Math.Clamp(1f - cosTheta, 0f, 1f), 5f);
            return f0 + (SysVec3.One - f0) * p;
        }

        private static SysVec3 AcesToneMap(SysVec3 x)
        {
            var num = x * (2.51f * x + new SysVec3(0.03f));
            var den = x * (2.43f * x + new SysVec3(0.59f)) + new SysVec3(0.14f);
            return new SysVec3(
                Math.Clamp(num.X / Math.Max(den.X, 1e-5f), 0f, 1f),
                Math.Clamp(num.Y / Math.Max(den.Y, 1e-5f), 0f, 1f),
                Math.Clamp(num.Z / Math.Max(den.Z, 1e-5f), 0f, 1f));
        }

        private static float SrgbChannelToLinear(float c)
        {
            if (!float.IsFinite(c) || c <= 0f)
            {
                return 0f;
            }
            return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        private static float LinearChannelToSrgb(float c)
        {
            if (!float.IsFinite(c) || c <= 0f)
            {
                return 0f;
            }
            if (c >= 1f)
            {
                return 1f;
            }
            return c <= 0.0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        }

        private static SysVec3 SrgbToLinear(SysVec3 c) => new(
            SrgbChannelToLinear(c.X),
            SrgbChannelToLinear(c.Y),
            SrgbChannelToLinear(c.Z));

        private static SysVec3 LinearToSrgb(SysVec3 c) => new(
            LinearChannelToSrgb(c.X),
            LinearChannelToSrgb(c.Y),
            LinearChannelToSrgb(c.Z));

        private static SysVec3 ClampVec3(SysVec3 v, float min, float max) => new(
            Math.Clamp(v.X, min, max),
            Math.Clamp(v.Y, min, max),
            Math.Clamp(v.Z, min, max));

        private static SysVec3 SafeNormalize(SysVec3 v, SysVec3 fallback)
        {
            float lenSq = v.LengthSquared();
            if (lenSq <= 1e-10f || !float.IsFinite(lenSq))
            {
                return fallback;
            }
            return v / MathF.Sqrt(lenSq);
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            float t = Math.Clamp((x - edge0) / Math.Max(edge1 - edge0, 1e-5f), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static byte FloatToByte(float v) => (byte)Math.Clamp((int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f), 0, 255);
    }
}
