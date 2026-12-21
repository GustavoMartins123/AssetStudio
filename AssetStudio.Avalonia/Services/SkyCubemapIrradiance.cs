using System;
using AssetStudio.Avalonia.Services.Pipelines;
using Vec3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services;

internal static class SkyCubemapIrradiance
{
    internal static UnityShaderShVectors IntegrateCubemapStripToSh(ReadOnlySpan<Half> stripRgba, int faceSize)
    {
        int stripWidth = faceSize * 6;
        if (stripRgba.Length < stripWidth * faceSize * 4)
        {
            return default;
        }

        Span<double> shR = stackalloc double[9];
        Span<double> shG = stackalloc double[9];
        Span<double> shB = stackalloc double[9];
        double weightSum = 0.0;
        float invSize = 1f / faceSize;

        for (int y = 0; y < faceSize; y++)
        {
            float vc = 1f - 2f * ((y + 0.5f) * invSize);
            int rowOffset = y * stripWidth;
            for (int face = 0; face < 6; face++)
            {
                int faceBase = (rowOffset + face * faceSize) * 4;
                for (int x = 0; x < faceSize; x++)
                {
                    float uc = 2f * ((x + 0.5f) * invSize) - 1f;
                    int idx = faceBase + x * 4;
                    var rgb = SanitizeHdrColor(new Vec3((float)stripRgba[idx], (float)stripRgba[idx + 1], (float)stripRgba[idx + 2]));
                    var dir = CubemapFaceUvToDir(face, uc, vc);
                    double w = 1.0 / Math.Pow(1.0 + uc * uc + vc * vc, 1.5);
                    AccumulateShSample(dir, rgb, w, shR, shG, shB);
                    weightSum += w;
                }
            }
        }

        return FinalizeSh(shR, shG, shB, weightSum);
    }

    internal static Vec3 CubemapFaceUvToDir(int face, float uc, float vc)
    {
        var raw = face switch
        {
            0 => new Vec3(1f, vc, -uc),
            1 => new Vec3(-1f, vc, uc),
            2 => new Vec3(uc, 1f, -vc),
            3 => new Vec3(uc, -1f, vc),
            4 => new Vec3(uc, vc, 1f),
            _ => new Vec3(-uc, vc, -1f)
        };
        return Vec3.Normalize(raw);
    }

    internal static Vec3 SanitizeHdrColor(Vec3 rgb) => new(
        float.IsFinite(rgb.X) ? Math.Clamp(rgb.X, 0f, 65504f) : 0f,
        float.IsFinite(rgb.Y) ? Math.Clamp(rgb.Y, 0f, 65504f) : 0f,
        float.IsFinite(rgb.Z) ? Math.Clamp(rgb.Z, 0f, 65504f) : 0f);

    internal static void AccumulateShSample(
        Vec3 dir,
        Vec3 rgb,
        double weight,
        Span<double> shR,
        Span<double> shG,
        Span<double> shB)
    {
        double x = dir.X;
        double y = dir.Y;
        double z = dir.Z;

        Span<double> basis =
        [
            SphericalHarmonicsL2.C0,
            SphericalHarmonicsL2.C1 * y,
            SphericalHarmonicsL2.C1 * z,
            SphericalHarmonicsL2.C1 * x,
            SphericalHarmonicsL2.C2 * (x * y),
            SphericalHarmonicsL2.C2 * (y * z),
            SphericalHarmonicsL2.C3 * (3.0 * z * z - 1.0),
            SphericalHarmonicsL2.C2 * (x * z),
            SphericalHarmonicsL2.C4 * (x * x - y * y)
        ];

        double wr = rgb.X * weight;
        double wg = rgb.Y * weight;
        double wb = rgb.Z * weight;
        for (int i = 0; i < 9; i++)
        {
            double b = basis[i];
            shR[i] += wr * b;
            shG[i] += wg * b;
            shB[i] += wb * b;
        }
    }

    internal static UnityShaderShVectors FinalizeSh(
        ReadOnlySpan<double> shR,
        ReadOnlySpan<double> shG,
        ReadOnlySpan<double> shB,
        double weightSum)
    {
        if (weightSum <= 1e-9)
        {
            return default;
        }

        double norm = 4.0 * Math.PI / weightSum;
        // Lambertian cosine-lobe convolution divided by PI, multiplied by real SH basis constants for Unity shader packing.
        ReadOnlySpan<double> scale =
        [
            norm * 1.0 * SphericalHarmonicsL2.C0,
            norm * (2.0 / 3.0) * SphericalHarmonicsL2.C1,
            norm * (2.0 / 3.0) * SphericalHarmonicsL2.C1,
            norm * (2.0 / 3.0) * SphericalHarmonicsL2.C1,
            norm * 0.25 * SphericalHarmonicsL2.C2,
            norm * 0.25 * SphericalHarmonicsL2.C2,
            norm * 0.25 * SphericalHarmonicsL2.C3,
            norm * 0.25 * SphericalHarmonicsL2.C2,
            norm * 0.25 * SphericalHarmonicsL2.C4
        ];

        Span<float> packed = stackalloc float[SphericalHarmonicsL2.CoefficientCount];
        for (int i = 0; i < 9; i++)
        {
            double s = scale[i];
            packed[i] = (float)(shR[i] * s);
            packed[9 + i] = (float)(shG[i] * s);
            packed[18 + i] = (float)(shB[i] * s);
        }

        return SphericalHarmonicsL2.ToUnityShaderVectors(packed);
    }
}
