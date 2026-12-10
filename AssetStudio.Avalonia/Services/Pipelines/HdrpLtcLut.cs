using System;
using System.Runtime.InteropServices;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services.Pipelines;

/// <summary>
/// Generates a 64x64x3 <see cref="PreviewTextureFormat.Rgba16Float"/> Linearly Transformed Cosines (LTC)
/// lookup table (<c>_LtcData</c>) following Heitz et al. 2016 and Unity HDRP's exact sampling layout:
/// <list type="bullet">
/// <item><description>X axis: perceptual roughness in [0, 1] (<c>alpha = max(0.001, perceptualRoughness^2)</c>).</description></item>
/// <item><description>Y axis: <c>sqrt(1 - NdotV)</c> in [0, 1].</description></item>
/// <item><description>Slice 0: GGX specular inverse LTC matrix <c>(m00, m20, m11, m02) / m22</c>.</description></item>
/// <item><description>Slice 1: Burley Disney Diffuse inverse LTC matrix <c>(m00, m20, m11, m02) / m22</c>.</description></item>
/// <item><description>Slice 2: Identity cosine lobe <c>(1, 0, 1, 0)</c> fallback.</description></item>
/// </list>
/// </summary>
internal static class HdrpLtcLut
{
    internal const int Resolution = 64;
    internal const int SliceCount = 3;
    internal const int GgxSlice = 0;
    internal const int DisneyDiffuseSlice = 1;
    internal const int IdentitySlice = 2;

    private const int CoarseGridSize = 9;
    private const double MinAlpha = 0.001;
    private const double MinCosTheta = 3.7540224885647058e-4;
    private const double MaxThetaZ = 1.52;
    private const double HalfMaxSafe = 65000.0;

    private static readonly Lazy<ShaderPreviewTexture> CachedTexture = new(BuildTexture);

    internal static ShaderPreviewTexture Texture => CachedTexture.Value;

    private readonly struct LtcParams(double scaleX, double scaleY, double skew, double thetaZ)
    {
        public readonly double ScaleX = scaleX;
        public readonly double ScaleY = scaleY;
        public readonly double Skew = skew;
        public readonly double ThetaZ = thetaZ;
    }

    private static ShaderPreviewTexture BuildTexture()
    {
        var pixels = new Half[SliceCount * Resolution * Resolution * 4];
        var ggxCoarse = FitCoarseGrid(isGgx: true);
        var disneyCoarse = FitCoarseGrid(isGgx: false);

        FillSliceFromCoarseGrid(pixels, GgxSlice, ggxCoarse, isGgx: true);
        FillSliceFromCoarseGrid(pixels, DisneyDiffuseSlice, disneyCoarse, isGgx: false);
        FillIdentitySlice(pixels, IdentitySlice);

        byte[] rawBytes = MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
        return new ShaderPreviewTexture(
            Resolution,
            Resolution,
            MipCount: 1,
            PreviewTextureFormat.Rgba16Float,
            BytesPerBlock: 8,
            BlockCompressed: false,
            rawBytes,
            Filter: 1,
            Wrap: 1,
            Anisotropy: 1,
            MipBias: 0f,
            ArraySize: SliceCount,
            Comparison: false,
            VolumeDepth: 0,
            Dimension: ShaderPreviewTextureDimension.Texture2DArray);
    }

    private static void FillIdentitySlice(Half[] pixels, int slice)
    {
        int baseOffset = slice * Resolution * Resolution * 4;
        Half one = (Half)1f;
        Half zero = (Half)0f;
        for (int i = 0; i < Resolution * Resolution; i++)
        {
            int o = baseOffset + i * 4;
            pixels[o] = one;
            pixels[o + 1] = zero;
            pixels[o + 2] = one;
            pixels[o + 3] = zero;
        }
    }

