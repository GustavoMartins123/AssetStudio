#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio
{
    public sealed class LightProbeProxyVolume : Behaviour
    {
        public long PayloadOffset { get; }

        public LightProbeProxyVolume(ObjectReader reader) : base(reader)
        {
            PayloadOffset = reader.Position - reader.byteStart;
        }
    }

    public sealed class LightProbeOcclusion
    {
        public int[] m_ProbeOcclusionLightIndex = new int[4];
        public float[] m_Occlusion = new float[4];
        public sbyte[] m_OcclusionMaskChannel = new sbyte[4];

        public LightProbeOcclusion()
        {
        }

        internal LightProbeOcclusion(int[] indices, float[] occlusion, sbyte[] channels)
        {
            m_ProbeOcclusionLightIndex = indices;
            m_Occlusion = occlusion;
            m_OcclusionMaskChannel = channels;
        }
    }

    public sealed class LightProbeTetrahedron
    {
        public int[] indices = new int[4];
        public int[] neighbors = new int[4];
        public float[] matrix = new float[12];
    }

    public sealed class ProbeSetIndex
    {
        public byte[] m_Hash = new byte[16];
        public int m_Offset;
        public int m_Size;
    }

    public sealed class NonTetrahedralizedProbeSetIndexEntry
    {
        public byte[] m_Hash = new byte[16];
        public int m_Index;
    }

    public sealed class LightProbes : NamedObject
    {
        private const int CancellationCheckIntervalMask = 4095;
        private const int StreamChunkBytes = 65536;

        public LightProbeTetrahedron[] m_Tetrahedra = Array.Empty<LightProbeTetrahedron>();
        public Vector3[] m_HullRays = Array.Empty<Vector3>();
        public ProbeSetIndex[] m_ProbeSets = Array.Empty<ProbeSetIndex>();
        public NonTetrahedralizedProbeSetIndexEntry[] m_NonTetrahedralizedProbeSetIndexMap = Array.Empty<NonTetrahedralizedProbeSetIndexEntry>();
        public Vector3[] m_Positions = Array.Empty<Vector3>();
        public SphericalHarmonicsL2[] m_BakedCoefficients = Array.Empty<SphericalHarmonicsL2>();
        public LightProbeOcclusion[] m_BakedLightOcclusion = Array.Empty<LightProbeOcclusion>();
        public bool IsTruncated { get; private set; }

        public LightProbes(ObjectReader reader) : this(reader, CancellationToken.None)
        {
        }

        public LightProbes(ObjectReader reader, CancellationToken cancellationToken) : base(reader)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryReadFromTypeTreeStreaming(reader, cancellationToken))
            {
                return;
            }

            if (TryReadFromTypeTree(reader))
            {
                return;
            }

            ReadBinary(reader, cancellationToken);
        }

        private bool TryReadFromTypeTreeStreaming(ObjectReader reader, CancellationToken cancellationToken)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            var savedPosition = reader.Position;
            try
            {
                var nodes = typeTree.m_Nodes;
                var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
                reader.Reset();

                bool foundAnyLightProbesField = false;
                for (int i = 1; i < nodes.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    switch (nodes[i].m_Name)
                    {
                        case "m_Name" when nodes[i].m_Type == "string":
                            if (TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref i, out var nameStr, depth: 0))
                            {
                                m_Name = nameStr;
                            }
                            break;
                        case "m_Data":
                            ReadLightProbeDataStreaming(nodes, nextSibling, reader, ref i, cancellationToken);
                            foundAnyLightProbesField = true;
                            break;
                        case "m_Tetrahedralization":
                            ReadTetrahedralizationStreaming(nodes, nextSibling, reader, ref i, depth: 1, cancellationToken);
                            foundAnyLightProbesField = true;
                            break;
                        case "m_Tetrahedra":
                            m_Tetrahedra = ReadTetrahedraVectorStreaming(nodes, nextSibling, reader, ref i, depth: 1, cancellationToken);
                            foundAnyLightProbesField = true;
                            break;
                        case "m_HullRays":
                            m_HullRays = ReadVector3VectorStreaming(nodes, nextSibling, reader, ref i, depth: 1, cancellationToken);
                            foundAnyLightProbesField = true;
                            break;
                        case "m_ProbeSets":
                            m_ProbeSets = ReadProbeSetVectorStreaming(nodes, nextSibling, reader, ref i, depth: 1, cancellationToken);
                            foundAnyLightProbesField = true;
                            break;
                        case "m_Positions":
                            m_Positions = ReadVector3VectorStreaming(nodes, nextSibling, reader, ref i, depth: 1, cancellationToken);
                            foundAnyLightProbesField = true;
                            break;
                        case "m_NonTetrahedralizedProbeSetIndexMap":
                            m_NonTetrahedralizedProbeSetIndexMap = ReadNonTetMapVectorStreaming(nodes, nextSibling, reader, ref i, depth: 1, cancellationToken);
                            foundAnyLightProbesField = true;
                            break;
                        case "m_BakedCoefficients":
                            m_BakedCoefficients = ReadBakedCoefficientsVectorStreaming(nodes, nextSibling, reader, ref i, depth: 1, cancellationToken);
                            foundAnyLightProbesField = true;
                            break;
                        case "m_BakedLightOcclusion":
                            m_BakedLightOcclusion = ReadBakedLightOcclusionVectorStreaming(nodes, nextSibling, reader, ref i, depth: 1, cancellationToken);
                            foundAnyLightProbesField = true;
                            break;
                        default:
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 0);
                            break;
                    }
                }

                if (!foundAnyLightProbesField)
                {
                    reader.Position = savedPosition;
                    return false;
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"LightProbes '{m_Name}' (PathID {m_PathID}): streaming TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
            catch
            {
                reader.Position = savedPosition;
                return false;
            }
        }

        private void ReadLightProbeDataStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            CancellationToken cancellationToken)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 1);
                return;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (nodes[j].m_Name)
                {
                    case "m_Tetrahedralization":
                        ReadTetrahedralizationStreaming(nodes, nextSibling, reader, ref j, depth: 2, cancellationToken);
                        break;
                    case "m_Tetrahedra":
                        m_Tetrahedra = ReadTetrahedraVectorStreaming(nodes, nextSibling, reader, ref j, depth: 2, cancellationToken);
                        break;
                    case "m_HullRays":
                        m_HullRays = ReadVector3VectorStreaming(nodes, nextSibling, reader, ref j, depth: 2, cancellationToken);
                        break;
                    case "m_ProbeSets":
                        m_ProbeSets = ReadProbeSetVectorStreaming(nodes, nextSibling, reader, ref j, depth: 2, cancellationToken);
                        break;
                    case "m_Positions":
                        m_Positions = ReadVector3VectorStreaming(nodes, nextSibling, reader, ref j, depth: 2, cancellationToken);
                        break;
                    case "m_NonTetrahedralizedProbeSetIndexMap":
                        m_NonTetrahedralizedProbeSetIndexMap = ReadNonTetMapVectorStreaming(nodes, nextSibling, reader, ref j, depth: 2, cancellationToken);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
        }

        private void ReadTetrahedralizationStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth,
            CancellationToken cancellationToken)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                return;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (nodes[j].m_Name)
                {
                    case "m_Tetrahedra":
                        m_Tetrahedra = ReadTetrahedraVectorStreaming(nodes, nextSibling, reader, ref j, depth + 1, cancellationToken);
                        break;
                    case "m_HullRays":
                        m_HullRays = ReadVector3VectorStreaming(nodes, nextSibling, reader, ref j, depth + 1, cancellationToken);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth);
                        break;
                }
            }

            if (align) reader.AlignStream();
        }

        private static bool TryBeginVector(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            long minElementBytes,
            int depth,
            out int count,
            out int elemIndex,
            out bool align)
        {
            int vecEnd = nextSibling[index];
            align = (nodes[index].m_MetaFlag & 0x4000) != 0;

            int arrayIdx = index + 1;
            if (arrayIdx >= vecEnd || nodes[arrayIdx].m_Type != "Array")
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                count = 0;
                elemIndex = -1;
                return false;
            }

            if ((nodes[arrayIdx].m_MetaFlag & 0x4000) != 0)
            {
                align = true;
            }

            int sizeIdx = arrayIdx + 1;
            elemIndex = sizeIdx < vecEnd ? nextSibling[sizeIdx] : vecEnd;
            index = vecEnd - 1;

            EnsureRemainingBytes(reader, 4);
            count = reader.ReadInt32();
            reader.CheckArrayLength(count);
            if (minElementBytes > 0)
            {
                EnsureRemainingBytes(reader, checked((long)count * minElementBytes));
            }

            if (count > 0 && elemIndex >= vecEnd)
            {
                throw new InvalidDataException("Invalid LightProbes vector TypeTree layout.");
            }

            return true;
        }

        private static LightProbeTetrahedron[] ReadTetrahedraVectorStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth,
            CancellationToken cancellationToken)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 0, depth, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<LightProbeTetrahedron>();
            }

            LightProbeTetrahedron[] result;
            if (count == 0)
            {
                result = Array.Empty<LightProbeTetrahedron>();
            }
            else if (IsCanonicalTetrahedronSchema(nodes, nextSibling, elemIndex))
            {
                result = ReadTetrahedraChunked(reader, count, cancellationToken);
            }
            else
            {
                result = new LightProbeTetrahedron[count];
                for (int i = 0; i < count; i++)
                {
                    if ((i & CancellationCheckIntervalMask) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    int eIdx = elemIndex;
                    result[i] = ReadTetrahedronStreaming(nodes, nextSibling, reader, ref eIdx, depth + 1);
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static LightProbeTetrahedron[] ReadTetrahedraChunked(
            ObjectReader reader,
            int count,
            CancellationToken cancellationToken)
        {
            const int stride = 80;
            EnsureRemainingBytes(reader, checked((long)count * stride));
            bool littleEndian = reader.Endian == EndianType.LittleEndian;
            var result = new LightProbeTetrahedron[count];
            int chunkCapacity = Math.Max(1, StreamChunkBytes / stride);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkCapacity * stride);
            try
            {
                int offset = 0;
                while (offset < count)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int batch = Math.Min(chunkCapacity, count - offset);
                    int byteCount = batch * stride;
                    ReadExact(reader, buffer, byteCount);
                    var span = buffer.AsSpan(0, byteCount);
                    if (littleEndian && BitConverter.IsLittleEndian)
                    {
                        var ints = MemoryMarshal.Cast<byte, int>(span);
                        var floats = MemoryMarshal.Cast<byte, float>(span);
                        for (int k = 0; k < batch; k++)
                        {
                            int w = k * 20;
                            var tet = new LightProbeTetrahedron();
                            ints.Slice(w, 4).CopyTo(tet.indices);
                            ints.Slice(w + 4, 4).CopyTo(tet.neighbors);
                            floats.Slice(w + 8, 12).CopyTo(tet.matrix);
                            result[offset + k] = tet;
                        }
                    }
                    else
                    {
                        for (int k = 0; k < batch; k++)
                        {
                            var rec = span.Slice(k * stride, stride);
                            var tet = new LightProbeTetrahedron();
                            var indices = tet.indices;
                            var neighbors = tet.neighbors;
                            var matrix = tet.matrix;
                            if (littleEndian)
                            {
                                indices[0] = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(0, 4));
                                indices[1] = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(4, 4));
                                indices[2] = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(8, 4));
                                indices[3] = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(12, 4));
                                neighbors[0] = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(16, 4));
                                neighbors[1] = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(20, 4));
                                neighbors[2] = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(24, 4));
                                neighbors[3] = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(28, 4));
                                for (int m = 0; m < 12; m++)
                                {
                                    matrix[m] = BinaryPrimitives.ReadSingleLittleEndian(rec.Slice(32 + m * 4, 4));
                                }
                            }
                            else
                            {
                                indices[0] = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(0, 4));
                                indices[1] = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(4, 4));
                                indices[2] = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(8, 4));
                                indices[3] = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(12, 4));
                                neighbors[0] = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(16, 4));
                                neighbors[1] = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(20, 4));
                                neighbors[2] = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(24, 4));
                                neighbors[3] = BinaryPrimitives.ReadInt32BigEndian(rec.Slice(28, 4));
                                for (int m = 0; m < 12; m++)
                                {
                                    matrix[m] = BinaryPrimitives.ReadSingleBigEndian(rec.Slice(32 + m * 4, 4));
                                }
                            }
                            result[offset + k] = tet;
                        }
                    }
                    offset += batch;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return result;
        }

        private static LightProbeTetrahedron ReadTetrahedronStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            var tet = new LightProbeTetrahedron();
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                return tet;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "indices[0]":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int i0, depth + 1)) tet.indices[0] = i0;
                        break;
                    case "indices[1]":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int i1, depth + 1)) tet.indices[1] = i1;
                        break;
                    case "indices[2]":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int i2, depth + 1)) tet.indices[2] = i2;
                        break;
                    case "indices[3]":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int i3, depth + 1)) tet.indices[3] = i3;
                        break;
                    case "neighbors[0]":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int n0, depth + 1)) tet.neighbors[0] = n0;
                        break;
                    case "neighbors[1]":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int n1, depth + 1)) tet.neighbors[1] = n1;
                        break;
                    case "neighbors[2]":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int n2, depth + 1)) tet.neighbors[2] = n2;
                        break;
                    case "neighbors[3]":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int n3, depth + 1)) tet.neighbors[3] = n3;
                        break;
                    case "matrix":
                        ReadMatrix3x4Streaming(nodes, nextSibling, reader, ref j, tet.matrix, depth + 1);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return tet;
        }

        private static void ReadMatrix3x4Streaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            float[] matrix,
            int depth)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                return;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                string name = nodes[j].m_Name;
                if (name.Length == 3 && name[0] == 'e'
                    && name[1] is >= '0' and <= '2'
                    && name[2] is >= '0' and <= '3')
                {
                    int slot = (name[1] - '0') * 4 + (name[2] - '0');
                    if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float v, depth + 1))
                    {
                        matrix[slot] = v;
                    }
                }
                else
                {
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                }
            }

            if (align) reader.AlignStream();
        }

        private static Vector3[] ReadVector3VectorStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth,
            CancellationToken cancellationToken)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 0, depth, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<Vector3>();
            }

            Vector3[] result;
            if (count == 0)
            {
                result = Array.Empty<Vector3>();
            }
            else if (IsCanonicalVector3Schema(nodes, nextSibling, elemIndex))
            {
                result = ReadVector3Chunked(reader, count, cancellationToken);
            }
            else
            {
                result = new Vector3[count];
                for (int i = 0; i < count; i++)
                {
                    if ((i & CancellationCheckIntervalMask) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    int eIdx = elemIndex;
                    result[i] = ReadVector3Streaming(nodes, nextSibling, reader, ref eIdx, depth + 1);
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static Vector3[] ReadVector3Chunked(
            ObjectReader reader,
            int count,
            CancellationToken cancellationToken)
        {
            const int stride = 12;
            EnsureRemainingBytes(reader, checked((long)count * stride));
            bool littleEndian = reader.Endian == EndianType.LittleEndian;
            var result = new Vector3[count];
            int chunkCapacity = Math.Max(1, StreamChunkBytes / stride);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkCapacity * stride);
            try
            {
                int offset = 0;
                while (offset < count)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int batch = Math.Min(chunkCapacity, count - offset);
                    int byteCount = batch * stride;
                    ReadExact(reader, buffer, byteCount);
                    var span = buffer.AsSpan(0, byteCount);
                    if (littleEndian && BitConverter.IsLittleEndian)
                    {
                        var floats = MemoryMarshal.Cast<byte, float>(span);
                        for (int k = 0; k < batch; k++)
                        {
                            int f = k * 3;
                            result[offset + k] = new Vector3(floats[f], floats[f + 1], floats[f + 2]);
                        }
                    }
                    else if (littleEndian)
                    {
                        for (int k = 0; k < batch; k++)
                        {
                            int pos = k * stride;
                            result[offset + k] = new Vector3(
                                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos, 4)),
                                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 4, 4)),
                                BinaryPrimitives.ReadSingleLittleEndian(span.Slice(pos + 8, 4)));
                        }
                    }
                    else
                    {
                        for (int k = 0; k < batch; k++)
                        {
                            int pos = k * stride;
                            result[offset + k] = new Vector3(
                                BinaryPrimitives.ReadSingleBigEndian(span.Slice(pos, 4)),
                                BinaryPrimitives.ReadSingleBigEndian(span.Slice(pos + 4, 4)),
                                BinaryPrimitives.ReadSingleBigEndian(span.Slice(pos + 8, 4)));
                        }
                    }
                    offset += batch;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return result;
        }

        private static Vector3 ReadVector3Streaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                return default;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            float x = 0f, y = 0f, z = 0f;
            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "x":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out x, depth + 1);
                        break;
                    case "y":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out y, depth + 1);
                        break;
                    case "z":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out z, depth + 1);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return new Vector3(x, y, z);
        }

        private static ProbeSetIndex[] ReadProbeSetVectorStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth,
            CancellationToken cancellationToken)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 0, depth, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<ProbeSetIndex>();
            }

            ProbeSetIndex[] result;
            if (count == 0)
            {
                result = Array.Empty<ProbeSetIndex>();
            }
            else if (IsCanonicalProbeSetIndexSchema(nodes, nextSibling, elemIndex))
            {
                result = ReadProbeSetsChunked(reader, count, cancellationToken);
            }
            else
            {
                result = new ProbeSetIndex[count];
                for (int i = 0; i < count; i++)
                {
                    if ((i & CancellationCheckIntervalMask) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    int eIdx = elemIndex;
                    result[i] = ReadProbeSetStreaming(nodes, nextSibling, reader, ref eIdx, depth + 1);
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static ProbeSetIndex[] ReadProbeSetsChunked(
            ObjectReader reader,
            int count,
            CancellationToken cancellationToken)
        {
            const int stride = 24;
            EnsureRemainingBytes(reader, checked((long)count * stride));
            bool littleEndian = reader.Endian == EndianType.LittleEndian;
            var result = new ProbeSetIndex[count];
            int chunkCapacity = Math.Max(1, StreamChunkBytes / stride);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkCapacity * stride);
            try
            {
                int offset = 0;
                while (offset < count)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int batch = Math.Min(chunkCapacity, count - offset);
                    int byteCount = batch * stride;
                    ReadExact(reader, buffer, byteCount);
                    var span = buffer.AsSpan(0, byteCount);
                    for (int k = 0; k < batch; k++)
                    {
                        var rec = span.Slice(k * stride, stride);
                        var hash = new byte[16];
                        rec.Slice(0, 16).CopyTo(hash);
                        result[offset + k] = new ProbeSetIndex
                        {
                            m_Hash = hash,
                            m_Offset = littleEndian
                                ? BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(16, 4))
                                : BinaryPrimitives.ReadInt32BigEndian(rec.Slice(16, 4)),
                            m_Size = littleEndian
                                ? BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(20, 4))
                                : BinaryPrimitives.ReadInt32BigEndian(rec.Slice(20, 4))
                        };
                    }
                    offset += batch;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return result;
        }

        private static ProbeSetIndex ReadProbeSetStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            var entry = new ProbeSetIndex();
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                return entry;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "m_Hash":
                        entry.m_Hash = ReadHash128Streaming(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                    case "m_Offset":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int off, depth + 1)) entry.m_Offset = off;
                        break;
                    case "m_Size":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int sz, depth + 1)) entry.m_Size = sz;
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return entry;
        }

        private static NonTetrahedralizedProbeSetIndexEntry[] ReadNonTetMapVectorStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth,
            CancellationToken cancellationToken)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 0, depth, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<NonTetrahedralizedProbeSetIndexEntry>();
            }

            NonTetrahedralizedProbeSetIndexEntry[] result;
            if (count == 0)
            {
                result = Array.Empty<NonTetrahedralizedProbeSetIndexEntry>();
            }
            else if (IsCanonicalNonTetPairSchema(nodes, nextSibling, elemIndex))
            {
                result = ReadNonTetEntriesChunked(reader, count, cancellationToken);
            }
            else
            {
                result = new NonTetrahedralizedProbeSetIndexEntry[count];
                for (int i = 0; i < count; i++)
                {
                    if ((i & CancellationCheckIntervalMask) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    int eIdx = elemIndex;
                    result[i] = ReadNonTetEntryStreaming(nodes, nextSibling, reader, ref eIdx, depth + 1);
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static NonTetrahedralizedProbeSetIndexEntry[] ReadNonTetEntriesChunked(
            ObjectReader reader,
            int count,
            CancellationToken cancellationToken)
        {
            const int stride = 20;
            EnsureRemainingBytes(reader, checked((long)count * stride));
            bool littleEndian = reader.Endian == EndianType.LittleEndian;
            var result = new NonTetrahedralizedProbeSetIndexEntry[count];
            int chunkCapacity = Math.Max(1, StreamChunkBytes / stride);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkCapacity * stride);
            try
            {
                int offset = 0;
                while (offset < count)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int batch = Math.Min(chunkCapacity, count - offset);
                    int byteCount = batch * stride;
                    ReadExact(reader, buffer, byteCount);
                    var span = buffer.AsSpan(0, byteCount);
                    for (int k = 0; k < batch; k++)
                    {
                        var rec = span.Slice(k * stride, stride);
                        var hash = new byte[16];
                        rec.Slice(0, 16).CopyTo(hash);
                        result[offset + k] = new NonTetrahedralizedProbeSetIndexEntry
                        {
                            m_Hash = hash,
                            m_Index = littleEndian
                                ? BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(16, 4))
                                : BinaryPrimitives.ReadInt32BigEndian(rec.Slice(16, 4))
                        };
                    }
                    offset += batch;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return result;
        }

        private static NonTetrahedralizedProbeSetIndexEntry ReadNonTetEntryStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            var entry = new NonTetrahedralizedProbeSetIndexEntry();
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                return entry;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "first":
                        entry.m_Hash = ReadHash128Streaming(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                    case "second":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int idx, depth + 1)) entry.m_Index = idx;
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return entry;
        }

        private static byte[] ReadHash128Streaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            var hash = new byte[16];
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                return hash;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            int bytePos = 0;
            for (int j = childStart; j < childEnd; j++)
            {
                if (bytePos < 16 && nodes[j].m_Type is "UInt8" or "SInt8" or "char")
                {
                    bool childAlign = (nodes[j].m_MetaFlag & 0x4000) != 0;
                    hash[bytePos++] = reader.ReadByte();
                    if (childAlign) reader.AlignStream();
                    j = nextSibling[j] - 1;
                }
                else
                {
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                }
            }

            if (align) reader.AlignStream();
            return hash;
        }

        private static SphericalHarmonicsL2[] ReadBakedCoefficientsVectorStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth,
            CancellationToken cancellationToken)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 0, depth, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<SphericalHarmonicsL2>();
            }

            SphericalHarmonicsL2[] result;
            if (count == 0)
            {
                result = Array.Empty<SphericalHarmonicsL2>();
            }
            else if (IsCanonicalSphericalHarmonicsSchema(nodes, nextSibling, elemIndex))
            {
                result = ReadBakedCoefficientsChunked(reader, count, cancellationToken);
            }
            else
            {
                result = new SphericalHarmonicsL2[count];
                for (int i = 0; i < count; i++)
                {
                    if ((i & CancellationCheckIntervalMask) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    int eIdx = elemIndex;
                    result[i] = ReadSphericalHarmonicsStreaming(nodes, nextSibling, reader, ref eIdx, depth + 1);
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static SphericalHarmonicsL2[] ReadBakedCoefficientsChunked(
            ObjectReader reader,
            int count,
            CancellationToken cancellationToken)
        {
            const int stride = SphericalHarmonicsL2.CoefficientCount * sizeof(float);
            EnsureRemainingBytes(reader, checked((long)count * stride));
            bool littleEndian = reader.Endian == EndianType.LittleEndian;
            var result = new SphericalHarmonicsL2[count];
            int chunkCapacity = Math.Max(1, StreamChunkBytes / stride);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkCapacity * stride);
            try
            {
                int offset = 0;
                while (offset < count)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int batch = Math.Min(chunkCapacity, count - offset);
                    int byteCount = batch * stride;
                    ReadExact(reader, buffer, byteCount);
                    var span = buffer.AsSpan(0, byteCount);
                    if (littleEndian && BitConverter.IsLittleEndian)
                    {
                        var floats = MemoryMarshal.Cast<byte, float>(span);
                        for (int k = 0; k < batch; k++)
                        {
                            var src = floats.Slice(k * SphericalHarmonicsL2.CoefficientCount, SphericalHarmonicsL2.CoefficientCount);
                            var coeffs = new float[SphericalHarmonicsL2.CoefficientCount];
                            src.CopyTo(coeffs);
                            for (int c = 0; c < SphericalHarmonicsL2.CoefficientCount; c++)
                            {
                                if (!float.IsFinite(coeffs[c])) coeffs[c] = 0f;
                            }
                            result[offset + k] = SphericalHarmonicsL2.FromOwnedCoefficients(coeffs);
                        }
                    }
                    else if (littleEndian)
                    {
                        for (int k = 0; k < batch; k++)
                        {
                            var rec = span.Slice(k * stride, stride);
                            var coeffs = new float[SphericalHarmonicsL2.CoefficientCount];
                            for (int c = 0; c < SphericalHarmonicsL2.CoefficientCount; c++)
                            {
                                float v = BinaryPrimitives.ReadSingleLittleEndian(rec.Slice(c * 4, 4));
                                coeffs[c] = float.IsFinite(v) ? v : 0f;
                            }
                            result[offset + k] = SphericalHarmonicsL2.FromOwnedCoefficients(coeffs);
                        }
                    }
                    else
                    {
                        for (int k = 0; k < batch; k++)
                        {
                            var rec = span.Slice(k * stride, stride);
                            var coeffs = new float[SphericalHarmonicsL2.CoefficientCount];
                            for (int c = 0; c < SphericalHarmonicsL2.CoefficientCount; c++)
                            {
                                float v = BinaryPrimitives.ReadSingleBigEndian(rec.Slice(c * 4, 4));
                                coeffs[c] = float.IsFinite(v) ? v : 0f;
                            }
                            result[offset + k] = SphericalHarmonicsL2.FromOwnedCoefficients(coeffs);
                        }
                    }
                    offset += batch;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return result;
        }

        private static SphericalHarmonicsL2 ReadSphericalHarmonicsStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                return default;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            var coeffs = new float[SphericalHarmonicsL2.CoefficientCount];
            int idx = 0;
            for (int j = childStart; j < childEnd; j++)
            {
                if (idx < SphericalHarmonicsL2.CoefficientCount
                    && nodes[j].m_Name.StartsWith("sh[", StringComparison.Ordinal))
                {
                    if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float v, depth + 1))
                    {
                        coeffs[idx] = float.IsFinite(v) ? v : 0f;
                    }
                    idx++;
                }
                else
                {
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                }
            }

            if (align) reader.AlignStream();
            return SphericalHarmonicsL2.FromOwnedCoefficients(coeffs);
        }

        private static LightProbeOcclusion[] ReadBakedLightOcclusionVectorStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth,
            CancellationToken cancellationToken)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 0, depth, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<LightProbeOcclusion>();
            }

            LightProbeOcclusion[] result;
            if (count == 0)
            {
                result = Array.Empty<LightProbeOcclusion>();
            }
            else if (IsCanonicalLightProbeOcclusionSchema(nodes, nextSibling, elemIndex, out bool alignChannels, out bool alignRecord))
            {
                result = ReadBakedLightOcclusionFast(reader, count, alignChannels, alignRecord, cancellationToken);
            }
            else
            {
                result = new LightProbeOcclusion[count];
                for (int i = 0; i < count; i++)
                {
                    if ((i & CancellationCheckIntervalMask) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    int eIdx = elemIndex;
                    result[i] = ReadLightProbeOcclusionStreaming(nodes, nextSibling, reader, ref eIdx, depth + 1);
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static LightProbeOcclusion[] ReadBakedLightOcclusionFast(
            ObjectReader reader,
            int count,
            bool alignChannels,
            bool alignRecord,
            CancellationToken cancellationToken)
        {
            long objectEnd = reader.byteStart + reader.byteSize;
            long remaining = objectEnd - reader.Position;
            if (remaining < checked((long)count * 12L))
            {
                throw new EndOfStreamException($"LightProbes stream truncated: need {checked((long)count * 12L)} bytes, only {Math.Max(0, remaining)} remaining.");
            }

            bool littleEndian = reader.Endian == EndianType.LittleEndian;
            bool nativeLittleEndian = littleEndian && BitConverter.IsLittleEndian;
            var result = new LightProbeOcclusion[count];
            byte[] chunk = ArrayPool<byte>.Shared.Rent(StreamChunkBytes);
            int bufPos = 0;
            int bufLen = 0;
            long logicalPos = reader.Position;
            bool needAlign = alignChannels || alignRecord;

            int FillFor(int needed)
            {
                int avail = bufLen - bufPos;
                if (avail >= needed)
                {
                    return avail;
                }
                if (needed > chunk.Length)
                {
                    byte[] grown = ArrayPool<byte>.Shared.Rent(needed);
                    if (avail > 0) Buffer.BlockCopy(chunk, bufPos, grown, 0, avail);
                    ArrayPool<byte>.Shared.Return(chunk);
                    chunk = grown;
                }
                else if (avail > 0 && bufPos > 0)
                {
                    Buffer.BlockCopy(chunk, bufPos, chunk, 0, avail);
                }
                bufPos = 0;
                bufLen = avail;

                long maxCanRead = objectEnd - (logicalPos + bufLen);
                if (maxCanRead < needed - bufLen)
                {
                    throw new EndOfStreamException($"LightProbes stream truncated: need {needed} bytes, only {bufLen + Math.Max(0, maxCanRead)} remaining.");
                }

                int toRead = (int)Math.Min(chunk.Length - bufLen, maxCanRead);
                while (bufLen < needed)
                {
                    int read = reader.Read(chunk, bufLen, toRead);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of stream while reading {needed} bytes for LightProbes.");
                    }
                    bufLen += read;
                    toRead -= read;
                }
                return bufLen;
            }

            int ReadInt32Buffered()
            {
                FillFor(4);
                int v = littleEndian
                    ? BinaryPrimitives.ReadInt32LittleEndian(chunk.AsSpan(bufPos, 4))
                    : BinaryPrimitives.ReadInt32BigEndian(chunk.AsSpan(bufPos, 4));
                bufPos += 4;
                logicalPos += 4;
                return v;
            }

            try
            {
                for (int i = 0; i < count; i++)
                {
                    if ((i & CancellationCheckIntervalMask) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    int idxLen = ReadInt32Buffered();
                    if (idxLen < 0 || (long)idxLen * 4L > objectEnd - logicalPos)
                    {
                        throw new EndOfStreamException($"LightProbes occlusion index length {idxLen} exceeds remaining object bytes.");
                    }
                    int[] indices;
                    if (idxLen == 0)
                    {
                        indices = Array.Empty<int>();
                    }
                    else
                    {
                        int idxBytes = checked(idxLen * 4);
                        FillFor(idxBytes);
                        indices = new int[idxLen];
                        var span = chunk.AsSpan(bufPos, idxBytes);
                        if (nativeLittleEndian)
                        {
                            MemoryMarshal.Cast<byte, int>(span).CopyTo(indices);
                        }
                        else
                        {
                            for (int j = 0; j < idxLen; j++)
                            {
                                indices[j] = littleEndian
                                    ? BinaryPrimitives.ReadInt32LittleEndian(span.Slice(j * 4, 4))
                                    : BinaryPrimitives.ReadInt32BigEndian(span.Slice(j * 4, 4));
                            }
                        }
                        bufPos += idxBytes;
                        logicalPos += idxBytes;
                    }

                    int valLen = ReadInt32Buffered();
                    if (valLen < 0 || (long)valLen * 4L > objectEnd - logicalPos)
                    {
                        throw new EndOfStreamException($"LightProbes occlusion value length {valLen} exceeds remaining object bytes.");
                    }
                    float[] occlusion;
                    if (valLen == 0)
                    {
                        occlusion = Array.Empty<float>();
                    }
                    else
                    {
                        int valBytes = checked(valLen * 4);
                        FillFor(valBytes);
                        occlusion = new float[valLen];
                        var span = chunk.AsSpan(bufPos, valBytes);
                        if (nativeLittleEndian)
                        {
                            MemoryMarshal.Cast<byte, float>(span).CopyTo(occlusion);
                        }
                        else
                        {
                            for (int j = 0; j < valLen; j++)
                            {
                                occlusion[j] = littleEndian
                                    ? BinaryPrimitives.ReadSingleLittleEndian(span.Slice(j * 4, 4))
                                    : BinaryPrimitives.ReadSingleBigEndian(span.Slice(j * 4, 4));
                            }
                        }
                        bufPos += valBytes;
                        logicalPos += valBytes;
                    }

                    int chLen = ReadInt32Buffered();
                    if (chLen < 0 || (long)chLen > objectEnd - logicalPos)
                    {
                        throw new EndOfStreamException($"LightProbes occlusion channel length {chLen} exceeds remaining object bytes.");
                    }
                    sbyte[] channels;
                    if (chLen == 0)
                    {
                        channels = Array.Empty<sbyte>();
                    }
                    else
                    {
                        FillFor(chLen);
                        channels = new sbyte[chLen];
                        MemoryMarshal.Cast<byte, sbyte>(chunk.AsSpan(bufPos, chLen)).CopyTo(channels);
                        bufPos += chLen;
                        logicalPos += chLen;
                    }

                    if (needAlign)
                    {
                        int pad = (int)((4 - (logicalPos & 3)) & 3);
                        if (pad > 0)
                        {
                            FillFor(pad);
                            bufPos += pad;
                            logicalPos += pad;
                        }
                    }

                    result[i] = new LightProbeOcclusion(indices, occlusion, channels);
                }

                reader.Position = logicalPos;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
            return result;
        }

        private static LightProbeOcclusion ReadLightProbeOcclusionStreaming(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            int depth)
        {
            var occ = new LightProbeOcclusion();
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth);
                return occ;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "m_ProbeOcclusionLightIndex":
                        occ.m_ProbeOcclusionLightIndex = ReadInt32VectorStreaming(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                    case "m_Occlusion":
                        occ.m_Occlusion = ReadSingleVectorStreaming(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                    case "m_OcclusionMaskChannel":
                        occ.m_OcclusionMaskChannel = ReadSByteVectorStreaming(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return occ;
        }

        private static int[] ReadInt32VectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 4, depth, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<int>();
            }

            var result = count == 0 ? Array.Empty<int>() : new int[count];
            bool fast = elemIndex < nodes.Count && nodes[elemIndex].m_Type is "int" or "SInt32" && (nodes[elemIndex].m_MetaFlag & 0x4000) == 0;
            if (fast)
            {
                for (int i = 0; i < count; i++) result[i] = reader.ReadInt32();
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    int tmp = elemIndex;
                    if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref tmp, out int v, depth + 1))
                        result[i] = v;
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static float[] ReadSingleVectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 4, depth, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<float>();
            }

            var result = count == 0 ? Array.Empty<float>() : new float[count];
            bool fast = elemIndex < nodes.Count && nodes[elemIndex].m_Type == "float" && (nodes[elemIndex].m_MetaFlag & 0x4000) == 0;
            if (fast)
            {
                for (int i = 0; i < count; i++) result[i] = reader.ReadSingle();
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    int tmp = elemIndex;
                    if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref tmp, out float v, depth + 1))
                        result[i] = v;
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static sbyte[] ReadSByteVectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 1, depth, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<sbyte>();
            }

            var result = count == 0 ? Array.Empty<sbyte>() : new sbyte[count];
            bool fast = elemIndex < nodes.Count && nodes[elemIndex].m_Type is "SInt8" or "UInt8" or "char" && (nodes[elemIndex].m_MetaFlag & 0x4000) == 0;
            if (fast)
            {
                for (int i = 0; i < count; i++) result[i] = reader.ReadSByte();
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    int tmp = elemIndex;
                    if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref tmp, out int v, depth + 1))
                        result[i] = unchecked((sbyte)v);
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static bool IsCanonicalTetrahedronSchema(List<TypeTreeNode> nodes, int[] nextSibling, int elemIndex)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, elemIndex)) return false;
            int child = elemIndex + 1;
            int end = nextSibling[elemIndex];
            for (int k = 0; k < 4; k++)
            {
                if (child >= end || nodes[child].m_Name != $"indices[{k}]" || nodes[child].m_Type is not ("int" or "SInt32"))
                    return false;
                child = nextSibling[child];
            }
            for (int k = 0; k < 4; k++)
            {
                if (child >= end || nodes[child].m_Name != $"neighbors[{k}]" || nodes[child].m_Type is not ("int" or "SInt32"))
                    return false;
                child = nextSibling[child];
            }
            if (child >= end || nodes[child].m_Name != "matrix" || !TypeTreeHelper.IsClassNode(nodes, child))
                return false;
            int matChild = child + 1;
            int matEnd = nextSibling[child];
            for (int r = 0; r < 3; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    if (matChild >= matEnd
                        || nodes[matChild].m_Type != "float"
                        || nodes[matChild].m_Name.Length != 3
                        || nodes[matChild].m_Name[0] != 'e'
                        || nodes[matChild].m_Name[1] != (char)('0' + r)
                        || nodes[matChild].m_Name[2] != (char)('0' + c))
                        return false;
                    matChild = nextSibling[matChild];
                }
            }
            return matChild == matEnd && nextSibling[child] == end;
        }

        private static bool IsCanonicalVector3Schema(List<TypeTreeNode> nodes, int[] nextSibling, int elemIndex)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, elemIndex)) return false;
            int c0 = elemIndex + 1;
            int end = nextSibling[elemIndex];
            if (c0 >= end || nodes[c0].m_Name != "x" || nodes[c0].m_Type != "float") return false;
            int c1 = nextSibling[c0];
            if (c1 >= end || nodes[c1].m_Name != "y" || nodes[c1].m_Type != "float") return false;
            int c2 = nextSibling[c1];
            if (c2 >= end || nodes[c2].m_Name != "z" || nodes[c2].m_Type != "float") return false;
            return nextSibling[c2] == end;
        }

        private static bool IsCanonicalHash128Schema(List<TypeTreeNode> nodes, int[] nextSibling, int hashIndex)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, hashIndex)) return false;
            int c = hashIndex + 1;
            int end = nextSibling[hashIndex];
            for (int i = 0; i < 16; i++)
            {
                if (c >= end || nodes[c].m_Type is not ("UInt8" or "SInt8") || (nodes[c].m_MetaFlag & 0x4000) != 0)
                    return false;
                c = nextSibling[c];
            }
            return c == end;
        }

        private static bool IsCanonicalProbeSetIndexSchema(List<TypeTreeNode> nodes, int[] nextSibling, int elemIndex)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, elemIndex)) return false;
            int c0 = elemIndex + 1;
            int end = nextSibling[elemIndex];
            if (c0 >= end || nodes[c0].m_Name != "m_Hash" || !IsCanonicalHash128Schema(nodes, nextSibling, c0)) return false;
            int c1 = nextSibling[c0];
            if (c1 >= end || nodes[c1].m_Name != "m_Offset" || nodes[c1].m_Type is not ("int" or "SInt32")) return false;
            int c2 = nextSibling[c1];
            if (c2 >= end || nodes[c2].m_Name != "m_Size" || nodes[c2].m_Type is not ("int" or "SInt32")) return false;
            return nextSibling[c2] == end;
        }

        private static bool IsCanonicalNonTetPairSchema(List<TypeTreeNode> nodes, int[] nextSibling, int elemIndex)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, elemIndex)) return false;
            int c0 = elemIndex + 1;
            int end = nextSibling[elemIndex];
            if (c0 >= end || nodes[c0].m_Name != "first" || !IsCanonicalHash128Schema(nodes, nextSibling, c0)) return false;
            int c1 = nextSibling[c0];
            if (c1 >= end || nodes[c1].m_Name != "second" || nodes[c1].m_Type is not ("int" or "SInt32")) return false;
            return nextSibling[c1] == end;
        }

        private static bool IsCanonicalSphericalHarmonicsSchema(List<TypeTreeNode> nodes, int[] nextSibling, int elemIndex)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, elemIndex)) return false;
            int c = elemIndex + 1;
            int end = nextSibling[elemIndex];
            for (int i = 0; i < SphericalHarmonicsL2.CoefficientCount; i++)
            {
                if (c >= end || nodes[c].m_Type != "float" || !nodes[c].m_Name.StartsWith("sh[", StringComparison.Ordinal))
                    return false;
                c = nextSibling[c];
            }
            return c == end;
        }

        private static bool IsCanonicalLightProbeOcclusionSchema(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int elemIndex,
            out bool alignChannels,
            out bool alignRecord)
        {
            alignChannels = false;
            alignRecord = false;
            if (!TypeTreeHelper.IsClassNode(nodes, elemIndex)) return false;
            alignRecord = (nodes[elemIndex].m_MetaFlag & 0x4000) != 0;

            int c0 = elemIndex + 1;
            int end = nextSibling[elemIndex];
            if (c0 >= end || nodes[c0].m_Name != "m_ProbeOcclusionLightIndex" || !IsSimplePrimitiveVector(nodes, nextSibling, c0, "int", "SInt32", out _))
                return false;
            int c1 = nextSibling[c0];
            if (c1 >= end || nodes[c1].m_Name != "m_Occlusion" || !IsSimplePrimitiveVector(nodes, nextSibling, c1, "float", null, out _))
                return false;
            int c2 = nextSibling[c1];
            if (c2 >= end || nodes[c2].m_Name != "m_OcclusionMaskChannel" || !IsSimplePrimitiveVector(nodes, nextSibling, c2, "SInt8", "UInt8", "char", out alignChannels))
                return false;
            return nextSibling[c2] == end;
        }

        private static bool IsSimplePrimitiveVector(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int vecIndex,
            string allowedType1,
            string? allowedType2,
            out bool align)
            => IsSimplePrimitiveVector(nodes, nextSibling, vecIndex, allowedType1, allowedType2, null, out align);

        private static bool IsSimplePrimitiveVector(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            int vecIndex,
            string allowedType1,
            string? allowedType2,
            string? allowedType3,
            out bool align)
        {
            int vecEnd = nextSibling[vecIndex];
            align = (nodes[vecIndex].m_MetaFlag & 0x4000) != 0;
            int arrayIdx = vecIndex + 1;
            if (arrayIdx >= vecEnd || nodes[arrayIdx].m_Type != "Array")
                return false;
            if ((nodes[arrayIdx].m_MetaFlag & 0x4000) != 0)
                align = true;
            int sizeIdx = arrayIdx + 1;
            if (sizeIdx >= vecEnd) return false;
            int dataIdx = nextSibling[sizeIdx];
            if (dataIdx >= vecEnd || (nodes[dataIdx].m_MetaFlag & 0x4000) != 0)
                return false;
            string elemType = nodes[dataIdx].m_Type;
            return elemType == allowedType1
                || (allowedType2 != null && elemType == allowedType2)
                || (allowedType3 != null && elemType == allowedType3);
        }

        private static void ReadExact(ObjectReader reader, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = reader.Read(buffer, offset, count - offset);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of stream while reading {count} bytes for LightProbes.");
                }
                offset += read;
            }
        }

        private bool TryReadFromTypeTree(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            if (!TypeTreeHelper.TryReadType(typeTree, reader, out OrderedDictionary? dict, out var error) || dict == null)
            {
                throw new InvalidDataException($"Cannot read LightProbes type tree for object {m_PathID}: {error}");
            }

            try
            {
                if (dict.Contains("m_Name") && dict["m_Name"] is string parsedName)
                {
                    m_Name = parsedName;
                }

                // Positions and tetrahedralization reside inside m_Data (Unity 5.0+) or top-level dict
                IDictionary? dataDict = dict.Contains("m_Data") ? dict["m_Data"] as IDictionary : null;
                IDictionary? tetDict = null;
                if (dataDict != null && dataDict.Contains("m_Tetrahedralization") && dataDict["m_Tetrahedralization"] is IDictionary dataTet)
                {
                    tetDict = dataTet;
                }
                else if (dict.Contains("m_Tetrahedralization") && dict["m_Tetrahedralization"] is IDictionary topTet)
                {
                    tetDict = topTet;
                }
                else
                {
                    tetDict = dataDict ?? dict;
                }

                if (tetDict.Contains("m_Tetrahedra") && tetDict["m_Tetrahedra"] is IEnumerable tetSeq && tetDict["m_Tetrahedra"] is not string)
                {
                    var tetrahedra = new List<LightProbeTetrahedron>();
                    foreach (var item in tetSeq)
                    {
                        if (item is not IDictionary tDict)
                        {
                            continue;
                        }

                        var tet = new LightProbeTetrahedron
                        {
                            indices = ReadFixedIntArray(tDict, "indices", 4),
                            neighbors = ReadFixedIntArray(tDict, "neighbors", 4),
                            matrix = ReadMatrix3x4(tDict, "matrix")
                        };
                        tetrahedra.Add(tet);
                    }
                    m_Tetrahedra = tetrahedra.Count > 0 ? tetrahedra.ToArray() : Array.Empty<LightProbeTetrahedron>();
                }

                if (tetDict.Contains("m_HullRays") && tetDict["m_HullRays"] is IEnumerable hullSeq && tetDict["m_HullRays"] is not string)
                {
                    m_HullRays = ReadVector3Array(hullSeq);
                }

                IEnumerable? probeSetsSeq = null;
                if (dataDict != null && dataDict.Contains("m_ProbeSets") && dataDict["m_ProbeSets"] is IEnumerable dataSets && dataDict["m_ProbeSets"] is not string)
                {
                    probeSetsSeq = dataSets;
                }
                else if (dict.Contains("m_ProbeSets") && dict["m_ProbeSets"] is IEnumerable topSets && dict["m_ProbeSets"] is not string)
                {
                    probeSetsSeq = topSets;
                }

                if (probeSetsSeq != null)
                {
                    var sets = new List<ProbeSetIndex>();
                    foreach (var item in probeSetsSeq)
                    {
                        if (item is not IDictionary sDict)
                        {
                            continue;
                        }

                        var entry = new ProbeSetIndex
                        {
                            m_Hash = ReadHash128Bytes(sDict, "m_Hash")
                        };
                        TypeTreeHelper.TryExtractInt32(sDict, "m_Offset", out entry.m_Offset);
                        TypeTreeHelper.TryExtractInt32(sDict, "m_Size", out entry.m_Size);
                        sets.Add(entry);
                    }
                    m_ProbeSets = sets.Count > 0 ? sets.ToArray() : Array.Empty<ProbeSetIndex>();
                }

                IEnumerable? positionsSeq = null;
                if (dataDict != null && dataDict.Contains("m_Positions") && dataDict["m_Positions"] is IEnumerable dataPos && dataDict["m_Positions"] is not string)
                {
                    positionsSeq = dataPos;
                }
                else if (dict.Contains("m_Positions") && dict["m_Positions"] is IEnumerable topPos && dict["m_Positions"] is not string)
                {
                    positionsSeq = topPos;
                }

                if (positionsSeq != null)
                {
                    m_Positions = ReadVector3Array(positionsSeq);
                }

                IEnumerable? nonTetSeq = null;
                if (dataDict != null && dataDict.Contains("m_NonTetrahedralizedProbeSetIndexMap") && dataDict["m_NonTetrahedralizedProbeSetIndexMap"] is IEnumerable dataNonTet && dataDict["m_NonTetrahedralizedProbeSetIndexMap"] is not string)
                {
                    nonTetSeq = dataNonTet;
                }
                else if (dict.Contains("m_NonTetrahedralizedProbeSetIndexMap") && dict["m_NonTetrahedralizedProbeSetIndexMap"] is IEnumerable topNonTet && dict["m_NonTetrahedralizedProbeSetIndexMap"] is not string)
                {
                    nonTetSeq = topNonTet;
                }

                if (nonTetSeq != null)
                {
                    var entries = new List<NonTetrahedralizedProbeSetIndexEntry>();
                    foreach (var item in nonTetSeq)
                    {
                        if (item is not IDictionary pairDict)
                        {
                            continue;
                        }

                        var entry = new NonTetrahedralizedProbeSetIndexEntry
                        {
                            m_Hash = ReadHash128Bytes(pairDict, "first")
                        };
                        TypeTreeHelper.TryExtractInt32(pairDict, "second", out entry.m_Index);
                        entries.Add(entry);
                    }
                    m_NonTetrahedralizedProbeSetIndexMap = entries.Count > 0 ? entries.ToArray() : Array.Empty<NonTetrahedralizedProbeSetIndexEntry>();
                }

                if (dict.Contains("m_BakedCoefficients") && dict["m_BakedCoefficients"] is IEnumerable coeffSeq && dict["m_BakedCoefficients"] is not string)
                {
                    var coeffs = new List<SphericalHarmonicsL2>();
                    foreach (var item in coeffSeq)
                    {
                        if (item is IDictionary shDict && SphericalHarmonicsL2.TryReadFromTypeTree(shDict, out var sh))
                        {
                            coeffs.Add(sh);
                        }
                    }
                    m_BakedCoefficients = coeffs.Count > 0 ? coeffs.ToArray() : Array.Empty<SphericalHarmonicsL2>();
                }

                if (dict.Contains("m_BakedLightOcclusion") && dict["m_BakedLightOcclusion"] is IEnumerable occSeq && dict["m_BakedLightOcclusion"] is not string)
                {
                    var occlusions = new List<LightProbeOcclusion>();
                    foreach (var item in occSeq)
                    {
                        if (item is not IDictionary occDict)
                        {
                            continue;
                        }

                        var occ = new LightProbeOcclusion();
                        if (occDict.Contains("m_ProbeOcclusionLightIndex") && occDict["m_ProbeOcclusionLightIndex"] is IEnumerable idxSeq && occDict["m_ProbeOcclusionLightIndex"] is not string)
                        {
                            occ.m_ProbeOcclusionLightIndex = ReadIntArray(idxSeq);
                        }
                        if (occDict.Contains("m_Occlusion") && occDict["m_Occlusion"] is IEnumerable valSeq && occDict["m_Occlusion"] is not string)
                        {
                            occ.m_Occlusion = ReadFloatArray(valSeq);
                        }
                        if (occDict.Contains("m_OcclusionMaskChannel") && occDict["m_OcclusionMaskChannel"] is IEnumerable chSeq && occDict["m_OcclusionMaskChannel"] is not string)
                        {
                            occ.m_OcclusionMaskChannel = ReadSByteArray(chSeq);
                        }
                        occlusions.Add(occ);
                    }
                    m_BakedLightOcclusion = occlusions.Count > 0 ? occlusions.ToArray() : Array.Empty<LightProbeOcclusion>();
                }

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"LightProbes '{m_Name}' (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private void ReadBinary(ObjectReader reader, CancellationToken cancellationToken)
        {
            try
            {
                bool is5_0OrUp = IsVersionAtLeast(5, 0);
                bool is5_6OrUp = IsVersionAtLeast(5, 6);

                if (is5_0OrUp)
                {
                    EnsureRemainingBytes(reader, 4);
                    int tetCount = reader.ReadInt32();
                    reader.CheckArrayLength(tetCount);
                    if (tetCount > 0)
                    {
                        m_Tetrahedra = ReadTetrahedraChunked(reader, tetCount, cancellationToken);
                    }

                    EnsureRemainingBytes(reader, 4);
                    int hullRayCount = reader.ReadInt32();
                    reader.CheckArrayLength(hullRayCount);
                    if (hullRayCount > 0)
                    {
                        m_HullRays = ReadVector3Chunked(reader, hullRayCount, cancellationToken);
                    }

                    EnsureRemainingBytes(reader, 4);
                    int probeSetCount = reader.ReadInt32();
                    reader.CheckArrayLength(probeSetCount);
                    if (probeSetCount > 0)
                    {
                        m_ProbeSets = ReadProbeSetsChunked(reader, probeSetCount, cancellationToken);
                    }

                    EnsureRemainingBytes(reader, 4);
                    int posCount = reader.ReadInt32();
                    reader.CheckArrayLength(posCount);
                    if (posCount > 0)
                    {
                        m_Positions = ReadVector3Chunked(reader, posCount, cancellationToken);
                    }

                    EnsureRemainingBytes(reader, 4);
                    int nonTetCount = reader.ReadInt32();
                    reader.CheckArrayLength(nonTetCount);
                    if (nonTetCount > 0)
                    {
                        m_NonTetrahedralizedProbeSetIndexMap = ReadNonTetEntriesChunked(reader, nonTetCount, cancellationToken);
                    }
                }

                EnsureRemainingBytes(reader, 4);
                int coeffCount = reader.ReadInt32();
                reader.CheckArrayLength(coeffCount);
                if (coeffCount > 0)
                {
                    m_BakedCoefficients = ReadBakedCoefficientsChunked(reader, coeffCount, cancellationToken);
                }

                if (is5_6OrUp && RemainingObjectBytes(reader) >= 4)
                {
                    int occCount = reader.ReadInt32();
                    reader.CheckArrayLength(occCount);
                    if (occCount > 0)
                    {
                        m_BakedLightOcclusion = ReadBakedLightOcclusionFast(
                            reader,
                            occCount,
                            alignChannels: true,
                            alignRecord: false,
                            cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"LightProbes '{m_Name}' (PathID {m_PathID}): failed to read binary fields ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private static Vector3[] ReadVector3Array(IEnumerable seq)
        {
            var list = new List<Vector3>();
            foreach (var item in seq)
            {
                if (item is IDictionary vDict)
                {
                    TypeTreeHelper.TryExtractSingle(vDict, "x", out float x);
                    TypeTreeHelper.TryExtractSingle(vDict, "y", out float y);
                    TypeTreeHelper.TryExtractSingle(vDict, "z", out float z);
                    list.Add(new Vector3(x, y, z));
                }
            }
            return list.Count > 0 ? list.ToArray() : Array.Empty<Vector3>();
        }

        private static int[] ReadFixedIntArray(IDictionary dict, string key, int length)
        {
            var result = new int[length];
            if (dict.Contains(key) && dict[key] is IEnumerable seq && dict[key] is not string)
            {
                int i = 0;
                foreach (var item in seq)
                {
                    if (i >= length) break;
                    if (item is IConvertible convertible)
                    {
                        try { result[i] = Convert.ToInt32(convertible, CultureInfo.InvariantCulture); }
                        catch { }
                    }
                    i++;
                }
                return result;
            }

            for (int i = 0; i < length; i++)
            {
                string elemKey = string.Create(CultureInfo.InvariantCulture, $"{key}[{i}]");
                TypeTreeHelper.TryExtractInt32(dict, elemKey, out result[i]);
            }
            return result;
        }

        private static float[] ReadMatrix3x4(IDictionary dict, string key)
        {
            var matrix = new float[12];
            if (!dict.Contains(key))
            {
                return matrix;
            }

            if (dict[key] is IDictionary mDict)
            {
                int idx = 0;
                for (int r = 0; r < 3; r++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        string elemKey = string.Create(CultureInfo.InvariantCulture, $"e{r}{c}");
                        TypeTreeHelper.TryExtractSingle(mDict, elemKey, out matrix[idx++]);
                    }
                }
                return matrix;
            }

            if (dict[key] is IEnumerable seq && dict[key] is not string)
            {
                int i = 0;
                foreach (var item in seq)
                {
                    if (i >= 12) break;
                    if (item is IConvertible convertible)
                    {
                        try { matrix[i] = Convert.ToSingle(convertible, CultureInfo.InvariantCulture); }
                        catch { }
                    }
                    i++;
                }
            }
            return matrix;
        }

        private static byte[] ReadHash128Bytes(IDictionary dict, string key)
        {
            var hash = new byte[16];
            if (!dict.Contains(key))
            {
                return hash;
            }

            object? raw = dict[key];
            if (raw is byte[] rawBytes)
            {
                Array.Copy(rawBytes, hash, Math.Min(rawBytes.Length, 16));
                return hash;
            }

            if (raw is IDictionary hDict)
            {
                if (hDict.Contains("bytes") && hDict["bytes"] is IEnumerable byteSeq && hDict["bytes"] is not string)
                {
                    CopyEnumerableBytes(byteSeq, hash);
                    return hash;
                }

                for (int i = 0; i < 16; i++)
                {
                    string paddedKey = i < 10
                        ? string.Create(CultureInfo.InvariantCulture, $"bytes[ {i}]")
                        : string.Create(CultureInfo.InvariantCulture, $"bytes[{i}]");
                    string compactKey = string.Create(CultureInfo.InvariantCulture, $"bytes[{i}]");
                    object? bVal = hDict.Contains(paddedKey) ? hDict[paddedKey] : (hDict.Contains(compactKey) ? hDict[compactKey] : null);
                    if (bVal is IConvertible convertible)
                    {
                        try { hash[i] = Convert.ToByte(convertible, CultureInfo.InvariantCulture); }
                        catch { }
                    }
                }
                return hash;
            }

            if (raw is IEnumerable seq && raw is not string)
            {
                CopyEnumerableBytes(seq, hash);
            }

            return hash;
        }

        private static void CopyEnumerableBytes(IEnumerable seq, byte[] destination)
        {
            int i = 0;
            foreach (var item in seq)
            {
                if (i >= destination.Length) break;
                if (item is IConvertible convertible)
                {
                    try { destination[i] = Convert.ToByte(convertible, CultureInfo.InvariantCulture); }
                    catch { }
                }
                i++;
            }
        }

        private static int[] ReadIntArray(IEnumerable seq)
        {
            var list = new List<int>(4);
            foreach (var item in seq)
            {
                if (item is not IConvertible convertible) continue;
                try { list.Add(Convert.ToInt32(convertible, CultureInfo.InvariantCulture)); }
                catch { }
            }
            return list.ToArray();
        }

        private static float[] ReadFloatArray(IEnumerable seq)
        {
            var list = new List<float>(4);
            foreach (var item in seq)
            {
                if (item is not IConvertible convertible) continue;
                try { list.Add(Convert.ToSingle(convertible, CultureInfo.InvariantCulture)); }
                catch { }
            }
            return list.ToArray();
        }

        private static sbyte[] ReadSByteArray(IEnumerable seq)
        {
            var list = new List<sbyte>(4);
            foreach (var item in seq)
            {
                if (item is not IConvertible convertible) continue;
                try { list.Add(Convert.ToSByte(convertible, CultureInfo.InvariantCulture)); }
                catch { }
            }
            return list.ToArray();
        }

        private bool IsVersionAtLeast(int major, int minor)
        {
            if (version == null || version.Length == 0)
            {
                return false;
            }
            if (version[0] != major)
            {
                return version[0] > major;
            }
            return version.Length > 1 && version[1] >= minor;
        }

        private static void EnsureRemainingBytes(ObjectReader reader, long required)
        {
            long remaining = RemainingObjectBytes(reader);
            if (remaining < required)
            {
                throw new EndOfStreamException($"LightProbes requires {required} bytes, but only {remaining} remain.");
            }
        }

        private static long RemainingObjectBytes(ObjectReader reader)
        {
            long remainingInObject = (long)reader.byteSize - (reader.Position - reader.byteStart);
            long remainingInStream = reader.BaseStream.CanSeek
                ? reader.BaseStream.Length - reader.Position
                : remainingInObject;
            return Math.Min(remainingInObject, remainingInStream);
        }
    }
}
