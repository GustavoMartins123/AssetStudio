#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Models;
using Xunit;
using ASMatrix4x4 = AssetStudio.Matrix4x4;
using ASQuat = AssetStudio.Quaternion;
using ASVec3 = AssetStudio.Vector3;
using NMatrix4x4 = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;
using OtkMatrix3 = OpenTK.Mathematics.Matrix3;
using OtkMatrix4 = OpenTK.Mathematics.Matrix4;
using OtkQuat = OpenTK.Mathematics.Quaternion;
using OtkVec2 = OpenTK.Mathematics.Vector2;
using OtkVec3 = OpenTK.Mathematics.Vector3;
using OtkVec4 = OpenTK.Mathematics.Vector4;

namespace AssetStudio.Tests;

public sealed class MeshAnimationGeometryOptimizationTests
{
    private const int ParallelVertexThreshold = 131_072;
    private static readonly int[] OddAndTailCounts = { 1, 3, 7, 15, 17, 65, 1025 };

    private static readonly MethodInfo DecompressCompressedMeshMethod =
        typeof(Mesh).GetMethod("DecompressCompressedMesh", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(Mesh).FullName, "DecompressCompressedMesh");

    private static readonly MethodInfo ComputeNormalMatrixMethod =
        typeof(MeshPreviewControl).GetMethod(
            "ComputeNormalMatrix",
            BindingFlags.Static | BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(OtkMatrix4).MakeByRefType() },
            modifiers: null)
        ?? throw new MissingMethodException(typeof(MeshPreviewControl).FullName, "ComputeNormalMatrix");

    [Fact]
    public void ReadStridedFloatArray_MatchesScalarAcrossFormatsStridesAndTailCounts()
    {
        var allHalfBits = BuildExhaustiveHalfTestValues();
        var formats = new[]
        {
            MeshHelper.VertexFormat.Float,
            MeshHelper.VertexFormat.Float16,
            MeshHelper.VertexFormat.UNorm16,
            MeshHelper.VertexFormat.SNorm16,
            MeshHelper.VertexFormat.UNorm8,
            MeshHelper.VertexFormat.SNorm8
        };
        var dimensions = new[] { 1, 2, 3, 4 };
        var rng = new Random(12345);

        foreach (var format in formats)
        {
            int elemSize = (int)MeshHelper.GetFormatSize(format);
            foreach (int dim in dimensions)
            {
                int channelBytes = dim * elemSize;
                int[] strides = { channelBytes, channelBytes + 4, channelBytes + 11 };

                foreach (int stride in strides)
                {
                    foreach (int vertexCount in OddAndTailCounts)
                    {
                        int baseOffset = stride == channelBytes ? 0 : 3;
                        int totalBytes = baseOffset + (vertexCount - 1) * stride + channelBytes + 8;
                        var buffer = new byte[totalBytes];
                        rng.NextBytes(buffer);

                        PopulateFloatFormatBuffer(buffer, baseOffset, stride, vertexCount, dim, format, allHalfBits, rng);

                        var simd = new float[vertexCount * dim];
                        var scalar = new float[vertexCount * dim];
                        GeometrySimdKernels.ReadStridedFloatArray(buffer, vertexCount, baseOffset, stride, dim, format, bigEndian: false, simd, forceScalar: false);
                        GeometrySimdKernels.ReadStridedFloatArray(buffer, vertexCount, baseOffset, stride, dim, format, bigEndian: false, scalar, forceScalar: true);

                        AssertFloatArraysEquivalent(scalar, simd, format);
                    }
                }
            }
        }

        // Dedicated contiguous Float16 pass covering +0.0, -0.0, every positive/negative subnormal, normals, +/-Inf, qNaN, and sNaN.
        var halfBuffer = new byte[allHalfBits.Length * 2];
        MemoryMarshal.Cast<ushort, byte>(allHalfBits.AsSpan()).CopyTo(halfBuffer);
        var halfSimd = new float[allHalfBits.Length];
        var halfScalar = new float[allHalfBits.Length];
        GeometrySimdKernels.ReadStridedFloatArray(halfBuffer, allHalfBits.Length, 0, 2, 1, MeshHelper.VertexFormat.Float16, bigEndian: false, halfSimd, forceScalar: false);
        GeometrySimdKernels.ReadStridedFloatArray(halfBuffer, allHalfBits.Length, 0, 2, 1, MeshHelper.VertexFormat.Float16, bigEndian: false, halfScalar, forceScalar: true);
        AssertFloatArraysEquivalent(halfScalar, halfSimd, MeshHelper.VertexFormat.Float16);

        // Verify SNorm16 -32768 and SNorm8 -128 clamp cleanly to -1.0f.
        var sNorm16Buf = new byte[4];
        BinaryPrimitives.WriteInt16LittleEndian(sNorm16Buf.AsSpan(0, 2), short.MinValue);
        BinaryPrimitives.WriteInt16LittleEndian(sNorm16Buf.AsSpan(2, 2), short.MaxValue);
        var sNorm16Out = new float[2];
        GeometrySimdKernels.ReadStridedFloatArray(sNorm16Buf, 2, 0, 2, 1, MeshHelper.VertexFormat.SNorm16, bigEndian: false, sNorm16Out);
        Assert.Equal(-1.0f, sNorm16Out[0]);
        Assert.Equal(1.0f, sNorm16Out[1]);

        var sNorm8Buf = new byte[] { unchecked((byte)(sbyte)-128), 127 };
        var sNorm8Out = new float[2];
        GeometrySimdKernels.ReadStridedFloatArray(sNorm8Buf, 2, 0, 1, 1, MeshHelper.VertexFormat.SNorm8, bigEndian: false, sNorm8Out);
        Assert.Equal(-1.0f, sNorm8Out[0]);
        Assert.Equal(1.0f, sNorm8Out[1]);
    }

    [Fact]
    public void ReadStridedFloatArray_ParallelThreshold_MatchesScalarBitExact()
    {
        int vertexCount = ParallelVertexThreshold + 17;
        var allHalfBits = BuildExhaustiveHalfTestValues();
        var rng = new Random(2026);

        var cases = new[]
        {
            (Format: MeshHelper.VertexFormat.Float16, Dim: 4, ExtraStride: 0),
            (Format: MeshHelper.VertexFormat.Float16, Dim: 2, ExtraStride: 8),
            (Format: MeshHelper.VertexFormat.UNorm8, Dim: 4, ExtraStride: 12),
            (Format: MeshHelper.VertexFormat.SNorm8, Dim: 4, ExtraStride: 4),
            (Format: MeshHelper.VertexFormat.SNorm16, Dim: 3, ExtraStride: 0)
        };

        foreach (var testCase in cases)
        {
            int elemSize = (int)MeshHelper.GetFormatSize(testCase.Format);
            int channelBytes = testCase.Dim * elemSize;
            int stride = channelBytes + testCase.ExtraStride;
            int baseOffset = testCase.ExtraStride > 0 ? 4 : 0;
            var buffer = new byte[baseOffset + (vertexCount - 1) * stride + channelBytes];
            PopulateFloatFormatBuffer(buffer, baseOffset, stride, vertexCount, testCase.Dim, testCase.Format, allHalfBits, rng);

            var simd = new float[vertexCount * testCase.Dim];
            var scalar = new float[vertexCount * testCase.Dim];
            GeometrySimdKernels.ReadStridedFloatArray(buffer, vertexCount, baseOffset, stride, testCase.Dim, testCase.Format, bigEndian: false, simd, forceScalar: false);
            GeometrySimdKernels.ReadStridedFloatArray(buffer, vertexCount, baseOffset, stride, testCase.Dim, testCase.Format, bigEndian: false, scalar, forceScalar: true);

            AssertFloatArraysEquivalent(scalar, simd, testCase.Format);
        }
    }

    [Fact]
    public void ReadStridedIntArray_MatchesScalarAcrossFormatsStridesCountsAndParallelThreshold()
    {
        var formats = new[]
        {
            MeshHelper.VertexFormat.UInt8,
            MeshHelper.VertexFormat.SInt8,
            MeshHelper.VertexFormat.UInt16,
            MeshHelper.VertexFormat.SInt16,
            MeshHelper.VertexFormat.UInt32,
            MeshHelper.VertexFormat.SInt32
        };
        var dimensions = new[] { 1, 3, 4 };
        var counts = OddAndTailCounts.Concat(new[] { ParallelVertexThreshold + 13 }).ToArray();
        var rng = new Random(9911);

        foreach (var format in formats)
        {
            int elemSize = (int)MeshHelper.GetFormatSize(format);
            foreach (int dim in dimensions)
            {
                int channelBytes = dim * elemSize;
                int[] strides = { channelBytes, channelBytes + 7 };
                foreach (int stride in strides)
                {
                    foreach (int vertexCount in counts)
                    {
                        if (vertexCount > 10_000 && (dim == 3 || (stride != channelBytes && format is MeshHelper.VertexFormat.UInt32 or MeshHelper.VertexFormat.SInt32)))
                        {
                            continue;
                        }

                        int baseOffset = stride == channelBytes ? 0 : 2;
                        var buffer = new byte[baseOffset + (vertexCount - 1) * stride + channelBytes + 4];
                        rng.NextBytes(buffer);

                        var simd = new int[vertexCount * dim];
                        var scalar = new int[vertexCount * dim];
                        GeometrySimdKernels.ReadStridedIntArray(buffer, vertexCount, baseOffset, stride, dim, format, bigEndian: false, simd, forceScalar: false);
                        GeometrySimdKernels.ReadStridedIntArray(buffer, vertexCount, baseOffset, stride, dim, format, bigEndian: false, scalar, forceScalar: true);

                        Assert.Equal(scalar, simd);
                    }
                }
            }
        }
    }

    [Fact]
    public void WidenUInt16ToUInt32_MatchesScalarAcrossTailCountsAndThrowsOnShortDestination()
    {
        var counts = new[] { 0, 1, 3, 7, 8, 9, 15, 16, 17, 31, 33, 1025, 65_536 };
        foreach (int count in counts)
        {
            var src = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                src[i] = count == 65_536 ? (ushort)i : (ushort)((i * 257 + 13) & 0xFFFF);
            }

            var simd = new uint[count];
            var scalar = new uint[count];
            GeometrySimdKernels.WidenUInt16ToUInt32(src, simd, forceScalar: false);
            GeometrySimdKernels.WidenUInt16ToUInt32(src, scalar, forceScalar: true);
            Assert.Equal(scalar, simd);
        }

        Assert.Throws<ArgumentException>(() =>
        {
            ushort[] src = { 1, 2, 3, 4 };
            uint[] dst = new uint[3];
            GeometrySimdKernels.WidenUInt16ToUInt32(src, dst);
        });
    }

    [Fact]
    public void ComputeAabb_MatchesScalarWithTailCountsNaNAndInfinity()
    {
        var rng = new Random(404);
        var counts = new[] { 0, 1, 3, 7, 8, 9, 17, 25, 1025 };

        foreach (int count in counts)
        {
            var positions = new float[count * 3];
            for (int i = 0; i < positions.Length; i++)
            {
                positions[i] = (float)(rng.NextDouble() * 200.0 - 100.0);
            }

            GeometrySimdKernels.ComputeAabb(positions, out var minSimd, out var maxSimd, forceScalar: false);
            GeometrySimdKernels.ComputeAabb(positions, out var minScalar, out var maxScalar, forceScalar: true);
            AssertVec3BitExact(minScalar, minSimd);
            AssertVec3BitExact(maxScalar, maxSimd);
        }

        // Finite vertex 0 with embedded NaN in SIMD lanes and tail: NaN must be skipped by both paths.
        var nanPositions = new float[29 * 3];
        for (int v = 0; v < 29; v++)
        {
            nanPositions[v * 3] = v - 10f;
            nanPositions[v * 3 + 1] = (v - 14f) * 2f;
            nanPositions[v * 3 + 2] = 5f - v;
        }
        nanPositions[3 * 3] = float.NaN;
        nanPositions[10 * 3 + 1] = float.NaN;
        nanPositions[28 * 3 + 2] = float.NaN;

        GeometrySimdKernels.ComputeAabb(nanPositions, out var nanMinSimd, out var nanMaxSimd, forceScalar: false);
        GeometrySimdKernels.ComputeAabb(nanPositions, out var nanMinScalar, out var nanMaxScalar, forceScalar: true);
        AssertVec3BitExact(nanMinScalar, nanMinSimd);
        AssertVec3BitExact(nanMaxScalar, nanMaxSimd);
        Assert.True(float.IsFinite(nanMinSimd.X) && float.IsFinite(nanMinSimd.Y) && float.IsFinite(nanMinSimd.Z));
        Assert.True(float.IsFinite(nanMaxSimd.X) && float.IsFinite(nanMaxSimd.Y) && float.IsFinite(nanMaxSimd.Z));

        // Embedded +Infinity / -Infinity must match bit-for-bit between SIMD and scalar.
        var infPositions = (float[])nanPositions.Clone();
        infPositions[5 * 3] = float.NegativeInfinity;
        infPositions[12 * 3 + 1] = float.PositiveInfinity;
        infPositions[27 * 3 + 2] = float.NegativeInfinity;

        GeometrySimdKernels.ComputeAabb(infPositions, out var infMinSimd, out var infMaxSimd, forceScalar: false);
        GeometrySimdKernels.ComputeAabb(infPositions, out var infMinScalar, out var infMaxScalar, forceScalar: true);
        AssertVec3BitExact(infMinScalar, infMinSimd);
        AssertVec3BitExact(infMaxScalar, infMaxSimd);
        Assert.Equal(float.NegativeInfinity, infMinSimd.X);
        Assert.Equal(float.PositiveInfinity, infMaxSimd.Y);
        Assert.Equal(float.NegativeInfinity, infMinSimd.Z);
    }

    [Fact]
    public void AssetStudioMatrix4x4_MultiplyAndTransposeInPlace_MatchReference()
    {
        var rng = new Random(777);
        for (int trial = 0; trial < 20; trial++)
        {
            var aValues = new float[16];
            var bValues = new float[16];
            for (int i = 0; i < 16; i++)
            {
                aValues[i] = trial == 0 ? i - 7 : (float)(rng.NextDouble() * 10.0 - 5.0);
                bValues[i] = trial == 0 ? (i * 2) - 11 : (float)(rng.NextDouble() * 10.0 - 5.0);
            }

            var lhs = new ASMatrix4x4(aValues);
            var rhs = new ASMatrix4x4(bValues);
            var actual = lhs * rhs;

            var expected = new ASMatrix4x4();
            for (int col = 0; col < 4; col++)
            {
                for (int row = 0; row < 4; row++)
                {
                    float sum = 0f;
                    for (int k = 0; k < 4; k++)
                    {
                        sum += lhs[row, k] * rhs[k, col];
                    }
                    expected[row, col] = sum;
                }
            }

            float tolerance = trial == 0 ? 0f : 1e-4f;
            for (int i = 0; i < 16; i++)
            {
                Assert.True(
                    MathF.Abs(actual[i] - expected[i]) <= tolerance,
                    $"Trial {trial} element {i}: expected {expected[i]}, actual {actual[i]}");
            }
        }

        foreach (int count in new[] { 0, 1, 5, 17 })
        {
            var simdMats = new ASMatrix4x4[count];
            var scalarMats = new ASMatrix4x4[count];
            for (int m = 0; m < count; m++)
            {
                var vals = new float[16];
                for (int i = 0; i < 16; i++)
                {
                    vals[i] = m * 16f + i + 0.25f;
                }
                simdMats[m] = new ASMatrix4x4(vals);
                scalarMats[m] = new ASMatrix4x4(vals);
            }

            ASMatrix4x4.TransposeInPlace(simdMats, forceScalar: false);
            ASMatrix4x4.TransposeInPlace(scalarMats, forceScalar: true);
            for (int m = 0; m < count; m++)
            {
                for (int i = 0; i < 16; i++)
                {
                    Assert.Equal(BitConverter.SingleToInt32Bits(scalarMats[m][i]), BitConverter.SingleToInt32Bits(simdMats[m][i]));
                }
            }
        }
    }

    [Fact]
    public void PackedVectors_UnpackBitExactAcrossBitSizesAndQuatBranches()
    {
        var bitSizes = new byte[] { 0, 1, 5, 8, 12, 16, 24, 32 };
        var rng = new Random(31415);
        const int itemCount = 131;

        foreach (byte bitSize in bitSizes)
        {
            uint mask = bitSize == 32 ? uint.MaxValue : (bitSize == 0 ? 0u : (1u << bitSize) - 1u);
            var expectedRaw = new uint[itemCount];
            for (int i = 0; i < itemCount; i++)
            {
                expectedRaw[i] = bitSize == 0 ? 0u : (uint)rng.NextInt64(0, (long)mask + 1L);
            }
            if (bitSize > 0)
            {
                expectedRaw[0] = 0u;
                expectedRaw[^1] = mask;
            }

            byte[] packedBytes = PackBits(expectedRaw, bitSize);

            var packedInt = new PackedIntVector
            {
                m_NumItems = itemCount,
                m_BitSize = bitSize,
                m_Data = packedBytes
            };
            var unpackedUInts = packedInt.UnpackUInts();
            var unpackedInts = packedInt.UnpackInts();
            Assert.Equal(itemCount, unpackedUInts.Length);
            Assert.Equal(itemCount, unpackedInts.Length);
            for (int i = 0; i < itemCount; i++)
            {
                Assert.Equal(expectedRaw[i], unpackedUInts[i]);
                Assert.Equal(unchecked((int)expectedRaw[i]), unpackedInts[i]);
            }

            const float start = -3.5f;
            const float range = 17.25f;
            var packedFloat = new PackedFloatVector
            {
                m_NumItems = itemCount,
                m_Start = start,
                m_Range = range,
                m_BitSize = bitSize,
                m_Data = packedBytes
            };
            var unpackedFloats = packedFloat.UnpackFloats(itemCountInChunk: 1, chunkStride: 4);
            Assert.Equal(itemCount, unpackedFloats.Length);
            float scale = 1.0f / range;
            float divisor = scale * mask;
            for (int i = 0; i < itemCount; i++)
            {
                float expected = bitSize == 0 ? start : expectedRaw[i] / divisor + start;
                Assert.Equal(BitConverter.SingleToInt32Bits(expected), BitConverter.SingleToInt32Bits(unpackedFloats[i]));
            }

            // Exercise non-zero start offset and multi-item chunk unpacking.
            var chunkFloats = packedFloat.UnpackFloats(itemCountInChunk: 3, chunkStride: 12, start: 5, numChunks: 10);
            Assert.Equal(30, chunkFloats.Length);
            for (int i = 0; i < 30; i++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(unpackedFloats[5 + i]), BitConverter.SingleToInt32Bits(chunkFloats[i]));
            }

            // Zero range returns constant m_Start.
            var zeroRangeFloat = new PackedFloatVector
            {
                m_NumItems = 17,
                m_Start = 4.25f,
                m_Range = 0f,
                m_BitSize = bitSize,
                m_Data = packedBytes
            };
            var zeroRangeOut = zeroRangeFloat.UnpackFloats(1, 4);
            Assert.All(zeroRangeOut, v => Assert.Equal(4.25f, v));
        }

        // PackedQuatVector: cover all 4 dropped-component slots and both sign flags, including clamped remaining <= 0.
        const float div9 = 0.5f * ((1 << 9) - 1);
        const float div10 = 0.5f * ((1 << 10) - 1);
        var packedQuatWords = new uint[12];
        var expectedQuats = new ASQuat[packedQuatWords.Length];
        for (int i = 0; i < packedQuatWords.Length; i++)
        {
            uint flags = (uint)(i & 7);
            uint bits;
            if (i >= 8)
            {
                // Extreme components force sum > 1 so remaining <= 0 clamps missing component to 0.
                bits = 0x1FFFFFFFu;
            }
            else
            {
                uint c0 = 200u + (uint)i * 7u;
                uint c1 = 300u + (uint)i * 11u;
                uint c2 = 150u + (uint)i * 13u;
                bits = (flags & 3u) switch
                {
                    0u => (c0 & 0x1FFu) | ((c1 & 0x3FFu) << 9) | ((c2 & 0x3FFu) << 19),
                    1u => (c0 & 0x3FFu) | ((c1 & 0x1FFu) << 10) | ((c2 & 0x3FFu) << 19),
                    2u => (c0 & 0x3FFu) | ((c1 & 0x3FFu) << 10) | ((c2 & 0x1FFu) << 20),
                    _ => (c0 & 0x1FFu) | ((c1 & 0x3FFu) << 9) | ((c2 & 0x3FFu) << 19)
                };
            }

            packedQuatWords[i] = (bits << 3) | flags;
            expectedQuats[i] = DecodePackedQuatReference(packedQuatWords[i], div9, div10);
        }

        var quatBytes = new byte[packedQuatWords.Length * 4];
        for (int i = 0; i < packedQuatWords.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(quatBytes.AsSpan(i * 4, 4), packedQuatWords[i]);
        }

        var packedQuatVec = new PackedQuatVector
        {
            m_NumItems = (uint)packedQuatWords.Length,
            m_Data = quatBytes
        };
        var actualQuats = packedQuatVec.UnpackQuats();
        Assert.Equal(expectedQuats.Length, actualQuats.Length);
        for (int i = 0; i < expectedQuats.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedQuats[i].X), BitConverter.SingleToInt32Bits(actualQuats[i].X));
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedQuats[i].Y), BitConverter.SingleToInt32Bits(actualQuats[i].Y));
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedQuats[i].Z), BitConverter.SingleToInt32Bits(actualQuats[i].Z));
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedQuats[i].W), BitConverter.SingleToInt32Bits(actualQuats[i].W));
        }
    }

    [Fact]
    public void PackedIntVector_ExceedsLegacySixteenMillionCap_UnpacksExactBits()
    {
        const uint count = 17_000_000u;
        var bytes = new byte[(count + 7u) / 8u];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 37 + 13) & 0xFF);
        }

        var packed = new PackedIntVector
        {
            m_NumItems = count,
            m_BitSize = 1,
            m_Data = bytes
        };

        uint[] unpackedUInts = packed.UnpackUInts();
        Assert.Equal((int)count, unpackedUInts.Length);

        int[] checkpoints =
        {
            0, 1, 7, 8, 127, 4096,
            8_388_607, 8_388_608,
            16_777_215, 16_777_216, 16_777_217,
            16_999_992, 16_999_998, 16_999_999
        };
        foreach (int idx in checkpoints)
        {
            uint expected = (uint)((bytes[idx >> 3] >> (idx & 7)) & 1);
            Assert.Equal(expected, unpackedUInts[idx]);
        }

        int[] unpackedInts = packed.UnpackInts();
        Assert.Equal((int)count, unpackedInts.Length);
        foreach (int idx in checkpoints)
        {
            int expected = (bytes[idx >> 3] >> (idx & 7)) & 1;
            Assert.Equal(expected, unpackedInts[idx]);
        }
    }

    [Fact]
    public void CompressedVectors_ZeroBitOomBombs_RejectedByCurveAndMesh()
    {
        // CompressedAnimationCurve rejects zero-bit time count exceeding backed quaternion count.
        var badCurve = new CompressedAnimationCurve
        {
            m_Times = new PackedIntVector { m_NumItems = 10_000_000u, m_BitSize = 0, m_Data = Array.Empty<byte>() },
            m_Values = new PackedQuatVector { m_NumItems = 4u, m_Data = new byte[16] }
        };
        Assert.Throws<InvalidDataException>(() => badCurve.ValidateZeroBitTimes());

        var shortBackedCurve = new CompressedAnimationCurve
        {
            m_Times = new PackedIntVector { m_NumItems = 10u, m_BitSize = 0, m_Data = Array.Empty<byte>() },
            m_Values = new PackedQuatVector { m_NumItems = 10u, m_Data = new byte[8] }
        };
        Assert.Throws<InvalidDataException>(() => shortBackedCurve.ValidateZeroBitTimes());

        var validCurve = new CompressedAnimationCurve
        {
            m_Times = new PackedIntVector { m_NumItems = 4u, m_BitSize = 0, m_Data = Array.Empty<byte>() },
            m_Values = new PackedQuatVector { m_NumItems = 4u, m_Data = new byte[16] }
        };
        validCurve.ValidateZeroBitTimes();

        // Mesh.DecompressCompressedMesh rejects zero-bit bombs across every compressed channel.
        AssertMeshDecompressThrows(m =>
        {
            m.m_CompressedMesh!.m_Vertices = new PackedFloatVector { m_NumItems = 30_000_000u, m_BitSize = 0 };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.m_VertexCount = 100;
            m.m_CompressedMesh!.m_UV = new PackedFloatVector { m_NumItems = 200u, m_BitSize = 0 };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.m_VertexCount = 4;
            m.m_CompressedMesh!.m_Normals = new PackedFloatVector { m_NumItems = 20u, m_BitSize = 0 };
            m.m_CompressedMesh.m_NormalSigns = new PackedIntVector { m_NumItems = 10u, m_BitSize = 1, m_Data = new byte[2] };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.m_VertexCount = 4;
            m.m_CompressedMesh!.m_Normals = new PackedFloatVector { m_NumItems = 8u, m_BitSize = 8, m_Range = 1f, m_Data = new byte[8] };
            m.m_CompressedMesh.m_NormalSigns = new PackedIntVector { m_NumItems = 8u, m_BitSize = 0 };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.m_VertexCount = 4;
            m.m_CompressedMesh!.m_Tangents = new PackedFloatVector { m_NumItems = 20u, m_BitSize = 0 };
            m.m_CompressedMesh.m_TangentSigns = new PackedIntVector { m_NumItems = 20u, m_BitSize = 1, m_Data = new byte[4] };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.m_VertexCount = 4;
            m.m_CompressedMesh!.m_Tangents = new PackedFloatVector { m_NumItems = 8u, m_BitSize = 8, m_Range = 1f, m_Data = new byte[8] };
            m.m_CompressedMesh.m_TangentSigns = new PackedIntVector { m_NumItems = 12u, m_BitSize = 0 };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.version = new[] { 4, 7, 0, 0 };
            m.m_VertexCount = 4;
            m.m_BoneNameHashes = new uint[2];
            m.m_CompressedMesh!.m_BindPoses = new PackedFloatVector { m_NumItems = 160u, m_BitSize = 0 };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.version = new[] { 5, 6, 0, 0 };
            m.m_VertexCount = 4;
            m.m_CompressedMesh!.m_FloatColors = new PackedFloatVector { m_NumItems = 32u, m_BitSize = 0 };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.m_VertexCount = 4;
            m.m_CompressedMesh!.m_Weights = new PackedIntVector { m_NumItems = 32u, m_BitSize = 0 };
            m.m_CompressedMesh.m_BoneIndices = new PackedIntVector { m_NumItems = 32u, m_BitSize = 1, m_Data = new byte[4] };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.m_VertexCount = 4;
            m.m_CompressedMesh!.m_Weights = new PackedIntVector { m_NumItems = 4u, m_BitSize = 8, m_Data = new byte[4] };
            m.m_CompressedMesh.m_BoneIndices = new PackedIntVector { m_NumItems = 12u, m_BitSize = 0 };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.m_CompressedMesh!.m_Triangles = new PackedIntVector { m_NumItems = 10_000_000u, m_BitSize = 0 };
        });

        AssertMeshDecompressThrows(m =>
        {
            m.version = new[] { 4, 7, 0, 0 };
            m.m_VertexCount = 4;
            m.m_CompressedMesh!.m_Colors = new PackedIntVector { m_NumItems = 16u, m_BitSize = 0 };
        });
    }

    [Fact]
    public void LargeMeshOverOneMillionVertices_StridedReadWidenAabbAndSimplifierSucceed()
    {
        const int triangleCount = 333_336;
        const int vertexCount = triangleCount * 3; // 1,000,008 unique vertices
        const int subMeshCount = 3;
        const int trisPerSubMesh = triangleCount / subMeshCount;

        var rawVertexBytes = new byte[vertexCount * 12];
        var rawSpan = MemoryMarshal.Cast<byte, float>(rawVertexBytes);
        var indices = new List<uint>(vertexCount);
        var subMeshIndexCounts = new int[subMeshCount];
        for (int s = 0; s < subMeshCount; s++)
        {
            subMeshIndexCounts[s] = trisPerSubMesh * 3;
        }

        const int gridX = 70;
        const int gridY = 70;
        for (int t = 0; t < triangleCount; t++)
        {
            int gx = t % gridX;
            int gy = (t / gridX) % gridY;
            int gz = t / (gridX * gridY);
            float x = gx * 2.0f;
            float y = gy * 2.0f;
            float z = gz * 2.0f;

            int vBase = t * 3;
            int fBase = vBase * 3;
            rawSpan[fBase] = x;
            rawSpan[fBase + 1] = y;
            rawSpan[fBase + 2] = z;

            rawSpan[fBase + 3] = x + 4.5f;
            rawSpan[fBase + 4] = y;
            rawSpan[fBase + 5] = z;

            rawSpan[fBase + 6] = x;
            rawSpan[fBase + 7] = y + 4.5f;
            rawSpan[fBase + 8] = z;

            indices.Add((uint)vBase);
            indices.Add((uint)(vBase + 1));
            indices.Add((uint)(vBase + 2));
        }

        float[] positions = MeshHelper.ReadStridedFloatArray(
            rawVertexBytes, vertexCount, baseOffset: 0, streamStride: 12, dimension: 3, MeshHelper.VertexFormat.Float, bigEndian: false);
        Assert.Equal(vertexCount * 3, positions.Length);

        var scalarPositions = new float[positions.Length];
        GeometrySimdKernels.ReadStridedFloatArray(
            rawVertexBytes, vertexCount, 0, 12, 3, MeshHelper.VertexFormat.Float, bigEndian: false, scalarPositions, forceScalar: true);
        Assert.Equal(scalarPositions[0], positions[0]);
        Assert.Equal(scalarPositions[positions.Length / 2], positions[positions.Length / 2]);
        Assert.Equal(scalarPositions[^1], positions[^1]);

        var packedU16 = new ushort[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            packedU16[i] = (ushort)(i & 0xFFFF);
        }
        var widenedSimd = new uint[vertexCount];
        var widenedScalar = new uint[vertexCount];
        GeometrySimdKernels.WidenUInt16ToUInt32(packedU16, widenedSimd, forceScalar: false);
        GeometrySimdKernels.WidenUInt16ToUInt32(packedU16, widenedScalar, forceScalar: true);
        Assert.Equal(widenedScalar[0], widenedSimd[0]);
        Assert.Equal(widenedScalar[vertexCount / 2], widenedSimd[vertexCount / 2]);
        Assert.Equal(widenedScalar[^1], widenedSimd[^1]);

        GeometrySimdKernels.ComputeAabb(positions, out var minSimd, out var maxSimd, forceScalar: false);
        GeometrySimdKernels.ComputeAabb(positions, out var minScalar, out var maxScalar, forceScalar: true);
        AssertVec3BitExact(minScalar, minSimd);
        AssertVec3BitExact(maxScalar, maxSimd);

        var otkVertices = new OtkVec3[vertexCount];
        MemoryMarshal.Cast<float, OtkVec3>(positions).CopyTo(otkVertices);
        var minOtk = new OtkVec3(minSimd.X, minSimd.Y, minSimd.Z);
        var maxOtk = new OtkVec3(maxSimd.X, maxSimd.Y, maxSimd.Z);

        var simplified = PreviewMeshSimplifier.Build(otkVertices, indices, minOtk, maxOtk, densityPercent: 15f, subMeshIndexCounts);
        Assert.NotEmpty(simplified.Vertices);
        Assert.NotEmpty(simplified.Indices);
        Assert.Equal(0, simplified.Indices.Length % 3);
        Assert.True(simplified.Vertices.Length < vertexCount);
        Assert.NotNull(simplified.SubMeshIndexCounts);
        Assert.Equal(subMeshCount, simplified.SubMeshIndexCounts!.Length);
        Assert.Equal(simplified.Indices.Length, simplified.SubMeshIndexCounts.Sum());
        Assert.All(simplified.SubMeshIndexCounts, count => Assert.True(count > 0 && count % 3 == 0));

        for (int i = 0; i < simplified.Vertices.Length; i++)
        {
            var v = simplified.Vertices[i];
            Assert.True(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z));
            Assert.InRange(v.X, minOtk.X - 1e-4f, maxOtk.X + 1e-4f);
            Assert.InRange(v.Y, minOtk.Y - 1e-4f, maxOtk.Y + 1e-4f);
            Assert.InRange(v.Z, minOtk.Z - 1e-4f, maxOtk.Z + 1e-4f);
        }
    }

    [Fact]
    public void MeshPreviewGeometryCacheSerializer_RoundTripsWireFormatAndRejectsCorruptLengths()
    {
        var original = new MeshPreviewGeometryCache
        {
            ModelMatrix = new OtkMatrix4(
                1f, 2f, 3f, 4f,
                5f, 6f, 7f, 8f,
                9f, 10f, 11f, 12f,
                13f, 14f, 15f, 16f),
            Vertices = new[] { new OtkVec3(1f, 2f, 3f), new OtkVec3(-4.5f, 5.25f, 6.75f), new OtkVec3(7f, -8f, 9f) },
            Indices = new[] { 0, 1, 2 },
            Normals = new[] { new OtkVec3(0f, 1f, 0f), new OtkVec3(0f, 0f, 1f), new OtkVec3(1f, 0f, 0f) },
            CalculatedNormals = new[] { new OtkVec3(0f, 0f, 1f), new OtkVec3(0f, 0f, 1f), new OtkVec3(0f, 0f, 1f) },
            Colors = new[] { new OtkVec4(1f, 0.5f, 0.25f, 1f), new OtkVec4(0f, 1f, 0f, 0.5f), new OtkVec4(0.2f, 0.4f, 0.8f, 1f) },
            Uvs = new[] { new OtkVec2(0f, 0f), new OtkVec2(1f, 0f), new OtkVec2(0f, 1f) },
            SubMeshIndexCounts = new[] { 3 }
        };

        byte[] payload = MeshPreviewGeometryCacheSerializer.Serialize(original);
        Assert.Equal(0x41534d50, BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4)));
        Assert.Equal(MeshPreviewGeometryCache.AlgorithmVersion, BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4, 4)));

        var decoded = MeshPreviewGeometryCacheSerializer.Deserialize(payload);
        Assert.Equal(original.ModelMatrix, decoded.ModelMatrix);
        Assert.Equal(original.Vertices, decoded.Vertices);
        Assert.Equal(original.Indices, decoded.Indices);
        Assert.Equal(original.Normals, decoded.Normals);
        Assert.Equal(original.CalculatedNormals, decoded.CalculatedNormals);
        Assert.Equal(original.Colors, decoded.Colors);
        Assert.Equal(original.Uvs, decoded.Uvs);
        Assert.Equal(original.SubMeshIndexCounts, decoded.SubMeshIndexCounts);

        // Null optional arrays and empty required arrays roundtrip accurately.
        var minimal = new MeshPreviewGeometryCache
        {
            ModelMatrix = OtkMatrix4.Identity,
            Vertices = Array.Empty<OtkVec3>(),
            Indices = Array.Empty<int>(),
            Colors = Array.Empty<OtkVec4>()
        };
        var minimalDecoded = MeshPreviewGeometryCacheSerializer.Deserialize(MeshPreviewGeometryCacheSerializer.Serialize(minimal));
        Assert.Empty(minimalDecoded.Vertices);
        Assert.Empty(minimalDecoded.Indices);
        Assert.Empty(minimalDecoded.Colors);
        Assert.Null(minimalDecoded.Normals);
        Assert.Null(minimalDecoded.CalculatedNormals);
        Assert.Null(minimalDecoded.Uvs);
        Assert.Null(minimalDecoded.SubMeshIndexCounts);

        // Corrupt magic, version, and truncation.
        var badMagic = (byte[])payload.Clone();
        badMagic[0] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => MeshPreviewGeometryCacheSerializer.Deserialize(badMagic));

        var badVersion = (byte[])payload.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(badVersion.AsSpan(4, 4), MeshPreviewGeometryCache.AlgorithmVersion + 1);
        Assert.Throws<InvalidDataException>(() => MeshPreviewGeometryCacheSerializer.Deserialize(badVersion));

        Assert.Throws<InvalidDataException>(() => MeshPreviewGeometryCacheSerializer.Deserialize(payload.AsSpan(0, 20).ToArray()));

        // Negative, oversized, and overflowed lengths are rejected before allocating.
        const int verticesLengthOffset = 8 + 16 * 4;
        byte[] headerWithLength = new byte[verticesLengthOffset + 4];
        Array.Copy(payload, headerWithLength, verticesLengthOffset);

        foreach (int corruptLength in new[] { -1, -2, int.MaxValue, 0x4000_0000 })
        {
            BinaryPrimitives.WriteInt32LittleEndian(headerWithLength.AsSpan(verticesLengthOffset, 4), corruptLength);
            Assert.Throws<InvalidDataException>(() => MeshPreviewGeometryCacheSerializer.Deserialize(headerWithLength));
        }

        // Nullable field (Normals) rejects negative values other than -1.
        byte[] nullableCorrupt = MeshPreviewGeometryCacheSerializer.Serialize(minimal);
        int normalsLengthOffset = verticesLengthOffset + 4 + 4;
        BinaryPrimitives.WriteInt32LittleEndian(nullableCorrupt.AsSpan(normalsLengthOffset, 4), -2);
        Assert.Throws<InvalidDataException>(() => MeshPreviewGeometryCacheSerializer.Deserialize(nullableCorrupt));
    }

    [Fact]
    public void Scene3DFlatTransformSolver_DirtyFlagsInvalidateOnlyMutatedSubtree()
    {
        var sf = CreateSyntheticSerializedFile("hierarchy.assets");
        long nextId = 1;

        var (rootGo, rootTr) = CreateNode(sf, ref nextId, "Root", null, new ASVec3(0f, 1f, 0f), new ASQuat(0f, 0f, 0f, 1f), new ASVec3(1f, 1f, 1f), true);
        var (branchAGo, branchATr) = CreateNode(sf, ref nextId, "BranchA", rootTr, new ASVec3(2f, 0f, 0f), new ASQuat(0f, 0f, 0f, 1f), new ASVec3(1f, 1f, 1f), true);
        var (a1Go, a1Tr) = CreateNode(sf, ref nextId, "A1", branchATr, new ASVec3(0f, 2f, 0f), new ASQuat(0f, 0f, 0.38268343f, 0.9238795f), new ASVec3(1.5f, 1.5f, 1.5f), true);
        var (a2Go, a2Tr) = CreateNode(sf, ref nextId, "A2", a1Tr, new ASVec3(3f, 0f, 0f), new ASQuat(0f, 0f, 0f, 1f), new ASVec3(1f, 1f, 1f), true);
        var (a3Go, a3Tr) = CreateNode(sf, ref nextId, "A3", a2Tr, new ASVec3(0f, 0f, 4f), new ASQuat(0f, 0.70710677f, 0f, 0.70710677f), new ASVec3(2f, 1f, 0.5f), true);
        var (a1bGo, a1bTr) = CreateNode(sf, ref nextId, "A1b", branchATr, new ASVec3(-1f, 0f, 1f), new ASQuat(0f, 0f, 0f, 1f), new ASVec3(1f, 1f, 1f), true);

        var (branchBGo, branchBTr) = CreateNode(sf, ref nextId, "BranchB", rootTr, new ASVec3(-5f, 0f, 0f), new ASQuat(0f, 0f, 0f, 1f), new ASVec3(1f, 1f, 1f), true);
        var (b1Go, b1Tr) = CreateNode(sf, ref nextId, "B1", branchBTr, new ASVec3(0f, -2f, 0f), new ASQuat(0f, 0f, 0f, 1f), new ASVec3(1f, 1f, 1f), true);
        var (b2Go, b2Tr) = CreateNode(sf, ref nextId, "B2", b1Tr, new ASVec3(1f, 1f, 1f), new ASQuat(0f, 0f, 0f, 1f), new ASVec3(1f, 1f, 1f), true);
        var (b3Go, b3Tr) = CreateNode(sf, ref nextId, "B3", b2Tr, new ASVec3(0f, 0f, -3f), new ASQuat(0f, 0f, 0f, 1f), new ASVec3(1f, 1f, 1f), true);

        var allNodes = new[]
        {
            (rootGo, rootTr), (branchAGo, branchATr), (a1Go, a1Tr), (a2Go, a2Tr), (a3Go, a3Tr), (a1bGo, a1bTr),
            (branchBGo, branchBTr), (b1Go, b1Tr), (b2Go, b2Tr), (b3Go, b3Tr)
        };

        var solver = new Scene3DFlatTransformSolver(16);
        foreach (var (go, tr) in allNodes)
        {
            _ = solver.ResolveWorldMatrixLH(tr);
            _ = solver.ResolveEffectiveActive(go, tr);
        }

        // Identical UpdateLocalTransform does not invalidate anything.
        int noOp = solver.UpdateLocalTransform(branchATr, branchATr.m_LocalPosition, branchATr.m_LocalRotation, branchATr.m_LocalScale);
        Assert.Equal(0, noOp);
        Assert.Equal(0, solver.DirtyInvalidationCount);

        // Mutate BranchA: must invalidate only BranchA's 5-node subtree.
        int invalidatedA = solver.UpdateLocalTransform(
            branchATr,
            new ASVec3(7f, -3f, 2f),
            new ASQuat(0.1f, 0.2f, 0.3f, 0.92736185f),
            new ASVec3(2f, 0.5f, 1.25f));
        Assert.Equal(5, invalidatedA);
        Assert.Equal(5, solver.LastInvalidatedSubtreeSize);
        Assert.Equal(1, solver.DirtyInvalidationCount);

        const byte flagWorldResolved = 1 << 0;
        const byte flagActiveResolved = 1 << 1;
        Assert.True((GetSolverNodeFlags(solver, rootTr) & flagWorldResolved) != 0);
        foreach (var tr in new[] { branchBTr, b1Tr, b2Tr, b3Tr })
        {
            Assert.True((GetSolverNodeFlags(solver, tr) & flagWorldResolved) != 0);
        }
        foreach (var tr in new[] { branchATr, a1Tr, a2Tr, a3Tr, a1bTr })
        {
            Assert.True((GetSolverNodeFlags(solver, tr) & flagWorldResolved) == 0);
        }

        // Re-resolved descendants must match a fresh solver bit-for-bit.
        var freshSolver = new Scene3DFlatTransformSolver(16);
        foreach (var (_, tr) in allNodes)
        {
            var updated = solver.ResolveWorldMatrixLH(tr);
            var expected = freshSolver.ResolveWorldMatrixLH(tr);
            AssertMatrixBitExact(expected, updated);
        }

        // MarkTransformDirty on inner node A1 invalidates only A1 -> A2 -> A3 (3 nodes).
        int invalidatedA1 = solver.MarkTransformDirty(a1Tr);
        Assert.Equal(3, invalidatedA1);
        Assert.Equal(3, solver.LastInvalidatedSubtreeSize);
        Assert.True((GetSolverNodeFlags(solver, branchATr) & flagWorldResolved) != 0);
        Assert.True((GetSolverNodeFlags(solver, a1bTr) & flagWorldResolved) != 0);
        Assert.True((GetSolverNodeFlags(solver, a1Tr) & flagWorldResolved) == 0);

        // MarkActiveDirty on BranchB invalidates only BranchB's 4-node subtree.
        branchBGo.m_IsActive = false;
        int invalidatedActive = solver.MarkActiveDirty(branchBTr);
        Assert.Equal(4, invalidatedActive);
        Assert.Equal(4, solver.LastInvalidatedSubtreeSize);
        Assert.True((GetSolverNodeFlags(solver, a3Tr) & flagActiveResolved) != 0);
        Assert.True((GetSolverNodeFlags(solver, b3Tr) & flagActiveResolved) == 0);
        Assert.False(solver.ResolveEffectiveActive(b3Go, b3Tr));
        Assert.True(solver.ResolveEffectiveActive(a3Go, a3Tr));
    }

    [Fact]
    public void Scene3DGpuSkinningBufferSet_256BonesSixWeights_SimdParityAndMotionTransitions()
    {
        const int boneCount = 256;
        const int vertexCount = 64;
        const int weightsPerVertex = 6;

        var rng = new Random(512);
        var restPos = new float[vertexCount * 3];
        var restNorm = new float[vertexCount * 3];
        var restTang = new float[vertexCount * 4];
        var variableInfluences = new ReadOnlyMemory<(int BoneIndex, float Weight)>[vertexCount];

        for (int v = 0; v < vertexCount; v++)
        {
            restPos[v * 3] = (float)(rng.NextDouble() * 4.0 - 2.0);
            restPos[v * 3 + 1] = (float)(rng.NextDouble() * 4.0 - 2.0);
            restPos[v * 3 + 2] = (float)(rng.NextDouble() * 4.0 - 2.0);

            var n = NVector3.Normalize(new NVector3(
                (float)(rng.NextDouble() * 2.0 - 1.0),
                (float)(rng.NextDouble() * 2.0 - 1.0),
                (float)(rng.NextDouble() * 2.0 - 1.0) + 0.1f));
            restNorm[v * 3] = n.X;
            restNorm[v * 3 + 1] = n.Y;
            restNorm[v * 3 + 2] = n.Z;

            var t = NVector3.Normalize(new NVector3(
                (float)(rng.NextDouble() * 2.0 - 1.0),
                (float)(rng.NextDouble() * 2.0 - 1.0),
                (float)(rng.NextDouble() * 2.0 - 1.0) + 0.1f));
            restTang[v * 4] = t.X;
            restTang[v * 4 + 1] = t.Y;
            restTang[v * 4 + 2] = t.Z;
            restTang[v * 4 + 3] = (v & 1) == 0 ? 1f : -1f;

            var infs = new (int, float)[weightsPerVertex];
            for (int w = 0; w < weightsPerVertex; w++)
            {
                infs[w] = ((v * 7 + w * 43) % boneCount, (float)(rng.NextDouble() + 0.2));
            }
            variableInfluences[v] = infs;
        }

        var table = Scene3DGpuSkinningWeightTable.FromVariableInfluences(variableInfluences);
        Assert.Equal(weightsPerVertex, table.MaxInfluencesPerVertex);
        Assert.True(table.HasMoreThanFourWeights);

        var pose1 = BuildBonePoseArray(boneCount, phaseOffset: 0.1f, translationOffset: 1.0f);
        var pose2 = BuildBonePoseArray(boneCount, phaseOffset: 0.8f, translationOffset: 3.5f);

        using var simdSet = new Scene3DGpuSkinningBufferSet(table, restPos, restNorm, restTang, boneCount);
        using var scalarSet = new Scene3DGpuSkinningBufferSet(table, restPos, restNorm, restTang, boneCount);
        using var mockDevice = new CountingMockPreviewDevice();
        simdSet.AttachDevice(mockDevice);

        var simdPos = new float[vertexCount * 3];
        var simdNorm = new float[vertexCount * 3];
        var simdTang = new float[vertexCount * 4];
        var scalarPos = new float[vertexCount * 3];
        var scalarNorm = new float[vertexCount * 3];
        var scalarTang = new float[vertexCount * 4];

        // Frame 1: move (resetHistory = true) -> PreviousPosition == Frame1.Position.
        simdSet.EvaluateAndUpload(pose1, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, simdPos, simdNorm, simdTang, resetHistory: true, forceScalar: false);
        scalarSet.EvaluateAndUpload(pose1, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, scalarPos, scalarNorm, scalarTang, resetHistory: true, forceScalar: true);

        AssertFloatArraysClose(scalarPos, simdPos, 1e-4f);
        AssertFloatArraysClose(scalarNorm, simdNorm, 1e-4f);
        AssertFloatArraysClose(scalarTang, simdTang, 1e-4f);

        var frame1Positions = new NVector3[vertexCount];
        for (int v = 0; v < vertexCount; v++)
        {
            var d = simdSet.DeformedVertices[v];
            frame1Positions[v] = d.Position;
            Assert.Equal(d.Position, d.PreviousPosition);
            Assert.Equal((v & 1) == 0 ? 1f : -1f, simdTang[v * 4 + 3]);
        }

        // Frame 2: move -> PreviousPosition == Frame1.Position, non-zero velocity.
        simdSet.EvaluateAndUpload(pose2, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, simdPos, simdNorm, simdTang, resetHistory: false, forceScalar: false);
        scalarSet.EvaluateAndUpload(pose2, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, scalarPos, scalarNorm, scalarTang, resetHistory: false, forceScalar: true);

        AssertFloatArraysClose(scalarPos, simdPos, 1e-4f);
        AssertFloatArraysClose(scalarNorm, simdNorm, 1e-4f);
        AssertFloatArraysClose(scalarTang, simdTang, 1e-4f);

        var frame2Positions = new NVector3[vertexCount];
        var frame2Normals = (float[])simdNorm.Clone();
        var frame2Tangents = (float[])simdTang.Clone();
        bool anyMoved = false;
        for (int v = 0; v < vertexCount; v++)
        {
            var d = simdSet.DeformedVertices[v];
            frame2Positions[v] = d.Position;
            Assert.Equal(frame1Positions[v], d.PreviousPosition);
            if (NVector3.DistanceSquared(d.Position, d.PreviousPosition) > 1e-4f)
            {
                anyMoved = true;
            }
        }
        Assert.True(anyMoved);

        // Frame 3: stationary -> PreviousPosition transitions to Frame2.Position (zero velocity).
        simdSet.EvaluateAndUpload(pose2, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, simdPos, simdNorm, simdTang, resetHistory: false, forceScalar: false);
        for (int v = 0; v < vertexCount; v++)
        {
            var d = simdSet.DeformedVertices[v];
            Assert.Equal(frame2Positions[v], d.Position);
            Assert.Equal(frame2Positions[v], d.PreviousPosition);
        }

        // Frame 4: stationary skip path preserves PreviousPosition == Frame2, skips GPU uploads, and populates outputs.
        int uploadsBeforeSkip = mockDevice.UpdatedBuffers;
        Array.Fill(simdPos, -999f);
        Array.Fill(simdNorm, -999f);
        Array.Fill(simdTang, -999f);
        simdSet.EvaluateAndUpload(pose2, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, simdPos, simdNorm, simdTang, resetHistory: false, forceScalar: false);
        Assert.Equal(uploadsBeforeSkip, mockDevice.UpdatedBuffers);
        for (int v = 0; v < vertexCount; v++)
        {
            var d = simdSet.DeformedVertices[v];
            Assert.Equal(frame2Positions[v], d.PreviousPosition);
            Assert.Equal(frame2Positions[v].X, simdPos[v * 3]);
            Assert.Equal(frame2Positions[v].Y, simdPos[v * 3 + 1]);
            Assert.Equal(frame2Positions[v].Z, simdPos[v * 3 + 2]);
            Assert.Equal(frame2Normals[v * 3], simdNorm[v * 3]);
            Assert.Equal(frame2Tangents[v * 4 + 3], simdTang[v * 4 + 3]);
        }
    }

    [Fact]
    public void Scene3DBlendShapes_250Channels_EdgeCasesSimdParityAndSoaFootprint()
    {
        const int channelCount = 250;
        const int vertexCount = 512;
        var mesh = CreateBlendShapeMesh(channelCount, vertexCount);

        var bs = Scene3DBlendShapes.Create(mesh);
        Assert.NotNull(bs);
        Assert.Equal(channelCount, bs!.ChannelCount);
        Assert.True(bs.EstimateMemoryBytes() > 0L);

        // Zero-work short-circuit on channels without a zero-frame delta vs ZeroFrame on channel 0.
        var basePos = new float[vertexCount * 3];
        var baseNorm = new float[vertexCount * 3];
        var baseTang = new float[vertexCount * 4];
        for (int v = 0; v < vertexCount; v++)
        {
            basePos[v * 3] = v * 0.01f;
            baseNorm[v * 3 + 2] = 1f;
            baseTang[v * 4] = 1f;
            baseTang[v * 4 + 3] = (v & 1) == 0 ? 1f : -1f;
        }

        var zeroWeights = new float[channelCount];
        var posZero = (float[])basePos.Clone();
        var normZero = (float[])baseNorm.Clone();
        var tangZero = (float[])baseTang.Clone();
        bs.ApplyWeights(zeroWeights, posZero, normZero, tangZero, reorthogonalizeTangents: true, forceScalar: false);
        // Channel 0 has an explicit ZeroFrame delta on vertex 0 (+0.5 Y).
        Assert.Equal(0.5f, posZero[1], precision: 5);
        // Unrelated vertices remain completely untouched.
        Assert.Equal(basePos[10 * 3], posZero[10 * 3]);
        Assert.Equal(basePos[10 * 3 + 1], posZero[10 * 3 + 1]);

        // Test negative weight, >100 weight, NaN/Infinity weight safety, and SIMD vs scalar parity.
        var testWeights = new float[channelCount];
        testWeights[1] = -35f;
        testWeights[2] = 135f;
        testWeights[3] = float.NaN;
        testWeights[4] = float.PositiveInfinity;
        testWeights[5] = float.NegativeInfinity;
        for (int c = 6; c < channelCount; c += 5)
        {
            testWeights[c] = (c % 100) + 12.5f;
        }

        var posSimd = (float[])basePos.Clone();
        var normSimd = (float[])baseNorm.Clone();
        var tangSimd = (float[])baseTang.Clone();
        var posScalar = (float[])basePos.Clone();
        var normScalar = (float[])baseNorm.Clone();
        var tangScalar = (float[])baseTang.Clone();

        bs.ApplyWeights(testWeights, posSimd, normSimd, tangSimd, reorthogonalizeTangents: true, forceScalar: false);
        bs.ApplyWeights(testWeights, posScalar, normScalar, tangScalar, reorthogonalizeTangents: true, forceScalar: true);

        AssertFloatArraysClose(posScalar, posSimd, 1e-5f);
        AssertFloatArraysClose(normScalar, normSimd, 1e-5f);
        AssertFloatArraysClose(tangScalar, tangSimd, 1e-5f);
        Assert.All(posSimd, f => Assert.True(float.IsFinite(f)));
        for (int v = 0; v < vertexCount; v++)
        {
            float expectedSign = (v & 1) == 0 ? 1f : -1f;
            Assert.Equal(expectedSign, tangSimd[v * 4 + 3]);
        }

        // Short normals buffer bounds safety.
        var posShort = (float[])basePos.Clone();
        var shortNorm = new float[2 * 3];
        var tangShort = (float[])baseTang.Clone();
        bs.ApplyWeights(testWeights, posShort, shortNorm, tangShort, reorthogonalizeTangents: true, forceScalar: false);
        Assert.All(posShort, f => Assert.True(float.IsFinite(f)));

        // ReorthogonalizeTangents SIMD vs scalar parity on float[] and Vector3/Vector4[] overloads across tail counts.
        foreach (int count in new[] { 1, 3, 4, 7, 8, 9, 17, 65 })
        {
            var rnSimd = new float[count * 3];
            var rtSimd = new float[count * 4];
            var vNormSimd = new OtkVec3[count];
            var vTangSimd = new OtkVec4[count];

            for (int v = 0; v < count; v++)
            {
                float nx = 0.2f * ((v % 5) - 2);
                float ny = 0.3f * ((v % 3) - 1) + 0.5f;
                float nz = 0.8f;
                float tx = 0.9f;
                float ty = 0.4f * ((v % 4) - 1.5f);
                float tz = -0.3f;
                float tw = v switch
                {
                    0 => -2.5f,
                    1 => 0.75f,
                    2 => float.NaN,
                    3 => float.NegativeInfinity,
                    _ => (v & 1) == 0 ? 1f : -1f
                };

                rnSimd[v * 3] = nx;
                rnSimd[v * 3 + 1] = ny;
                rnSimd[v * 3 + 2] = nz;
                rtSimd[v * 4] = tx;
                rtSimd[v * 4 + 1] = ty;
                rtSimd[v * 4 + 2] = tz;
                rtSimd[v * 4 + 3] = tw;

                vNormSimd[v] = new OtkVec3(nx, ny, nz);
                vTangSimd[v] = new OtkVec4(tx, ty, tz, tw);
            }

            if (count >= 9)
            {
                // Exercise zero-length normal and parallel-tangent fallbacks.
                rnSimd[5 * 3] = 0f;
                rnSimd[5 * 3 + 1] = 0f;
                rnSimd[5 * 3 + 2] = 0f;
                vNormSimd[5] = OtkVec3.Zero;

                rtSimd[6 * 4] = rnSimd[6 * 3];
                rtSimd[6 * 4 + 1] = rnSimd[6 * 3 + 1];
                rtSimd[6 * 4 + 2] = rnSimd[6 * 3 + 2];
                vTangSimd[6] = new OtkVec4(vNormSimd[6], -1f);
            }

            var rnScalar = (float[])rnSimd.Clone();
            var rtScalar = (float[])rtSimd.Clone();
            Scene3DBlendShapes.ReorthogonalizeTangents(rnSimd, rtSimd, count, forceScalar: false);
            Scene3DBlendShapes.ReorthogonalizeTangents(rnScalar, rtScalar, count, forceScalar: true);
            AssertFloatArraysClose(rnScalar, rnSimd, 1e-5f);
            AssertFloatArraysClose(rtScalar, rtSimd, 1e-5f);

            var vNormScalar = (OtkVec3[])vNormSimd.Clone();
            var vTangScalar = (OtkVec4[])vTangSimd.Clone();
            Scene3DBlendShapes.ReorthogonalizeTangents(vNormSimd, vTangSimd, forceScalar: false);
            Scene3DBlendShapes.ReorthogonalizeTangents(vNormScalar, vTangScalar, forceScalar: true);
            for (int v = 0; v < count; v++)
            {
                Assert.InRange(MathF.Abs(vNormScalar[v].X - vNormSimd[v].X), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(vNormScalar[v].Y - vNormSimd[v].Y), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(vNormScalar[v].Z - vNormSimd[v].Z), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(vTangScalar[v].X - vTangSimd[v].X), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(vTangScalar[v].Y - vTangSimd[v].Y), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(vTangScalar[v].Z - vTangSimd[v].Z), 0f, 1e-5f);
                Assert.Equal(vTangScalar[v].W, vTangSimd[v].W);
            }
        }
    }

    [Fact]
    public void ComputeNormalMatrix_SmallAnisotropicScaleAndShear_MatchesInverseTranspose()
    {
        var aniso = new OtkMatrix4(
            0.003f, 0f, 0f, 0f,
            0f, 0.002f, 0f, 0f,
            0f, 0f, 0.002f, 0f,
            1f, 2f, 3f, 1f);
        var anisoNormal = InvokeComputeNormalMatrix(aniso);
        Assert.InRange(MathF.Abs(anisoNormal.M11 - (1f / 0.003f)), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(anisoNormal.M22 - (1f / 0.002f)), 0f, 1e-2f);
        Assert.InRange(MathF.Abs(anisoNormal.M33 - (1f / 0.002f)), 0f, 1e-2f);
        AssertMatrix3InverseTransposeProductIdentity(aniso, anisoNormal, 1e-4f);

        var shear = new OtkMatrix4(
            0.01f, 0.005f, 0f, 0f,
            0.002f, 0.02f, 0.004f, 0f,
            0f, 0.003f, 0.015f, 0f,
            -5f, 1f, 4f, 1f);
        var shearNormal = InvokeComputeNormalMatrix(shear);
        AssertMatrix3InverseTransposeProductIdentity(shear, shearNormal, 1e-4f);

        var normal = OtkVec3.Normalize(new OtkVec3(1f, 2f, -1f));
        var tangent = OtkVec3.Normalize(OtkVec3.Cross(normal, OtkVec3.UnitX));
        var upper = new OtkMatrix3(shear);
        var transformedNormal = OtkVec3.Normalize(normal * shearNormal);
        var transformedTangent = OtkVec3.Normalize(tangent * upper);
        Assert.InRange(MathF.Abs(OtkVec3.Dot(transformedNormal, transformedTangent)), 0f, 1e-4f);

        var rot = OtkMatrix4.CreateFromAxisAngle(OtkVec3.Normalize(new OtkVec3(1f, 2f, 3f)), 0.7f);
        var scaledRot = OtkMatrix4.CreateScale(2.5f) * rot;
        var scaledRotNormal = InvokeComputeNormalMatrix(scaledRot);
        AssertMatrix3InverseTransposeProductIdentity(scaledRot, scaledRotNormal, 1e-4f);
    }

    [Fact]
    public void StreamedCurveEvaluator_SingleCurveEvaluator_MatchesBinarySearchBitExact()
    {
        const int keyCount = 200;
        var keys = new HumanoidMuscleDecoder.StreamedCurveEvaluator.Key[keyCount];
        var frames = new List<(float Time, (int Idx, float C0, float C1, float C2, float C3)[] Keys)>(keyCount + 2)
        {
            (-3.4028235e38f, new[] { (0, 0f, 0f, 0f, 0f) })
        };

        for (int i = 0; i < keyCount; i++)
        {
            float t = i * 0.05f;
            bool stepped = (i % 5) == 0;
            float c0 = stepped ? 0f : -0.4f + (i % 7) * 0.1f;
            float c1 = stepped ? 0f : 0.8f - (i % 3) * 0.3f;
            float c2 = stepped ? 0f : 0.5f;
            float c3 = MathF.Sin(i * 0.17f);
            keys[i] = new HumanoidMuscleDecoder.StreamedCurveEvaluator.Key(t, c0, c1, c2, c3);
            frames.Add((t, new[] { (0, c0, c1, c2, c3) }));
        }
        frames.Add((float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, keys[^1].Value) }));

        var clip = new StreamedClip
        {
            curveCount = 1,
            data = BuildStreamedClipData(frames.ToArray())
        };
        var streamedEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(clip);
        Assert.True(streamedEval.TryGetCurveKeys(0, out var decodedKeys));
        Assert.Equal(keyCount, decodedKeys.Count);

        var single = new HumanoidMuscleDecoder.StreamedCurveEvaluator.SingleCurveEvaluator(decodedKeys.ToArray());
        var rng = new Random(101);
        float maxTime = keys[^1].Time;
        int explicitHint = 0;

        var probes = new List<float> { -10f, 0f, maxTime, maxTime + 10f };
        for (int i = 0; i < 400; i++)
        {
            probes.Add(i / 400f * maxTime);
        }
        for (int i = 399; i >= 0; i--)
        {
            probes.Add(i / 400f * maxTime);
        }
        for (int i = 0; i < 300; i++)
        {
            probes.Add((float)(rng.NextDouble() * (maxTime + 1.0) - 0.5));
        }

        foreach (float t in probes)
        {
            float expected = EvaluateStreamedReference(keys, t);
            float actualSingle = single.Evaluate(t);
            float actualHint = single.Evaluate(t, ref explicitHint);
            Assert.True(streamedEval.TryEvaluate(0, t, out float actualStreamed, out _));

            int expectedBits = BitConverter.SingleToInt32Bits(expected);
            Assert.Equal(expectedBits, BitConverter.SingleToInt32Bits(actualSingle));
            Assert.Equal(expectedBits, BitConverter.SingleToInt32Bits(actualHint));
            Assert.Equal(expectedBits, BitConverter.SingleToInt32Bits(actualStreamed));
        }
    }

    [Fact]
    public void AnimationTrackSet_IncrementalCursorsAndInvalidation_MatchBinarySearchBitExact()
    {
        const int boneCount = 16;
        const int keyCount = 128;
        var tracks = new AnimationTrackSet();
        var rng = new Random(808);

        for (int b = 0; b < boneCount; b++)
        {
            for (int k = 0; k < keyCount; k++)
            {
                float t = k * 0.04f;
                tracks.AddPosition(b, t, new OtkVec3(MathF.Sin(t + b), MathF.Cos(t * 0.7f), t * 0.5f - b));
                var rot = OtkQuat.FromAxisAngle(OtkVec3.Normalize(new OtkVec3(1f, b + 0.5f, 0.3f)), t * 0.8f);
                tracks.AddRotation(b, t, rot);
                tracks.AddScale(b, t, new OtkVec3(1f + t * 0.1f, 1f + MathF.Sin(t) * 0.2f, 1f));
            }
        }
        tracks.SortAll();

        float maxTime = (keyCount - 1) * 0.04f;
        var probes = new List<float> { -2f, 0f, maxTime, maxTime + 2f };
        for (int i = 0; i < 200; i++)
        {
            probes.Add(i / 200f * maxTime);
        }
        for (int i = 199; i >= 0; i--)
        {
            probes.Add(i / 200f * maxTime);
        }
        for (int i = 0; i < 200; i++)
        {
            probes.Add((float)(rng.NextDouble() * (maxTime + 1.0) - 0.5));
        }

        var posFallback = OtkVec3.Zero;
        var rotFallback = OtkQuat.Identity;
        var scaleFallback = OtkVec3.One;
        int posHint = 0, rotHint = 0, scaleHint = 0;

        foreach (float t in probes)
        {
            int bone = rng.Next(boneCount);
            var expectedPos = SampleVec3Reference(tracks.PosTracks[bone], t);
            var actualPos = tracks.SamplePosition(bone, t, posFallback);
            var actualPosHint = tracks.SamplePosition(bone, t, posFallback, ref posHint);
            AssertOtkVec3BitExact(expectedPos, actualPos);
            AssertOtkVec3BitExact(expectedPos, actualPosHint);

            var expectedRotNumeric = SampleQuatNumericReference(tracks.RotTracks[bone], t);
            var expectedRotOtk = SampleQuatReference(tracks.RotTracks[bone], t);
            var actualRot = tracks.SampleRotation(bone, t, rotFallback);
            var actualRotHint = tracks.SampleRotation(bone, t, rotFallback, ref rotHint);
            AssertOtkQuatBitExact(expectedRotNumeric, actualRot);
            AssertOtkQuatBitExact(expectedRotNumeric, actualRotHint);
            AssertOtkQuatClose(expectedRotOtk, actualRot, 1e-6f);

            var expectedScale = SampleVec3Reference(tracks.ScaleTracks[bone], t);
            var actualScale = tracks.SampleScale(bone, t, scaleFallback);
            var actualScaleHint = tracks.SampleScale(bone, t, scaleFallback, ref scaleHint);
            AssertOtkVec3BitExact(expectedScale, actualScale);
            AssertOtkVec3BitExact(expectedScale, actualScaleHint);
        }

        // Adding a new position keyframe must invalidate the dense cache immediately.
        float extendedTime = maxTime + 1.0f;
        var extendedVal = new OtkVec3(42f, -17f, 99f);
        tracks.AddPosition(0, extendedTime, extendedVal);
        AssertOtkVec3BitExact(extendedVal, tracks.SamplePosition(0, extendedTime, posFallback));

        // Out-of-order insertion invalidated dense cache; after SortAll it must match reference bit-exact.
        tracks.AddPosition(1, 0.02f, new OtkVec3(100f, 200f, 300f));
        tracks.SortAll();
        AssertOtkVec3BitExact(
            SampleVec3Reference(tracks.PosTracks[1], 0.02f),
            tracks.SamplePosition(1, 0.02f, posFallback));
    }

    [Fact]
    public void AnimationScalarTrack_WeightedBezierEdgeCases_MatchDoubleBisection()
    {
        var cases = new[]
        {
            (
                Name: "ZeroOutWeightFullInWeight",
                Left: MakeKeyframe(0f, 0f, 0f, 2f, weightedMode: 2, inWeight: 1f / 3f, outWeight: 0f),
                Right: MakeKeyframe(1f, 3f, -1.5f, 0f, weightedMode: 1, inWeight: 1f, outWeight: 1f / 3f)
            ),
            (
                Name: "SteepNearZeroOutWeight",
                Left: MakeKeyframe(0f, 0.5f, 0f, 1e6f, weightedMode: 2, inWeight: 1f / 3f, outWeight: 1e-5f),
                Right: MakeKeyframe(1f, 2.0f, 0.25f, 0f, weightedMode: 1, inWeight: 1f, outWeight: 1f / 3f)
            ),
            (
                Name: "AsymmetricWeighted",
                Left: MakeKeyframe(0.25f, -1f, 0f, 4f, weightedMode: 3, inWeight: 0.2f, outWeight: 0.1f),
                Right: MakeKeyframe(1.75f, 5f, -2f, 0f, weightedMode: 3, inWeight: 0.85f, outWeight: 0.3f)
            ),
            (
                Name: "WeightedOutOnly",
                Left: MakeKeyframe(0f, 1f, 0f, -3f, weightedMode: 2, inWeight: 1f / 3f, outWeight: 0.75f),
                Right: MakeKeyframe(2f, -2f, 1.5f, 0f, weightedMode: 0, inWeight: 1f / 3f, outWeight: 1f / 3f)
            ),
            (
                Name: "WeightedInOnly",
                Left: MakeKeyframe(0f, 0f, 0f, 1.5f, weightedMode: 0, inWeight: 1f / 3f, outWeight: 1f / 3f),
                Right: MakeKeyframe(2f, 4f, 6f, 0f, weightedMode: 1, inWeight: 0.05f, outWeight: 1f / 3f)
            )
        };

        var sampleFractions = new List<float> { 0f, 1e-5f, 1e-4f, 1e-3f, 0.01f, 0.5f, 0.99f, 0.999f, 0.9999f, 0.99999f, 1f };
        for (int i = 1; i < 200; i++)
        {
            sampleFractions.Add(i / 200f);
        }

        foreach (var tc in cases)
        {
            var track = new AnimationScalarTrack();
            track.SetKeyframes(new[] { tc.Left, tc.Right });
            float span = tc.Right.time - tc.Left.time;

            foreach (float frac in sampleFractions)
            {
                float t = tc.Left.time + frac * span;
                float actual = track.Sample(t);
                float expected = EvaluateWeightedBezierDoubleBisection(tc.Left, tc.Right, t);
                Assert.True(
                    MathF.Abs(actual - expected) <= 1e-5f,
                    $"Case {tc.Name} at frac={frac} (t={t}): expected {expected}, actual {actual}");
            }
        }

        // Infinity slope produces stepped constant segment.
        var steppedTrack = new AnimationScalarTrack();
        steppedTrack.SetKeyframes(new[]
        {
            MakeKeyframe(0f, 2.5f, 0f, float.PositiveInfinity, weightedMode: 0, 1f / 3f, 1f / 3f),
            MakeKeyframe(1f, 9.0f, 0f, 0f, weightedMode: 0, 1f / 3f, 1f / 3f)
        });
        Assert.Equal(2.5f, steppedTrack.Sample(0.5f));
        Assert.Equal(9.0f, steppedTrack.Sample(1.0f));
    }

    [Fact]
    public void HotPaths_ZeroAllocAfterWarmup()
    {
        // StreamedCurveEvaluator and SingleCurveEvaluator.
        var streamedClip = new StreamedClip
        {
            curveCount = 1,
            data = BuildStreamedClipData(
            [
                (-3.4028235e38f, new[] { (0, 0f, 0f, 0f, 0f) }),
                (0f, new[] { (0, 0.1f, -0.2f, 0.5f, 1f) }),
                (0.5f, new[] { (0, -0.1f, 0.2f, -0.5f, 1.2f) }),
                (1.0f, new[] { (0, 0f, 0f, 0f, 1.0f) }),
                (float.PositiveInfinity, new[] { (0, 0f, 0f, 0f, 1.0f) })
            ])
        };
        var streamedEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator(streamedClip);
        Assert.True(streamedEval.TryGetCurveKeys(0, out var streamedKeys));
        var singleEval = new HumanoidMuscleDecoder.StreamedCurveEvaluator.SingleCurveEvaluator(streamedKeys.ToArray());
        Assert.True(streamedEval.TryEvaluate(0, 0.25f, out _, out _));
        _ = singleEval.Evaluate(0.25f);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; i++)
        {
            float t = (i & 31) * 0.03f;
            _ = streamedEval.TryEvaluate(0, t, out _, out _);
            _ = singleEval.Evaluate(t);
        }
        long streamedAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, streamedAlloc);

        // AnimationTrackSet sampling.
        var trackSet = new AnimationTrackSet();
        for (int k = 0; k < 32; k++)
        {
            float t = k * 0.05f;
            trackSet.AddPosition(0, t, new OtkVec3(t, t * 2f, -t));
            trackSet.AddRotation(0, t, OtkQuat.FromAxisAngle(OtkVec3.UnitY, t));
            trackSet.AddScale(0, t, new OtkVec3(1f + t * 0.1f));
        }
        trackSet.SortAll();
        _ = trackSet.SamplePosition(0, 0.4f, OtkVec3.Zero);
        _ = trackSet.SampleRotation(0, 0.4f, OtkQuat.Identity);
        _ = trackSet.SampleScale(0, 0.4f, OtkVec3.One);

        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; i++)
        {
            float t = (i & 31) * 0.04f;
            _ = trackSet.SamplePosition(0, t, OtkVec3.Zero);
            _ = trackSet.SampleRotation(0, t, OtkQuat.Identity);
            _ = trackSet.SampleScale(0, t, OtkVec3.One);
        }
        long trackSetAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, trackSetAlloc);

        // AnimationScalarTrack.Sample (weighted Bezier and linear).
        var bezierTrack = new AnimationScalarTrack();
        bezierTrack.SetKeyframes(new[]
        {
            MakeKeyframe(0f, 0f, 0f, 2f, weightedMode: 3, 0.2f, 0.15f),
            MakeKeyframe(1f, 3f, -1f, 0f, weightedMode: 3, 0.8f, 0.25f)
        });
        var linearTrack = new AnimationScalarTrack();
        linearTrack.AddSample(0f, 0f);
        linearTrack.AddSample(1f, 10f);
        _ = bezierTrack.Sample(0.4f);
        _ = linearTrack.Sample(0.4f);

        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; i++)
        {
            float t = (i & 31) / 31f;
            _ = bezierTrack.Sample(t);
            _ = linearTrack.Sample(t);
        }
        long scalarTrackAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, scalarTrackAlloc);

        // Scene3DBlendShapes.ApplyWeights (stays inside inline stackalloc dirty tracker).
        var bsMesh = CreateBlendShapeMesh(channelCount: 8, vertexCount: 256);
        var bs = Scene3DBlendShapes.Create(bsMesh)!;
        var bsWeights = new float[] { 10f, 25f, 50f, 0f, 75f, 100f, 20f, 5f };
        var bsPos = new float[256 * 3];
        var bsNorm = new float[256 * 3];
        var bsTang = new float[256 * 4];
        for (int v = 0; v < 256; v++)
        {
            bsNorm[v * 3 + 2] = 1f;
            bsTang[v * 4] = 1f;
            bsTang[v * 4 + 3] = 1f;
        }
        bs.ApplyWeights(bsWeights, bsPos, bsNorm, bsTang, reorthogonalizeTangents: true);

        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        bs.ApplyWeights(bsWeights, bsPos, bsNorm, bsTang, reorthogonalizeTangents: true);
        long blendShapeAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, blendShapeAlloc);

        // Scene3DGpuSkinningBufferSet.EvaluateAndUpload (moving and stationary).
        var infs = new ReadOnlyMemory<(int BoneIndex, float Weight)>[64];
        for (int v = 0; v < 64; v++)
        {
            infs[v] = new[] { (v % 4, 0.5f), ((v + 1) % 4, 0.5f) };
        }
        var skinTable = Scene3DGpuSkinningWeightTable.FromVariableInfluences(infs);
        var skinRestPos = new float[64 * 3];
        var skinRestNorm = new float[64 * 3];
        var skinRestTang = new float[64 * 4];
        for (int v = 0; v < 64; v++)
        {
            skinRestNorm[v * 3 + 1] = 1f;
            skinRestTang[v * 4] = 1f;
            skinRestTang[v * 4 + 3] = 1f;
        }
        using var skinSet = new Scene3DGpuSkinningBufferSet(skinTable, skinRestPos, skinRestNorm, skinRestTang, boneCount: 4);
        var skinPoseA = BuildBonePoseArray(4, 0.1f, 0.5f);
        var skinPoseB = BuildBonePoseArray(4, 0.6f, 1.5f);
        var outP = new float[64 * 3];
        var outN = new float[64 * 3];
        var outT = new float[64 * 4];
        skinSet.EvaluateAndUpload(skinPoseA, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, outP, outN, outT, resetHistory: true);
        skinSet.EvaluateAndUpload(skinPoseB, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, outP, outN, outT);
        skinSet.EvaluateAndUpload(skinPoseB, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, outP, outN, outT);

        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        skinSet.EvaluateAndUpload(skinPoseA, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, outP, outN, outT);
        skinSet.EvaluateAndUpload(skinPoseA, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<float>.Empty, outP, outN, outT);
        long skinAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, skinAlloc);

        // Scene3DCullingAccelerator.CullFrustum with dynamicOverrides.
        var items = new Scene3DRenderItem[128];
        for (int i = 0; i < items.Length; i++)
        {
            var center = new NVector3((i % 16) * 2f, 0f, (i / 16) * 2f);
            items[i] = new Scene3DRenderItem
            {
                Index = i,
                MeshIndex = 0,
                Name = $"Item_{i}",
                HierarchyPath = $"Item_{i}",
                Layer = 0,
                IsActive = true,
                WorldMatrix = NMatrix4x4.CreateTranslation(center),
                WorldMin = center - new NVector3(0.5f),
                WorldMax = center + new NVector3(0.5f),
                CastShadows = Renderer.ShadowCastingModeOn,
                GameObjectPathId = 100 + i,
                SourceFileName = "cull.assets"
            };
        }
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "CullAlloc",
            UniqueMeshes = new[]
            {
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    Name = "M",
                    PreparedGeometry = new Scene3DMeshGeometryPayload { InterleavedPosNormUv = new float[24], Indices = new[] { 0, 1, 2 } },
                    LocalMin = new NVector3(-0.5f),
                    LocalMax = new NVector3(0.5f)
                }
            },
            Items = items,
            BoundsMin = new NVector3(-5f),
            BoundsMax = new NVector3(40f),
            FocusBoundsMin = new NVector3(-5f),
            FocusBoundsMax = new NVector3(40f),
            RendererItemCount = items.Length
        };
        var acc = new Scene3DCullingAccelerator(snapshot);
        var view = NMatrix4x4.CreateLookAt(new NVector3(16f, 12f, 40f), new NVector3(16f, 0f, 8f), NVector3.UnitY);
        var proj = NMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 200f);
        var frustum = ViewFrustum.FromViewProjection(view * proj);
        var filters = new Scene3DFilterOptions(
            ShowRenderers: true, ShowColliders: false, ShowTriggers: false,
            ShowInactiveObjects: false, EnableFrustumCulling: true, VisibleLayers: null,
            EnableOcclusionCulling: false, EnableLodGroups: false);
        var dynamicOverrides = new Dictionary<int, Scene3DCullingDynamicOverride>
        {
            [0] = new Scene3DCullingDynamicOverride(NMatrix4x4.CreateTranslation(16f, 0f, 8f), new NVector3(15f, -1f, 7f), new NVector3(17f, 1f, 9f), IsActive: true),
            [1] = new Scene3DCullingDynamicOverride(NMatrix4x4.CreateTranslation(500f, 0f, 500f), new NVector3(499f, -1f, 499f), new NVector3(501f, 1f, 501f), IsActive: true)
        };
        var visibleOut = new List<int>(items.Length);
        acc.CullFrustum(in frustum, filters, visibleOut, out _, out _, dynamicOverrides);
        visibleOut.Clear();

        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        acc.CullFrustum(in frustum, filters, visibleOut, out _, out _, dynamicOverrides);
        long cullAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, cullAlloc);
    }

    [Fact]
    public void Scene3DFlatLbvh_DeepSkewedTreeOver150Depth_GrowsStackWithoutDroppingNodesAndZeroAlloc()
    {
        // Direct GrowTraversalStack growth verification across multiple doublings.
        var initial = new int[128];
        for (int i = 0; i < initial.Length; i++)
        {
            initial[i] = i + 1;
        }
        int[] grown1 = Scene3DFlatLbvh.GrowTraversalStack(initial, initial.Length, previousPooled: null);
        Assert.True(grown1.Length >= 256);
        for (int i = 0; i < initial.Length; i++)
        {
            Assert.Equal(initial[i], grown1[i]);
        }
        int[] grown2 = Scene3DFlatLbvh.GrowTraversalStack(grown1.AsSpan(0, 200), 200, previousPooled: grown1);
        Assert.True(grown2.Length >= 512);
        for (int i = 0; i < initial.Length; i++)
        {
            Assert.Equal(initial[i], grown2[i]);
        }
        ArrayPool<int>.Shared.Return(grown2, clearArray: false);

        // Synthetic 200-deep left-skewed LBVH (200 internal nodes + 201 leaves = 401 nodes).
        // Traversal stack depth exceeds 128 and forces GrowTraversalStack in every query method.
        const int depth = 200;
        const int itemCount = depth + 1;
        var bvh = BuildSkewedLbvh(depth);
        Assert.Equal(depth * 2 + 1, bvh.NodeCount);
        Assert.Equal(itemCount, bvh.ItemCount);

        var fullView = NMatrix4x4.CreateLookAt(new NVector3(100f, 50f, 400f), new NVector3(100f, 0f, 0f), NVector3.UnitY);
        var fullProj = NMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2f, 1f, 0.1f, 1000f);
        var fullFrustum = ViewFrustum.FromViewProjection(fullView * fullProj);

        var partialView = NMatrix4x4.CreateLookAt(new NVector3(100f, 0f, 10f), new NVector3(100f, 0f, 0f), NVector3.UnitY);
        var partialProj = NMatrix4x4.CreateOrthographic(100f, 10f, 0.1f, 50f);
        var partialFrustum = ViewFrustum.FromViewProjection(partialView * partialProj);

        var outFrustumFull = new List<int>(itemCount);
        var outFrustumPartial = new List<int>(itemCount);
        var outOrtho = new List<int>(itemCount);
        var outSphere = new List<int>(itemCount);

        bvh.QueryFrustum(in fullFrustum, outFrustumFull);
        Assert.Equal(itemCount, outFrustumFull.Count);
        Assert.Equal(itemCount, outFrustumFull.Distinct().Count());

        bvh.QueryFrustum(in partialFrustum, outFrustumPartial);
        Assert.NotEmpty(outFrustumPartial);
        Assert.True(outFrustumPartial.Count < itemCount);
        var expectedPartial = new HashSet<int>();
        for (int i = 0; i < itemCount; i++)
        {
            if (partialFrustum.IntersectsAabb(new NVector3(i, 0f, 0f), new NVector3(i + 0.5f, 1f, 1f)))
            {
                expectedPartial.Add(i);
            }
        }
        Assert.Equal(expectedPartial, outFrustumPartial.ToHashSet());

        bvh.QueryOrthoBox(NVector3.UnitX, NVector3.UnitY, NVector3.UnitZ, -1f, itemCount + 1f, -1f, 2f, -1f, 2f, outOrtho, out float maxCasterZ);
        Assert.Equal(itemCount, outOrtho.Count);
        Assert.Equal(itemCount, outOrtho.Distinct().Count());
        Assert.Equal(1f, maxCasterZ);

        bvh.QuerySphere(new NVector3(100f, 0.5f, 0.5f), 500f, outSphere);
        Assert.Equal(itemCount, outSphere.Count);
        Assert.Equal(itemCount, outSphere.Distinct().Count());

        // Zero-alloc after ArrayPool warmup across all three query paths.
        outFrustumFull.Clear();
        outOrtho.Clear();
        outSphere.Clear();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        bvh.QueryFrustum(in fullFrustum, outFrustumFull);
        bvh.QueryOrthoBox(NVector3.UnitX, NVector3.UnitY, NVector3.UnitZ, -1f, itemCount + 1f, -1f, 2f, -1f, 2f, outOrtho, out _);
        bvh.QuerySphere(new NVector3(100f, 0.5f, 0.5f), 500f, outSphere);
        long bvhAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, bvhAlloc);
        Assert.Equal(itemCount, outFrustumFull.Count);
        Assert.Equal(itemCount, outOrtho.Count);
        Assert.Equal(itemCount, outSphere.Count);
    }

    private static ushort[] BuildExhaustiveHalfTestValues()
    {
        var values = new List<ushort>(2100)
        {
            0x0000, // +0.0
            0x8000, // -0.0
            0x7C00, // +Inf
            0xFC00, // -Inf
            0x7E00, // +qNaN
            0xFE00, // -qNaN
            0x7C01, // +sNaN
            0xFC01, // -sNaN
            0x7FFF, // +qNaN max payload
            0xFFFF, // -qNaN max payload
            0x0400, // smallest positive normal
            0x8400, // smallest negative normal
            0x7BFF, // largest positive finite normal
            0xFBFF, // largest negative finite normal
            0x3C00, // +1.0
            0xBC00  // -1.0
        };

        for (ushort h = 0x0001; h <= 0x03FF; h++)
        {
            values.Add(h);
            values.Add((ushort)(h | 0x8000));
        }

        return values.ToArray();
    }

    private static void PopulateFloatFormatBuffer(
        byte[] buffer,
        int baseOffset,
        int stride,
        int vertexCount,
        int dim,
        MeshHelper.VertexFormat format,
        ushort[] halfPalette,
        Random rng)
    {
        int elemSize = (int)MeshHelper.GetFormatSize(format);
        for (int v = 0; v < vertexCount; v++)
        {
            int vOff = baseOffset + v * stride;
            for (int d = 0; d < dim; d++)
            {
                int off = vOff + d * elemSize;
                switch (format)
                {
                    case MeshHelper.VertexFormat.Float:
                        float fv = (v * dim + d) switch
                        {
                            0 => 0.0f,
                            1 => -0.0f,
                            2 => float.PositiveInfinity,
                            3 => float.NegativeInfinity,
                            4 => float.NaN,
                            _ => (float)(rng.NextDouble() * 100.0 - 50.0)
                        };
                        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(off, 4), fv);
                        break;
                    case MeshHelper.VertexFormat.Float16:
                        ushort hv = halfPalette[(v * dim + d) % halfPalette.Length];
                        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(off, 2), hv);
                        break;
                    case MeshHelper.VertexFormat.UNorm16:
                        ushort u16 = (v * dim + d) switch
                        {
                            0 => 0,
                            1 => ushort.MaxValue,
                            _ => (ushort)rng.Next(0, ushort.MaxValue + 1)
                        };
                        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(off, 2), u16);
                        break;
                    case MeshHelper.VertexFormat.SNorm16:
                        short s16 = (v * dim + d) switch
                        {
                            0 => short.MinValue,
                            1 => -32767,
                            2 => 0,
                            3 => short.MaxValue,
                            _ => (short)rng.Next(short.MinValue, short.MaxValue + 1)
                        };
                        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(off, 2), s16);
                        break;
                    case MeshHelper.VertexFormat.UNorm8:
                        buffer[off] = (v * dim + d) switch
                        {
                            0 => 0,
                            1 => 255,
                            _ => (byte)rng.Next(0, 256)
                        };
                        break;
                    case MeshHelper.VertexFormat.SNorm8:
                        buffer[off] = (v * dim + d) switch
                        {
                            0 => unchecked((byte)(sbyte)-128),
                            1 => unchecked((byte)(sbyte)-127),
                            2 => 0,
                            3 => 127,
                            _ => unchecked((byte)(sbyte)rng.Next(-128, 128))
                        };
                        break;
                }
            }
        }
    }

    private static void AssertFloatArraysEquivalent(float[] expected, float[] actual, MeshHelper.VertexFormat format)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            float e = expected[i];
            float a = actual[i];
            if (float.IsNaN(e) || float.IsNaN(a))
            {
                Assert.True(float.IsNaN(e) && float.IsNaN(a), $"Format {format} index {i}: NaN mismatch ({e} vs {a}).");
                int eBits = BitConverter.SingleToInt32Bits(e);
                int aBits = BitConverter.SingleToInt32Bits(a);
                Assert.Equal(eBits & unchecked((int)0x80000000), aBits & unchecked((int)0x80000000));
                Assert.True((aBits & 0x00400000) != 0);
            }
            else
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(e), BitConverter.SingleToInt32Bits(a));
            }
        }
    }

    private static void AssertVec3BitExact(ASVec3 expected, ASVec3 actual)
    {
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.X), BitConverter.SingleToInt32Bits(actual.X));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.Y), BitConverter.SingleToInt32Bits(actual.Y));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.Z), BitConverter.SingleToInt32Bits(actual.Z));
    }

    private static void AssertOtkVec3BitExact(OtkVec3 expected, OtkVec3 actual)
    {
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.X), BitConverter.SingleToInt32Bits(actual.X));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.Y), BitConverter.SingleToInt32Bits(actual.Y));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.Z), BitConverter.SingleToInt32Bits(actual.Z));
    }

    private static void AssertOtkQuatBitExact(OtkQuat expected, OtkQuat actual)
    {
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.X), BitConverter.SingleToInt32Bits(actual.X));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.Y), BitConverter.SingleToInt32Bits(actual.Y));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.Z), BitConverter.SingleToInt32Bits(actual.Z));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.W), BitConverter.SingleToInt32Bits(actual.W));
    }

    private static void AssertMatrixBitExact(NMatrix4x4 expected, NMatrix4x4 actual)
    {
        ReadOnlySpan<float> e = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<NMatrix4x4, float>(ref expected), 16);
        ReadOnlySpan<float> a = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<NMatrix4x4, float>(ref actual), 16);
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(e[i]), BitConverter.SingleToInt32Bits(a[i]));
        }
    }

    private static void AssertFloatArraysClose(float[] expected, float[] actual, float tolerance)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            float diff = MathF.Abs(expected[i] - actual[i]);
            Assert.True(diff <= tolerance, $"Index {i}: expected {expected[i]}, actual {actual[i]}, diff {diff} > {tolerance}");
        }
    }

    private static byte[] PackBits(uint[] values, int bitSize)
    {
        if (bitSize == 0 || values.Length == 0)
        {
            return Array.Empty<byte>();
        }

        int totalBytes = (int)(((long)values.Length * bitSize + 7L) / 8L);
        var data = new byte[totalBytes];
        int bytePos = 0;
        int bitPos = 0;
        for (int i = 0; i < values.Length; i++)
        {
            uint v = values[i];
            int written = 0;
            while (written < bitSize)
            {
                int chunk = Math.Min(bitSize - written, 8 - bitPos);
                uint mask = chunk == 32 ? uint.MaxValue : (1u << chunk) - 1u;
                data[bytePos] |= (byte)(((v >> written) & mask) << bitPos);
                written += chunk;
                bitPos += chunk;
                if (bitPos == 8)
                {
                    bitPos = 0;
                    bytePos++;
                }
            }
        }
        return data;
    }

    private static ASQuat DecodePackedQuatReference(uint packed, float div9, float div10)
    {
        uint flags = packed & 7u;
        uint bits = packed >> 3;
        float x, y, z, w, sum, remaining, missing;
        switch (flags & 3u)
        {
            case 0u:
                y = (bits & 0x1FFu) / div9 - 1f;
                z = ((bits >> 9) & 0x3FFu) / div10 - 1f;
                w = (bits >> 19) / div10 - 1f;
                sum = y * y + z * z + w * w;
                remaining = 1f - sum;
                missing = remaining > 0f ? MathF.Sqrt(remaining) : 0f;
                x = (flags & 4u) != 0u ? -missing : missing;
                break;
            case 1u:
                x = (bits & 0x3FFu) / div10 - 1f;
                z = ((bits >> 10) & 0x1FFu) / div9 - 1f;
                w = (bits >> 19) / div10 - 1f;
                sum = x * x + z * z + w * w;
                remaining = 1f - sum;
                missing = remaining > 0f ? MathF.Sqrt(remaining) : 0f;
                y = (flags & 4u) != 0u ? -missing : missing;
                break;
            case 2u:
                x = (bits & 0x3FFu) / div10 - 1f;
                y = ((bits >> 10) & 0x3FFu) / div10 - 1f;
                w = (bits >> 20) / div9 - 1f;
                sum = x * x + y * y + w * w;
                remaining = 1f - sum;
                missing = remaining > 0f ? MathF.Sqrt(remaining) : 0f;
                z = (flags & 4u) != 0u ? -missing : missing;
                break;
            default:
                x = (bits & 0x1FFu) / div9 - 1f;
                y = ((bits >> 9) & 0x3FFu) / div10 - 1f;
                z = (bits >> 19) / div10 - 1f;
                sum = x * x + y * y + z * z;
                remaining = 1f - sum;
                missing = remaining > 0f ? MathF.Sqrt(remaining) : 0f;
                w = (flags & 4u) != 0u ? -missing : missing;
                break;
        }
        return new ASQuat(x, y, z, w);
    }

    private static void AssertMeshDecompressThrows(Action<Mesh> configure)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.version = new[] { 2022, 3, 0, 0 };
        mesh.m_SubMeshes = Array.Empty<SubMesh>();
        mesh.m_BoneNameHashes = Array.Empty<uint>();
        mesh.m_CompressedMesh = new CompressedMesh();
        configure(mesh);

        var ex = Assert.Throws<TargetInvocationException>(() => DecompressCompressedMeshMethod.Invoke(mesh, null));
        Assert.IsType<InvalidDataException>(ex.InnerException);
    }

    private static SerializedFile CreateSyntheticSerializedFile(string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        sf.m_Externals = new List<FileIdentifier>();
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, new object());
        return sf;
    }

    private static (GameObject Go, Transform Tr) CreateNode(
        SerializedFile sf,
        ref long nextId,
        string name,
        Transform? parent,
        ASVec3 pos,
        ASQuat rot,
        ASVec3 scale,
        bool isActive)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = nextId++;
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.type = ClassIDType.GameObject;

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = nextId++;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_Father = parent != null ? new PPtr<Transform>(0, parent.m_PathID, sf) : new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        tr.m_LocalPosition = pos;
        tr.m_LocalRotation = rot;
        tr.m_LocalScale = scale;
        go.m_Components = new[] { new PPtr<Component>(0, tr.m_PathID, sf) };

        sf.Objects.Add(go);
        sf.ObjectsDic[go.m_PathID] = go;
        sf.Objects.Add(tr);
        sf.ObjectsDic[tr.m_PathID] = tr;
        return (go, tr);
    }

    private static byte GetSolverNodeFlags(Scene3DFlatTransformSolver solver, Transform tr)
    {
        var mapField = typeof(Scene3DFlatTransformSolver).GetField("_indexByTransform", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var nodesField = typeof(Scene3DFlatTransformSolver).GetField("_nodes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var map = (Dictionary<Transform, int>)mapField.GetValue(solver)!;
        var nodes = (Array)nodesField.GetValue(solver)!;
        object entry = nodes.GetValue(map[tr])!;
        return (byte)entry.GetType().GetField("Flags")!.GetValue(entry)!;
    }

    private static NMatrix4x4[] BuildBonePoseArray(int boneCount, float phaseOffset, float translationOffset)
    {
        var poses = new NMatrix4x4[boneCount];
        for (int b = 0; b < boneCount; b++)
        {
            poses[b] = NMatrix4x4.CreateRotationY(phaseOffset + b * 0.03f)
                * NMatrix4x4.CreateRotationX(b * 0.01f)
                * NMatrix4x4.CreateTranslation(translationOffset + b * 0.05f, b * 0.02f, -b * 0.01f);
        }
        return poses;
    }

    private static Mesh CreateBlendShapeMesh(int channelCount, int vertexCount)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_Name = "MorphMesh";
        mesh.type = ClassIDType.Mesh;
        mesh.m_VertexCount = vertexCount;

        var deltas = new List<BlendShapeVertex>(channelCount * 4);
        var frames = new List<MeshBlendShape>(channelCount + 2);
        var channels = new List<MeshBlendShapeChannel>(channelCount);
        var fullWeights = new List<float>(channelCount + 2);

        for (int c = 0; c < channelCount; c++)
        {
            int frameStart = frames.Count;
            if (c == 0)
            {
                // Channel 0 includes an explicit ZeroFrame carrying a delta on vertex 0.
                int first = deltas.Count;
                deltas.Add(MakeDelta(0u, 0f, 0.5f, 0f, 0f, 0.1f, 0f, 0f, 0.1f, 0f));
                frames.Add(MakeShape((uint)first, 1u, hasNormals: true, hasTangents: true));
                fullWeights.Add(0f);

                first = deltas.Count;
                deltas.Add(MakeDelta(0u, 0f, 1.5f, 0f, 0f, 0.2f, 0f, 0f, 0.2f, 0f));
                frames.Add(MakeShape((uint)first, 1u, hasNormals: true, hasTangents: true));
                fullWeights.Add(100f);

                channels.Add(MakeChannel($"Shape_{c}", frameStart, 2));
                continue;
            }

            if (c == 1)
            {
                // Channel 1 spans a negative frame weight and a positive frame weight.
                int first = deltas.Count;
                uint vIdx = (uint)(c % vertexCount);
                deltas.Add(MakeDelta(vIdx, -0.4f, 0f, 0f, 0.05f, 0f, 0f, 0f, 0.05f, 0f));
                frames.Add(MakeShape((uint)first, 1u, hasNormals: true, hasTangents: true));
                fullWeights.Add(-50f);

                first = deltas.Count;
                deltas.Add(MakeDelta(vIdx, 0.8f, 0f, 0f, -0.05f, 0f, 0f, 0f, -0.05f, 0f));
                frames.Add(MakeShape((uint)first, 1u, hasNormals: true, hasTangents: true));
                fullWeights.Add(100f);

                channels.Add(MakeChannel($"Shape_{c}", frameStart, 2));
                continue;
            }

            int deltaStart = deltas.Count;
            uint targetVert = (uint)((c * 3) % vertexCount);
            deltas.Add(MakeDelta(targetVert, 0.01f * (c % 11), 0.02f, -0.01f, 0.01f, 0.02f, 0f, 0f, 0.01f, 0.02f));
            frames.Add(MakeShape((uint)deltaStart, 1u, hasNormals: true, hasTangents: true));
            fullWeights.Add(100f);
            channels.Add(MakeChannel($"Shape_{c}", frameStart, 1));
        }

        var shapes = (BlendShapeData)RuntimeHelpers.GetUninitializedObject(typeof(BlendShapeData));
        shapes.vertices = deltas.ToArray();
        shapes.shapes = frames.ToArray();
        shapes.channels = channels.ToArray();
        shapes.fullWeights = fullWeights.ToArray();
        mesh.m_Shapes = shapes;
        return mesh;
    }

    private static BlendShapeVertex MakeDelta(uint index, float px, float py, float pz, float nx, float ny, float nz, float tx, float ty, float tz)
    {
        var v = (BlendShapeVertex)RuntimeHelpers.GetUninitializedObject(typeof(BlendShapeVertex));
        v.index = index;
        v.vertex = new ASVec3(px, py, pz);
        v.normal = new ASVec3(nx, ny, nz);
        v.tangent = new ASVec3(tx, ty, tz);
        return v;
    }

    private static MeshBlendShape MakeShape(uint first, uint count, bool hasNormals, bool hasTangents)
    {
        var s = (MeshBlendShape)RuntimeHelpers.GetUninitializedObject(typeof(MeshBlendShape));
        s.firstVertex = first;
        s.vertexCount = count;
        s.hasNormals = hasNormals;
        s.hasTangents = hasTangents;
        return s;
    }

    private static MeshBlendShapeChannel MakeChannel(string name, int frameIndex, int frameCount)
    {
        var c = (MeshBlendShapeChannel)RuntimeHelpers.GetUninitializedObject(typeof(MeshBlendShapeChannel));
        c.name = name;
        c.frameIndex = frameIndex;
        c.frameCount = frameCount;
        return c;
    }

    private static OtkMatrix3 InvokeComputeNormalMatrix(OtkMatrix4 skinningMatrix)
    {
        object[] args = { skinningMatrix };
        return (OtkMatrix3)ComputeNormalMatrixMethod.Invoke(null, args)!;
    }

    private static void AssertMatrix3InverseTransposeProductIdentity(OtkMatrix4 m4, OtkMatrix3 normalMat, float tolerance)
    {
        var upper = new OtkMatrix3(m4);
        var prod = OtkMatrix3.Transpose(upper) * normalMat;
        var identity = OtkMatrix3.Identity;
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 3; c++)
            {
                float diff = MathF.Abs(prod[r, c] - identity[r, c]);
                Assert.True(diff <= tolerance, $"({r},{c}): expected {identity[r, c]}, actual {prod[r, c]}, diff {diff}");
            }
        }
    }

    private static uint[] BuildStreamedClipData((float Time, (int Idx, float C0, float C1, float C2, float C3)[] Keys)[] frames)
    {
        var words = new List<uint>();
        foreach (var frame in frames)
        {
            words.Add(BitConverter.SingleToUInt32Bits(frame.Time));
            words.Add((uint)frame.Keys.Length);
            foreach (var k in frame.Keys)
            {
                words.Add(unchecked((uint)k.Idx));
                words.Add(BitConverter.SingleToUInt32Bits(k.C0));
                words.Add(BitConverter.SingleToUInt32Bits(k.C1));
                words.Add(BitConverter.SingleToUInt32Bits(k.C2));
                words.Add(BitConverter.SingleToUInt32Bits(k.C3));
            }
        }
        return words.ToArray();
    }

    private static float EvaluateStreamedReference(HumanoidMuscleDecoder.StreamedCurveEvaluator.Key[] keys, float time)
    {
        if (keys.Length == 1 || time <= keys[0].Time)
        {
            return keys[0].Value;
        }
        if (time >= keys[^1].Time)
        {
            return keys[^1].Value;
        }
        int lo = 0;
        int hi = keys.Length - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >>> 1;
            if (keys[mid].Time <= time) lo = mid;
            else hi = mid - 1;
        }
        return keys[lo].Evaluate(time - keys[lo].Time);
    }

    private static OtkVec3 SampleVec3Reference(List<(float time, OtkVec3 value)> track, float t)
    {
        if (track.Count == 1 || t <= track[0].time) return track[0].value;
        if (t >= track[^1].time) return track[^1].value;
        int lo = 0;
        int hi = track.Count - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >>> 1;
            if (track[mid].time <= t) lo = mid;
            else hi = mid - 1;
        }
        float dt = track[lo + 1].time - track[lo].time;
        float f = dt > 1e-6f ? (t - track[lo].time) / dt : 0f;
        return OtkVec3.Lerp(track[lo].value, track[lo + 1].value, f);
    }

    private static void AssertOtkQuatClose(OtkQuat expected, OtkQuat actual, float tolerance)
    {
        Assert.True(MathF.Abs(expected.X - actual.X) <= tolerance, $"Quat X mismatch: expected {expected.X}, actual {actual.X}");
        Assert.True(MathF.Abs(expected.Y - actual.Y) <= tolerance, $"Quat Y mismatch: expected {expected.Y}, actual {actual.Y}");
        Assert.True(MathF.Abs(expected.Z - actual.Z) <= tolerance, $"Quat Z mismatch: expected {expected.Z}, actual {actual.Z}");
        Assert.True(MathF.Abs(expected.W - actual.W) <= tolerance, $"Quat W mismatch: expected {expected.W}, actual {actual.W}");
    }

    private static OtkQuat SampleQuatNumericReference(List<(float time, OtkQuat value)> track, float t)
    {
        if (track.Count == 1 || t <= track[0].time) return track[0].value;
        if (t >= track[^1].time) return track[^1].value;
        int lo = 0;
        int hi = track.Count - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >>> 1;
            if (track[mid].time <= t) lo = mid;
            else hi = mid - 1;
        }
        float dt = track[lo + 1].time - track[lo].time;
        float f = dt > 1e-6f ? (t - track[lo].time) / dt : 0f;
        var a = track[lo].value;
        var b = track[lo + 1].value;
        var q = System.Numerics.Quaternion.Slerp(
            new System.Numerics.Quaternion(a.X, a.Y, a.Z, a.W),
            new System.Numerics.Quaternion(b.X, b.Y, b.Z, b.W),
            f);
        return new OtkQuat(q.X, q.Y, q.Z, q.W);
    }

    private static OtkQuat SampleQuatReference(List<(float time, OtkQuat value)> track, float t)
    {
        if (track.Count == 1 || t <= track[0].time) return track[0].value;
        if (t >= track[^1].time) return track[^1].value;
        int lo = 0;
        int hi = track.Count - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >>> 1;
            if (track[mid].time <= t) lo = mid;
            else hi = mid - 1;
        }
        float dt = track[lo + 1].time - track[lo].time;
        float f = dt > 1e-6f ? (t - track[lo].time) / dt : 0f;
        return OtkQuat.Slerp(track[lo].value, track[lo + 1].value, f);
    }

    private static Keyframe<float> MakeKeyframe(float time, float value, float inSlope, float outSlope, int weightedMode, float inWeight, float outWeight)
    {
        var kf = (Keyframe<float>)RuntimeHelpers.GetUninitializedObject(typeof(Keyframe<float>));
        kf.time = time;
        kf.value = value;
        kf.inSlope = inSlope;
        kf.outSlope = outSlope;
        kf.weightedMode = weightedMode;
        kf.inWeight = inWeight;
        kf.outWeight = outWeight;
        return kf;
    }

    private static float EvaluateWeightedBezierDoubleBisection(Keyframe<float> left, Keyframe<float> right, float time)
    {
        if (time <= left.time) return left.value;
        if (time >= right.time) return right.value;

        double span = (double)right.time - left.time;
        double t = ((double)time - left.time) / span;
        bool weightedOut = (left.weightedMode & 2) != 0;
        bool weightedIn = (right.weightedMode & 1) != 0;
        const double unweighted = 1.0 / 3.0;
        double outWeight = weightedOut ? left.outWeight : unweighted;
        double inWeight = weightedIn ? right.inWeight : unweighted;
        double p1 = outWeight;
        double p2 = 1.0 - inWeight;

        double lo = 0.0;
        double hi = 1.0;
        for (int i = 0; i < 64; i++)
        {
            double mid = (lo + hi) * 0.5;
            if (CubicBezierDouble(0.0, p1, p2, 1.0, mid) < t) lo = mid;
            else hi = mid;
        }
        double u = (lo + hi) * 0.5;
        return (float)CubicBezierDouble(
            left.value,
            left.value + left.outSlope * span * outWeight,
            right.value - right.inSlope * span * inWeight,
            right.value,
            u);
    }

    private static double CubicBezierDouble(double start, double c1, double c2, double end, double t)
    {
        double s = 1.0 - t;
        return s * s * (s * start + 3.0 * t * c1) + t * t * (3.0 * s * c2 + t * end);
    }

    private static Scene3DFlatLbvh BuildSkewedLbvh(int depth)
    {
        int itemCount = depth + 1;
        int nodeCount = depth * 2 + 1;
        var nodes = new Scene3DLbvhNode[nodeCount];
        var orderedSlots = new int[itemCount];
        var minX = new float[itemCount];
        var minY = new float[itemCount];
        var minZ = new float[itemCount];
        var maxX = new float[itemCount];
        var maxY = new float[itemCount];
        var maxZ = new float[itemCount];
        var flags = new uint[itemCount];
        var originalIndices = new int[itemCount];

        for (int i = 0; i < itemCount; i++)
        {
            orderedSlots[i] = i;
            minX[i] = i;
            minY[i] = 0f;
            minZ[i] = 0f;
            maxX[i] = i + 0.5f;
            maxY[i] = 1f;
            maxZ[i] = 1f;
            flags[i] = Scene3DCullingAccelerator.FlagIsActive
                | Scene3DCullingAccelerator.FlagCastShadows
                | Scene3DCullingAccelerator.FlagHasMesh;
            originalIndices[i] = i;
        }

        for (int i = 0; i < depth; i++)
        {
            nodes[i] = new Scene3DLbvhNode
            {
                MinX = 0f,
                MinY = 0f,
                MinZ = 0f,
                MaxX = itemCount,
                MaxY = 1f,
                MaxZ = 1f,
                FirstOrRight = itemCount + i,
                Count = 0
            };

            nodes[itemCount + i] = new Scene3DLbvhNode
            {
                MinX = minX[i],
                MinY = minY[i],
                MinZ = minZ[i],
                MaxX = maxX[i],
                MaxY = maxY[i],
                MaxZ = maxZ[i],
                FirstOrRight = i,
                Count = 1
            };
        }

        nodes[depth] = new Scene3DLbvhNode
        {
            MinX = minX[depth],
            MinY = minY[depth],
            MinZ = minZ[depth],
            MaxX = maxX[depth],
            MaxY = maxY[depth],
            MaxZ = maxZ[depth],
            FirstOrRight = depth,
            Count = 1
        };

        var bvh = new Scene3DFlatLbvh();
        const BindingFlags priv = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(Scene3DFlatLbvh).GetField("_nodes", priv)!.SetValue(bvh, nodes);
        typeof(Scene3DFlatLbvh).GetField("_orderedSlots", priv)!.SetValue(bvh, orderedSlots);
        typeof(Scene3DFlatLbvh).GetField("_nonStandardSlots", priv)!.SetValue(bvh, Array.Empty<int>());
        typeof(Scene3DFlatLbvh).GetField("_nodeCount", priv)!.SetValue(bvh, nodeCount);
        typeof(Scene3DFlatLbvh).GetField("_itemCount", priv)!.SetValue(bvh, itemCount);
        typeof(Scene3DFlatLbvh).GetField("_minX", priv)!.SetValue(bvh, minX);
        typeof(Scene3DFlatLbvh).GetField("_minY", priv)!.SetValue(bvh, minY);
        typeof(Scene3DFlatLbvh).GetField("_minZ", priv)!.SetValue(bvh, minZ);
        typeof(Scene3DFlatLbvh).GetField("_maxX", priv)!.SetValue(bvh, maxX);
        typeof(Scene3DFlatLbvh).GetField("_maxY", priv)!.SetValue(bvh, maxY);
        typeof(Scene3DFlatLbvh).GetField("_maxZ", priv)!.SetValue(bvh, maxZ);
        typeof(Scene3DFlatLbvh).GetField("_flags", priv)!.SetValue(bvh, flags);
        typeof(Scene3DFlatLbvh).GetField("_originalIndices", priv)!.SetValue(bvh, originalIndices);
        return bvh;
    }

    private sealed class CountingMockPreviewDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;
        public int CreatedTextures { get; private set; }
        public int ReleasedTextures { get; private set; }
        public int CreatedBuffers { get; private set; }
        public int UpdatedBuffers { get; private set; }
        public int CopyColorCalls { get; private set; }

        public string BackendName => "MockPreviewDevice";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; } = new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: true);

        public IDisposable EnterContextScope() => DummyDisposable.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
        {
            CreatedBuffers++;
            return new GpuBufferHandle(_nextId++);
        }
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) => UpdatedBuffers++;
        public void DestroyBuffer(GpuBufferHandle buffer) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public void DestroyComputeBuffer(GpuComputeBufferHandle buffer) { }
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default)
        {
            CreatedTextures++;
            return new GpuTextureHandle(_nextId++);
        }
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public void DestroyTexture(GpuTextureHandle texture) => ReleasedTextures++;
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public void DestroySampler(GpuSamplerHandle sampler) { }
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline) { }
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void SetRenderPass(PreviewRenderPassDesc desc) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle target, NVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) => CopyColorCalls++;
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => Array.Empty<byte>();
        public void Flush() { }
        public void Dispose() { }

        private sealed class DummyDisposable : IDisposable
        {
            public static readonly DummyDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
