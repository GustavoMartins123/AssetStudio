using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace AssetStudio
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct Matrix4x4 : IEquatable<Matrix4x4>
    {
        public float M00;
        public float M10;
        public float M20;
        public float M30;

        public float M01;
        public float M11;
        public float M21;
        public float M31;

        public float M02;
        public float M12;
        public float M22;
        public float M32;

        public float M03;
        public float M13;
        public float M23;
        public float M33;

        public Matrix4x4(float[] values)
        {
            if (values == null)
                throw new ArgumentNullException(nameof(values));
            if (values.Length != 16)
                throw new ArgumentOutOfRangeException(nameof(values), "There must be sixteen and only sixteen input values for Matrix.");

            M00 = values[0];
            M10 = values[1];
            M20 = values[2];
            M30 = values[3];

            M01 = values[4];
            M11 = values[5];
            M21 = values[6];
            M31 = values[7];

            M02 = values[8];
            M12 = values[9];
            M22 = values[10];
            M32 = values[11];

            M03 = values[12];
            M13 = values[13];
            M23 = values[14];
            M33 = values[15];
        }

        public float this[int row, int column]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => this[row + column * 4];

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => this[row + column * 4] = value;
        }

        public float this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                switch (index)
                {
                    case 0: return M00;
                    case 1: return M10;
                    case 2: return M20;
                    case 3: return M30;
                    case 4: return M01;
                    case 5: return M11;
                    case 6: return M21;
                    case 7: return M31;
                    case 8: return M02;
                    case 9: return M12;
                    case 10: return M22;
                    case 11: return M32;
                    case 12: return M03;
                    case 13: return M13;
                    case 14: return M23;
                    case 15: return M33;
                    default: throw new ArgumentOutOfRangeException(nameof(index), "Invalid Matrix4x4 index!");
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                switch (index)
                {
                    case 0: M00 = value; break;
                    case 1: M10 = value; break;
                    case 2: M20 = value; break;
                    case 3: M30 = value; break;
                    case 4: M01 = value; break;
                    case 5: M11 = value; break;
                    case 6: M21 = value; break;
                    case 7: M31 = value; break;
                    case 8: M02 = value; break;
                    case 9: M12 = value; break;
                    case 10: M22 = value; break;
                    case 11: M32 = value; break;
                    case 12: M03 = value; break;
                    case 13: M13 = value; break;
                    case 14: M23 = value; break;
                    case 15: M33 = value; break;
                    default: throw new ArgumentOutOfRangeException(nameof(index), "Invalid Matrix4x4 index!");
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode()
        {
            return GetColumn(0).GetHashCode() ^ (GetColumn(1).GetHashCode() << 2) ^ (GetColumn(2).GetHashCode() >> 2) ^ (GetColumn(3).GetHashCode() >> 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(object? other)
        {
            return other is Matrix4x4 m && Equals(m);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(Matrix4x4 other)
        {
            return M00.Equals(other.M00) && M10.Equals(other.M10) && M20.Equals(other.M20) && M30.Equals(other.M30)
                   && M01.Equals(other.M01) && M11.Equals(other.M11) && M21.Equals(other.M21) && M31.Equals(other.M31)
                   && M02.Equals(other.M02) && M12.Equals(other.M12) && M22.Equals(other.M22) && M32.Equals(other.M32)
                   && M03.Equals(other.M03) && M13.Equals(other.M13) && M23.Equals(other.M23) && M33.Equals(other.M33);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector4 GetColumn(int index)
        {
            switch (index)
            {
                case 0: return new Vector4(M00, M10, M20, M30);
                case 1: return new Vector4(M01, M11, M21, M31);
                case 2: return new Vector4(M02, M12, M22, M32);
                case 3: return new Vector4(M03, M13, M23, M33);
                default: throw new IndexOutOfRangeException("Invalid column index!");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector4 GetRow(int index)
        {
            switch (index)
            {
                case 0: return new Vector4(M00, M01, M02, M03);
                case 1: return new Vector4(M10, M11, M12, M13);
                case 2: return new Vector4(M20, M21, M22, M23);
                case 3: return new Vector4(M30, M31, M32, M33);
                default: throw new IndexOutOfRangeException("Invalid row index!");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Matrix4x4 operator *(Matrix4x4 lhs, Matrix4x4 rhs)
        {
            // Column-major memory layout is the transpose of System.Numerics row-major layout,
            // so (lhs * rhs)^T = rhs^T * lhs^T matches all 16 elements directly.
            var result = System.Numerics.Matrix4x4.Multiply(
                Unsafe.As<Matrix4x4, System.Numerics.Matrix4x4>(ref rhs),
                Unsafe.As<Matrix4x4, System.Numerics.Matrix4x4>(ref lhs));
            return Unsafe.As<System.Numerics.Matrix4x4, Matrix4x4>(ref result);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator ==(Matrix4x4 lhs, Matrix4x4 rhs)
        {
            return lhs.GetColumn(0) == rhs.GetColumn(0)
                && lhs.GetColumn(1) == rhs.GetColumn(1)
                && lhs.GetColumn(2) == rhs.GetColumn(2)
                && lhs.GetColumn(3) == rhs.GetColumn(3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool operator !=(Matrix4x4 lhs, Matrix4x4 rhs)
        {
            return !(lhs == rhs);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Matrix4x4 Scale(Vector3 vector)
        {
            Matrix4x4 m;
            m.M00 = vector.X; m.M01 = 0F; m.M02 = 0F; m.M03 = 0F;
            m.M10 = 0F; m.M11 = vector.Y; m.M12 = 0F; m.M13 = 0F;
            m.M20 = 0F; m.M21 = 0F; m.M22 = vector.Z; m.M23 = 0F;
            m.M30 = 0F; m.M31 = 0F; m.M32 = 0F; m.M33 = 1F;
            return m;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Matrix4x4 Translate(Vector3 vector)
        {
            Matrix4x4 m;
            m.M00 = 1F; m.M01 = 0F; m.M02 = 0F; m.M03 = vector.X;
            m.M10 = 0F; m.M11 = 1F; m.M12 = 0F; m.M13 = vector.Y;
            m.M20 = 0F; m.M21 = 0F; m.M22 = 1F; m.M23 = vector.Z;
            m.M30 = 0F; m.M31 = 0F; m.M32 = 0F; m.M33 = 1F;
            return m;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Matrix4x4 Rotate(Quaternion q)
        {
            float x = q.X * 2.0F;
            float y = q.Y * 2.0F;
            float z = q.Z * 2.0F;
            float xx = q.X * x;
            float yy = q.Y * y;
            float zz = q.Z * z;
            float xy = q.X * y;
            float xz = q.X * z;
            float yz = q.Y * z;
            float wx = q.W * x;
            float wy = q.W * y;
            float wz = q.W * z;

            Matrix4x4 m;
            m.M00 = 1.0f - (yy + zz); m.M10 = xy + wz; m.M20 = xz - wy; m.M30 = 0.0F;
            m.M01 = xy - wz; m.M11 = 1.0f - (xx + zz); m.M21 = yz + wx; m.M31 = 0.0F;
            m.M02 = xz + wy; m.M12 = yz - wx; m.M22 = 1.0f - (xx + yy); m.M32 = 0.0F;
            m.M03 = 0.0F; m.M13 = 0.0F; m.M23 = 0.0F; m.M33 = 1.0F;
            return m;
        }

        internal static void TransposeInPlace(Span<Matrix4x4> matrices, bool forceScalar = false)
        {
            if (matrices.IsEmpty)
            {
                return;
            }

            if (!forceScalar && Sse.IsSupported)
            {
                ref float ptr = ref Unsafe.As<Matrix4x4, float>(ref MemoryMarshal.GetReference(matrices));
                for (int i = 0; i < matrices.Length; i++)
                {
                    nuint offset = (nuint)i * 16;
                    Vector128<float> c0 = Vector128.LoadUnsafe(ref ptr, offset);
                    Vector128<float> c1 = Vector128.LoadUnsafe(ref ptr, offset + 4);
                    Vector128<float> c2 = Vector128.LoadUnsafe(ref ptr, offset + 8);
                    Vector128<float> c3 = Vector128.LoadUnsafe(ref ptr, offset + 12);

                    Vector128<float> t0 = Sse.UnpackLow(c0, c1);
                    Vector128<float> t1 = Sse.UnpackHigh(c0, c1);
                    Vector128<float> t2 = Sse.UnpackLow(c2, c3);
                    Vector128<float> t3 = Sse.UnpackHigh(c2, c3);

                    Vector128.StoreUnsafe(Sse.Shuffle(t0, t2, 0b_01_00_01_00), ref ptr, offset);
                    Vector128.StoreUnsafe(Sse.Shuffle(t0, t2, 0b_11_10_11_10), ref ptr, offset + 4);
                    Vector128.StoreUnsafe(Sse.Shuffle(t1, t3, 0b_01_00_01_00), ref ptr, offset + 8);
                    Vector128.StoreUnsafe(Sse.Shuffle(t1, t3, 0b_11_10_11_10), ref ptr, offset + 12);
                }
                return;
            }

            for (int i = 0; i < matrices.Length; i++)
            {
                ref Matrix4x4 m = ref matrices[i];
                (m.M01, m.M10) = (m.M10, m.M01);
                (m.M02, m.M20) = (m.M20, m.M02);
                (m.M03, m.M30) = (m.M30, m.M03);
                (m.M12, m.M21) = (m.M21, m.M12);
                (m.M13, m.M31) = (m.M31, m.M13);
                (m.M23, m.M32) = (m.M32, m.M23);
            }
        }
    }
}
