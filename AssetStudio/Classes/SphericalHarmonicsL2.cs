#nullable enable
using System;
using System.Collections;
using System.Globalization;
using System.IO;

namespace AssetStudio
{
    public readonly record struct UnityShaderShVectors(
        System.Numerics.Vector4 ShAr,
        System.Numerics.Vector4 ShAg,
        System.Numerics.Vector4 ShAb,
        System.Numerics.Vector4 ShBr,
        System.Numerics.Vector4 ShBg,
        System.Numerics.Vector4 ShBb,
        System.Numerics.Vector4 ShC);

    public readonly struct SphericalHarmonicsL2
    {
        public const int CoefficientCount = 27;

        // Exact Unity real spherical harmonic basis polynomial constants (C0..C4)
        public const float C0 = 0.28209479177387814f; // 1 / (2 * sqrt(pi))
        public const float C1 = 0.48860251190291992f; // sqrt(3) / (2 * sqrt(pi))
        public const float C2 = 1.09254843059207920f; // sqrt(15) / (2 * sqrt(pi))
        public const float C3 = 0.31539156525252005f; // sqrt(5) / (4 * sqrt(pi))
        public const float C4 = 0.54627421529603960f; // sqrt(15) / (4 * sqrt(pi))

        private static readonly string[] PaddedTypeTreeKeys = BuildTypeTreeKeys(padded: true);
        private static readonly string[] CompactTypeTreeKeys = BuildTypeTreeKeys(padded: false);

        private readonly float[]? _coefficients;

        public SphericalHarmonicsL2(ReadOnlySpan<float> coefficients)
        {
            if (coefficients.Length < CoefficientCount)
            {
                throw new ArgumentException($"SphericalHarmonicsL2 requires at least {CoefficientCount} floats.", nameof(coefficients));
            }

            var copy = new float[CoefficientCount];
            for (int i = 0; i < CoefficientCount; i++)
            {
                float v = coefficients[i];
                copy[i] = float.IsFinite(v) ? v : 0f;
            }

            _coefficients = copy;
        }

        public bool IsValid => _coefficients is { Length: CoefficientCount };

        public float this[int index] =>
            _coefficients != null && (uint)index < (uint)_coefficients.Length
                ? _coefficients[index]
                : 0f;

        public float this[int channel, int coeff] =>
            (uint)channel < 3u && (uint)coeff < 9u
                ? this[channel * 9 + coeff]
                : 0f;

        public float[] ToArray()
        {
            if (_coefficients == null || _coefficients.Length != CoefficientCount)
            {
                return Array.Empty<float>();
            }

            var copy = new float[CoefficientCount];
            Array.Copy(_coefficients, copy, CoefficientCount);
            return copy;
        }

        public UnityShaderShVectors ToUnityShaderVectors()
        {
            return _coefficients is { Length: CoefficientCount }
                ? ToUnityShaderVectors(_coefficients)
                : default;
        }

        public static UnityShaderShVectors ToUnityShaderVectors(ReadOnlySpan<float> sh)
        {
            if (sh.Length < CoefficientCount)
            {
                return default;
            }

            float r0 = Sanitize(sh[0]),  r1 = Sanitize(sh[1]),  r2 = Sanitize(sh[2]),
                  r3 = Sanitize(sh[3]),  r4 = Sanitize(sh[4]),  r5 = Sanitize(sh[5]),
                  r6 = Sanitize(sh[6]),  r7 = Sanitize(sh[7]),  r8 = Sanitize(sh[8]);

            float g0 = Sanitize(sh[9]),  g1 = Sanitize(sh[10]), g2 = Sanitize(sh[11]),
                  g3 = Sanitize(sh[12]), g4 = Sanitize(sh[13]), g5 = Sanitize(sh[14]),
                  g6 = Sanitize(sh[15]), g7 = Sanitize(sh[16]), g8 = Sanitize(sh[17]);

            float b0 = Sanitize(sh[18]), b1 = Sanitize(sh[19]), b2 = Sanitize(sh[20]),
                  b3 = Sanitize(sh[21]), b4 = Sanitize(sh[22]), b5 = Sanitize(sh[23]),
                  b6 = Sanitize(sh[24]), b7 = Sanitize(sh[25]), b8 = Sanitize(sh[26]);

            // Unity's serialized SphericalHarmonicsL2 (m_AmbientProbe, m_BakedCoefficients)
            // already stores basis- and cosine-lobe-premultiplied coefficients, matching
            // Unity's CoreRP SphericalHarmonicsL2Utils.GetShaderConstantsFromNormalizedSH.
            return new UnityShaderShVectors(
                ShAr: new System.Numerics.Vector4(r3, r1, r2, r0 - r6),
                ShAg: new System.Numerics.Vector4(g3, g1, g2, g0 - g6),
                ShAb: new System.Numerics.Vector4(b3, b1, b2, b0 - b6),
                ShBr: new System.Numerics.Vector4(r4, r5, 3f * r6, r7),
                ShBg: new System.Numerics.Vector4(g4, g5, 3f * g6, g7),
                ShBb: new System.Numerics.Vector4(b4, b5, 3f * b6, b7),
                ShC:  new System.Numerics.Vector4(r8, g8, b8, 1f));
        }

        private SphericalHarmonicsL2(float[] ownedCoefficients)
        {
            _coefficients = ownedCoefficients;
        }

        internal static SphericalHarmonicsL2 FromOwnedCoefficients(float[] coefficients)
        {
            if (coefficients == null || coefficients.Length != CoefficientCount)
            {
                throw new ArgumentException($"SphericalHarmonicsL2 requires exactly {CoefficientCount} floats.", nameof(coefficients));
            }

            for (int i = 0; i < CoefficientCount; i++)
            {
                if (!float.IsFinite(coefficients[i]))
                {
                    coefficients[i] = 0f;
                }
            }

            return new SphericalHarmonicsL2(coefficients);
        }

        public static SphericalHarmonicsL2 ReadBinary(ObjectReader reader)
        {
            long remainingInObject = (long)reader.byteSize - (reader.Position - reader.byteStart);
            long remainingInStream = reader.BaseStream.CanSeek
                ? reader.BaseStream.Length - reader.Position
                : remainingInObject;
            long remaining = Math.Min(remainingInObject, remainingInStream);
            const long requiredBytes = CoefficientCount * sizeof(float);
            if (remaining < requiredBytes)
            {
                throw new EndOfStreamException($"SphericalHarmonicsL2 requires {requiredBytes} bytes, but only {remaining} remain.");
            }

            var coeffs = new float[CoefficientCount];
            for (int i = 0; i < CoefficientCount; i++)
            {
                float v = reader.ReadSingle();
                coeffs[i] = float.IsFinite(v) ? v : 0f;
            }

            return new SphericalHarmonicsL2(coeffs);
        }

        public static bool TryReadFromTypeTree(IDictionary? dict, out SphericalHarmonicsL2 value)
        {
            value = default;
            if (dict == null)
            {
                return false;
            }

            var coeffs = new float[CoefficientCount];
            int foundCount = 0;

            for (int i = 0; i < CoefficientCount; i++)
            {
                if (TryReadSingle(dict, PaddedTypeTreeKeys[i], out float v)
                    || TryReadSingle(dict, CompactTypeTreeKeys[i], out v))
                {
                    coeffs[i] = float.IsFinite(v) ? v : 0f;
                    foundCount++;
                }
            }

            if (foundCount > 0)
            {
                value = new SphericalHarmonicsL2(coeffs);
                return true;
            }

            if (dict.Contains("sh") && dict["sh"] is IEnumerable shSeq && dict["sh"] is not string)
            {
                int idx = 0;
                foreach (var item in shSeq)
                {
                    if (idx >= CoefficientCount)
                    {
                        break;
                    }
                    if (TryConvertSingle(item, out float v))
                    {
                        coeffs[idx] = float.IsFinite(v) ? v : 0f;
                        foundCount++;
                    }
                    idx++;
                }

                if (foundCount > 0)
                {
                    value = new SphericalHarmonicsL2(coeffs);
                    return true;
                }
            }

            return false;
        }

        private static string[] BuildTypeTreeKeys(bool padded)
        {
            var keys = new string[CoefficientCount];
            for (int i = 0; i < CoefficientCount; i++)
            {
                keys[i] = padded && i < 10
                    ? string.Create(CultureInfo.InvariantCulture, $"sh[ {i}]")
                    : string.Create(CultureInfo.InvariantCulture, $"sh[{i}]");
            }
            return keys;
        }

        private static float Sanitize(float v) => float.IsFinite(v) ? v : 0f;

        private static bool TryReadSingle(IDictionary dict, string key, out float value)
        {
            value = 0f;
            if (!dict.Contains(key))
            {
                return false;
            }

            return TryConvertSingle(dict[key], out value);
        }

        private static bool TryConvertSingle(object? raw, out float value)
        {
            value = 0f;
            if (raw is not IConvertible convertible)
            {
                return false;
            }

            try
            {
                value = Convert.ToSingle(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
