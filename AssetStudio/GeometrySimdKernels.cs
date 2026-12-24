using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading.Tasks;
using AssetStudio.Scheduling;

namespace AssetStudio
{
    internal static class GeometrySimdKernels
    {
        private const int ParallelVertexThreshold = 131_072;
        private const int MaxParallelWorkers = 4;

        internal static void ReadStridedFloatArray(
            byte[] data,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            MeshHelper.VertexFormat format,
            bool bigEndian,
            float[] result,
            bool forceScalar = false)
        {
            if (vertexCount <= 0 || dimension <= 0)
            {
                return;
            }

            int componentByteSize = (int)MeshHelper.GetFormatSize(format);
            bool isContiguous = streamStride == dimension * componentByteSize;

            if (!forceScalar
                && !bigEndian
                && BitConverter.IsLittleEndian
                && vertexCount >= ParallelVertexThreshold
                && !(isContiguous && format == MeshHelper.VertexFormat.Float))
            {
                int requestedWorkers = Math.Min(Environment.ProcessorCount, MaxParallelWorkers);
                int workerCount = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                    WorkloadKind.CpuBound,
                    WorkloadPriority.Normal,
                    requestedWorkers);
                if (workerCount > 1)
                {
                    int chunkVertices = (int)((((long)vertexCount + workerCount - 1L) / workerCount + 31L) & ~31L);
                    int numChunks = (int)(((long)vertexCount + chunkVertices - 1L) / chunkVertices);
                    int channelBytes = dimension * componentByteSize;
                    Parallel.For(0, numChunks, new ParallelOptions { MaxDegreeOfParallelism = workerCount }, chunkIdx =>
                    {
                        int startV = chunkIdx * chunkVertices;
                        int countV = Math.Min(chunkVertices, vertexCount - startV);
                        int srcStart = baseOffset + startV * streamStride;
                        int srcLen = (countV - 1) * streamStride + channelBytes;
                        int dstStart = startV * dimension;
                        int dstLen = countV * dimension;
                        ReadStridedFloatArrayCore(
                            data.AsSpan(srcStart, srcLen),
                            countV,
                            0,
                            streamStride,
                            dimension,
                            format,
                            bigEndian: false,
                            result.AsSpan(dstStart, dstLen),
                            forceScalar: false);
                    });
                    return;
                }
            }

            ReadStridedFloatArrayCore(data, vertexCount, baseOffset, streamStride, dimension, format, bigEndian, result, forceScalar);
        }

        internal static void ReadStridedFloatArrayCore(
            ReadOnlySpan<byte> src,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            MeshHelper.VertexFormat format,
            bool bigEndian,
            Span<float> dst,
            bool forceScalar = false)
        {
            if (vertexCount <= 0 || dimension <= 0)
            {
                return;
            }

            int componentByteSize = (int)MeshHelper.GetFormatSize(format);
            if (!forceScalar && !bigEndian && BitConverter.IsLittleEndian)
            {
                bool isContiguous = streamStride == dimension * componentByteSize;
                if (isContiguous)
                {
                    int totalCount = vertexCount * dimension;
                    ReadOnlySpan<byte> contiguous = src.Slice(baseOffset, totalCount * componentByteSize);
                    Span<float> outSpan = dst.Slice(0, totalCount);
                    switch (format)
                    {
                        case MeshHelper.VertexFormat.Float:
                            MemoryMarshal.Cast<byte, float>(contiguous).CopyTo(outSpan);
                            return;
                        case MeshHelper.VertexFormat.Float16:
                            ConvertHalfToFloat(MemoryMarshal.Cast<byte, ushort>(contiguous), outSpan);
                            return;
                        case MeshHelper.VertexFormat.UNorm16:
                            ConvertUNorm16ToFloat(MemoryMarshal.Cast<byte, ushort>(contiguous), outSpan);
                            return;
                        case MeshHelper.VertexFormat.SNorm16:
                            ConvertSNorm16ToFloat(MemoryMarshal.Cast<byte, short>(contiguous), outSpan);
                            return;
                        case MeshHelper.VertexFormat.UNorm8:
                            ConvertUNorm8ToFloat(contiguous, outSpan);
                            return;
                        case MeshHelper.VertexFormat.SNorm8:
                            ConvertSNorm8ToFloat(MemoryMarshal.Cast<byte, sbyte>(contiguous), outSpan);
                            return;
                    }
                }
                else
                {
                    ReadStridedFloatLittleEndian(src, vertexCount, baseOffset, streamStride, dimension, format, dst);
                    return;
                }
            }

            ReadStridedFloatScalar(src, vertexCount, baseOffset, streamStride, dimension, componentByteSize, format, bigEndian, dst);
        }

        internal static void ReadStridedIntArray(
            byte[] data,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            MeshHelper.VertexFormat format,
            bool bigEndian,
            int[] result,
            bool forceScalar = false)
        {
            if (vertexCount <= 0 || dimension <= 0)
            {
                return;
            }

            int componentByteSize = (int)MeshHelper.GetFormatSize(format);
            bool isContiguous = streamStride == dimension * componentByteSize;

            if (!forceScalar
                && !bigEndian
                && BitConverter.IsLittleEndian
                && vertexCount >= ParallelVertexThreshold
                && !(isContiguous && format is MeshHelper.VertexFormat.UInt32 or MeshHelper.VertexFormat.SInt32))
            {
                int requestedWorkers = Math.Min(Environment.ProcessorCount, MaxParallelWorkers);
                int workerCount = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                    WorkloadKind.CpuBound,
                    WorkloadPriority.Normal,
                    requestedWorkers);
                if (workerCount > 1)
                {
                    int chunkVertices = (int)((((long)vertexCount + workerCount - 1L) / workerCount + 31L) & ~31L);
                    int numChunks = (int)(((long)vertexCount + chunkVertices - 1L) / chunkVertices);
                    int channelBytes = dimension * componentByteSize;
                    Parallel.For(0, numChunks, new ParallelOptions { MaxDegreeOfParallelism = workerCount }, chunkIdx =>
                    {
                        int startV = chunkIdx * chunkVertices;
                        int countV = Math.Min(chunkVertices, vertexCount - startV);
                        int srcStart = baseOffset + startV * streamStride;
                        int srcLen = (countV - 1) * streamStride + channelBytes;
                        int dstStart = startV * dimension;
                        int dstLen = countV * dimension;
                        ReadStridedIntArrayCore(
                            data.AsSpan(srcStart, srcLen),
                            countV,
                            0,
                            streamStride,
                            dimension,
                            format,
                            bigEndian: false,
                            result.AsSpan(dstStart, dstLen),
                            forceScalar: false);
                    });
                    return;
                }
            }