    private static void FillSliceFromCoarseGrid(Half[] pixels, int slice, LtcParams[,] coarse, bool isGgx)
    {
        int baseOffset = slice * Resolution * Resolution * 4;
        for (int y = 0; y < Resolution; y++)
        {
            double v = (double)y / (Resolution - 1);
            double gy = v * (CoarseGridSize - 1);
            for (int x = 0; x < Resolution; x++)
            {
                double u = (double)x / (Resolution - 1);
                double gx = u * (CoarseGridSize - 1);
                double alpha = Math.Max(MinAlpha, u * u);
                double widthScale = isGgx ? 2.0 * alpha : 1.0;

                LtcParams p = SampleBicubic(coarse, gx, gy);
                double m11 = Math.Max(1e-4, p.ScaleX * widthScale);
                double m22 = Math.Max(1e-4, p.ScaleY * widthScale);
                double m13 = p.Skew;
                double thetaZ = Math.Clamp(p.ThetaZ, -MaxThetaZ, MaxThetaZ);

                if (y == 0)
                {
                    // Normal incidence is rotationally symmetric around the surface normal.
                    thetaZ = 0.0;
                    m13 = 0.0;
                    m22 = m11;
                }

                double cosZ = Math.Cos(thetaZ);
                double tanZ = Math.Tan(thetaZ);
                // Keep transformed lobe pole strictly in the upper hemisphere (1 - m13 * tanZ >= 0.1 -> R > 0).
                if (m13 * tanZ > 0.9)
                {
                    m13 = 0.9 / tanZ;
                }

                // Clamp m11/m22 just enough to keep all four channels safely representable in FP16
                // while preserving the exact algebraic structure det = 1 / (m11 * m22 * cosZ^3) > 0.
                double minM11 = Math.Max(Math.Abs(1.0 - m13 * tanZ), Math.Abs(m13 + tanZ)) / HalfMaxSafe;
                double minM22 = 1.0 / (HalfMaxSafe * cosZ);
                if (m11 < minM11) m11 = minM11;
                if (m22 < minM22) m22 = minM22;

                double r = (1.0 - m13 * tanZ) / m11;
                double g = tanZ;
                double b = 1.0 / (m22 * cosZ);
                double a = -(m13 + tanZ) / m11;

                int o = baseOffset + (y * Resolution + x) * 4;
                pixels[o] = (Half)(float)r;
                pixels[o + 1] = (Half)(float)g;
                pixels[o + 2] = (Half)(float)b;
                pixels[o + 3] = (Half)(float)a;
            }
        }
    }

    private static LtcParams[,] FitCoarseGrid(bool isGgx)
    {
        var grid = new LtcParams[CoarseGridSize, CoarseGridSize];
        const int avgSamples = 96;

        (double u1, double u2)[] avgHammersley = BuildHammersley2D(avgSamples);
        (double u1, double u2)[] fitHammersley = BuildStratifiedGrid(7);

        // First row (iy == 0, normal incidence): fit from roughest down to smoothest.
        double prevIsoWidth = isGgx ? 1.15 : 1.0;
        for (int ix = CoarseGridSize - 1; ix >= 0; ix--)
        {
            double u = (double)ix / (CoarseGridSize - 1);
            double alpha = Math.Max(MinAlpha, u * u);
            double widthScale = isGgx ? 2.0 * alpha : 1.0;

            if (isGgx && ix == 0)
            {
                // Exact narrow-lobe GGX limit at alpha = 0.001, normal incidence: m11 = m22 = 2 * alpha.
                grid[0, 0] = new LtcParams(1.0, 1.0, 0.0, 0.0);
                prevIsoWidth = 2.0 * alpha;
                continue;
            }

            var view = new NumericsVector3(0f, 0f, 1f);
            ComputeBrdfMoments(isGgx, view, alpha, avgHammersley, out double magnitude, out double _, out double estX, out double _);
            double initWidth = isGgx
                ? Math.Clamp(Math.Min(prevIsoWidth, estX), 0.25 * widthScale, 2.0)
                : Math.Clamp(estX, 0.5, 1.5);
            double fitted = FitIsotropicWidth(isGgx, view, alpha, magnitude, initWidth, fitHammersley);
            grid[0, ix] = new LtcParams(fitted / widthScale, fitted / widthScale, 0.0, 0.0);
            prevIsoWidth = fitted;
        }

        // Remaining rows (iy = 1..CoarseGridSize-1): sweep from normal incidence to grazing along each roughness column.
        for (int ix = 0; ix < CoarseGridSize; ix++)
        {
            double u = (double)ix / (CoarseGridSize - 1);
            double alpha = Math.Max(MinAlpha, u * u);
            double widthScale = isGgx ? 2.0 * alpha : 1.0;

            double curM11 = grid[0, ix].ScaleX * widthScale;
            double curM22 = grid[0, ix].ScaleY * widthScale;
            double curM13 = 0.0;

            for (int iy = 1; iy < CoarseGridSize; iy++)
            {
                double v = (double)iy / (CoarseGridSize - 1);
                double cosTheta = Math.Max(MinCosTheta, 1.0 - v * v);
                double sinTheta = Math.Sqrt(Math.Max(0.0, 1.0 - cosTheta * cosTheta));
                var view = new NumericsVector3((float)sinTheta, 0f, (float)cosTheta);

                if (isGgx && ix == 0)
                {
                    // Exact narrow-lobe GGX microfacet reflection limit at alpha = 0.001:
                    // specular reflection points toward (-sinTheta, 0, cosTheta) with foreshortened transverse width.
                    double thetaRefl = -Math.Acos(cosTheta);
                    double clampedTheta = Math.Clamp(thetaRefl, -MaxThetaZ, MaxThetaZ);
                    double m11Limit = 2.0 * alpha;
                    double m22Limit = Math.Max(2.0 * alpha * Math.Max(cosTheta, 0.02), 1e-4);
                    grid[iy, ix] = new LtcParams(m11Limit / widthScale, m22Limit / widthScale, 0.0, clampedTheta);
                    curM11 = m11Limit;
                    curM22 = m22Limit;
                    curM13 = 0.0;
                    continue;
                }

                ComputeBrdfMoments(isGgx, view, alpha, avgHammersley, out double magnitude, out double thetaZ, out double estX, out double estY);
                if (magnitude <= 1e-7)
                {
                    grid[iy, ix] = grid[iy - 1, ix];
                    continue;
                }

                // Blend previous theta's solution with local moment estimate for stable warm-starting.
                double startM11 = Math.Max(1e-4, 0.5 * curM11 + 0.5 * estX);
                double startM22 = Math.Max(1e-4, 0.5 * curM22 + 0.5 * estY);
                double startM13 = curM13;

                FitAnisotropicLobe(isGgx, view, alpha, magnitude, thetaZ, startM11, startM22, startM13, fitHammersley,
                    out curM11, out curM22, out curM13);

                grid[iy, ix] = new LtcParams(curM11 / widthScale, curM22 / widthScale, curM13, thetaZ);
            }
        }

        return grid;
    }