            ReadStridedIntArrayCore(data, vertexCount, baseOffset, streamStride, dimension, format, bigEndian, result, forceScalar);
        }

        internal static void ReadStridedIntArrayCore(
            ReadOnlySpan<byte> src,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            MeshHelper.VertexFormat format,
            bool bigEndian,
            Span<int> dst,
            bool forceScalar = false)
        {
            if (vertexCount <= 0 || dimension <= 0)
            {
                return;
            }

            int componentByteSize = (int)MeshHelper.GetFormatSize(format);
            if (!forceScalar && !bigEndian && BitConverter.IsLittleEndian)
            {
                bool isContiguous = streamStride == dimension * componentByteSize;
                if (isContiguous)
                {
                    int totalCount = vertexCount * dimension;
                    ReadOnlySpan<byte> contiguous = src.Slice(baseOffset, totalCount * componentByteSize);
                    Span<int> outSpan = dst.Slice(0, totalCount);
                    switch (format)
                    {
                        case MeshHelper.VertexFormat.UInt32:
                        case MeshHelper.VertexFormat.SInt32:
                            MemoryMarshal.Cast<byte, int>(contiguous).CopyTo(outSpan);
                            return;
                        case MeshHelper.VertexFormat.UInt16:
                            WidenUInt16ToUInt32(MemoryMarshal.Cast<byte, ushort>(contiguous), MemoryMarshal.Cast<int, uint>(outSpan), forceScalar: false);
                            return;
                        case MeshHelper.VertexFormat.SInt16:
                            WidenInt16ToInt32(MemoryMarshal.Cast<byte, short>(contiguous), outSpan);
                            return;
                        case MeshHelper.VertexFormat.UInt8:
                            WidenUInt8ToInt32(contiguous, outSpan);
                            return;
                        case MeshHelper.VertexFormat.SInt8:
                            WidenInt8ToInt32(MemoryMarshal.Cast<byte, sbyte>(contiguous), outSpan);
                            return;
                    }
                }
                else
                {
                    ReadStridedIntLittleEndian(src, vertexCount, baseOffset, streamStride, dimension, format, dst);
                    return;
                }
            }

            ReadStridedIntScalar(src, vertexCount, baseOffset, streamStride, dimension, componentByteSize, format, bigEndian, dst);
        }

        internal static void WidenUInt16ToUInt32(ReadOnlySpan<ushort> src, Span<uint> dst, bool forceScalar = false)
        {
            if (dst.Length < src.Length)
            {
                throw new ArgumentException($"Destination length ({dst.Length}) must be at least source length ({src.Length}).", nameof(dst));
            }

            if (src.IsEmpty)
            {
                return;
            }

            ref ushort srcRef = ref MemoryMarshal.GetReference(src);
            ref uint dstRef = ref MemoryMarshal.GetReference(dst);
            nuint count = (nuint)src.Length;
            nuint i = 0;

            if (!forceScalar)
            {
                if (Vector256.IsHardwareAccelerated)
                {
                    for (; i + 16 <= count; i += 16)
                    {
                        (Vector256<uint> lo, Vector256<uint> hi) = Vector256.Widen(Vector256.LoadUnsafe(ref srcRef, i));
                        Vector256.StoreUnsafe(lo, ref dstRef, i);
                        Vector256.StoreUnsafe(hi, ref dstRef, i + 8);
                    }
                }

                if (Vector128.IsHardwareAccelerated)
                {
                    for (; i + 8 <= count; i += 8)
                    {
                        (Vector128<uint> lo, Vector128<uint> hi) = Vector128.Widen(Vector128.LoadUnsafe(ref srcRef, i));
                        Vector128.StoreUnsafe(lo, ref dstRef, i);
                        Vector128.StoreUnsafe(hi, ref dstRef, i + 4);
                    }
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref srcRef, i);
            }
        }

        internal static void ComputeAabb(ReadOnlySpan<float> positions3, out Vector3 min, out Vector3 max, bool forceScalar = false)
        {
            int vertexCount = positions3.Length / 3;
            if (vertexCount <= 0)
            {
                min = default;
                max = default;
                return;
            }

            ref float p = ref MemoryMarshal.GetReference(positions3);
            float x0 = p;
            float y0 = Unsafe.Add(ref p, 1);
            float z0 = Unsafe.Add(ref p, 2);

            float minX = x0, minY = y0, minZ = z0;
            float maxX = x0, maxY = y0, maxZ = z0;
            nuint floatCount = (nuint)vertexCount * 3;
            nuint i = 3;

            if (!forceScalar && Vector256.IsHardwareAccelerated && floatCount >= 24)
            {
                Vector256<float> min0 = Vector256.Create(x0, y0, z0, x0, y0, z0, x0, y0);
                Vector256<float> min1 = Vector256.Create(z0, x0, y0, z0, x0, y0, z0, x0);
                Vector256<float> min2 = Vector256.Create(y0, z0, x0, y0, z0, x0, y0, z0);

                Vector256<float> max0 = min0;
                Vector256<float> max1 = min1;
                Vector256<float> max2 = min2;

                i = 0;
                for (; i + 24 <= floatCount; i += 24)
                {
                    Vector256<float> v0 = Vector256.LoadUnsafe(ref p, i);
                    Vector256<float> v1 = Vector256.LoadUnsafe(ref p, i + 8);
                    Vector256<float> v2 = Vector256.LoadUnsafe(ref p, i + 16);

                    min0 = Vector256.ConditionalSelect(Vector256.LessThan(v0, min0), v0, min0);
                    max0 = Vector256.ConditionalSelect(Vector256.GreaterThan(v0, max0), v0, max0);

                    min1 = Vector256.ConditionalSelect(Vector256.LessThan(v1, min1), v1, min1);
                    max1 = Vector256.ConditionalSelect(Vector256.GreaterThan(v1, max1), v1, max1);

                    min2 = Vector256.ConditionalSelect(Vector256.LessThan(v2, min2), v2, min2);
                    max2 = Vector256.ConditionalSelect(Vector256.GreaterThan(v2, max2), v2, max2);
                }

                ReduceMin(min0.GetElement(0), ref minX);
                ReduceMin(min0.GetElement(3), ref minX);
                ReduceMin(min0.GetElement(6), ref minX);
                ReduceMin(min1.GetElement(1), ref minX);
                ReduceMin(min1.GetElement(4), ref minX);
                ReduceMin(min1.GetElement(7), ref minX);
                ReduceMin(min2.GetElement(2), ref minX);
                ReduceMin(min2.GetElement(5), ref minX);

                ReduceMin(min0.GetElement(1), ref minY);
                ReduceMin(min0.GetElement(4), ref minY);
                ReduceMin(min0.GetElement(7), ref minY);
                ReduceMin(min1.GetElement(2), ref minY);
                ReduceMin(min1.GetElement(5), ref minY);
                ReduceMin(min2.GetElement(0), ref minY);
                ReduceMin(min2.GetElement(3), ref minY);
                ReduceMin(min2.GetElement(6), ref minY);

                ReduceMin(min0.GetElement(2), ref minZ);
                ReduceMin(min0.GetElement(5), ref minZ);
                ReduceMin(min1.GetElement(0), ref minZ);
                ReduceMin(min1.GetElement(3), ref minZ);
                ReduceMin(min1.GetElement(6), ref minZ);
                ReduceMin(min2.GetElement(1), ref minZ);
                ReduceMin(min2.GetElement(4), ref minZ);
                ReduceMin(min2.GetElement(7), ref minZ);

                ReduceMax(max0.GetElement(0), ref maxX);
                ReduceMax(max0.GetElement(3), ref maxX);
                ReduceMax(max0.GetElement(6), ref maxX);
                ReduceMax(max1.GetElement(1), ref maxX);
                ReduceMax(max1.GetElement(4), ref maxX);
                ReduceMax(max1.GetElement(7), ref maxX);
                ReduceMax(max2.GetElement(2), ref maxX);
                ReduceMax(max2.GetElement(5), ref maxX);

                ReduceMax(max0.GetElement(1), ref maxY);
                ReduceMax(max0.GetElement(4), ref maxY);
                ReduceMax(max0.GetElement(7), ref maxY);
                ReduceMax(max1.GetElement(2), ref maxY);
                ReduceMax(max1.GetElement(5), ref maxY);
                ReduceMax(max2.GetElement(0), ref maxY);
                ReduceMax(max2.GetElement(3), ref maxY);
                ReduceMax(max2.GetElement(6), ref maxY);

                ReduceMax(max0.GetElement(2), ref maxZ);
                ReduceMax(max0.GetElement(5), ref maxZ);
                ReduceMax(max1.GetElement(0), ref maxZ);
                ReduceMax(max1.GetElement(3), ref maxZ);
                ReduceMax(max1.GetElement(6), ref maxZ);
                ReduceMax(max2.GetElement(1), ref maxZ);
                ReduceMax(max2.GetElement(4), ref maxZ);
                ReduceMax(max2.GetElement(7), ref maxZ);
            }
            else if (!forceScalar && Vector128.IsHardwareAccelerated && floatCount >= 12)
            {
                Vector128<float> min0 = Vector128.Create(x0, y0, z0, x0);
                Vector128<float> min1 = Vector128.Create(y0, z0, x0, y0);
                Vector128<float> min2 = Vector128.Create(z0, x0, y0, z0);

                Vector128<float> max0 = min0;
                Vector128<float> max1 = min1;
                Vector128<float> max2 = min2;

                i = 0;
                for (; i + 12 <= floatCount; i += 12)
                {
                    Vector128<float> v0 = Vector128.LoadUnsafe(ref p, i);
                    Vector128<float> v1 = Vector128.LoadUnsafe(ref p, i + 4);
                    Vector128<float> v2 = Vector128.LoadUnsafe(ref p, i + 8);

                    min0 = Vector128.ConditionalSelect(Vector128.LessThan(v0, min0), v0, min0);
                    max0 = Vector128.ConditionalSelect(Vector128.GreaterThan(v0, max0), v0, max0);

                    min1 = Vector128.ConditionalSelect(Vector128.LessThan(v1, min1), v1, min1);
                    max1 = Vector128.ConditionalSelect(Vector128.GreaterThan(v1, max1), v1, max1);

                    min2 = Vector128.ConditionalSelect(Vector128.LessThan(v2, min2), v2, min2);
                    max2 = Vector128.ConditionalSelect(Vector128.GreaterThan(v2, max2), v2, max2);
                }

                ReduceMin(min0.GetElement(0), ref minX);
                ReduceMin(min0.GetElement(3), ref minX);
                ReduceMin(min1.GetElement(2), ref minX);
                ReduceMin(min2.GetElement(1), ref minX);

                ReduceMin(min0.GetElement(1), ref minY);
                ReduceMin(min1.GetElement(0), ref minY);
                ReduceMin(min1.GetElement(3), ref minY);
                ReduceMin(min2.GetElement(2), ref minY);

                ReduceMin(min0.GetElement(2), ref minZ);
                ReduceMin(min1.GetElement(1), ref minZ);
                ReduceMin(min2.GetElement(0), ref minZ);
                ReduceMin(min2.GetElement(3), ref minZ);

                ReduceMax(max0.GetElement(0), ref maxX);
                ReduceMax(max0.GetElement(3), ref maxX);
                ReduceMax(max1.GetElement(2), ref maxX);
                ReduceMax(max2.GetElement(1), ref maxX);

                ReduceMax(max0.GetElement(1), ref maxY);
                ReduceMax(max1.GetElement(0), ref maxY);
                ReduceMax(max1.GetElement(3), ref maxY);
                ReduceMax(max2.GetElement(2), ref maxY);

                ReduceMax(max0.GetElement(2), ref maxZ);
                ReduceMax(max1.GetElement(1), ref maxZ);
                ReduceMax(max2.GetElement(0), ref maxZ);
                ReduceMax(max2.GetElement(3), ref maxZ);
            }

            for (; i < floatCount; i += 3)
            {
                float x = Unsafe.Add(ref p, i);
                float y = Unsafe.Add(ref p, i + 1);
                float z = Unsafe.Add(ref p, i + 2);
                ReduceMin(x, ref minX);
                ReduceMin(y, ref minY);
                ReduceMin(z, ref minZ);
                ReduceMax(x, ref maxX);
                ReduceMax(y, ref maxY);
                ReduceMax(z, ref maxZ);
            }

            min = new Vector3(minX, minY, minZ);
            max = new Vector3(maxX, maxY, maxZ);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReduceMin(float value, ref float current)
        {
            if (value < current)
            {
                current = value;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReduceMax(float value, ref float current)
        {
            if (value > current)
            {
                current = value;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> HalfBitsToSingle256(Vector256<uint> h)
        {
            Vector256<uint> sign = Vector256.ShiftLeft(h & Vector256.Create(0x8000u), 16);
            Vector256<uint> body = h & Vector256.Create(0x7FFFu);
            Vector256<uint> shifted = Vector256.ShiftLeft(body, 13);

            Vector256<uint> normal = shifted + Vector256.Create(112u << 23);

            Vector256<uint> vMagicBits = Vector256.Create(113u << 23);
            Vector256<float> vMagicFloat = vMagicBits.AsSingle();
            Vector256<uint> subnormal = ((shifted | vMagicBits).AsSingle() - vMagicFloat).AsUInt32();

            Vector256<uint> vExpMask = Vector256.Create(0x7C00u);
            Vector256<uint> isInfNan = Vector256.Equals(body & vExpMask, vExpMask);
            Vector256<uint> isNan = Vector256.GreaterThan(body, vExpMask);
            Vector256<uint> infNan = (shifted | Vector256.Create(0x7F800000u)) | (isNan & Vector256.Create(0x00400000u));

            Vector256<uint> isSubnormal = Vector256.LessThan(body, Vector256.Create(0x0400u));
            Vector256<uint> result = Vector256.ConditionalSelect(isInfNan, infNan, normal);
            result = Vector256.ConditionalSelect(isSubnormal, subnormal, result);
            return (result | sign).AsSingle();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<float> HalfBitsToSingle128(Vector128<uint> h)
        {
            Vector128<uint> sign = Vector128.ShiftLeft(h & Vector128.Create(0x8000u), 16);
            Vector128<uint> body = h & Vector128.Create(0x7FFFu);
            Vector128<uint> shifted = Vector128.ShiftLeft(body, 13);

            Vector128<uint> normal = shifted + Vector128.Create(112u << 23);

            Vector128<uint> vMagicBits = Vector128.Create(113u << 23);
            Vector128<float> vMagicFloat = vMagicBits.AsSingle();
            Vector128<uint> subnormal = ((shifted | vMagicBits).AsSingle() - vMagicFloat).AsUInt32();

            Vector128<uint> vExpMask = Vector128.Create(0x7C00u);
            Vector128<uint> isInfNan = Vector128.Equals(body & vExpMask, vExpMask);
            Vector128<uint> isNan = Vector128.GreaterThan(body, vExpMask);
            Vector128<uint> infNan = (shifted | Vector128.Create(0x7F800000u)) | (isNan & Vector128.Create(0x00400000u));

            Vector128<uint> isSubnormal = Vector128.LessThan(body, Vector128.Create(0x0400u));
            Vector128<uint> result = Vector128.ConditionalSelect(isInfNan, infNan, normal);
            result = Vector128.ConditionalSelect(isSubnormal, subnormal, result);
            return (result | sign).AsSingle();
        }

        private static void ConvertHalfToFloat(ReadOnlySpan<ushort> src, Span<float> dst)
        {
            ref ushort srcRef = ref MemoryMarshal.GetReference(src);
            ref float dstRef = ref MemoryMarshal.GetReference(dst);
            nuint count = (nuint)src.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                if (Avx2.IsSupported)
                {
                    for (; i + 8 <= count; i += 8)
                    {
                        Vector256<uint> bits = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, i)).AsUInt32();
                        Vector256.StoreUnsafe(HalfBitsToSingle256(bits), ref dstRef, i);
                    }
                }
                else
                {
                    for (; i + 16 <= count; i += 16)
                    {
                        (Vector256<uint> lo, Vector256<uint> hi) = Vector256.Widen(Vector256.LoadUnsafe(ref srcRef, i));
                        Vector256.StoreUnsafe(HalfBitsToSingle256(lo), ref dstRef, i);
                        Vector256.StoreUnsafe(HalfBitsToSingle256(hi), ref dstRef, i + 8);
                    }
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                for (; i + 8 <= count; i += 8)
                {
                    (Vector128<uint> lo, Vector128<uint> hi) = Vector128.Widen(Vector128.LoadUnsafe(ref srcRef, i));
                    Vector128.StoreUnsafe(HalfBitsToSingle128(lo), ref dstRef, i);
                    Vector128.StoreUnsafe(HalfBitsToSingle128(hi), ref dstRef, i + 4);
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = (float)BitConverter.UInt16BitsToHalf(Unsafe.Add(ref srcRef, i));
            }
        }

        private static void ConvertUNorm16ToFloat(ReadOnlySpan<ushort> src, Span<float> dst)
        {
            ref ushort srcRef = ref MemoryMarshal.GetReference(src);
            ref float dstRef = ref MemoryMarshal.GetReference(dst);
            nuint count = (nuint)src.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<float> vDivisor = Vector256.Create(65535.0f);
                if (Avx2.IsSupported)
                {
                    for (; i + 8 <= count; i += 8)
                    {
                        Vector256<int> ints = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, i));
                        Vector256.StoreUnsafe(Avx.ConvertToVector256Single(ints) / vDivisor, ref dstRef, i);
                    }
                }
                else
                {
                    for (; i + 16 <= count; i += 16)
                    {
                        (Vector256<uint> lo, Vector256<uint> hi) = Vector256.Widen(Vector256.LoadUnsafe(ref srcRef, i));
                        Vector256.StoreUnsafe(Vector256.ConvertToSingle(lo) / vDivisor, ref dstRef, i);
                        Vector256.StoreUnsafe(Vector256.ConvertToSingle(hi) / vDivisor, ref dstRef, i + 8);
                    }
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<float> vDivisor = Vector128.Create(65535.0f);
                for (; i + 8 <= count; i += 8)
                {
                    (Vector128<uint> lo, Vector128<uint> hi) = Vector128.Widen(Vector128.LoadUnsafe(ref srcRef, i));
                    Vector128.StoreUnsafe(Vector128.ConvertToSingle(lo) / vDivisor, ref dstRef, i);
                    Vector128.StoreUnsafe(Vector128.ConvertToSingle(hi) / vDivisor, ref dstRef, i + 4);
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref srcRef, i) / 65535.0f;
            }
        }

        private static void ConvertSNorm16ToFloat(ReadOnlySpan<short> src, Span<float> dst)
        {
            ref short srcRef = ref MemoryMarshal.GetReference(src);
            ref float dstRef = ref MemoryMarshal.GetReference(dst);
            nuint count = (nuint)src.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<float> vDivisor = Vector256.Create(32767.0f);
                Vector256<float> vNegOne = Vector256.Create(-1.0f);
                if (Avx2.IsSupported)
                {
                    for (; i + 8 <= count; i += 8)
                    {
                        Vector256<int> ints = Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, i));
                        Vector256.StoreUnsafe(Vector256.Max(Avx.ConvertToVector256Single(ints) / vDivisor, vNegOne), ref dstRef, i);
                    }
                }
                else
                {
                    for (; i + 16 <= count; i += 16)
                    {
                        (Vector256<int> lo, Vector256<int> hi) = Vector256.Widen(Vector256.LoadUnsafe(ref srcRef, i));
                        Vector256.StoreUnsafe(Vector256.Max(Vector256.ConvertToSingle(lo) / vDivisor, vNegOne), ref dstRef, i);
                        Vector256.StoreUnsafe(Vector256.Max(Vector256.ConvertToSingle(hi) / vDivisor, vNegOne), ref dstRef, i + 8);
                    }
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<float> vDivisor = Vector128.Create(32767.0f);
                Vector128<float> vNegOne = Vector128.Create(-1.0f);
                for (; i + 8 <= count; i += 8)
                {
                    (Vector128<int> lo, Vector128<int> hi) = Vector128.Widen(Vector128.LoadUnsafe(ref srcRef, i));
                    Vector128.StoreUnsafe(Vector128.Max(Vector128.ConvertToSingle(lo) / vDivisor, vNegOne), ref dstRef, i);
                    Vector128.StoreUnsafe(Vector128.Max(Vector128.ConvertToSingle(hi) / vDivisor, vNegOne), ref dstRef, i + 4);
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = MathF.Max(Unsafe.Add(ref srcRef, i) / 32767.0f, -1.0f);
            }
        }

        private static void ConvertUNorm8ToFloat(ReadOnlySpan<byte> src, Span<float> dst)
        {
            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            ref float dstRef = ref MemoryMarshal.GetReference(dst);
            nuint count = (nuint)src.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<float> vDivisor = Vector256.Create(255.0f);
                if (Avx2.IsSupported)
                {
                    for (; i + 16 <= count; i += 16)
                    {
                        Vector128<byte> bytes = Vector128.LoadUnsafe(ref srcRef, i);
                        Vector256<int> lo = Avx2.ConvertToVector256Int32(bytes);
                        Vector256<int> hi = Avx2.ConvertToVector256Int32(Sse2.ShiftRightLogical128BitLane(bytes, 8));
                        Vector256.StoreUnsafe(Avx.ConvertToVector256Single(lo) / vDivisor, ref dstRef, i);
                        Vector256.StoreUnsafe(Avx.ConvertToVector256Single(hi) / vDivisor, ref dstRef, i + 8);
                    }
                    for (; i + 8 <= count; i += 8)
                    {
                        Vector256<int> ints = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, i))).AsByte());
                        Vector256.StoreUnsafe(Avx.ConvertToVector256Single(ints) / vDivisor, ref dstRef, i);
                    }
                }
                else
                {
                    for (; i + 32 <= count; i += 32)
                    {
                        (Vector256<ushort> lo16, Vector256<ushort> hi16) = Vector256.Widen(Vector256.LoadUnsafe(ref srcRef, i));
                        (Vector256<uint> w0, Vector256<uint> w1) = Vector256.Widen(lo16);
                        (Vector256<uint> w2, Vector256<uint> w3) = Vector256.Widen(hi16);
                        Vector256.StoreUnsafe(Vector256.ConvertToSingle(w0) / vDivisor, ref dstRef, i);
                        Vector256.StoreUnsafe(Vector256.ConvertToSingle(w1) / vDivisor, ref dstRef, i + 8);
                        Vector256.StoreUnsafe(Vector256.ConvertToSingle(w2) / vDivisor, ref dstRef, i + 16);
                        Vector256.StoreUnsafe(Vector256.ConvertToSingle(w3) / vDivisor, ref dstRef, i + 24);
                    }
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<float> vDivisor = Vector128.Create(255.0f);
                for (; i + 16 <= count; i += 16)
                {
                    (Vector128<ushort> lo16, Vector128<ushort> hi16) = Vector128.Widen(Vector128.LoadUnsafe(ref srcRef, i));
                    (Vector128<uint> w0, Vector128<uint> w1) = Vector128.Widen(lo16);
                    (Vector128<uint> w2, Vector128<uint> w3) = Vector128.Widen(hi16);
                    Vector128.StoreUnsafe(Vector128.ConvertToSingle(w0) / vDivisor, ref dstRef, i);
                    Vector128.StoreUnsafe(Vector128.ConvertToSingle(w1) / vDivisor, ref dstRef, i + 4);
                    Vector128.StoreUnsafe(Vector128.ConvertToSingle(w2) / vDivisor, ref dstRef, i + 8);
                    Vector128.StoreUnsafe(Vector128.ConvertToSingle(w3) / vDivisor, ref dstRef, i + 12);
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref srcRef, i) / 255.0f;
            }
        }

        private static void ConvertSNorm8ToFloat(ReadOnlySpan<sbyte> src, Span<float> dst)
        {
            ref sbyte srcRef = ref MemoryMarshal.GetReference(src);
            ref float dstRef = ref MemoryMarshal.GetReference(dst);
            nuint count = (nuint)src.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<float> vDivisor = Vector256.Create(127.0f);
                Vector256<float> vNegOne = Vector256.Create(-1.0f);
                if (Avx2.IsSupported)
                {
                    for (; i + 16 <= count; i += 16)
                    {
                        Vector128<sbyte> bytes = Vector128.LoadUnsafe(ref srcRef, i);
                        Vector256<int> lo = Avx2.ConvertToVector256Int32(bytes);
                        Vector256<int> hi = Avx2.ConvertToVector256Int32(Sse2.ShiftRightLogical128BitLane(bytes, 8));
                        Vector256.StoreUnsafe(Vector256.Max(Avx.ConvertToVector256Single(lo) / vDivisor, vNegOne), ref dstRef, i);
                        Vector256.StoreUnsafe(Vector256.Max(Avx.ConvertToVector256Single(hi) / vDivisor, vNegOne), ref dstRef, i + 8);
                    }
                    for (; i + 8 <= count; i += 8)
                    {
                        Vector256<int> ints = Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<long>(ref Unsafe.As<sbyte, byte>(ref Unsafe.Add(ref srcRef, i)))).AsSByte());
                        Vector256.StoreUnsafe(Vector256.Max(Avx.ConvertToVector256Single(ints) / vDivisor, vNegOne), ref dstRef, i);
                    }
                }
                else
                {
                    for (; i + 32 <= count; i += 32)
                    {
                        (Vector256<short> lo16, Vector256<short> hi16) = Vector256.Widen(Vector256.LoadUnsafe(ref srcRef, i));
                        (Vector256<int> w0, Vector256<int> w1) = Vector256.Widen(lo16);
                        (Vector256<int> w2, Vector256<int> w3) = Vector256.Widen(hi16);
                        Vector256.StoreUnsafe(Vector256.Max(Vector256.ConvertToSingle(w0) / vDivisor, vNegOne), ref dstRef, i);
                        Vector256.StoreUnsafe(Vector256.Max(Vector256.ConvertToSingle(w1) / vDivisor, vNegOne), ref dstRef, i + 8);
                        Vector256.StoreUnsafe(Vector256.Max(Vector256.ConvertToSingle(w2) / vDivisor, vNegOne), ref dstRef, i + 16);
                        Vector256.StoreUnsafe(Vector256.Max(Vector256.ConvertToSingle(w3) / vDivisor, vNegOne), ref dstRef, i + 24);
                    }
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<float> vDivisor = Vector128.Create(127.0f);
                Vector128<float> vNegOne = Vector128.Create(-1.0f);
                for (; i + 16 <= count; i += 16)
                {
                    (Vector128<short> lo16, Vector128<short> hi16) = Vector128.Widen(Vector128.LoadUnsafe(ref srcRef, i));
                    (Vector128<int> w0, Vector128<int> w1) = Vector128.Widen(lo16);
                    (Vector128<int> w2, Vector128<int> w3) = Vector128.Widen(hi16);
                    Vector128.StoreUnsafe(Vector128.Max(Vector128.ConvertToSingle(w0) / vDivisor, vNegOne), ref dstRef, i);
                    Vector128.StoreUnsafe(Vector128.Max(Vector128.ConvertToSingle(w1) / vDivisor, vNegOne), ref dstRef, i + 4);
                    Vector128.StoreUnsafe(Vector128.Max(Vector128.ConvertToSingle(w2) / vDivisor, vNegOne), ref dstRef, i + 8);
                    Vector128.StoreUnsafe(Vector128.Max(Vector128.ConvertToSingle(w3) / vDivisor, vNegOne), ref dstRef, i + 12);
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = MathF.Max(Unsafe.Add(ref srcRef, i) / 127.0f, -1.0f);
            }
        }

        private static void WidenInt16ToInt32(ReadOnlySpan<short> src, Span<int> dst)
        {
            ref short srcRef = ref MemoryMarshal.GetReference(src);
            ref int dstRef = ref MemoryMarshal.GetReference(dst);
            nuint count = (nuint)src.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                for (; i + 16 <= count; i += 16)
                {
                    (Vector256<int> lo, Vector256<int> hi) = Vector256.Widen(Vector256.LoadUnsafe(ref srcRef, i));
                    Vector256.StoreUnsafe(lo, ref dstRef, i);
                    Vector256.StoreUnsafe(hi, ref dstRef, i + 8);
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                for (; i + 8 <= count; i += 8)
                {
                    (Vector128<int> lo, Vector128<int> hi) = Vector128.Widen(Vector128.LoadUnsafe(ref srcRef, i));
                    Vector128.StoreUnsafe(lo, ref dstRef, i);
                    Vector128.StoreUnsafe(hi, ref dstRef, i + 4);
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref srcRef, i);
            }
        }

        private static void WidenUInt8ToInt32(ReadOnlySpan<byte> src, Span<int> dst)
        {
            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            ref int dstRef = ref MemoryMarshal.GetReference(dst);
            nuint count = (nuint)src.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                for (; i + 32 <= count; i += 32)
                {
                    (Vector256<ushort> lo16, Vector256<ushort> hi16) = Vector256.Widen(Vector256.LoadUnsafe(ref srcRef, i));
                    (Vector256<uint> w0, Vector256<uint> w1) = Vector256.Widen(lo16);
                    (Vector256<uint> w2, Vector256<uint> w3) = Vector256.Widen(hi16);
                    Vector256.StoreUnsafe(w0.AsInt32(), ref dstRef, i);
                    Vector256.StoreUnsafe(w1.AsInt32(), ref dstRef, i + 8);
                    Vector256.StoreUnsafe(w2.AsInt32(), ref dstRef, i + 16);
                    Vector256.StoreUnsafe(w3.AsInt32(), ref dstRef, i + 24);
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                for (; i + 16 <= count; i += 16)
                {
                    (Vector128<ushort> lo16, Vector128<ushort> hi16) = Vector128.Widen(Vector128.LoadUnsafe(ref srcRef, i));
                    (Vector128<uint> w0, Vector128<uint> w1) = Vector128.Widen(lo16);
                    (Vector128<uint> w2, Vector128<uint> w3) = Vector128.Widen(hi16);
                    Vector128.StoreUnsafe(w0.AsInt32(), ref dstRef, i);
                    Vector128.StoreUnsafe(w1.AsInt32(), ref dstRef, i + 4);
                    Vector128.StoreUnsafe(w2.AsInt32(), ref dstRef, i + 8);
                    Vector128.StoreUnsafe(w3.AsInt32(), ref dstRef, i + 12);
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref srcRef, i);
            }
        }

        private static void WidenInt8ToInt32(ReadOnlySpan<sbyte> src, Span<int> dst)
        {
            ref sbyte srcRef = ref MemoryMarshal.GetReference(src);
            ref int dstRef = ref MemoryMarshal.GetReference(dst);
            nuint count = (nuint)src.Length;
            nuint i = 0;

            if (Vector256.IsHardwareAccelerated)
            {
                for (; i + 32 <= count; i += 32)
                {
                    (Vector256<short> lo16, Vector256<short> hi16) = Vector256.Widen(Vector256.LoadUnsafe(ref srcRef, i));
                    (Vector256<int> w0, Vector256<int> w1) = Vector256.Widen(lo16);
                    (Vector256<int> w2, Vector256<int> w3) = Vector256.Widen(hi16);
                    Vector256.StoreUnsafe(w0, ref dstRef, i);
                    Vector256.StoreUnsafe(w1, ref dstRef, i + 8);
                    Vector256.StoreUnsafe(w2, ref dstRef, i + 16);
                    Vector256.StoreUnsafe(w3, ref dstRef, i + 24);
                }
            }

            if (Vector128.IsHardwareAccelerated)
            {
                for (; i + 16 <= count; i += 16)
                {
                    (Vector128<short> lo16, Vector128<short> hi16) = Vector128.Widen(Vector128.LoadUnsafe(ref srcRef, i));
                    (Vector128<int> w0, Vector128<int> w1) = Vector128.Widen(lo16);
                    (Vector128<int> w2, Vector128<int> w3) = Vector128.Widen(hi16);
                    Vector128.StoreUnsafe(w0, ref dstRef, i);
                    Vector128.StoreUnsafe(w1, ref dstRef, i + 4);
                    Vector128.StoreUnsafe(w2, ref dstRef, i + 8);
                    Vector128.StoreUnsafe(w3, ref dstRef, i + 12);
                }
            }

            for (; i < count; i++)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref srcRef, i);
            }
        }

        private static void ReadStridedFloatLittleEndian(
            ReadOnlySpan<byte> src,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            MeshHelper.VertexFormat format,
            Span<float> dst)
        {
            ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetReference(src), baseOffset);
            ref float o = ref MemoryMarshal.GetReference(dst);
            nuint stride = (nuint)streamStride;
            nuint byteOff = 0;

            switch (format)
            {
                case MeshHelper.VertexFormat.Float:
                    switch (dimension)
                    {
                        case 1:
                            for (int v = 0; v < vertexCount; v++, byteOff += stride)
                            {
                                Unsafe.Add(ref o, v) = Unsafe.ReadUnaligned<float>(ref Unsafe.AddByteOffset(ref p, byteOff));
                            }
                            return;
                        case 2:
                            for (int v = 0; v < vertexCount; v++, byteOff += stride)
                            {
                                ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                                nuint oi = (nuint)v * 2;
                                Unsafe.Add(ref o, oi) = Unsafe.ReadUnaligned<float>(ref vp);
                                Unsafe.Add(ref o, oi + 1) = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref vp, 4));
                            }
                            return;
                        case 3:
                            for (int v = 0; v < vertexCount; v++, byteOff += stride)
                            {
                                ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                                nuint oi = (nuint)v * 3;
                                Unsafe.Add(ref o, oi) = Unsafe.ReadUnaligned<float>(ref vp);
                                Unsafe.Add(ref o, oi + 1) = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref vp, 4));
                                Unsafe.Add(ref o, oi + 2) = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref vp, 8));
                            }
                            return;
                        case 4:
                            for (int v = 0; v < vertexCount; v++, byteOff += stride)
                            {
                                ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                                nuint oi = (nuint)v * 4;
                                Unsafe.Add(ref o, oi) = Unsafe.ReadUnaligned<float>(ref vp);
                                Unsafe.Add(ref o, oi + 1) = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref vp, 4));
                                Unsafe.Add(ref o, oi + 2) = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref vp, 8));
                                Unsafe.Add(ref o, oi + 3) = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref vp, 12));
                            }
                            return;
                        default:
                            int outIdx = 0;
                            for (int v = 0; v < vertexCount; v++, byteOff += stride)
                            {
                                ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                                for (int d = 0; d < dimension; d++)
                                {
                                    Unsafe.Add(ref o, outIdx++) = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref vp, d * 4));
                                }
                            }
                            return;
                    }

                case MeshHelper.VertexFormat.Float16:
                    switch (dimension)
                    {
                        case 2:
                        {
                            int v = 0;
                            if (Vector256.IsHardwareAccelerated)
                            {
                                nuint stride4 = stride * 4;
                                for (; v + 4 <= vertexCount; v += 4, byteOff += stride4)
                                {
                                    ref byte vp0 = ref Unsafe.AddByteOffset(ref p, byteOff);
                                    uint pair0 = Unsafe.ReadUnaligned<uint>(ref vp0);
                                    uint pair1 = Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref vp0, stride));
                                    uint pair2 = Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref vp0, stride * 2));
                                    uint pair3 = Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref vp0, stride * 3));
                                    Vector128<ushort> packed = Vector128.Create(pair0, pair1, pair2, pair3).AsUInt16();
                                    Vector256<uint> wide = Avx2.IsSupported
                                        ? Avx2.ConvertToVector256Int32(packed).AsUInt32()
                                        : Vector256.Create(Vector128.WidenLower(packed), Vector128.WidenUpper(packed));
                                    Vector256.StoreUnsafe(HalfBitsToSingle256(wide), ref o, (nuint)v * 2);
                                }
                            }
                            for (; v < vertexCount; v++, byteOff += stride)
                            {
                                ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                                nuint oi = (nuint)v * 2;
                                Unsafe.Add(ref o, oi) = (float)Unsafe.ReadUnaligned<Half>(ref vp);
                                Unsafe.Add(ref o, oi + 1) = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref vp, 2));
                            }
                            return;
                        }
                        case 3:
                            for (int v = 0; v < vertexCount; v++, byteOff += stride)
                            {
                                ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                                nuint oi = (nuint)v * 3;
                                Unsafe.Add(ref o, oi) = (float)Unsafe.ReadUnaligned<Half>(ref vp);
                                Unsafe.Add(ref o, oi + 1) = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref vp, 2));
                                Unsafe.Add(ref o, oi + 2) = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref vp, 4));
                            }
                            return;
                        case 4:
                        {
                            int v = 0;
                            if (Vector256.IsHardwareAccelerated)
                            {
                                nuint stride2 = stride * 2;
                                for (; v + 2 <= vertexCount; v += 2, byteOff += stride2)
                                {
                                    ref byte vp0 = ref Unsafe.AddByteOffset(ref p, byteOff);
                                    ulong q0 = Unsafe.ReadUnaligned<ulong>(ref vp0);
                                    ulong q1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.AddByteOffset(ref vp0, stride));
                                    Vector128<ushort> packed = Vector128.Create(q0, q1).AsUInt16();
                                    Vector256<uint> wide = Avx2.IsSupported
                                        ? Avx2.ConvertToVector256Int32(packed).AsUInt32()
                                        : Vector256.Create(Vector128.WidenLower(packed), Vector128.WidenUpper(packed));
                                    Vector256.StoreUnsafe(HalfBitsToSingle256(wide), ref o, (nuint)v * 4);
                                }
                            }
                            for (; v < vertexCount; v++, byteOff += stride)
                            {
                                ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                                nuint oi = (nuint)v * 4;
                                Unsafe.Add(ref o, oi) = (float)Unsafe.ReadUnaligned<Half>(ref vp);
                                Unsafe.Add(ref o, oi + 1) = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref vp, 2));
                                Unsafe.Add(ref o, oi + 2) = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref vp, 4));
                                Unsafe.Add(ref o, oi + 3) = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref vp, 6));
                            }
                            return;
                        }
                        default:
                            int outIdx = 0;
                            for (int v = 0; v < vertexCount; v++, byteOff += stride)
                            {
                                ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                                for (int d = 0; d < dimension; d++)
                                {
                                    Unsafe.Add(ref o, outIdx++) = (float)Unsafe.ReadUnaligned<Half>(ref Unsafe.Add(ref vp, d * 2));
                                }
                            }
                            return;
                    }

                case MeshHelper.VertexFormat.UNorm16:
                    for (int v = 0, outIdx = 0; v < vertexCount; v++, byteOff += stride)
                    {
                        ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                        for (int d = 0; d < dimension; d++)
                        {
                            Unsafe.Add(ref o, outIdx++) = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref vp, d * 2)) / 65535.0f;
                        }
                    }
                    return;

                case MeshHelper.VertexFormat.SNorm16:
                    for (int v = 0, outIdx = 0; v < vertexCount; v++, byteOff += stride)
                    {
                        ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                        for (int d = 0; d < dimension; d++)
                        {
                            Unsafe.Add(ref o, outIdx++) = MathF.Max(Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref vp, d * 2)) / 32767.0f, -1.0f);
                        }
                    }
                    return;

                case MeshHelper.VertexFormat.UNorm8:
                    if (dimension == 4 && Sse41.IsSupported)
                    {
                        Vector128<float> vDivisor = Vector128.Create(255.0f);
                        for (int v = 0; v < vertexCount; v++, byteOff += stride)
                        {
                            uint packed = Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref p, byteOff));
                            Vector128<int> ints = Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(packed).AsByte());
                            Vector128.StoreUnsafe(Sse2.ConvertToVector128Single(ints) / vDivisor, ref o, (nuint)v * 4);
                        }
                        return;
                    }
                    for (int v = 0, outIdx = 0; v < vertexCount; v++, byteOff += stride)
                    {
                        ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                        for (int d = 0; d < dimension; d++)
                        {
                            Unsafe.Add(ref o, outIdx++) = Unsafe.Add(ref vp, d) / 255.0f;
                        }
                    }
                    return;

                case MeshHelper.VertexFormat.SNorm8:
                    if (dimension == 4 && Sse41.IsSupported)
                    {
                        Vector128<float> vDivisor = Vector128.Create(127.0f);
                        Vector128<float> vNegOne = Vector128.Create(-1.0f);
                        for (int v = 0; v < vertexCount; v++, byteOff += stride)
                        {
                            uint packed = Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref p, byteOff));
                            Vector128<int> ints = Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(packed).AsSByte());
                            Vector128.StoreUnsafe(Vector128.Max(Sse2.ConvertToVector128Single(ints) / vDivisor, vNegOne), ref o, (nuint)v * 4);
                        }
                        return;
                    }
                    for (int v = 0, outIdx = 0; v < vertexCount; v++, byteOff += stride)
                    {
                        ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                        for (int d = 0; d < dimension; d++)
                        {
                            Unsafe.Add(ref o, outIdx++) = MathF.Max((sbyte)Unsafe.Add(ref vp, d) / 127.0f, -1.0f);
                        }
                    }
                    return;
            }
        }

        private static void ReadStridedIntLittleEndian(
            ReadOnlySpan<byte> src,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            MeshHelper.VertexFormat format,
            Span<int> dst)
        {
            ref byte p = ref Unsafe.Add(ref MemoryMarshal.GetReference(src), baseOffset);
            ref int o = ref MemoryMarshal.GetReference(dst);
            nuint stride = (nuint)streamStride;
            nuint byteOff = 0;

            switch (format)
            {
                case MeshHelper.VertexFormat.UInt8:
                    if (dimension == 4 && Sse41.IsSupported)
                    {
                        for (int v = 0; v < vertexCount; v++, byteOff += stride)
                        {
                            uint packed = Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref p, byteOff));
                            Vector128.StoreUnsafe(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(packed).AsByte()), ref o, (nuint)v * 4);
                        }
                        return;
                    }
                    for (int v = 0, outIdx = 0; v < vertexCount; v++, byteOff += stride)
                    {
                        ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                        for (int d = 0; d < dimension; d++)
                        {
                            Unsafe.Add(ref o, outIdx++) = Unsafe.Add(ref vp, d);
                        }
                    }
                    return;

                case MeshHelper.VertexFormat.SInt8:
                    if (dimension == 4 && Sse41.IsSupported)
                    {
                        for (int v = 0; v < vertexCount; v++, byteOff += stride)
                        {
                            uint packed = Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref p, byteOff));
                            Vector128.StoreUnsafe(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(packed).AsSByte()), ref o, (nuint)v * 4);
                        }
                        return;
                    }
                    for (int v = 0, outIdx = 0; v < vertexCount; v++, byteOff += stride)
                    {
                        ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                        for (int d = 0; d < dimension; d++)
                        {
                            Unsafe.Add(ref o, outIdx++) = (sbyte)Unsafe.Add(ref vp, d);
                        }
                    }
                    return;

                case MeshHelper.VertexFormat.UInt16:
                    if (dimension == 4 && Sse41.IsSupported)
                    {
                        for (int v = 0; v < vertexCount; v++, byteOff += stride)
                        {
                            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.AddByteOffset(ref p, byteOff));
                            Vector128.StoreUnsafe(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(packed).AsUInt16()), ref o, (nuint)v * 4);
                        }
                        return;
                    }
                    for (int v = 0, outIdx = 0; v < vertexCount; v++, byteOff += stride)
                    {
                        ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                        for (int d = 0; d < dimension; d++)
                        {
                            Unsafe.Add(ref o, outIdx++) = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref vp, d * 2));
                        }
                    }
                    return;

                case MeshHelper.VertexFormat.SInt16:
                    if (dimension == 4 && Sse41.IsSupported)
                    {
                        for (int v = 0; v < vertexCount; v++, byteOff += stride)
                        {
                            ulong packed = Unsafe.ReadUnaligned<ulong>(ref Unsafe.AddByteOffset(ref p, byteOff));
                            Vector128.StoreUnsafe(Sse41.ConvertToVector128Int32(Vector128.CreateScalarUnsafe(packed).AsInt16()), ref o, (nuint)v * 4);
                        }
                        return;
                    }
                    for (int v = 0, outIdx = 0; v < vertexCount; v++, byteOff += stride)
                    {
                        ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                        for (int d = 0; d < dimension; d++)
                        {
                            Unsafe.Add(ref o, outIdx++) = Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref vp, d * 2));
                        }
                    }
                    return;

                case MeshHelper.VertexFormat.UInt32:
                case MeshHelper.VertexFormat.SInt32:
                    if (dimension == 4 && Vector128.IsHardwareAccelerated)
                    {
                        for (int v = 0; v < vertexCount; v++, byteOff += stride)
                        {
                            Vector128<int> vec = Vector128.LoadUnsafe(ref Unsafe.As<byte, int>(ref Unsafe.AddByteOffset(ref p, byteOff)));
                            Vector128.StoreUnsafe(vec, ref o, (nuint)v * 4);
                        }
                        return;
                    }
                    for (int v = 0, outIdx = 0; v < vertexCount; v++, byteOff += stride)
                    {
                        ref byte vp = ref Unsafe.AddByteOffset(ref p, byteOff);
                        for (int d = 0; d < dimension; d++)
                        {
                            Unsafe.Add(ref o, outIdx++) = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref vp, d * 4));
                        }
                    }
                    return;
            }
        }

        private static void ReadStridedFloatScalar(
            ReadOnlySpan<byte> src,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            int componentByteSize,
            MeshHelper.VertexFormat format,
            bool bigEndian,
            Span<float> dst)
        {
            int outIdx = 0;
            for (int v = 0; v < vertexCount; v++)
            {
                int vOff = baseOffset + streamStride * v;
                for (int d = 0; d < dimension; d++)
                {
                    int off = vOff + componentByteSize * d;
                    dst[outIdx++] = format switch
                    {
                        MeshHelper.VertexFormat.Float => bigEndian
                            ? BinaryPrimitives.ReadSingleBigEndian(src.Slice(off, 4))
                            : BinaryPrimitives.ReadSingleLittleEndian(src.Slice(off, 4)),
                        MeshHelper.VertexFormat.Float16 => (float)(bigEndian
                            ? BinaryPrimitives.ReadHalfBigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadHalfLittleEndian(src.Slice(off, 2))),
                        MeshHelper.VertexFormat.UNorm8 => src[off] / 255.0f,
                        MeshHelper.VertexFormat.SNorm8 => MathF.Max((sbyte)src[off] / 127.0f, -1.0f),
                        MeshHelper.VertexFormat.UNorm16 => (bigEndian
                            ? BinaryPrimitives.ReadUInt16BigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off, 2))) / 65535.0f,
                        MeshHelper.VertexFormat.SNorm16 => MathF.Max((bigEndian
                            ? BinaryPrimitives.ReadInt16BigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off, 2))) / 32767.0f, -1.0f),
                        _ => 0.0f
                    };
                }
            }
        }

        private static void ReadStridedIntScalar(
            ReadOnlySpan<byte> src,
            int vertexCount,
            int baseOffset,
            int streamStride,
            int dimension,
            int componentByteSize,
            MeshHelper.VertexFormat format,
            bool bigEndian,
            Span<int> dst)
        {
            int outIdx = 0;
            for (int v = 0; v < vertexCount; v++)
            {
                int vOff = baseOffset + streamStride * v;
                for (int d = 0; d < dimension; d++)
                {
                    int off = vOff + componentByteSize * d;
                    dst[outIdx++] = format switch
                    {
                        MeshHelper.VertexFormat.UInt8 => src[off],
                        MeshHelper.VertexFormat.SInt8 => (sbyte)src[off],
                        MeshHelper.VertexFormat.UInt16 => bigEndian
                            ? BinaryPrimitives.ReadUInt16BigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(off, 2)),
                        MeshHelper.VertexFormat.SInt16 => bigEndian
                            ? BinaryPrimitives.ReadInt16BigEndian(src.Slice(off, 2))
                            : BinaryPrimitives.ReadInt16LittleEndian(src.Slice(off, 2)),
                        MeshHelper.VertexFormat.UInt32 => (int)(bigEndian
                            ? BinaryPrimitives.ReadUInt32BigEndian(src.Slice(off, 4))
                            : BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(off, 4))),
                        MeshHelper.VertexFormat.SInt32 => bigEndian
                            ? BinaryPrimitives.ReadInt32BigEndian(src.Slice(off, 4))
                            : BinaryPrimitives.ReadInt32LittleEndian(src.Slice(off, 4)),
                        _ => 0
                    };
                }
            }
        }
    }
}