    private static (double u1, double u2)[] BuildHammersley2D(int count)
    {
        var result = new (double, double)[count];
        for (int i = 0; i < count; i++)
        {
            double u1 = (i + 0.5) / count;
            uint bits = (uint)i;
            bits = (bits << 16) | (bits >> 16);
            bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
            bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
            bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
            bits = ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
            double u2 = (bits + 0.5) * (1.0 / 4294967296.0);
            result[i] = (u1, u2);
        }
        return result;
    }

    private static (double u1, double u2)[] BuildStratifiedGrid(int side)
    {
        var result = new (double, double)[side * side];
        int k = 0;
        for (int j = 0; j < side; j++)
        {
            double u2 = (j + 0.5) / side;
            for (int i = 0; i < side; i++)
            {
                double u1 = (i + 0.5) / side;
                result[k++] = (u1, u2);
            }
        }
        return result;
    }

    private static void ComputeBrdfMoments(
        bool isGgx,
        NumericsVector3 view,
        double alpha,
        (double u1, double u2)[] samples,
        out double magnitude,
        out double thetaZ,
        out double estM11,
        out double estM22)
    {
        double sumWeight = 0.0;
        double sumX = 0.0;
        double sumZ = 0.0;

        Span<double> lx = stackalloc double[samples.Length];
        Span<double> ly = stackalloc double[samples.Length];
        Span<double> lz = stackalloc double[samples.Length];
        Span<double> lw = stackalloc double[samples.Length];

        for (int i = 0; i < samples.Length; i++)
        {
            var light = isGgx
                ? SampleGgxVndf(view, alpha, samples[i].u1, samples[i].u2, out double weight)
                : SampleDisneyCosine(view, alpha, samples[i].u1, samples[i].u2, out weight);

            lx[i] = light.X;
            ly[i] = light.Y;
            lz[i] = light.Z;
            lw[i] = weight;
            sumWeight += weight;
            sumX += weight * light.X;
            sumZ += weight * light.Z;
        }

        magnitude = sumWeight / samples.Length;
        double avgLen = Math.Sqrt(sumX * sumX + sumZ * sumZ);
        if (avgLen > 1e-12)
        {
            thetaZ = Math.Clamp(Math.Atan2(sumX / avgLen, sumZ / avgLen), -MaxThetaZ, MaxThetaZ);
        }
        else
        {
            thetaZ = 0.0;
        }

        double cosZ = Math.Cos(thetaZ);
        double sinZ = Math.Sin(thetaZ);
        double varX = 0.0;
        double varY = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            if (lw[i] <= 0.0) continue;
            double px = lx[i] * cosZ - lz[i] * sinZ;
            double py = ly[i];
            varX += lw[i] * px * px;
            varY += lw[i] * py * py;
        }

        if (sumWeight > 1e-12)
        {
            varX /= sumWeight;
            varY /= sumWeight;
        }
        else
        {
            varX = 0.25;
            varY = 0.25;
        }

        // For an isotropic cosine lobe, E[px^2] = E[py^2] = 0.25 -> scale = 1.0.
        estM11 = Math.Clamp(Math.Sqrt(Math.Max(1e-6, varX / 0.25)), 1e-4, 4.0);
        estM22 = Math.Clamp(Math.Sqrt(Math.Max(1e-6, varY / 0.25)), 1e-4, 4.0);
    }

    // Heitz 2018 GGX Visible Normal Distribution sampling: zero below-horizon waste and bounded [0,1] weight G2/G1.
    private static NumericsVector3 SampleGgxVndf(NumericsVector3 view, double alpha, double u1, double u2, out double weight)
    {
        double vx = alpha * view.X;
        double vy = alpha * view.Y;
        double vz = view.Z;
        double vLen = Math.Sqrt(vx * vx + vy * vy + vz * vz);
        vx /= vLen;
        vy /= vLen;
        vz /= vLen;

        double lensq = vx * vx + vy * vy;
        double t1x, t1y, t1z;
        if (lensq > 1e-12)
        {
            double invLen = 1.0 / Math.Sqrt(lensq);
            t1x = -vy * invLen;
            t1y = vx * invLen;
            t1z = 0.0;
        }
        else
        {
            t1x = 1.0;
            t1y = 0.0;
            t1z = 0.0;
        }

        double t2x = vy * t1z - vz * t1y;
        double t2y = vz * t1x - vx * t1z;
        double t2z = vx * t1y - vy * t1x;

        double r = Math.Sqrt(Math.Clamp(u1, 1e-7, 1.0 - 1e-7));
        double phi = 2.0 * Math.PI * u2;
        double p1 = r * Math.Cos(phi);
        double p2 = r * Math.Sin(phi);
        double s = 0.5 * (1.0 + vz);
        p2 = (1.0 - s) * Math.Sqrt(Math.Max(0.0, 1.0 - p1 * p1)) + s * p2;

        double nhz = Math.Sqrt(Math.Max(0.0, 1.0 - p1 * p1 - p2 * p2));
        double nhx = p1 * t1x + p2 * t2x + nhz * vx;
        double nhy = p1 * t1y + p2 * t2y + nhz * vy;
        double nhzW = p1 * t1z + p2 * t2z + nhz * vz;

        double hx = alpha * nhx;
        double hy = alpha * nhy;
        double hz = Math.Max(1e-7, nhzW);
        double hLen = Math.Sqrt(hx * hx + hy * hy + hz * hz);
        hx /= hLen;
        hy /= hLen;
        hz /= hLen;

        double vDotH = view.X * hx + view.Y * hy + view.Z * hz;
        double lx = 2.0 * vDotH * hx - view.X;
        double ly = 2.0 * vDotH * hy - view.Y;
        double lz = 2.0 * vDotH * hz - view.Z;

        if (lz <= 0.0)
        {
            weight = 0.0;
            return new NumericsVector3((float)lx, (float)ly, (float)lz);
        }

        double lambdaV = GgxLambda(view.Z, alpha);
        double lambdaL = GgxLambda(lz, alpha);
        weight = (1.0 + lambdaV) / (1.0 + lambdaV + lambdaL);
        return new NumericsVector3((float)lx, (float)ly, (float)lz);
    }

    private static NumericsVector3 SampleDisneyCosine(NumericsVector3 view, double alpha, double u1, double u2, out double weight)
    {
        double r = Math.Sqrt(Math.Clamp(u1, 0.0, 1.0));
        double phi = 2.0 * Math.PI * u2;
        double lx = r * Math.Cos(phi);
        double ly = r * Math.Sin(phi);
        double lz = Math.Sqrt(Math.Max(0.0, 1.0 - u1));
        var light = new NumericsVector3((float)lx, (float)ly, (float)lz);
        double brdf = EvalDisneyBrdf(view, light, alpha, out double pdf);
        weight = pdf > 1e-12 ? brdf / pdf : 0.0;
        return light;
    }

    private static double GgxLambda(double cosTheta, double alpha)
    {
        if (cosTheta >= 1.0 - 1e-12) return 0.0;
        double cos2 = Math.Max(1e-12, cosTheta * cosTheta);
        double tan2 = (1.0 - cos2) / cos2;
        return 0.5 * (-1.0 + Math.Sqrt(1.0 + alpha * alpha * tan2));
    }

    private static double EvalGgxBrdf(NumericsVector3 view, NumericsVector3 light, double alpha, out double pdf)
    {
        if (view.Z <= 0f || light.Z <= 0f)
        {
            pdf = 0.0;
            return 0.0;
        }

        double hx = view.X + light.X;
        double hy = view.Y + light.Y;
        double hz = view.Z + light.Z;
        double hLen = Math.Sqrt(hx * hx + hy * hy + hz * hz);
        if (hLen <= 1e-8)
        {
            pdf = 0.0;
            return 0.0;
        }
        hx /= hLen;
        hy /= hLen;
        hz /= hLen;

        double a2 = alpha * alpha;
        double denom = hz * hz * (a2 - 1.0) + 1.0;
        double d = a2 / (Math.PI * denom * denom);

        double lambdaV = GgxLambda(view.Z, alpha);
        double lambdaL = GgxLambda(light.Z, alpha);
        double g2 = 1.0 / (1.0 + lambdaV + lambdaL);
        double g1V = 1.0 / (1.0 + lambdaV);

        // VNDF sampling pdf = G1(V) * D(H) / (4 * NdotV).
        pdf = d * g1V / (4.0 * view.Z);
        return d * g2 / (4.0 * view.Z);
    }

    private static double EvalDisneyBrdf(NumericsVector3 view, NumericsVector3 light, double alpha, out double pdf)
    {
        if (view.Z <= 0f || light.Z <= 0f)
        {
            pdf = 0.0;
            return 0.0;
        }

        double a = Math.Max(0.002, alpha);
        double ndl = light.Z;
        double ndv = view.Z;
        double ldv = Math.Max(0.0, view.X * light.X + view.Y * light.Y + view.Z * light.Z);
        double perceptual = Math.Sqrt(a);
        double fd90 = 0.5 + perceptual * (1.0 + ldv);

        double fl = 1.0 + (fd90 - 1.0) * Pow5(1.0 - ndl);
        double fv = 1.0 + (fd90 - 1.0) * Pow5(1.0 - ndv);

        pdf = ndl / Math.PI;
        return (fl * fv / (Math.PI * 1.03571)) * ndl;
    }

    private static double Pow5(double x)
    {
        double x2 = x * x;
        return x2 * x2 * x;
    }

    private static double EvalLtc(double m11, double m22, double m13, double cosZ, double sinZ, double magnitude, NumericsVector3 light)
    {
        // Analytical inverse of M = [ m11*c, 0, m13*c + s; 0, m22, 0; -m11*s, 0, -m13*s + c ], det(M) = m11 * m22.
        double lx = light.X;
        double ly = light.Y;
        double lz = light.Z;

        double invM00 = (-m13 * sinZ + cosZ) / m11;
        double invM02 = -(m13 * cosZ + sinZ) / m11;
        double ox = invM00 * lx + invM02 * lz;
        double oy = ly / m22;
        double oz = sinZ * lx + cosZ * lz;
        if (oz <= 0.0)
        {
            return 0.0;
        }

        double lenSq = ox * ox + oy * oy + oz * oz;
        if (lenSq <= 1e-24)
        {
            return 0.0;
        }

        double len = Math.Sqrt(lenSq);
        double d = (oz / len) / Math.PI;
        double jacobian = 1.0 / (m11 * m22 * lenSq * len);
        return magnitude * d * jacobian;
    }

    private static NumericsVector3 SampleLtcDirection(double m11, double m22, double m13, double cosZ, double sinZ, double u1, double u2)
    {
        double sinT = Math.Sqrt(Math.Max(0.0, 1.0 - u1));
        double cosT = Math.Sqrt(Math.Clamp(u1, 0.0, 1.0));
        double phi = 2.0 * Math.PI * u2;
        double dx = sinT * Math.Cos(phi);
        double dy = sinT * Math.Sin(phi);
        double dz = cosT;

        double wx = m11 * cosZ * dx + (m13 * cosZ + sinZ) * dz;
        double wy = m22 * dy;
        double wz = -m11 * sinZ * dx + (-m13 * sinZ + cosZ) * dz;
        double len = Math.Sqrt(wx * wx + wy * wy + wz * wz);
        if (len <= 1e-12)
        {
            return new NumericsVector3(0f, 0f, 1f);
        }
        return new NumericsVector3((float)(wx / len), (float)(wy / len), (float)(wz / len));
    }

    private static double ComputeFitError(
        bool isGgx,
        NumericsVector3 view,
        double alpha,
        double magnitude,
        double m11,
        double m22,
        double m13,
        double cosZ,
        double sinZ,
        (double u1, double u2)[] samples)
    {
        if (m11 <= 1e-6 || m22 <= 1e-6 || magnitude <= 1e-9 || (-m13 * sinZ + cosZ) <= 0.1 * cosZ)
        {
            return 1e9;
        }

        double sum = 0.0;
        double invMag = 1.0 / magnitude;
        for (int i = 0; i < samples.Length; i++)
        {
            double u1 = samples[i].u1;
            double u2 = samples[i].u2;

            // Sample from LTC lobe.
            var lLtc = SampleLtcDirection(m11, m22, m13, cosZ, sinZ, u1, u2);
            double evalBrdf1 = isGgx
                ? EvalGgxBrdf(view, lLtc, alpha, out double pdfBrdf1)
                : EvalDisneyBrdf(view, lLtc, alpha, out pdfBrdf1);
            double evalLtc1 = EvalLtc(m11, m22, m13, cosZ, sinZ, magnitude, lLtc);
            double pdfLtc1 = evalLtc1 * invMag;
            double diff1 = Math.Abs(evalBrdf1 - evalLtc1);
            if (diff1 > 0.0)
            {
                double denom1 = pdfLtc1 + pdfBrdf1;
                if (denom1 > 1e-12) sum += (diff1 * diff1 * diff1) / denom1;
            }

            // Sample from BRDF lobe.
            var lBrdf = isGgx
                ? SampleGgxVndf(view, alpha, u1, u2, out _)
                : SampleDisneyCosine(view, alpha, u1, u2, out _);
            double evalBrdf2 = isGgx
                ? EvalGgxBrdf(view, lBrdf, alpha, out double pdfBrdf2)
                : EvalDisneyBrdf(view, lBrdf, alpha, out pdfBrdf2);
            double evalLtc2 = EvalLtc(m11, m22, m13, cosZ, sinZ, magnitude, lBrdf);
            double pdfLtc2 = evalLtc2 * invMag;
            double diff2 = Math.Abs(evalBrdf2 - evalLtc2);
            if (diff2 > 0.0)
            {
                double denom2 = pdfLtc2 + pdfBrdf2;
                if (denom2 > 1e-12) sum += (diff2 * diff2 * diff2) / denom2;
            }
        }
        return sum / samples.Length;
    }

    private static double FitIsotropicWidth(
        bool isGgx,
        NumericsVector3 view,
        double alpha,
        double magnitude,
        double initWidth,
        (double u1, double u2)[] samples)
    {
        double bestX = Math.Max(1e-4, initWidth);
        double bestErr = ComputeFitError(isGgx, view, alpha, magnitude, bestX, bestX, 0.0, 1.0, 0.0, samples);
        double step = Math.Max(bestX * 0.25, 0.02);

        for (int iter = 0; iter < 18 && step > 1e-4; iter++)
        {
            double lo = Math.Max(1e-4, bestX - step);
            double hi = bestX + step;
            double errLo = ComputeFitError(isGgx, view, alpha, magnitude, lo, lo, 0.0, 1.0, 0.0, samples);
            double errHi = ComputeFitError(isGgx, view, alpha, magnitude, hi, hi, 0.0, 1.0, 0.0, samples);

            if (errLo < bestErr && errLo <= errHi)
            {
                bestX = lo;
                bestErr = errLo;
            }
            else if (errHi < bestErr)
            {
                bestX = hi;
                bestErr = errHi;
            }
            else
            {
                step *= 0.5;
            }
        }

        return bestX;
    }

    private static void FitAnisotropicLobe(
        bool isGgx,
        NumericsVector3 view,
        double alpha,
        double magnitude,
        double thetaZ,
        double startM11,
        double startM22,
        double startM13,
        (double u1, double u2)[] samples,
        out double bestM11,
        out double bestM22,
        out double bestM13)
    {
        double cosZ = Math.Cos(thetaZ);
        double sinZ = Math.Sin(thetaZ);

        // 3D Nelder-Mead simplex over (m11, m22, m13).
        Span<double> sx = stackalloc double[4];
        Span<double> sy = stackalloc double[4];
        Span<double> sz = stackalloc double[4];
        Span<double> sf = stackalloc double[4];

        double dx = Math.Max(startM11 * 0.2, 0.02);
        double dy = Math.Max(startM22 * 0.2, 0.02);
        double dz = 0.05;

        sx[0] = startM11; sy[0] = startM22; sz[0] = startM13;
        sx[1] = startM11 + dx; sy[1] = startM22; sz[1] = startM13;
        sx[2] = startM11; sy[2] = startM22 + dy; sz[2] = startM13;
        sx[3] = startM11; sy[3] = startM22; sz[3] = startM13 + dz;

        for (int i = 0; i < 4; i++)
        {
            sf[i] = ComputeFitError(isGgx, view, alpha, magnitude, sx[i], sy[i], sz[i], cosZ, sinZ, samples);
        }

        for (int iter = 0; iter < 40; iter++)
        {
            int best = 0;
            int worst = 0;
            int secondWorst = 0;
            for (int i = 1; i < 4; i++)
            {
                if (sf[i] < sf[best]) best = i;
                if (sf[i] > sf[worst]) worst = i;
            }
            secondWorst = best;
            for (int i = 0; i < 4; i++)
            {
                if (i != worst && sf[i] > sf[secondWorst]) secondWorst = i;
            }

            double spread = Math.Abs(sf[worst] - sf[best]);
            if (spread < 1e-6)
            {
                break;
            }

            double cx = 0.0, cy = 0.0, cz = 0.0;
            for (int i = 0; i < 4; i++)
            {
                if (i == worst) continue;
                cx += sx[i];
                cy += sy[i];
                cz += sz[i];
            }
            cx /= 3.0;
            cy /= 3.0;
            cz /= 3.0;

            double rx = Math.Max(1e-4, cx + (cx - sx[worst]));
            double ry = Math.Max(1e-4, cy + (cy - sy[worst]));
            double rz = Math.Clamp(cz + (cz - sz[worst]), -2.0, 2.0);
            double rf = ComputeFitError(isGgx, view, alpha, magnitude, rx, ry, rz, cosZ, sinZ, samples);

            if (rf < sf[best])
            {
                double ex = Math.Max(1e-4, cx + 2.0 * (rx - cx));
                double ey = Math.Max(1e-4, cy + 2.0 * (ry - cy));
                double ez = Math.Clamp(cz + 2.0 * (rz - cz), -2.0, 2.0);
                double ef = ComputeFitError(isGgx, view, alpha, magnitude, ex, ey, ez, cosZ, sinZ, samples);
                if (ef < rf)
                {
                    sx[worst] = ex; sy[worst] = ey; sz[worst] = ez; sf[worst] = ef;
                }
                else
                {
                    sx[worst] = rx; sy[worst] = ry; sz[worst] = rz; sf[worst] = rf;
                }
            }
            else if (rf < sf[secondWorst])
            {
                sx[worst] = rx; sy[worst] = ry; sz[worst] = rz; sf[worst] = rf;
            }
            else
            {
                double kx = Math.Max(1e-4, cx + 0.5 * (sx[worst] - cx));
                double ky = Math.Max(1e-4, cy + 0.5 * (sy[worst] - cy));
                double kz = Math.Clamp(cz + 0.5 * (sz[worst] - cz), -2.0, 2.0);
                double kf = ComputeFitError(isGgx, view, alpha, magnitude, kx, ky, kz, cosZ, sinZ, samples);
                if (kf < sf[worst])
                {
                    sx[worst] = kx; sy[worst] = ky; sz[worst] = kz; sf[worst] = kf;
                }
                else
                {
                    for (int i = 0; i < 4; i++)
                    {
                        if (i == best) continue;
                        sx[i] = Math.Max(1e-4, sx[best] + 0.5 * (sx[i] - sx[best]));
                        sy[i] = Math.Max(1e-4, sy[best] + 0.5 * (sy[i] - sy[best]));
                        sz[i] = Math.Clamp(sz[best] + 0.5 * (sz[i] - sz[best]), -2.0, 2.0);
                        sf[i] = ComputeFitError(isGgx, view, alpha, magnitude, sx[i], sy[i], sz[i], cosZ, sinZ, samples);
                    }
                }
            }
        }

        int finalBest = 0;
        for (int i = 1; i < 4; i++)
        {
            if (sf[i] < sf[finalBest]) finalBest = i;
        }

        bestM11 = Math.Max(1e-4, sx[finalBest]);
        bestM22 = Math.Max(1e-4, sy[finalBest]);
        bestM13 = Math.Clamp(sz[finalBest], -2.0, 2.0);
        double tanZ = sinZ / cosZ;
        if (bestM13 * tanZ > 0.9)
        {
            bestM13 = 0.9 / tanZ;
        }
    }

    private static LtcParams SampleBicubic(LtcParams[,] grid, double gx, double gy)
    {
        int x1 = Math.Clamp((int)Math.Floor(gx), 0, CoarseGridSize - 1);
        int y1 = Math.Clamp((int)Math.Floor(gy), 0, CoarseGridSize - 1);
        double tx = gx - x1;
        double ty = gy - y1;

        Span<double> rowSx = stackalloc double[4];
        Span<double> rowSy = stackalloc double[4];
        Span<double> rowSk = stackalloc double[4];
        Span<double> rowTh = stackalloc double[4];

        for (int j = -1; j <= 2; j++)
        {
            int y = Math.Clamp(y1 + j, 0, CoarseGridSize - 1);
            int xm1 = Math.Clamp(x1 - 1, 0, CoarseGridSize - 1);
            int x0 = x1;
            int xp1 = Math.Clamp(x1 + 1, 0, CoarseGridSize - 1);
            int xp2 = Math.Clamp(x1 + 2, 0, CoarseGridSize - 1);

            rowSx[j + 1] = CatmullRomClamped(grid[y, xm1].ScaleX, grid[y, x0].ScaleX, grid[y, xp1].ScaleX, grid[y, xp2].ScaleX, tx);
            rowSy[j + 1] = CatmullRomClamped(grid[y, xm1].ScaleY, grid[y, x0].ScaleY, grid[y, xp1].ScaleY, grid[y, xp2].ScaleY, tx);
            rowSk[j + 1] = CatmullRomClamped(grid[y, xm1].Skew, grid[y, x0].Skew, grid[y, xp1].Skew, grid[y, xp2].Skew, tx);
            rowTh[j + 1] = CatmullRomClamped(grid[y, xm1].ThetaZ, grid[y, x0].ThetaZ, grid[y, xp1].ThetaZ, grid[y, xp2].ThetaZ, tx);
        }

        return new LtcParams(
            CatmullRomClamped(rowSx[0], rowSx[1], rowSx[2], rowSx[3], ty),
            CatmullRomClamped(rowSy[0], rowSy[1], rowSy[2], rowSy[3], ty),
            CatmullRomClamped(rowSk[0], rowSk[1], rowSk[2], rowSk[3], ty),
            CatmullRomClamped(rowTh[0], rowTh[1], rowTh[2], rowTh[3], ty));
    }

    private static double CatmullRomClamped(double p0, double p1, double p2, double p3, double t)
    {
        double t2 = t * t;
        double t3 = t2 * t;
        double value = 0.5 * (
            (2.0 * p1)
            + (-p0 + p2) * t
            + (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * t2
            + (-p0 + 3.0 * p1 - 3.0 * p2 + p3) * t3);
        double lo = Math.Min(p1, p2);
        double hi = Math.Max(p1, p2);
        return Math.Clamp(value, lo, hi);
    }
}
